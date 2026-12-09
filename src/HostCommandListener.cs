using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Threading;

namespace PiDesk;

internal sealed class HostCommandRequest
{
    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("action")]
    public string? Action { get; init; }

    [JsonPropertyName("cwd")]
    public string? Cwd { get; init; }

    [JsonPropertyName("sessionFile")]
    public string? SessionFile { get; init; }

    [JsonPropertyName("sessionId")]
    public string? SessionId { get; init; }

    [JsonPropertyName("tag")]
    public string? Tag { get; init; }

    [JsonPropertyName("key")]
    public string? Key { get; init; }

    [JsonPropertyName("activate")]
    public bool? Activate { get; init; }
}

internal sealed class HostCommandResult
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("error")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; set; }

    [JsonPropertyName("action")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Action { get; set; }

    [JsonPropertyName("key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Key { get; set; }

    [JsonPropertyName("tag")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tag { get; set; }

    [JsonPropertyName("cwd")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Cwd { get; set; }

    [JsonPropertyName("sessionFile")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SessionFile { get; set; }

    [JsonPropertyName("sessionId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SessionId { get; set; }

    [JsonPropertyName("activated")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Activated { get; set; }

    [JsonPropertyName("alreadyOpen")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AlreadyOpen { get; set; }

    [JsonPropertyName("pid")]
    public int Pid { get; set; } = Environment.ProcessId;

    [JsonPropertyName("activeKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActiveKey { get; set; }

    [JsonPropertyName("openCount")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? OpenCount { get; set; }

    [JsonPropertyName("handledAt")]
    public string HandledAt { get; set; } = DateTime.UtcNow.ToString("O");
}

internal sealed class HostCommandListener : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly Dispatcher _dispatcher;
    private readonly Func<HostCommandRequest, HostCommandResult> _handler;
    private readonly string _cmdDir;
    private readonly string _receiptsDir;
    private readonly DispatcherTimer _pollTimer;
    private FileSystemWatcher? _watcher;
    private int _drainScheduled;
    private int _writeSeq;
    private bool _disposed;

    public HostCommandListener(Dispatcher dispatcher, Func<HostCommandRequest, HostCommandResult> handler)
    {
        _dispatcher = dispatcher;
        _handler = handler;
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PiDesk", "host-cmd");
        _cmdDir = root;
        _receiptsDir = Path.Combine(root, "receipts");
        _pollTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(500),
        };
        _pollTimer.Tick += (_, _) => Drain();
    }

    public void Start()
    {
        if (_disposed) return;
        var watchOk = false;
        try
        {
            Directory.CreateDirectory(_receiptsDir);
            _watcher = new FileSystemWatcher(_cmdDir, "*.json")
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.LastWrite,
                EnableRaisingEvents = true,
            };
            _watcher.Created += (_, _) => ScheduleDrain();
            _watcher.Renamed += (_, _) => ScheduleDrain();
            _watcher.Error += (_, _) => _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (!_disposed) _pollTimer.Interval = TimeSpan.FromMilliseconds(500);
            }));
            watchOk = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            TerminalWindow.Log($"宿主命令监听启动失败，改用轮询：{error.Message}");
        }
        _pollTimer.Interval = watchOk ? TimeSpan.FromSeconds(5) : TimeSpan.FromMilliseconds(500);
        _pollTimer.Start();
        Drain();
    }

    private void ScheduleDrain()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _drainScheduled, 1) != 0) return;
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref _drainScheduled, 0);
            Drain();
        }));
    }

    private void Drain()
    {
        if (_disposed || !Directory.Exists(_cmdDir)) return;
        string[] files;
        try
        {
            files = Directory.GetFiles(_cmdDir, "*.json", SearchOption.TopDirectoryOnly);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var src in files)
        {
            var fileStem = Path.GetFileNameWithoutExtension(src);
            var procPath = src + $".{Environment.ProcessId}.processing";
            try
            {
                File.Move(src, procPath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            var receiptPath = Path.Combine(_receiptsDir, fileStem + ".json");
            try
            {
                HostCommandRequest? request;
                try
                {
                    request = JsonSerializer.Deserialize<HostCommandRequest>(File.ReadAllText(procPath), JsonOptions);
                }
                catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
                {
                    WriteReceipt(receiptPath, new HostCommandResult
                    {
                        Id = fileStem,
                        Ok = false,
                        Error = $"invalid_json: {error.Message}",
                    });
                    continue;
                }

                if (request is null)
                {
                    WriteReceipt(receiptPath, new HostCommandResult
                    {
                        Id = fileStem,
                        Ok = false,
                        Error = "empty_request",
                    });
                    continue;
                }

                var msgId = string.IsNullOrWhiteSpace(request.Id) ? fileStem : request.Id!;
                HostCommandResult result;
                try
                {
                    result = _handler(request);
                }
                catch (Exception error)
                {
                    result = new HostCommandResult
                    {
                        Id = msgId,
                        Ok = false,
                        Action = request.Action,
                        Error = error.Message,
                    };
                }
                result.Id = msgId;
                result.Pid = Environment.ProcessId;
                result.HandledAt = DateTime.UtcNow.ToString("O");
                WriteReceipt(receiptPath, result);
            }
            finally
            {
                try
                {
                    if (File.Exists(procPath)) File.Delete(procPath);
                }
                catch (IOException)
                {
                    // 忽略清理失败
                }
                catch (UnauthorizedAccessException)
                {
                    // 同上
                }
            }
        }
    }

    private void WriteReceipt(string targetPath, HostCommandResult receipt)
    {
        try
        {
            Directory.CreateDirectory(_receiptsDir);
            var temp = $"{targetPath}.{Environment.ProcessId}.{Interlocked.Increment(ref _writeSeq)}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(receipt));
            File.Move(temp, targetPath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            TerminalWindow.Log($"写宿主命令回执失败：{error.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pollTimer.Stop();
        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
            _watcher = null;
        }
    }
}
