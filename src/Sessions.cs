using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PiDesk;

/// 一条会话：文件路径、所属目录、显示用的标题和首句。
public sealed class SessionItem
{
    public required string File { get; init; }
    public required string Id { get; init; }
    public required string Cwd { get; init; }
    /// 行首的名字；Pi 自己起的名字就是首句截断，那种留空，跟网页一致。
    public required string Title { get; init; }
    /// 第二行：第一条用户消息。
    public string Detail { get; init; } = "";
    /// 顶栏标题用的名字：没名字就用首句顶着。
    public required string Caption { get; init; }
    public DateTime UpdatedAt { get; init; }
}

/// 一个工作区：同一个目录下的所有会话。
public sealed class WorkspaceItem
{
    public required string Cwd { get; init; }
    public required string Name { get; init; }
    public List<SessionItem> Sessions { get; } = new();
}

/// 读 Pi 的会话目录。严格只读每个文件的轻量头尾（<= 16KB + 16KB）并持久化索引缓存，绝不整份扫描大文件。
public static class Sessions
{
    private const int HeadBytes = 16 * 1024;
    private const int HeadFallbackBytes = 64 * 1024;
    private const int TailBytes = 16 * 1024;

    private static readonly Regex NameSuffix = new(@"\s*·\s*[0-9A-Za-z-]+$", RegexOptions.Compiled);
    private static readonly Regex Ellipsis = new(@"[…]+$", RegexOptions.Compiled);
    private static readonly Regex Tags = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);

    private static readonly object Sync = new();
    private static readonly object ArchivedSync = new();
    private static readonly string IndexPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PiDesk", "session-index.json");

    private static readonly Dictionary<string, (long Length, DateTime Mtime, SessionItem Item)> Cache = LoadIndex();

    private static readonly string NamesPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PiDesk", "session-names.json");

    private static readonly string ArchivedPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PiDesk", "archived-sessions.json");

    private static readonly Dictionary<string, string> Names = LoadNames();
    private static readonly Dictionary<string, DateTime> Archived = LoadArchived();
    private static bool _namesDirty;
    private static bool _archivedDirty;
    private static bool _indexDirty;
    private static bool _legacyTrashMigrated;

    public static string AgentDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pi", "agent");

    public static string Root => Path.Combine(AgentDir, "sessions");

    public static List<WorkspaceItem> Load()
    {
        lock (Sync) return LoadCore();
    }

    private static List<WorkspaceItem> LoadCore()
    {
        MigrateLegacyTrashOnce();
        var byDir = new Dictionary<string, WorkspaceItem>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(Root)) return new List<WorkspaceItem>();

        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*.jsonl");
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
            {
                SessionItem? item;
                try
                {
                    item = Describe(file);
                }
                catch (IOException)
                {
                    continue;
                }
                catch (UnauthorizedAccessException)
                {
                    continue;
                }

                if (item is null) continue;
                AutoUnarchiveIfNewMessage(item);
                if (!byDir.TryGetValue(item.Cwd, out var workspace))
                {
                    workspace = new WorkspaceItem { Cwd = item.Cwd, Name = FolderName(item.Cwd) };
                    byDir[item.Cwd] = workspace;
                }
                workspace.Sessions.Add(item);
            }
        }

        FlushNames();
        FlushArchived();
        FlushIndex();

        var list = byDir.Values.ToList();
        foreach (var workspace in list)
        {
            workspace.Sessions.Sort((a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));
        }
        list.Sort((a, b) => string.Compare(a.Cwd, b.Cwd, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    public static bool IsArchived(string? file)
    {
        if (string.IsNullOrEmpty(file)) return false;
        lock (ArchivedSync) return Archived.ContainsKey(file);
    }

    public static void SetArchived(string file, bool archived, DateTime? sessionUpdatedAt = null)
    {
        lock (ArchivedSync)
        {
            if (archived)
            {
                var baseline = DateTime.UtcNow;
                if (sessionUpdatedAt is { } updated)
                {
                    var updatedUtc = updated.ToUniversalTime();
                    if (updatedUtc > baseline) baseline = updatedUtc;
                }
                Archived[file] = baseline;
            }
            else
            {
                Archived.Remove(file);
            }
            _archivedDirty = true;
            FlushArchivedLocked();
        }
    }

    public static List<SessionItem> SelectBatchTargets(
        IEnumerable<WorkspaceItem> workspaces,
        int days,
        bool permanentDelete,
        bool onlyArchived,
        ISet<string> openFiles)
    {
        lock (ArchivedSync)
        {
            var cutoff = DateTime.Now.AddDays(-days);
            var list = new List<SessionItem>();
            foreach (var workspace in workspaces)
            {
                foreach (var session in workspace.Sessions)
                {
                    if (openFiles.Contains(session.File)) continue;
                    if (session.UpdatedAt >= cutoff) continue;
                    var isArchived = Archived.ContainsKey(session.File);
                    if (!permanentDelete)
                    {
                        if (isArchived) continue;
                    }
                    else if (onlyArchived && !isArchived)
                    {
                        continue;
                    }
                    list.Add(session);
                }
            }
            return list;
        }
    }

    public static int ArchiveMany(IEnumerable<SessionItem> targets)
    {
        lock (ArchivedSync)
        {
            var nowUtc = DateTime.UtcNow;
            var count = 0;
            foreach (var session in targets)
            {
                if (Archived.ContainsKey(session.File)) continue;
                var baseline = session.UpdatedAt.ToUniversalTime();
                Archived[session.File] = baseline > nowUtc ? baseline : nowUtc;
                count += 1;
            }
            if (count > 0)
            {
                _archivedDirty = true;
                FlushArchivedLocked();
            }
            return count;
        }
    }

    public static (int Deleted, int Failed) DeleteManyPermanently(IEnumerable<SessionItem> targets)
    {
        lock (Sync)
        {
            var deleted = 0;
            var failed = 0;
            foreach (var session in targets)
            {
                try
                {
                    if (File.Exists(session.File)) File.Delete(session.File);
                    if (Cache.Remove(session.File)) _indexDirty = true;
                    lock (ArchivedSync)
                    {
                        if (Archived.Remove(session.File)) _archivedDirty = true;
                    }
                    if (Names.Remove(session.File)) _namesDirty = true;
                    deleted += 1;
                }
                catch (Exception)
                {
                    failed += 1;
                }
            }
            FlushArchived();
            FlushNames();
            FlushIndex();
            return (deleted, failed);
        }
    }

    public static bool DeletePermanently(string file)
    {
        lock (Sync)
        {
            if (!File.Exists(file))
            {
                if (Cache.Remove(file)) _indexDirty = true;
                lock (ArchivedSync)
                {
                    if (Archived.Remove(file)) _archivedDirty = true;
                }
                FlushArchived();
                FlushIndex();
                return false;
            }
            File.Delete(file);
            if (Cache.Remove(file)) _indexDirty = true;
            lock (ArchivedSync)
            {
                if (Archived.Remove(file)) _archivedDirty = true;
            }
            FlushArchived();
            if (Names.Remove(file))
            {
                _namesDirty = true;
                FlushNames();
            }
            FlushIndex();
            return true;
        }
    }

    private static string EncodeSessionDirName(string cwd)
    {
        var trimmed = cwd.TrimEnd('\\', '/');
        var encoded = trimmed.Replace(":\\", "--", StringComparison.Ordinal)
            .Replace(":/", "--", StringComparison.Ordinal)
            .Replace('\\', '-')
            .Replace('/', '-')
            .Replace(':', '-');
        return $"--{encoded}--";
    }

    private static string? ReadHeaderCwd(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            for (var i = 0; i < 8; i++)
            {
                var line = reader.ReadLine();
                if (line is null) break;
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || !trimmed.Contains("\"session\"", StringComparison.Ordinal)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    var root = doc.RootElement;
                    if (Text(root, "type") == "session" && Text(root, "cwd") is { Length: > 0 } cwd)
                        return cwd;
                }
                catch (JsonException)
                {
                }
            }
        }
        catch (Exception)
        {
        }
        return null;
    }

    /// 把旧版物理归档到 sessions-trash 里的 .jsonl 迁回 sessions 目录并标记为软归档，
    /// 已有同名活文件的不覆盖；迁移后清空空目录。
    private static void MigrateLegacyTrashOnce()
    {
        if (_legacyTrashMigrated) return;
        _legacyTrashMigrated = true;

        var trashRoot = Path.Combine(AgentDir, "sessions-trash");
        if (!Directory.Exists(trashRoot)) return;

        var nowUtc = DateTime.UtcNow;
        var migrated = 0;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(trashRoot).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
            {
                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(dir, "*.jsonl").ToList();
                }
                catch (Exception)
                {
                    continue;
                }

                foreach (var file in files)
                {
                    var cwd = ReadHeaderCwd(file);
                    if (string.IsNullOrWhiteSpace(cwd)) continue;

                    var targetDir = Path.Combine(Root, EncodeSessionDirName(cwd));
                    var dest = Path.Combine(targetDir, Path.GetFileName(file));
                    if (File.Exists(dest)) continue;

                    try
                    {
                        var info = new FileInfo(file);
                        var baseline = info.LastWriteTimeUtc > nowUtc ? info.LastWriteTimeUtc : nowUtc;
                        Directory.CreateDirectory(targetDir);
                        File.Move(file, dest);
                        lock (ArchivedSync)
                        {
                            Archived[dest] = baseline;
                            _archivedDirty = true;
                        }
                        migrated += 1;
                    }
                    catch (Exception)
                    {
                        // 单个文件迁移失败不影响其余会话
                    }
                }

                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any())
                        Directory.Delete(dir);
                }
                catch (Exception)
                {
                }
            }

            try
            {
                if (!Directory.EnumerateFileSystemEntries(trashRoot).Any())
                    Directory.Delete(trashRoot);
            }
            catch (Exception)
            {
            }
        }
        catch (Exception)
        {
        }

        if (migrated > 0)
        {
            FlushArchived();
        }
    }

    private static void AutoUnarchiveIfNewMessage(SessionItem item)
    {
        lock (ArchivedSync)
        {
            if (!Archived.TryGetValue(item.File, out var archivedAtUtc)) return;
            if (item.UpdatedAt.ToUniversalTime() > archivedAtUtc.AddSeconds(1))
            {
                Archived.Remove(item.File);
                _archivedDirty = true;
            }
        }
    }

    private static void FlushArchived()
    {
        lock (ArchivedSync) FlushArchivedLocked();
    }

    private static void FlushArchivedLocked()
    {
        if (!_archivedDirty) return;
        _archivedDirty = false;
        try
        {
            var dir = Path.GetDirectoryName(ArchivedPath)!;
            Directory.CreateDirectory(dir);
            var temp = $"{ArchivedPath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(Archived));
            File.Move(temp, ArchivedPath, overwrite: true);
        }
        catch (Exception)
        {
            // 写失败不影响主列表
        }
    }

    public static void Forget(string file)
    {
        lock (Sync) Cache.Remove(file);
    }

    /// 手动刷新时丢掉所有按 (大小, 修改时间) 缓存的结果，强制重读磁盘。
    public static void ClearCache()
    {
        lock (Sync) Cache.Clear();
    }

    public static string FolderName(string cwd)
    {
        var trimmed = cwd.TrimEnd('\\', '/');
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? cwd : name;
    }

    private static string ExtractSessionIdFromFileName(string file)
    {
        var stem = Path.GetFileNameWithoutExtension(file);
        var underscore = stem.LastIndexOf('_');
        return underscore >= 0 && underscore + 1 < stem.Length ? stem[(underscore + 1)..] : stem;
    }

    /// 当会话文件缺少首行 {"type":"session"} 头时（例如大文件被裁剪/移走后旧进程继续追加写入），
    /// 从目录名 `--D--project-shapez-MLJ_Shapez_Mods--` 还原工作区路径（优先按磁盘真实目录分段匹配）。
    private static string? ResolveFallbackCwd(string sessionFile)
    {
        var dirName = Path.GetFileName(Path.GetDirectoryName(sessionFile));
        if (string.IsNullOrEmpty(dirName) || !dirName.StartsWith("--", StringComparison.Ordinal) || !dirName.EndsWith("--", StringComparison.Ordinal))
            return null;
        var inner = dirName[2..^2];
        if (inner.Length < 3 || !char.IsLetter(inner[0]) || inner[1] != '-' || inner[2] != '-')
            return null;

        var root = $"{char.ToUpperInvariant(inner[0])}:\\";
        var rest = inner[3..];
        if (rest.Length == 0) return root;

        var tokens = rest.Split('-');
        return MatchExistingPath(root, tokens, 0) ?? Path.Combine(root, string.Join(Path.DirectorySeparatorChar, tokens));
    }

    private static string? MatchExistingPath(string currentDir, string[] tokens, int index)
    {
        if (index >= tokens.Length)
            return Directory.Exists(currentDir) ? currentDir : null;

        // 优先尝试含连字符的较长目录名（如 pi-desktop），再回退到短分段。
        for (var end = tokens.Length; end > index; end--)
        {
            var segment = string.Join("-", tokens, index, end - index);
            if (segment.Length == 0) continue;
            var candidate = Path.Combine(currentDir, segment);
            if (!Directory.Exists(candidate)) continue;
            var resolved = MatchExistingPath(candidate, tokens, end);
            if (resolved is not null) return resolved;
        }
        return null;
    }

    private static Dictionary<string, DateTime> LoadArchived()
    {
        var map = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(ArchivedPath))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(ArchivedPath));
                if (parsed is not null)
                {
                    foreach (var pair in parsed)
                        map[pair.Key] = DateTime.SpecifyKind(pair.Value, DateTimeKind.Utc);
                }
            }
        }
        catch (Exception)
        {
            // 归档索引损坏时忽略并重新建立
        }
        return map;
    }

    private sealed record CachedIndexEntry(long Length, long MtimeTicks, SessionItem Item);

    private static Dictionary<string, (long Length, DateTime Mtime, SessionItem Item)> LoadIndex()
    {
        var map = new Dictionary<string, (long Length, DateTime Mtime, SessionItem Item)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(IndexPath))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, CachedIndexEntry>>(File.ReadAllText(IndexPath));
                if (parsed is not null)
                {
                    foreach (var (path, entry) in parsed)
                    {
                        if (entry?.Item is null) continue;
                        map[path] = (entry.Length, new DateTime(entry.MtimeTicks, DateTimeKind.Utc), entry.Item);
                    }
                }
            }
        }
        catch (Exception)
        {
            // 索引缓存损坏时重建即可
        }
        return map;
    }

    private static void FlushIndex()
    {
        if (!_indexDirty) return;
        _indexDirty = false;
        try
        {
            var dir = Path.GetDirectoryName(IndexPath)!;
            Directory.CreateDirectory(dir);
            var payload = new Dictionary<string, CachedIndexEntry>(Cache.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (path, entry) in Cache)
            {
                payload[path] = new CachedIndexEntry(entry.Length, entry.Mtime.Ticks, entry.Item);
            }
            var temp = $"{IndexPath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(payload));
            File.Move(temp, IndexPath, overwrite: true);
        }
        catch (Exception)
        {
            // 写失败仅影响下次冷启动速度
        }
    }

    private static Dictionary<string, string> LoadNames()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(NamesPath))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(NamesPath));
                if (parsed is not null)
                {
                    foreach (var pair in parsed) map[pair.Key] = pair.Value;
                }
            }
        }
        catch (Exception)
        {
            // 名字缓存损坏就重新扫
        }
        return map;
    }

    private static void RememberName(string file, string name)
    {
        if (string.IsNullOrEmpty(name)) return;
        if (Names.TryGetValue(file, out var existing) && existing == name) return;
        Names[file] = name;
        _namesDirty = true;
    }

    private static void FlushNames()
    {
        if (!_namesDirty) return;
        _namesDirty = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(NamesPath)!);
            File.WriteAllText(NamesPath, JsonSerializer.Serialize(Names));
        }
        catch (Exception)
        {
            // 写不下只影响下次冷启动速度
        }
    }

    private static SessionItem? Describe(string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists) return null;

        if (Cache.TryGetValue(file, out var cached))
        {
            if (cached.Length == info.Length && cached.Mtime == info.LastWriteTimeUtc)
            {
                return cached.Item;
            }
            if (info.Length > cached.Length && !string.IsNullOrEmpty(cached.Item.Detail))
            {
                var updatedCached = DescribeAppended(file, info, cached.Length, cached.Item);
                Cache[file] = (info.Length, info.LastWriteTimeUtc, updatedCached);
                _indexDirty = true;
                return updatedCached;
            }
        }

        var headLen = (int)Math.Min(HeadBytes, info.Length);
        var (header, first, headName) = ReadHeadSummary(file, headLen);
        if (first.Length == 0 && info.Length > headLen)
        {
            // 少数会话首行或系统消息超过 16KB 时，仅针对该文件补读到 64KB。
            headLen = (int)Math.Min(HeadFallbackBytes, info.Length);
            (header, first, headName) = ReadHeadSummary(file, headLen);
        }
        var cwd = header?.Cwd is { Length: > 0 } headerCwd ? headerCwd : ResolveFallbackCwd(file);
        if (string.IsNullOrEmpty(cwd)) return null;

        string name = "";
        string lastMessageAt = "";
        string lastTimestamp = "";
        string lastUserText = "";
        if (info.Length > headLen)
        {
            (name, lastMessageAt, lastTimestamp, lastUserText) = ReadTailSummary(file, info.Length);
        }
        else if (headName.Length > 0)
        {
            name = headName;
        }

        // 绝不做几十 MB 的文件正文回扫：仅依次检查尾部窗口 → 本地名字缓存 → 文件头。
        var stampPrefix = info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|";
        if (name.Length > 0)
        {
            RememberName(file, stampPrefix + name);
        }
        else if (Names.TryGetValue(file, out var cachedEntry))
        {
            var sep = cachedEntry.IndexOf('|');
            var cachedName = sep > 0 ? cachedEntry[(sep + 1)..] : cachedEntry;
            if (cachedName.Length > 0) name = cachedName;
        }

        if (name.Length == 0 && headName.Length > 0)
            name = headName;

        if (first.Length == 0) first = lastUserText;
        var label = NameSuffix.Replace(name, "").Trim();
        // Pi 自己起的名字就是首句截断，跟下面的首句重复，这种就留空只显示首句。
        var stem = Ellipsis.Replace(label, "").Trim();
        var displayName = stem.Length > 0 && first.StartsWith(stem, StringComparison.Ordinal) ? "" : label;

        var activeStamp = lastMessageAt.Length > 0 ? lastMessageAt : lastTimestamp;
        var updated = DateTime.TryParse(activeStamp, out var stampTime)
            ? stampTime.ToLocalTime()
            : info.LastWriteTime;

        var caption = label.Length > 0 ? label : first.Length > 0 ? Truncate(first, 48) : Path.GetFileNameWithoutExtension(file);
        var item = new SessionItem
        {
            File = file,
            Id = header?.Id ?? ExtractSessionIdFromFileName(file),
            Cwd = cwd,
            Title = displayName,
            Detail = Truncate(first, 200),
            Caption = caption,
            UpdatedAt = updated,
        };
        Cache[file] = (info.Length, info.LastWriteTimeUtc, item);
        _indexDirty = true;
        return item;
    }

    private static SessionItem DescribeAppended(string file, FileInfo info, long cachedLength, SessionItem cachedItem)
    {
        var deltaStart = Math.Max(cachedLength, info.Length - 65536);
        var text = ReadRange(file, deltaStart, (int)(info.Length - deltaStart));
        var lines = text.Split('\n');
        var scanForInfo = text.Contains("\"session_info\"", StringComparison.Ordinal);
        var minIndex = deltaStart > cachedLength ? 1 : 0;

        var lastMessageAt = "";
        var lastTimestamp = "";
        var foundName = "";
        var hasSessionInfo = false;

        for (var index = lines.Length - 1; index >= minIndex; index -= 1)
        {
            var trimmed = lines[index].Trim();
            if (trimmed.Length == 0) continue;
            var maybeInfo = scanForInfo && trimmed.Contains("\"session_info\"", StringComparison.Ordinal);
            var maybeTimestamp = trimmed.Contains("\"timestamp\"", StringComparison.Ordinal);
            if (!maybeInfo && !maybeTimestamp) continue;

            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                var type = Text(root, "type") ?? "";
                if (maybeTimestamp && lastMessageAt.Length == 0 && Text(root, "timestamp") is { Length: > 0 } stamp)
                {
                    if (lastTimestamp.Length == 0) lastTimestamp = stamp;
                    if (type == "message") lastMessageAt = stamp;
                }
                if (maybeInfo && !hasSessionInfo && type == "session_info" && Text(root, "name") is { Length: > 0 } nameWritten)
                {
                    hasSessionInfo = true;
                    foundName = nameWritten;
                }
                if (lastMessageAt.Length > 0 && (!scanForInfo || hasSessionInfo)) break;
            }
            catch (JsonException)
            {
                // 半条记录或未写完的行，跳过
            }
        }

        var activeStamp = lastMessageAt.Length > 0 ? lastMessageAt : lastTimestamp;
        var updated = activeStamp.Length > 0 && DateTime.TryParse(activeStamp, out var stampTime)
            ? stampTime.ToLocalTime()
            : cachedItem.UpdatedAt;

        var displayName = cachedItem.Title;
        var caption = cachedItem.Caption;
        if (hasSessionInfo)
        {
            var label = NameSuffix.Replace(foundName, "").Trim();
            var stem = Ellipsis.Replace(label, "").Trim();
            displayName = stem.Length > 0 && cachedItem.Detail.StartsWith(stem, StringComparison.Ordinal) ? "" : label;
            if (label.Length > 0) caption = label;
            var stampPrefix = info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|";
            RememberName(file, stampPrefix + foundName);
        }

        return new SessionItem
        {
            File = cachedItem.File,
            Id = cachedItem.Id,
            Cwd = cachedItem.Cwd,
            Title = displayName,
            Detail = cachedItem.Detail,
            Caption = caption,
            UpdatedAt = updated,
        };
    }

    /// 快速扫头部：拿到 session 头、首条用户消息和头部名字就提前停止，不解析其余无关 JSON 行。
    private static (Record? Header, string FirstUser, string HeadName) ReadHeadSummary(string file, int length)
    {
        var text = ReadRange(file, 0, length);
        var lines = text.Split('\n');
        Record? header = null;
        var firstUser = "";
        var headName = "";
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var wantSession = header is null && line.Contains("\"session\"", StringComparison.Ordinal);
            var wantInfo = headName.Length == 0 && line.Contains("\"session_info\"", StringComparison.Ordinal);
            var wantUser = firstUser.Length == 0 && line.Contains("\"user\"", StringComparison.Ordinal);
            if (!wantSession && !wantInfo && !wantUser) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var rec = Read(doc.RootElement);
                if (header is null && rec.Type == "session") header = rec;
                else if (headName.Length == 0 && rec.Type == "session_info" && rec.Name is { Length: > 0 } n) headName = n;
                else if (firstUser.Length == 0 && rec.Type == "message" && rec.Role == "user" && rec.Text is { Length: > 0 } t) firstUser = t;
                if (header is not null && firstUser.Length > 0 && headName.Length > 0) break;
            }
            catch (JsonException)
            {
                // 半条或写坏的行，跳过
            }
        }
        return (header, firstUser, headName);
    }

    /// 单次固定上限倒扫尾部：只解析最后几条含 timestamp / session_info 的行，拿到即停。
    private static (string Name, string LastMessageAt, string LastTimestamp, string LastUserText) ReadTailSummary(string file, long size)
    {
        var length = (int)Math.Min(TailBytes, size);
        var start = size - length;
        var text = ReadRange(file, start, length);
        var lines = text.Split('\n');
        var minIndex = start > 0 ? 1 : 0;
        var hasInfoToken = text.Contains("\"session_info\"", StringComparison.Ordinal);

        var name = "";
        var lastMessageAt = "";
        var lastTimestamp = "";
        var lastUserText = "";
        for (var index = lines.Length - 1; index >= minIndex; index -= 1)
        {
            var line = lines[index].Trim();
            if (line.Length == 0) continue;
            var wantInfo = hasInfoToken && name.Length == 0 && line.Contains("\"session_info\"", StringComparison.Ordinal);
            var wantStamp = lastMessageAt.Length == 0 && line.Contains("\"timestamp\"", StringComparison.Ordinal);
            if (!wantInfo && !wantStamp) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var rec = Read(doc.RootElement);
                if (lastTimestamp.Length == 0 && rec.Timestamp is { Length: > 0 } anyStamp) lastTimestamp = anyStamp;
                if (lastMessageAt.Length == 0 && rec.Type == "message" && rec.Timestamp is { Length: > 0 } stamp) lastMessageAt = stamp;
                if (lastUserText.Length == 0 && rec.Type == "message" && rec.Role == "user" && rec.Text is { Length: > 0 } uText) lastUserText = uText;
                if (name.Length == 0 && rec.Type == "session_info" && rec.Name is { Length: > 0 } written) name = written;
                if (lastMessageAt.Length > 0 && (!hasInfoToken || name.Length > 0)) break;
            }
            catch (JsonException)
            {
                // 半条或写坏的行，跳过
            }
        }
        return (name, lastMessageAt, lastTimestamp, lastUserText);
    }

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length] + "…";

    private static string FirstUserText(List<Record> records)
    {
        foreach (var record in records)
        {
            if (record.Type == "message" && record.Role == "user" && record.Text is { Length: > 0 } text) return text;
        }
        return "";
    }

    private static string ReadRange(string file, long start, int length)
    {
        if (length <= 0) return "";
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.SequentialScan);
        stream.Seek(start, SeekOrigin.Begin);
        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var count = stream.Read(buffer, read, length - read);
            if (count <= 0) break;
            read += count;
        }
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    /// 按行解析；从文件中间读起来的第一行可能是半条记录，丢掉。
    private static List<Record> Parse(string text, bool dropFirstLine)
    {
        var records = new List<Record>();
        var lines = text.Split('\n');
        for (var index = dropFirstLine ? 1 : 0; index < lines.Length; index += 1)
        {
            var line = lines[index].Trim();
            if (line.Length == 0) continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                records.Add(Read(document.RootElement));
            }
            catch (JsonException)
            {
                // 半条记录或写坏的记录，跳过
            }
        }
        return records;
    }

    private static Record Read(JsonElement root)
    {
        var type = Text(root, "type") ?? "";
        string? role = null;
        string? message = null;
        if (root.TryGetProperty("message", out var body) && body.ValueKind == JsonValueKind.Object)
        {
            role = Text(body, "role");
            message = role == "user" ? UserText(body) : null;
        }
        return new Record(type, Text(root, "timestamp"), Text(root, "name"), role, message, Text(root, "cwd"), Text(root, "id"));
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? UserText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content)) return null;
        string raw;
        if (content.ValueKind == JsonValueKind.String)
        {
            raw = content.GetString() ?? "";
        }
        else if (content.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind == JsonValueKind.Object && Text(part, "type") == "text" && Text(part, "text") is { } text)
                {
                    parts.Add(text);
                }
            }
            raw = string.Join(" ", parts);
        }
        else
        {
            return null;
        }

        var stripped = Spaces.Replace(Tags.Replace(raw, " "), " ").Trim();
        return stripped.Length == 0 ? null : stripped;
    }

    private sealed record Record(string Type, string? Timestamp, string? Name, string? Role, string? Text, string? Cwd, string? Id);
}
