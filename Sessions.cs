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

/// 读 Pi 的会话目录。只读每个文件的头和尾：几百兆的老会话不能整份读。
public static class Sessions
{
    private const int HeadBytes = 128 * 1024;
    private const int TailBytes = 256 * 1024;
    private const int ScanChunkBytes = 1024 * 1024;
    private const int ScanOverlapBytes = 8 * 1024;
    private const long ScanLimitBytes = 64L * 1024 * 1024;

    private static readonly Regex NameSuffix = new(@"\s*·\s*[0-9A-Za-z-]+$", RegexOptions.Compiled);
    private static readonly Regex Ellipsis = new(@"[…]+$", RegexOptions.Compiled);
    private static readonly Regex Tags = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled);

    private static readonly object Sync = new();
    private static readonly Dictionary<string, (long Length, DateTime Mtime, SessionItem Item)> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly string NamesPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PiDesk", "session-names.json");

    private static readonly Dictionary<string, string> Names = LoadNames();
    private static readonly HashSet<string> ScannedNames = new(StringComparer.OrdinalIgnoreCase);
    private static bool _namesDirty;

    public static string AgentDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pi", "agent");

    public static string Root => Path.Combine(AgentDir, "sessions");

    public static List<WorkspaceItem> Load()
    {
        lock (Sync) return LoadCore();
    }

    private static List<WorkspaceItem> LoadCore()
    {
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
                if (!byDir.TryGetValue(item.Cwd, out var workspace))
                {
                    workspace = new WorkspaceItem { Cwd = item.Cwd, Name = FolderName(item.Cwd) };
                    byDir[item.Cwd] = workspace;
                }
                workspace.Sessions.Add(item);
            }
        }

        FlushNames();

        var list = byDir.Values.ToList();
        foreach (var workspace in list)
        {
            workspace.Sessions.Sort((a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));
        }
        list.Sort((a, b) => string.Compare(a.Cwd, b.Cwd, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    public static bool Archive(string file)
    {
        lock (Sync)
        {
            if (!File.Exists(file)) return false;
            var stamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH-mm-ss-fffZ");
            var trashDir = Path.Combine(AgentDir, "sessions-trash", stamp);
            Directory.CreateDirectory(trashDir);
            File.Move(file, Path.Combine(trashDir, Path.GetFileName(file)), overwrite: true);
            Cache.Remove(file);
            return true;
        }
    }

    public static (int Moved, string TrashDir) Prune(int days, ISet<string> openFiles)
    {
        lock (Sync)
        {
            var cutoff = DateTime.Now.AddDays(-days);
            var stamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH-mm-ss-fffZ");
            var trashDir = Path.Combine(AgentDir, "sessions-trash", stamp);
            var moved = 0;
            foreach (var workspace in LoadCore())
            {
                foreach (var session in workspace.Sessions)
                {
                    if (openFiles.Contains(session.File)) continue;
                    if (session.UpdatedAt >= cutoff) continue;
                    try
                    {
                        Directory.CreateDirectory(trashDir);
                        File.Move(session.File, Path.Combine(trashDir, Path.GetFileName(session.File)), overwrite: true);
                        Cache.Remove(session.File);
                        moved += 1;
                    }
                    catch (IOException)
                    {
                        // 单个文件移动失败不影响其余会话
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // 同上
                    }
                }
            }
            return (moved, trashDir);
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
                return updatedCached;
            }
        }

        var headText = ReadRange(file, 0, (int)Math.Min(HeadBytes, info.Length));
        var head = Parse(headText, false);
        var header = head.Find(record => record.Type == "session");
        if (header?.Cwd is null || header.Cwd.Length == 0) return null;

        List<Record> tail;
        if (info.Length > HeadBytes)
        {
            tail = ReadTailRecords(file, info.Length);
        }
        else
        {
            tail = head;
        }

        var name = "";
        var lastMessageAt = "";
        var lastTimestamp = "";
        var lastUserText = "";
        for (var index = tail.Count - 1; index >= 0; index -= 1)
        {
            var record = tail[index];
            if (lastTimestamp.Length == 0 && record.Timestamp is { Length: > 0 } anyStamp) lastTimestamp = anyStamp;
            if (lastMessageAt.Length == 0 && record.Type == "message" && record.Timestamp is { Length: > 0 } stamp)
            {
                lastMessageAt = stamp;
            }
            if (lastUserText.Length == 0 && record.Type == "message" && record.Role == "user" && record.Text is { Length: > 0 } uText)
            {
                lastUserText = uText;
            }
            if (name.Length == 0 && record.Type == "session_info" && record.Name is { Length: > 0 } written)
            {
                name = written;
            }
            if (name.Length > 0 && lastMessageAt.Length > 0 && lastUserText.Length > 0 && lastTimestamp.Length > 0) break;
        }

        // 名字记录是追加写的，文件一长会滚出尾部窗口：依次退到 名字缓存（含已扫无名标记）→ 往回翻块 → 文件头
        var stampPrefix = info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|";
        if (name.Length > 0)
        {
            RememberName(file, stampPrefix + name);
        }
        else if (Names.TryGetValue(file, out var cachedEntry))
        {
            var sep = cachedEntry.IndexOf('|');
            if (sep > 0)
            {
                var cachedName = cachedEntry[(sep + 1)..];
                if (cachedName.Length > 0) name = cachedName;
                else if (cachedEntry.StartsWith(stampPrefix, StringComparison.Ordinal)) ScannedNames.Add(file);
            }
            else if (cachedEntry.Length > 0)
            {
                name = cachedEntry;
            }
        }

        if (name.Length == 0 && !ScannedNames.Contains(file) && info.Length > TailBytes)
        {
            name = ScanNewestName(file, info.Length);
            ScannedNames.Add(file);
            RememberName(file, stampPrefix + name);
        }
        if (name.Length == 0)
        {
            var headInfo = head.Find(record => record.Type == "session_info" && record.Name is { Length: > 0 });
            if (headInfo?.Name is { } fallbackName) name = fallbackName;
        }

        var first = FirstUserText(head);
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
            Id = header.Id ?? Path.GetFileNameWithoutExtension(file),
            Cwd = header.Cwd,
            Title = displayName,
            Detail = Truncate(first, 200),
            Caption = caption,
            UpdatedAt = updated,
        };
        Cache[file] = (info.Length, info.LastWriteTimeUtc, item);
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

    private static List<Record> ReadTailRecords(string file, long size)
    {
        long length = Math.Min(TailBytes, size);
        while (true)
        {
            var start = size - length;
            var text = ReadRange(file, start, (int)Math.Min(int.MaxValue, length));
            var records = Parse(text, start > 0);
            if (records.Count > 0 || start == 0 || length >= size) return records;
            length = Math.Min(size, length * 4);
            if (length > 16 * 1024 * 1024) return records;
        }
    }

    private static string ScanNewestName(string file, long size)
    {
        var end = size;
        while (end > 0 && size - end < ScanLimitBytes)
        {
            var start = Math.Max(0, end - ScanChunkBytes);
            var text = ReadRange(file, start, (int)(end - start));
            var lines = text.Split('\n');
            for (var index = lines.Length - 1; index >= 0; index -= 1)
            {
                var trimmed = lines[index].Trim();
                if (!trimmed.Contains("\"session_info\"", StringComparison.Ordinal)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    var root = doc.RootElement;
                    if (Text(root, "type") == "session_info" && Text(root, "name") is { Length: > 0 } found)
                    {
                        return found;
                    }
                }
                catch (JsonException)
                {
                    // 跨块切断的行跳过，靠重叠窗口补
                }
            }
            if (start == 0) break;
            end = start + ScanOverlapBytes;
        }
        return "";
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
