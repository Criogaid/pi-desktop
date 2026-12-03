using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiDesk;

internal sealed record ExportPackageResult(string ZipPath, string ShaPath, int FileCount, string Output);
internal enum CpaAuthSeedStatus { AlreadyConfigured, Seeded, NotFound }
internal sealed record ImportConfigResult(int ImportedCount, int SkippedPrivateCount, string? BackupDir, CpaAuthSeedStatus CpaAuthStatus, string? CpaAuthSource);

internal static class MigrationManager
{
    private static readonly string[] PrivatePrefixes =
    [
        "sessions/",
        "collab/",
        "clipboard-images/",
        "install/",
        "dist/",
        ".codex/",
    ];

    private static readonly HashSet<string> PrivateFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "auth.json",
        "models-store.json",
        "MANIFEST.txt",
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mjs",
        ".cmd",
        ".ps1",
        ".sh",
        ".json",
        ".md",
    };

    public static string DefaultConfigExportDir() => Path.Combine(Shell.AgentDir, "dist");

    public static string DefaultExeExportDir()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "PiDesk.csproj")))
                return Path.Combine(folder.FullName, "dist");
        }
        var parent = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return Path.Combine(parent?.FullName ?? AppContext.BaseDirectory, "dist");
    }

    public static ExportPackageResult ExportExe(string targetDirectory)
    {
        var sourceDir = Path.GetFullPath(AppContext.BaseDirectory);
        var outDir = Path.GetFullPath(targetDirectory);
        Directory.CreateDirectory(outDir);

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var rootName = $"PiDesk-{stamp}";
        var zipPath = Path.Combine(outDir, $"{rootName}.zip");
        var shaPath = zipPath + ".sha256";
        var count = 0;

        if (File.Exists(zipPath)) File.Delete(zipPath);
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(sourceDir, file);
                if (ShouldSkipExeFile(rel)) continue;
                var entryName = $"{rootName}/{rel.Replace('\\', '/')}";
                archive.CreateEntryFromFile(file, entryName, CompressionLevel.Optimal);
                count += 1;
            }
        }

        if (count == 0)
        {
            File.Delete(zipPath);
            throw new InvalidOperationException($"当前运行目录没有可打包的 PiDesk 文件：{sourceDir}");
        }

        var digest = ComputeSha256(zipPath);
        File.WriteAllText(shaPath, $"{digest}  {Path.GetFileName(zipPath)}\n", new UTF8Encoding(false));
        return new ExportPackageResult(zipPath, shaPath, count, "");
    }

    public static async Task<ExportPackageResult> ExportConfigAsync(string targetDirectory)
    {
        var node = Shell.ResolveNode();
        if (node is null)
            throw new InvalidOperationException("未检测到 Node.js（22+ LTS）。请先安装 Node.js：https://nodejs.org/");

        var packageScript = Path.Combine(Shell.AgentDir, "scripts", "package.mjs");
        if (!File.Exists(packageScript))
            throw new FileNotFoundException($"找不到打包脚本：{packageScript}", packageScript);

        var outDir = Path.GetFullPath(targetDirectory);
        Directory.CreateDirectory(outDir);

        var start = new ProcessStartInfo(node)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Shell.AgentDir,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add(packageScript);
        start.ArgumentList.Add(outDir);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动配置打包脚本。");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0)
        {
            var detail = (stderr + "\n" + stdout).Trim();
            throw new InvalidOperationException(string.IsNullOrEmpty(detail) ? $"打包脚本退出码：{process.ExitCode}" : detail);
        }

        string? zipPath = null;
        foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            const string prefix = "复刻包：";
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                zipPath = line[prefix.Length..].Trim();
                break;
            }
        }
        if (string.IsNullOrEmpty(zipPath) || !File.Exists(zipPath))
        {
            zipPath = Directory.EnumerateFiles(outDir, "pi-agent-*.zip")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault() ?? throw new FileNotFoundException($"未在 {outDir} 找到生成的配置压缩包。");
        }

        var shaPath = zipPath + ".sha256";
        if (!File.Exists(shaPath))
        {
            var digest = ComputeSha256(zipPath);
            File.WriteAllText(shaPath, $"{digest}  {Path.GetFileName(zipPath)}\n", new UTF8Encoding(false));
        }

        var count = 0;
        foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            const string prefix = "条目：";
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var parts = line[prefix.Length..].Trim().Split(' ');
            if (parts.Length > 0 && int.TryParse(parts[0], out var parsed)) count = parsed;
            break;
        }

        return new ExportPackageResult(zipPath, shaPath, count, stdout.Trim());
    }

    public static ImportConfigResult ImportConfig(string zipPath)
    {
        var fullZip = Path.GetFullPath(zipPath);
        if (!File.Exists(fullZip))
            throw new FileNotFoundException($"找不到配置压缩包：{fullZip}", fullZip);

        var shaPath = fullZip + ".sha256";
        if (File.Exists(shaPath))
        {
            var expected = File.ReadAllText(shaPath, Encoding.UTF8).Trim().Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (string.IsNullOrEmpty(expected) || expected.Length != 64)
                throw new InvalidDataException($"校验文件格式无效：{shaPath}");
            var actual = ComputeSha256(fullZip);
            if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"配置包 SHA-256 校验失败。\n预期：{expected}\n实际：{actual}");
        }

        var agentDir = Path.GetFullPath(Shell.AgentDir);
        var homeDir = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        var nodeExe = Shell.ResolveNode();

        using var archive = ZipFile.OpenRead(fullZip);
        var entries = archive.Entries
            .Where(e => !string.IsNullOrEmpty(e.Name))
            .Select(e => (Entry: e, Normalized: e.FullName.Replace('\\', '/').TrimStart('/')))
            .ToList();

        if (entries.Count == 0)
            throw new InvalidDataException("配置压缩包为空。");

        var prefix = DetectCommonPrefix(entries.Select(x => x.Normalized));
        var mapped = new List<(ZipArchiveEntry Entry, string RelPath)>(entries.Count);
        foreach (var (entry, normalized) in entries)
        {
            var rel = prefix.Length > 0 ? normalized[prefix.Length..] : normalized;
            if (string.IsNullOrEmpty(rel)) continue;
            mapped.Add((entry, rel));
        }

        var hasManifest = mapped.Any(x => string.Equals(x.RelPath, "MANIFEST.txt", StringComparison.OrdinalIgnoreCase));
        var hasAgents = mapped.Any(x => string.Equals(x.RelPath, "AGENTS.md", StringComparison.OrdinalIgnoreCase));
        if (!hasManifest || !hasAgents)
            throw new InvalidDataException("所选压缩包不是有效的 Pi 配置复刻包（缺少 MANIFEST.txt 或 AGENTS.md）。");

        Directory.CreateDirectory(agentDir);
        var agentRootWithSep = agentDir.EndsWith(Path.DirectorySeparatorChar)
            ? agentDir
            : agentDir + Path.DirectorySeparatorChar;

        string? backupDir = null;
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var imported = 0;
        var skippedPrivate = 0;

        foreach (var (entry, rel) in mapped)
        {
            if (IsPrivatePath(rel))
            {
                skippedPrivate += 1;
                continue;
            }

            var relWin = rel.Replace('/', Path.DirectorySeparatorChar);
            var dest = Path.GetFullPath(Path.Combine(agentDir, relWin));
            if (!dest.StartsWith(agentRootWithSep, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"压缩包内包含非法路径：{rel}");

            var destDir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);

            if (File.Exists(dest))
            {
                backupDir ??= Path.Combine(agentDir, ".codex", "trash", $"import-backup-{stamp}");
                var backupTarget = Path.Combine(backupDir, relWin);
                var backupParent = Path.GetDirectoryName(backupTarget);
                if (!string.IsNullOrEmpty(backupParent)) Directory.CreateDirectory(backupParent);
                File.Copy(dest, backupTarget, overwrite: true);
            }

            var ext = Path.GetExtension(rel);
            if (TextExtensions.Contains(ext))
            {
                using var stream = entry.Open();
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var text = reader.ReadToEnd();
                text = RestorePlaceholders(text, rel, ext, agentDir, homeDir, nodeExe);
                File.WriteAllText(dest, text, new UTF8Encoding(false));
            }
            else
            {
                using var input = entry.Open();
                using var output = File.Create(dest);
                input.CopyTo(output);
            }

            imported += 1;
        }

        var (authStatus, authSource) = TryEnsureLocalCpaAuth(agentDir, homeDir);
        return new ImportConfigResult(imported, skippedPrivate, backupDir, authStatus, authSource);
    }

    private static (CpaAuthSeedStatus Status, string? Source) TryEnsureLocalCpaAuth(string agentDir, string homeDir)
    {
        var authPath = Path.Combine(agentDir, "auth.json");
        JsonObject? existingRoot = null;
        if (File.Exists(authPath))
        {
            try
            {
                existingRoot = JsonNode.Parse(File.ReadAllText(authPath, Encoding.UTF8)) as JsonObject;
                var existingKey = existingRoot?["custom"]?["key"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(existingKey))
                    return (CpaAuthSeedStatus.AlreadyConfigured, null);
            }
            catch
            {
                existingRoot = null;
            }
        }

        string? resolvedKey = null;
        string? resolvedSource = null;

        var envKey = Environment.GetEnvironmentVariable("CPA_API_KEY")?.Trim();
        if (!string.IsNullOrEmpty(envKey))
        {
            resolvedKey = envKey;
            resolvedSource = "环境变量 CPA_API_KEY";
        }
        else
        {
            foreach (var candidate in LocalCpaConfigCandidates(homeDir))
            {
                if (!File.Exists(candidate)) continue;
                try
                {
                    var key = ParseCpaConfigApiKey(File.ReadAllText(candidate, Encoding.UTF8));
                    if (!string.IsNullOrEmpty(key))
                    {
                        resolvedKey = key;
                        resolvedSource = candidate;
                        break;
                    }
                }
                catch
                {
                    // Ignore unreadable candidate files.
                }
            }
        }

        if (string.IsNullOrEmpty(resolvedKey))
            return (CpaAuthSeedStatus.NotFound, null);

        var root = existingRoot ?? new JsonObject();
        root["custom"] = new JsonObject
        {
            ["type"] = "api_key",
            ["key"] = resolvedKey,
        };
        Directory.CreateDirectory(agentDir);
        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        File.WriteAllText(authPath, json, new UTF8Encoding(false));
        return (CpaAuthSeedStatus.Seeded, resolvedSource);
    }

    private static List<string> LocalCpaConfigCandidates(string homeDir)
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var full = Path.GetFullPath(path.Trim());
            if (seen.Add(full)) candidates.Add(full);
        }

        Add(Environment.GetEnvironmentVariable("CPA_CONFIG_PATH"));

        try
        {
            foreach (var proc in Process.GetProcessesByName("cli-proxy-api"))
            {
                using (proc)
                {
                    try
                    {
                        var exe = proc.MainModule?.FileName;
                        var dir = string.IsNullOrEmpty(exe) ? null : Path.GetDirectoryName(exe);
                        if (!string.IsNullOrEmpty(dir)) Add(Path.Combine(dir, "config.yaml"));
                    }
                    catch
                    {
                        // Ignore inaccessible process module details.
                    }
                }
            }
        }
        catch
        {
            // Ignore process enumeration errors.
        }

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(pf)) Add(Path.Combine(pf, "CLIProxyAPI", "config.yaml"));
        if (!string.IsNullOrEmpty(pf86)) Add(Path.Combine(pf86, "CLIProxyAPI", "config.yaml"));
        if (!string.IsNullOrEmpty(localApp)) Add(Path.Combine(localApp, "CLIProxyAPI", "config.yaml"));
        if (!string.IsNullOrEmpty(appData)) Add(Path.Combine(appData, "CLIProxyAPI", "config.yaml"));
        Add(Path.Combine(homeDir, ".cli-proxy-api", "config.yaml"));
        Add(Path.Combine(homeDir, ".cliproxyapi", "config.yaml"));
        Add(Path.Combine(homeDir, "CLIProxyAPI", "config.yaml"));
        return candidates;
    }

    private static string? ParseCpaConfigApiKey(string yamlText)
    {
        var lines = yamlText.Split(["\r\n", "\n"], StringSplitOptions.None);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!line.StartsWith("api-keys", StringComparison.Ordinal)) continue;
            var rest = line["api-keys".Length..];
            var trimmedKey = rest.TrimStart();
            if (!trimmedKey.StartsWith(':')) continue;

            var inline = StripYamlComment(trimmedKey[1..]).Trim();
            if (inline.StartsWith('[') && inline.EndsWith(']'))
            {
                var inner = inline[1..^1].Trim();
                if (inner.Length == 0) return null;
                foreach (var part in inner.Split(','))
                {
                    var value = UnquoteYamlScalar(part);
                    if (!string.IsNullOrEmpty(value)) return value;
                }
                return null;
            }
            if (inline.Length > 0)
            {
                var value = UnquoteYamlScalar(inline);
                if (!string.IsNullOrEmpty(value)) return value;
            }

            for (var j = i + 1; j < lines.Length; j++)
            {
                var next = lines[j];
                if (string.IsNullOrWhiteSpace(next) || next.TrimStart().StartsWith('#')) continue;
                if (!char.IsWhiteSpace(next[0])) break;

                var t = next.TrimStart();
                if (!t.StartsWith('-')) continue;
                if (t.Length > 1 && !char.IsWhiteSpace(t[1])) continue;
                var value = UnquoteYamlScalar(t[1..]);
                if (!string.IsNullOrEmpty(value)) return value;
            }
            return null;
        }
        return null;
    }

    private static string StripYamlComment(string raw)
    {
        char? quote = null;
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (quote == '"')
            {
                if (ch == '\\' && i + 1 < raw.Length) { i++; continue; }
                if (ch == '"') quote = null;
            }
            else if (quote == '\'')
            {
                if (ch == '\'')
                {
                    if (i + 1 < raw.Length && raw[i + 1] == '\'') { i++; continue; }
                    quote = null;
                }
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
            }
            else if (ch == '#' && (i == 0 || char.IsWhiteSpace(raw[i - 1])))
            {
                return raw[..i];
            }
        }
        return raw;
    }

    private static string UnquoteYamlScalar(string raw)
    {
        var trimmed = StripYamlComment(raw).Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
            return trimmed[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\").Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '\'' && trimmed[^1] == '\'')
            return trimmed[1..^1].Replace("''", "'").Trim();
        return trimmed;
    }

    private static string RestorePlaceholders(string text, string relPath, string ext, string agentDir, string homeDir, string? nodeExe)
    {
        if (string.Equals(ext, ".json", StringComparison.OrdinalIgnoreCase))
        {
            var agentJson = agentDir.Replace("\\", "\\\\", StringComparison.Ordinal);
            var homeJson = homeDir.Replace("\\", "\\\\", StringComparison.Ordinal);
            var restored = text.Replace("%AGENT_DIR%", agentJson, StringComparison.Ordinal)
                .Replace("%HOME%", homeJson, StringComparison.Ordinal);

            if (string.Equals(relPath, "pi-lsp.json", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(nodeExe))
            {
                try
                {
                    var root = JsonNode.Parse(restored);
                    if (root?["servers"] is JsonObject servers)
                    {
                        foreach (var lang in new[] { "typescript", "python" })
                        {
                            if (servers[lang]?["command"] is JsonArray cmd && cmd.Count > 0)
                                cmd[0] = nodeExe;
                        }
                        restored = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
                    }
                }
                catch (JsonException)
                {
                }
            }
            return restored;
        }

        return text.Replace("%AGENT_DIR%", agentDir, StringComparison.Ordinal)
            .Replace("%HOME%", homeDir, StringComparison.Ordinal);
    }

    private static string DetectCommonPrefix(IEnumerable<string> paths)
    {
        var list = paths.ToList();
        if (list.Count == 0) return "";
        var firstSlash = list[0].IndexOf('/');
        if (firstSlash <= 0) return "";
        var candidate = list[0][..(firstSlash + 1)];
        return list.All(p => p.StartsWith(candidate, StringComparison.Ordinal)) ? candidate : "";
    }

    private static bool IsPrivatePath(string rel)
    {
        if (PrivateFiles.Contains(rel)) return true;
        return PrivatePrefixes.Any(prefix => rel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ShouldSkipExeFile(string relPath)
    {
        var normalized = relPath.Replace('\\', '/');
        if (normalized.StartsWith("dist/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith(".codex/", StringComparison.OrdinalIgnoreCase))
            return true;
        var ext = Path.GetExtension(normalized);
        return ext.Equals(".pdb", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".sha256", StringComparison.OrdinalIgnoreCase);
    }

    private static string ComputeSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        var hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
