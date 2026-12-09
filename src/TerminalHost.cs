using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace PiDesk;

internal static class Native
{
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const int DWMWA_BORDER_COLOR = 34;
    public const int DWMWA_CAPTION_COLOR = 35;
    public const int DWMWA_TEXT_COLOR = 36;
    public const int DWMWCP_DONOTROUND = 1;
    public const int DWMWCP_ROUND = 2;
    public const int WS_CHILD = 0x40000000;
    public const int WS_VISIBLE = 0x10000000;
    public const int WS_CLIPCHILDREN = 0x02000000;
    public const int WS_CLIPSIBLINGS = 0x04000000;
    public const int WS_POPUP = unchecked((int)0x80000000);
    public const int WS_OVERLAPPEDWINDOW = 0x00CF0000;
    public const int GWL_STYLE = -16;
    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_APPWINDOW = 0x00040000;
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;
    public const uint SWP_SHOWWINDOW = 0x0040;
    public const uint SWP_HIDEWINDOW = 0x0080;
    public const uint SWP_ASYNCWINDOWPOS = 0x4000;
    public const uint GA_ROOT = 2;
    public const uint GW_OWNER = 4;
    public const uint GW_CHILD = 5;
    public const uint WM_ACTIVATE = 0x0006;
    public const int WA_ACTIVE = 1;
    public const uint WM_CLOSE = 0x0010;

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateWindowEx(int exStyle, string className, string name, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    public static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindow(string? className, string title);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    public static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    public static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetParent(IntPtr child, IntPtr parent);

    [DllImport("user32.dll")]
    public static extern IntPtr GetParent(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextLength(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    public static extern bool AttachThreadInput(uint from, uint to, bool attach);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    public static extern bool IsChild(IntPtr parent, IntPtr child);

    [DllImport("user32.dll")]
    public static extern IntPtr SetFocus(IntPtr hwnd);
}

internal enum TerminalKind { Session, Shell, Update, Check }

internal sealed record PendingTerminalInfo(string Key, string Cwd, TerminalKind Kind, DateTime StartedAt, bool Starting, bool Working);

internal sealed record ExternalTermInfo(
    string Tag, int Pid, string File, string? Cwd, string? SessionId, string? SessionName, DateTime? WorkingSince, long? ProcStartMs, DateTime StatusMtimeUtc);

internal enum ExternalTakeoverResult { Clear, HasWorking, HasLiveWindow, UnknownError, KillFailed }

internal sealed record RestartTarget(string Key, string Cwd, TerminalKind Kind, string? SessionFile, bool WasActive);

internal sealed record DetachedTerminal(
    long Hwnd, string Tag, string Key, string Cwd, TerminalKind Kind, string? SessionFile, DateTime StartedAt);

internal sealed record DetachedState(DetachedTerminal[] Terminals, string? ActiveKey);

internal static class Shell
{
    public static string WindowsPowerShell { get; } =
        Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    /// 用户的 PowerShell：PATH 上有 PowerShell 7（pwsh）就用它，否则用系统自带的 Windows PowerShell。
    /// 「终端」用它并加载用户 profile；Pi 会话也用它，但不加载 profile（见 ResolvePiLaunch）。
    /// 找到一次后缓存；只有缓存的文件不在了（例如卸载了 PowerShell 7）才重新查找。
    public static string PowerShell =>
        _powerShell is { } cached && File.Exists(cached) ? cached : _powerShell = FindOnPath("pwsh.exe") ?? WindowsPowerShell;

    private static string? _powerShell;

    public static IReadOnlyList<string> Interactive => [PowerShell, "-NoLogo"];

    public static string AgentDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pi", "agent");

    /// 启动 Pi 会话的命令。ManagedInstallRoot 不为空时需要设置 PI_MANAGED_INSTALL_ROOT（官方 launcher 原本会设置它）。
    public sealed record PiLaunch(IReadOnlyList<string> Command, string? ManagedInstallRoot);

    /// 查找 pi 的顺序：环境变量 PI_DESK_PI_BIN → 用户 PATH → 系统 PATH → mise。
    /// PI_DESK_PI_BIN 可指定 pi 的完整路径（.ps1 / .exe / .cmd / .bat，或用 node 运行的 .js），自动查找不合适时使用。
    /// 官方安装器、npm / pnpm / bun 全局安装、nvm / volta / scoop 都把 pi 放在注册表 PATH 上；找到后用完整路径启动，
    /// 会话自身的 PATH 不变。找到的是官方安装器的 pi 时直接运行它管理的 CLI（见 ManagedCli）。
    /// mise 只在执行过 `mise activate` 的 shell 里把工具加进 PATH，前两处都没有时，
    /// 先执行 `mise env` 得到它在当前目录下的环境再运行 pi。PowerShell 不加载 profile。
    public static PiLaunch ResolvePiLaunch(IReadOnlyList<string> piArgs)
    {
        var args = string.Join(' ', piArgs.Select(Quote));
        if (PiOverride() is { } custom)
        {
            if (Path.GetExtension(custom).ToLowerInvariant() is ".js" or ".mjs" or ".cjs")
                return new([ResolveNode() ?? throw new FileNotFoundException("PI_DESK_PI_BIN 指向 JS 文件，但 PATH 上找不到 node.exe。", custom), custom, .. piArgs], null);
            if (ManagedCli(custom) is { } managedCustom && ManagedNode(custom) is { } customNode)
                return new([customNode, managedCustom.Cli, .. piArgs], managedCustom.InstallRoot);
            return new(PowerShellCommand($"& {Quote(custom)} {args}"), null);
        }
        if (Pi is { } pi)
        {
            if (ManagedCli(pi) is { } managed && ManagedNode(pi) is { } node)
                return new([node, managed.Cli, .. piArgs], managed.InstallRoot);
            return new(PowerShellCommand($"& {Quote(pi)} {args}"), null);
        }
        if (Mise is { } mise)
        {
            return new(PowerShellCommand(
                $"& {Quote(mise)} env -s pwsh | Out-String | Invoke-Expression; " +
                $"if (Get-Command pi -ErrorAction SilentlyContinue) {{ pi {args} }} else {{ " +
                "Write-Host 'PATH 和 mise 里都找不到 pi 命令。请先安装 Pi（https://pi.dev）。' -ForegroundColor Red; " +
                "Write-Host '按任意键关闭…'; [void][Console]::ReadKey($true) }"), null);
        }
        throw new FileNotFoundException("找不到 pi 命令。请先安装 Pi（https://pi.dev），并确认新开的 PowerShell 能直接运行 pi。", "pi");

        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        static IReadOnlyList<string> PowerShellCommand(string script) => [PowerShell, "-NoLogo", "-NoProfile", "-Command", script];
    }

    /// 官方安装器（https://pi.dev/install.ps1）把 pi 和 pi-launcher.js 放在 <agentDir>\bin；launcher 读取
    /// <agentDir>\install\current-version，再 spawnSync 一个 node 运行该版本的 CLI。这里按同样的规则直接找到 CLI，
    /// 每次开会话少启动一个 node。布局对不上时返回 null，按普通方式启动 pi。
    /// 与官方 pi 用同一个 node：安装时用了安装器自带的 standalone node，安装器会把它写进同目录的 pi.ps1，
    /// 该文件存在时优先用它；否则用 PATH 上的 node。
    private static string? ManagedNode(string piPath)
    {
        var standalone = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "pi-node", "current", "node.exe");
        try
        {
            var shim = Path.Combine(Path.GetDirectoryName(piPath)!, "pi.ps1");
            if (File.Exists(standalone) && File.Exists(shim) && File.ReadAllText(shim).Contains("pi-node/current/node.exe", StringComparison.OrdinalIgnoreCase))
                return standalone;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        return ResolveNode();
    }

    private static (string Cli, string InstallRoot)? ManagedCli(string piPath)
    {
        var binDir = Path.GetDirectoryName(piPath);
        var agentDir = binDir is null ? null : Path.GetDirectoryName(binDir);
        if (agentDir is null || !File.Exists(Path.Combine(binDir!, "pi-launcher.js"))) return null;
        var installRoot = Path.Combine(agentDir, "install");
        try
        {
            // 与官方 launcher 的校验一致：版本号只允许 [0-9A-Za-z._+-]，CLI 必须位于包目录内。
            var version = File.ReadAllText(Path.Combine(installRoot, "current-version")).Trim();
            if (version is "" or "." or ".." || !version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '+' or '-'))
                return null;
            var packageDir = Path.GetFullPath(Path.Combine(installRoot, "releases", version, "node_modules", "@earendil-works", "pi-coding-agent"));
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(packageDir, "package.json")));
            if (!doc.RootElement.TryGetProperty("bin", out var bin)) return null;
            var relative = bin.ValueKind switch
            {
                JsonValueKind.String => bin.GetString(),
                JsonValueKind.Object when bin.TryGetProperty("pi", out var piBin) && piBin.ValueKind == JsonValueKind.String => piBin.GetString(),
                _ => null,
            };
            if (string.IsNullOrWhiteSpace(relative)) return null;
            var cli = Path.GetFullPath(Path.Combine(packageDir, relative));
            var packagePrefix = Path.TrimEndingDirectorySeparator(packageDir) + Path.DirectorySeparatorChar;
            return cli.StartsWith(packagePrefix, StringComparison.OrdinalIgnoreCase) && File.Exists(cli) ? (cli, installRoot) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// 依次读进程、用户、系统环境变量里的 PI_DESK_PI_BIN；PiDesk 打开后才设置的也能读到。设置了但文件不存在时报错。
    private static string? PiOverride()
    {
        var value = Environment.GetEnvironmentVariable("PI_DESK_PI_BIN")
                    ?? Environment.GetEnvironmentVariable("PI_DESK_PI_BIN", EnvironmentVariableTarget.User)
                    ?? Environment.GetEnvironmentVariable("PI_DESK_PI_BIN", EnvironmentVariableTarget.Machine);
        if (string.IsNullOrWhiteSpace(value)) return null;
        var path = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
        return File.Exists(path) ? path : throw new FileNotFoundException($"环境变量 PI_DESK_PI_BIN 指向的文件不存在：{path}", path);
    }

    /// 同一目录下按 PowerShell 的解析优先级：先 .ps1，再按 PATHEXT 的 .exe、.cmd。
    private static string? Pi =>
        _pi is { } cached && File.Exists(cached) ? cached : _pi = FindOnPath("pi.ps1", "pi.exe", "pi.cmd");

    private static string? Mise =>
        _mise is { } cached && File.Exists(cached) ? cached : _mise = FindOnPath("mise.exe");

    private static string? _pi;
    private static string? _mise;

    public static string? ResolveNode() => FindOnPath("node.exe");

    /// 先查用户 PATH，再查系统 PATH，都直接读注册表，PiDesk 打开后才安装的工具也能找到。
    /// 同一目录下按 fileNames 的顺序取第一个存在的文件。
    public static string? FindOnPath(params string[] fileNames)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in new[] { EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            var raw = Environment.GetEnvironmentVariable("Path", target);
            if (string.IsNullOrEmpty(raw)) continue;
            foreach (var entry in raw.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                // 注册表里的 PATH 可能保留 %LOCALAPPDATA% 这类未展开的变量。
                var dir = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
                if (dir.Length == 0 || !seen.Add(dir)) continue;
                foreach (var name in fileNames)
                {
                    var candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate)) return candidate;
                }
            }
        }
        return null;
    }
}

internal sealed class TerminalWindow
{
    private const string WindowClass = "CASCADIA_HOSTING_WINDOW_CLASS";
    private Process? _launcher;

    public TerminalWindow(string key, string cwd, TerminalKind kind, string? sessionFile = null)
        : this(key, cwd, kind, sessionFile, Guid.NewGuid().ToString("N"), DateTime.Now)
    {
    }

    private TerminalWindow(string key, string cwd, TerminalKind kind, string? sessionFile, string tag, DateTime startedAt)
    {
        Key = key;
        Cwd = cwd;
        Kind = kind;
        SessionFile = sessionFile;
        Tag = tag;
        StartedAt = startedAt;
        if (kind is TerminalKind.Update or TerminalKind.Check) WorkingSince = StartedAt;
    }

    public static TerminalWindow AttachExisting(
        string key, string cwd, TerminalKind kind, string? sessionFile, string tag, DateTime startedAt, IntPtr hwnd)
    {
        return new TerminalWindow(key, cwd, kind, sessionFile, tag, startedAt)
        {
            Handle = hwnd,
            LaunchedAt = startedAt,
        };
    }

    public string Key { get; set; }
    public string Cwd { get; }
    public TerminalKind Kind { get; }
    public string? SessionFile { get; set; }
    public string Tag { get; }
    public DateTime StartedAt { get; }
    public string Title => $"PiDesk:{Tag}";
    public IntPtr Handle { get; set; }
    public IntPtr Container { get; set; }
    public DateTime? LaunchedAt { get; private set; }
    public DateTime? VisibleSince { get; set; }
    public string? WaitForCloseTag { get; set; }
    public bool NeedsInitialFocus { get; set; }
    public bool PreserveBackground { get; set; }
    public IntPtr PreviousForeground { get; set; }
    public bool CloseSent { get; set; }
    public DateTime? CloseSentAt { get; set; }
    public bool CloseTimedOut { get; set; }
    public bool Exited => Handle != IntPtr.Zero && !Native.IsWindow(Handle);
    public int? LaunchExitCode => _launcher is { HasExited: true } proc ? proc.ExitCode : null;
    public DateTime? WorkingSince { get; set; }

    public void Start()
    {
        var alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "wt.exe");
        if (!File.Exists(alias))
            throw new FileNotFoundException("找不到 Windows Terminal。请安装 Windows Terminal 并启用 wt.exe 执行别名。", alias);
        if (!Directory.Exists(Cwd))
            throw new DirectoryNotFoundException($"工作区目录不存在：{Cwd}");

        var start = new ProcessStartInfo(alias) { UseShellExecute = false, WorkingDirectory = Cwd };
        start.Environment.Remove("PI_DESK_TERM");
        start.Environment.Remove("PI_DESK_WINDOW_TOKEN");
        var args = new List<string> { "--window", "new" };
        if (!PreserveBackground)
        {
            args.Add("--focus");
            args.Add("new-tab");
        }
        args.AddRange(new[]
        {
            "--startingDirectory", Cwd,
            "--title", Title, "--suppressApplicationTitle", "--inheritEnvironment",
        });
        if (Kind == TerminalKind.Shell)
        {
            args.AddRange(Shell.Interactive);
        }
        else if (Kind == TerminalKind.Update)
        {
            var bootstrap = Path.Combine(AppContext.BaseDirectory, "pidesk-bootstrap-update.ps1");
            var wrapper = Path.Combine(AppContext.BaseDirectory, "pidesk-update-terminal.mjs");
            if (!File.Exists(bootstrap)) throw new FileNotFoundException("缺少 PiDesk 更新引导脚本，请重新发布应用。", bootstrap);
            if (!File.Exists(wrapper)) throw new FileNotFoundException("缺少 PiDesk 更新终端脚本，请重新发布应用。", wrapper);
            start.Environment.Remove("PI_OFFLINE");
            args.AddRange(new[]
            {
                Shell.WindowsPowerShell, "-NoLogo", "-ExecutionPolicy", "Bypass",
                "-File", bootstrap,
                "-AgentDir", Shell.AgentDir,
                "-UpdateWrapper", wrapper,
                "-StatusFile", TerminalHost.TermStatusPath(Tag),
            });
        }
        else if (Kind == TerminalKind.Check)
        {
            var checkCmd = Path.Combine(Shell.AgentDir, "scripts", "check.cmd");
            if (!File.Exists(checkCmd)) throw new FileNotFoundException($"找不到环境自检脚本：{checkCmd}", checkCmd);
            var statusFile = TerminalHost.TermStatusPath(Tag);
            var escapedCmd = checkCmd.Replace("'", "''");
            var escapedStatus = statusFile.Replace("'", "''");
            var script = $"& '{escapedCmd}'; $d = Split-Path -Parent '{escapedStatus}'; if ($d) {{ New-Item -ItemType Directory -Path $d -Force | Out-Null }}; [IO.File]::WriteAllText('{escapedStatus}', '{{\"workingSince\":null}}'); Write-Host ''; Write-Host '环境自检已结束。可继续使用 PowerShell，或从左侧关闭终端。'";
            args.AddRange([.. Shell.Interactive, "-NoExit", "-Command", script]);
        }
        else
        {
            var extension = Path.Combine(AppContext.BaseDirectory, "pidesk-terminal-status.ts");
            if (!File.Exists(extension)) throw new FileNotFoundException("缺少 PiDesk 会话状态扩展，请重新发布应用。", extension);
            start.Environment["PI_DESK"] = "1";
            start.Environment["PI_OFFLINE"] = "1";
            start.Environment["PI_DESK_WINDOW_TOKEN"] = Tag;
            var piArgs = new List<string> { "--extension", extension };
            if (SessionFile is not null) piArgs.AddRange(new[] { "--session", SessionFile });
            var launch = Shell.ResolvePiLaunch(piArgs);
            if (launch.ManagedInstallRoot is { } installRoot) start.Environment["PI_MANAGED_INSTALL_ROOT"] = installRoot;
            args.AddRange(launch.Command);
        }
        foreach (var arg in args) start.ArgumentList.Add(arg.Replace(";", "\\;", StringComparison.Ordinal));
        _launcher = Process.Start(start) ?? throw new InvalidOperationException("Windows Terminal 未启动。");
        LaunchedAt = DateTime.Now;
        Log($"请求 Windows Terminal tag={Tag} cwd={Cwd} session={SessionFile ?? "新终端"}");
    }

    public IntPtr FindHandle() => FindHandle(Title);

    public static IntPtr FindHandle(string title)
    {
        var hwnd = Native.FindWindow(WindowClass, title);
        return IsWindowsTerminalWindow(hwnd) ? hwnd : IntPtr.Zero;
    }

    public static IntPtr ResolveLiveDetachedHandle(long savedHwnd, string tag)
    {
        var expectedTitle = $"PiDesk:{tag}";
        if (savedHwnd != 0)
        {
            var candidate = new IntPtr(savedHwnd);
            if (IsDetachedWtWindow(candidate, expectedTitle)) return candidate;
        }
        var found = Native.FindWindow(WindowClass, expectedTitle);
        return IsDetachedWtWindow(found, expectedTitle) ? found : IntPtr.Zero;
    }

    public static bool IsPiDeskTerminalWindow(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && Native.IsWindow(hwnd) && IsWindowsTerminalWindow(hwnd)
        && ReadWindowTitle(hwnd).StartsWith("PiDesk:", StringComparison.Ordinal);

    private static bool IsDetachedWtWindow(IntPtr hwnd, string expectedTitle)
    {
        if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return false;
        if (Native.GetParent(hwnd) != IntPtr.Zero) return false;
        if (!IsWindowsTerminalWindow(hwnd)) return false;
        return string.Equals(ReadWindowTitle(hwnd), expectedTitle, StringComparison.Ordinal);
    }

    private static bool IsWindowsTerminalWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        try
        {
            using var owner = Process.GetProcessById((int)pid);
            return owner.ProcessName == "WindowsTerminal";
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string ReadWindowTitle(IntPtr hwnd)
    {
        var length = Native.GetWindowTextLength(hwnd);
        if (length <= 0) return "";
        var sb = new StringBuilder(length + 1);
        var copied = Native.GetWindowText(hwnd, sb, sb.Capacity);
        return copied > 0 ? sb.ToString(0, copied) : "";
    }

    public void ReleaseLauncher()
    {
        _launcher?.Dispose();
        _launcher = null;
    }

    public static void Log(string message)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PiDesk");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "log.txt"), $"{DateTime.Now:HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine(error.Message);
        }
    }
}

internal sealed class TerminalHost : HwndHost
{
    private static readonly TimeSpan AttachTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan ColdStartReadyTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly string TermsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PiDesk", "terms");
    private static readonly string StatePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PiDesk", "state.json");
    private static readonly string DetachedPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PiDesk", "detached.json");

    public bool CloseAllOnExit { get; set; }
    private readonly Dictionary<string, TerminalWindow> _windows = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<ExternalTermInfo>> _externalByFile = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CachedTermFile> _termFileCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _warnedDuplicates = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastExternalScanUtc = DateTime.MinValue;
    private readonly List<TerminalWindow> _closing = new();
    private readonly DispatcherTimer _attachTimer = new() { Interval = TimeSpan.FromMilliseconds(25) };
    private readonly DispatcherTimer _alignmentTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private int _alignmentTicks;
    private TerminalWindow? _active;
    private bool _hostMinimized;
    private bool _startupComplete;
    private IntPtr _surface;
    private IntPtr _lastExternalForeground;
    private string _lastStateJson = "";

    public event Action<string, string>? SessionRebound;
    public event Action<string>? Alert;
    public event Action<string, string>? StartFailed;

    public TerminalHost()
    {
        Focusable = true;
        Visibility = Visibility.Hidden;
        _attachTimer.Tick += (_, _) => AttachWindows();
        _alignmentTimer.Tick += (_, _) =>
        {
            ResizeActive();
            if (_active is { NeedsInitialFocus: true } active && FocusActiveTerminal(sendActivate: true, out var focusInChild))
            {
                if (focusInChild || _alignmentTicks >= 1)
                    active.NeedsInitialFocus = false;
            }
            if (++_alignmentTicks >= 6) _alignmentTimer.Stop();
        };
        SizeChanged += (_, _) => ResizeActive();
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _surface = Native.CreateWindowEx(0, "STATIC", "", Native.WS_CHILD | Native.WS_VISIBLE | Native.WS_CLIPCHILDREN,
            0, 0, 0, 0, hwndParent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (_surface == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        return new HandleRef(this, _surface);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (CloseAllOnExit) Shutdown(clearDetached: true);
        else DetachAll(_active?.Key);
        _surface = IntPtr.Zero;
        Native.DestroyWindow(hwnd.Handle);
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        ResizeActive();
    }

    private void AttachWindows()
    {
        if (_surface == IntPtr.Zero) return;
        _closing.RemoveAll(TryCloseWindow);
        foreach (var window in _windows.Values.Where(w => w.Handle == IntPtr.Zero).ToList())
        {
            if (window.LaunchedAt is null)
            {
                if (IsClosing(window))
                {
                    if (DateTime.Now - window.StartedAt >= AttachTimeout)
                        FailStart(window, "旧终端仍在关闭。请关闭旧终端后再打开会话。");
                    continue;
                }
                try
                {
                    CaptureLaunchForeground(window);
                    window.Start();
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception)
                {
                    FailStart(window, error.Message);
                    continue;
                }
            }
            var hwnd = window.FindHandle();
            if (hwnd == IntPtr.Zero)
            {
                if (window.LaunchExitCode is int code && code != 0)
                    FailStart(window, $"Windows Terminal 启动失败，退出码 {code}。");
                else if (window.LaunchedAt is { } launched && DateTime.Now - launched >= AttachTimeout)
                    FailStart(window, "等待 Windows Terminal 窗口超时。请确认 WT 启用了在标题栏显示终端标题。");
                continue;
            }

            if (!Native.IsWindowVisible(hwnd) && window.LaunchedAt is { } started && DateTime.Now - started < AttachTimeout)
                continue;

            // 冷启动时等待 WT 内部的 XAML Island 子窗口挂载完成再 SetParent，避免过早嵌入打断 TSF/IME 初始化。
            window.VisibleSince ??= DateTime.Now;
            if (Native.GetWindow(hwnd, Native.GW_CHILD) == IntPtr.Zero
                && DateTime.Now - window.VisibleSince.Value < ColdStartReadyTimeout)
                continue;

            try
            {
                var hadForeground = Native.GetForegroundWindow() == hwnd;
                window.Handle = hwnd;
                // WT 可能在嵌入后继续完成初始化。由 PiDesk 的父窗口控制它能否显示。
                EmbedHandle(window, hwnd);
                window.NeedsInitialFocus = true;
                window.ReleaseLauncher();
                var root = Native.GetAncestor(_surface, Native.GA_ROOT);
                var shouldForegroundHost = !window.PreserveBackground || ReferenceEquals(_active, window);
                if (hadForeground)
                {
                    var fg = Native.GetForegroundWindow();
                    if (shouldForegroundHost)
                    {
                        if (root != IntPtr.Zero && (fg == IntPtr.Zero || fg == hwnd))
                            Native.SetForegroundWindow(root);
                    }
                    else if (window.PreviousForeground != IntPtr.Zero
                        && window.PreviousForeground != root
                        && Native.IsWindow(window.PreviousForeground)
                        && (fg == IntPtr.Zero || fg == hwnd || fg == root))
                    {
                        Native.SetForegroundWindow(window.PreviousForeground);
                    }
                }
                if (ReferenceEquals(_active, window))
                {
                    ShowActive();
                }
                else if (shouldForegroundHost && hadForeground && _active is { Handle: var activeHwnd } && activeHwnd != IntPtr.Zero)
                {
                    FocusActiveTerminal(sendActivate: true, out _);
                }
                TerminalWindow.Log($"嵌入 Windows Terminal tag={window.Tag} hwnd=0x{hwnd:X}");
            }
            catch (Win32Exception error)
            {
                FailStart(window, $"嵌入 Windows Terminal 失败（{error.NativeErrorCode}）：{error.Message}");
            }
        }
        if (_closing.All(w => w.CloseTimedOut) && _windows.Values.All(w => w.Handle != IntPtr.Zero))
            _attachTimer.Stop();
    }

    private void EmbedHandle(TerminalWindow window, IntPtr hwnd)
    {
        var container = Native.CreateWindowEx(0, "STATIC", "",
            Native.WS_CHILD | Native.WS_CLIPCHILDREN | Native.WS_CLIPSIBLINGS,
            0, 0, 0, 0, _surface, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (container == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());

        var origExStyle = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
        var origStyle = Native.GetWindowLong(hwnd, Native.GWL_STYLE);
        try
        {
            var exStyle = origExStyle & ~Native.WS_EX_TOOLWINDOW;
            Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, exStyle);

            var style = (origStyle
                & ~(Native.WS_POPUP | Native.WS_OVERLAPPEDWINDOW | Native.WS_VISIBLE))
                | Native.WS_CHILD | Native.WS_CLIPSIBLINGS;
            if (Native.SetWindowLong(hwnd, Native.GWL_STYLE, style) == 0 && Marshal.GetLastWin32Error() != 0)
                throw new Win32Exception(Marshal.GetLastWin32Error());

            Native.SetParent(hwnd, container);
            var setParentError = Marshal.GetLastWin32Error();
            if (Native.GetParent(hwnd) != container)
                throw new Win32Exception(setParentError);

            if (!Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED | Native.SWP_HIDEWINDOW))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            window.Container = container;
        }
        catch
        {
            try
            {
                if (Native.IsWindow(hwnd))
                {
                    if (Native.GetParent(hwnd) == container)
                        Native.SetParent(hwnd, IntPtr.Zero);
                    Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, origExStyle);
                    Native.SetWindowLong(hwnd, Native.GWL_STYLE, origStyle);
                    Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                        Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED);
                }
            }
            catch
            {
            }
            if (!Native.IsWindow(hwnd) || Native.GetParent(hwnd) != container)
                Native.DestroyWindow(container);
            throw;
        }
    }

    private void FailStart(TerminalWindow window, string message)
    {
        TerminalWindow.Log($"终端启动失败 tag={window.Tag}：{message}");
        CloseKey(window.Key);
        Dispatcher.BeginInvoke(() => StartFailed?.Invoke(window.Key, message));
    }

    private void ResizeActive(bool force = false)
    {
        if (_active is not { Handle: var hwnd, Container: var container }
            || hwnd == IntPtr.Zero || container == IntPtr.Zero || _surface == IntPtr.Zero) return;

        if (!Native.GetWindowRect(_surface, out var area)) return;
        var width = area.Right - area.Left;
        var height = area.Bottom - area.Top;
        if (width <= 0 || height <= 0) return;

        const uint flags = Native.SWP_NOZORDER | Native.SWP_NOACTIVATE;
        if (force || (Native.GetWindowRect(container, out var containerRect) && !SameBounds(containerRect, area)))
            Native.SetWindowPos(container, IntPtr.Zero, 0, 0, width, height, flags);

        // WT 启动时可能自行改动位置。跨进程用 SWP_ASYNCWINDOWPOS 避免在 RDP 下同步等待造成 UI 死锁。
        if (force || (Native.GetWindowRect(hwnd, out var actual) && !SameBounds(actual, area)))
            Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, width, height, flags | Native.SWP_ASYNCWINDOWPOS);
    }

    private static bool SameBounds(Native.RECT a, Native.RECT b) =>
        a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

    public void FocusActive() => FocusActiveTerminal(sendActivate: true, out _);

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        FocusActiveTerminal(sendActivate: true, out _);
    }

    private bool FocusActiveTerminal(bool sendActivate, out bool focusInChild)
    {
        focusInChild = false;
        if (_active is not { Handle: var hwnd, Container: var container }
            || hwnd == IntPtr.Zero || container == IntPtr.Zero || _surface == IntPtr.Zero
            || Visibility != Visibility.Visible)
            return false;

        var root = Native.GetAncestor(_surface, Native.GA_ROOT);
        if (root == IntPtr.Zero || Native.GetForegroundWindow() != root)
            return false;

        if (Keyboard.FocusedElement is TextBoxBase
            or System.Windows.Controls.MenuItem
            or System.Windows.Controls.ContextMenu)
            return false;

        var thread = Native.GetWindowThreadProcessId(_surface, out _);
        var terminalThread = Native.GetWindowThreadProcessId(hwnd, out _);
        if (thread == 0 || terminalThread == 0)
            return false;

        var crossThread = thread != terminalThread;
        var attached = crossThread && Native.AttachThreadInput(thread, terminalThread, true);
        if (crossThread && !attached) return false;
        try
        {
            var focused = Native.GetFocus();
            if (focused != IntPtr.Zero && Native.IsChild(hwnd, focused))
            {
                focusInChild = true;
                return true;
            }
            if (sendActivate)
                Native.PostMessage(hwnd, Native.WM_ACTIVATE, new IntPtr(Native.WA_ACTIVE), IntPtr.Zero);
            Native.SetFocus(hwnd);
            var after = Native.GetFocus();
            focusInChild = after != IntPtr.Zero && Native.IsChild(hwnd, after);
            return focusInChild || after == hwnd;
        }
        finally
        {
            if (attached) Native.AttachThreadInput(thread, terminalThread, false);
        }
    }

    private void ShowActive()
    {
        if (_active is not { Handle: var hwnd, Container: var container }
            || hwnd == IntPtr.Zero || container == IntPtr.Zero) return;
        Visibility = Visibility.Visible;
        ResizeActive(force: true);
        const uint flags = Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW;
        Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, flags | Native.SWP_ASYNCWINDOWPOS);
        Native.SetWindowPos(container, IntPtr.Zero, 0, 0, 0, 0, flags);
        _alignmentTicks = 0;
        _alignmentTimer.Start();
        FocusActiveTerminal(sendActivate: true, out _);
    }

    public string OpenSession(string? sessionFile, string cwd, bool activate = true, string? waitForCloseTag = null)
    {
        SyncWindows(sessionFile is null ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { sessionFile }, forceExternalScan: false);
        var key = sessionFile ?? $"new:{Guid.NewGuid():N}";
        if (_windows.ContainsKey(key))
        {
            if (activate) ActivateKey(key);
            return key;
        }
        return OpenWindow(new TerminalWindow(key, cwd, TerminalKind.Session, sessionFile) { WaitForCloseTag = waitForCloseTag }, activate);
    }

    public string OpenShell(string cwd, bool activate = true, string? waitForCloseTag = null) =>
        OpenWindow(new TerminalWindow($"shell:{Guid.NewGuid():N}", cwd, TerminalKind.Shell) { WaitForCloseTag = waitForCloseTag }, activate);

    public string OpenUpdate(string cwd)
    {
        SyncWindows();
        var running = _windows.Values.FirstOrDefault(w => w.Kind == TerminalKind.Update && w.WorkingSince is not null);
        if (running is not null && ActivateKey(running.Key)) return running.Key;
        return OpenWindow(new TerminalWindow($"update:{Guid.NewGuid():N}", cwd, TerminalKind.Update));
    }

    public string OpenCheck(string cwd)
    {
        SyncWindows();
        var running = _windows.Values.FirstOrDefault(w => w.Kind == TerminalKind.Check && w.WorkingSince is not null);
        if (running is not null && ActivateKey(running.Key)) return running.Key;
        return OpenWindow(new TerminalWindow($"check:{Guid.NewGuid():N}", cwd, TerminalKind.Check));
    }

    public bool CanRestart(string key) => _windows.TryGetValue(key, out var window) && window.Kind is not (TerminalKind.Update or TerminalKind.Check);

    private bool IsClosing(TerminalWindow window) =>
        (window.WaitForCloseTag is not null && _closing.Any(w =>
            !w.Exited && string.Equals(w.Tag, window.WaitForCloseTag, StringComparison.OrdinalIgnoreCase)))
        || (window.SessionFile is not null && _closing.Any(w =>
            !w.Exited && string.Equals(w.SessionFile, window.SessionFile, StringComparison.OrdinalIgnoreCase)));

    private void CaptureLaunchForeground(TerminalWindow window)
    {
        if (!window.PreserveBackground)
        {
            window.PreviousForeground = IntPtr.Zero;
            return;
        }
        var root = _surface != IntPtr.Zero ? Native.GetAncestor(_surface, Native.GA_ROOT) : IntPtr.Zero;
        var fg = Native.GetForegroundWindow();
        if (fg != IntPtr.Zero && root != IntPtr.Zero && (fg == root || Native.IsChild(root, fg)))
        {
            // 启动前用户本来就在 PiDesk 前台，嵌入后保持 PiDesk 焦点即可。
            window.PreserveBackground = false;
            window.PreviousForeground = IntPtr.Zero;
            return;
        }
        if (fg != IntPtr.Zero && !TerminalWindow.IsPiDeskTerminalWindow(fg))
        {
            _lastExternalForeground = fg;
            window.PreviousForeground = fg;
            return;
        }
        if (_lastExternalForeground != IntPtr.Zero
            && _lastExternalForeground != root
            && Native.IsWindow(_lastExternalForeground))
        {
            window.PreviousForeground = _lastExternalForeground;
        }
    }

    private string OpenWindow(TerminalWindow window, bool activate = true)
    {
        window.PreserveBackground = !activate;
        try
        {
            if (!IsClosing(window))
            {
                CaptureLaunchForeground(window);
                window.Start();
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception)
        {
            window.ReleaseLauncher();
            TerminalWindow.Log($"启动终端失败：{error.Message}");
            StartFailed?.Invoke(window.Key, error.Message);
            return "";
        }
        _windows.Add(window.Key, window);
        if (activate) ActivateKey(window.Key);
        _attachTimer.Start();
        PublishState();
        return window.Key;
    }

    public bool ActivateKey(string key)
    {
        if (!_windows.TryGetValue(key, out var window) || window.Exited) return false;
        if (!ReferenceEquals(_active, window))
        {
            HideActive();
            _active = window;
        }
        ShowActive();
        PublishState();
        return true;
    }

    public void SetHostMinimized(bool minimized)
    {
        if (_hostMinimized == minimized) return;
        _hostMinimized = minimized;
        PublishState();
    }

    private void HideActive()
    {
        _alignmentTimer.Stop();
        if (_active is { } current)
            current.NeedsInitialFocus = false;
        if (_active is { Container: var container } && container != IntPtr.Zero)
            Native.SetWindowPos(container, IntPtr.Zero, 0, 0, 0, 0,
                Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_HIDEWINDOW);
        Visibility = Visibility.Hidden;
        _active = null;
    }

    public void CloseKey(string key)
    {
        if (!_windows.Remove(key, out var window)) return;
        if (ReferenceEquals(_active, window)) HideActive();
        if (!TryCloseWindow(window))
        {
            _closing.Add(window);
            _attachTimer.Start();
        }
        PublishState();
    }

    private static bool TryCloseWindow(TerminalWindow window)
    {
        if (window.LaunchedAt is not { } launched) return true;
        if (window.Handle == IntPtr.Zero) window.Handle = window.FindHandle();
        var hwnd = window.Handle;
        if (hwnd == IntPtr.Zero && (window.LaunchExitCode is null or 0) && DateTime.Now - launched < AttachTimeout)
            return false;
        window.ReleaseLauncher();
        if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd))
        {
            if (window.Container != IntPtr.Zero) Native.DestroyWindow(window.Container);
            return true;
        }
        if (window.CloseSent)
        {
            if (!window.CloseTimedOut && window.CloseSentAt is { } sentAt && DateTime.Now - sentAt >= TimeSpan.FromSeconds(15))
            {
                // 窗口仍存活时不除名（继续保留在 _closing 以保护 tag 不被孤儿扫描误杀），仅停止高频轮询，等窗口真正退出再回收容器。
                window.CloseTimedOut = true;
                TerminalWindow.Log($"警告：Windows Terminal 尚未响应关闭请求，继续保留跟踪以防误杀 tag={window.Tag} hwnd=0x{hwnd:X}");
            }
            return false;
        }

        window.CloseSent = true;
        window.CloseSentAt = DateTime.Now;
        if (!Native.PostMessage(hwnd, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
            TerminalWindow.Log($"关闭 Windows Terminal 失败 tag={window.Tag}：{Marshal.GetLastWin32Error()}");
        return false;
    }

    public string? RestartKey(string key, bool activate = true)
    {
        if (!_windows.TryGetValue(key, out var window) || window.Kind is TerminalKind.Update or TerminalKind.Check) return null;
        var show = activate || ReferenceEquals(_active, window);
        var oldTag = window.Tag;
        CloseKey(key);
        var next = window.Kind == TerminalKind.Shell
            ? OpenShell(window.Cwd, show, waitForCloseTag: oldTag)
            : OpenSession(window.SessionFile, window.Cwd, show, waitForCloseTag: oldTag);
        return next.Length == 0 ? null : next;
    }

    public List<RestartTarget> CaptureRestartTargets() =>
        _windows.Values
            .Where(w => !w.Exited && CanRestart(w.Key))
            .OrderBy(w => ReferenceEquals(_active, w) ? 1 : 0)
            .ThenBy(w => w.StartedAt)
            .Select(w => new RestartTarget(w.Key, w.Cwd, w.Kind, w.SessionFile, ReferenceEquals(_active, w)))
            .ToList();

    public bool FlushClosing()
    {
        _closing.RemoveAll(TryCloseWindow);
        return _closing.Count == 0;
    }

    public void SyncWindows(IReadOnlySet<string>? visibleSessions = null, bool forceExternalScan = true, bool allowAutoKill = true)
    {
        _closing.RemoveAll(TryCloseWindow);
        foreach (var window in _windows.Values.ToList())
        {
            if (window.Exited)
            {
                CloseKey(window.Key);
                continue;
            }
            if (window.Kind == TerminalKind.Shell || ReadTermStatus(window.Tag) is not { } status) continue;
            window.WorkingSince = status.WorkingSince;
            if (window.Kind != TerminalKind.Session || status.File is not { } file || !File.Exists(file)) continue;
            window.SessionFile = file;
            if (visibleSessions?.Contains(file) != true || string.Equals(window.Key, file, StringComparison.OrdinalIgnoreCase) || _windows.ContainsKey(file)) continue;

            var oldKey = window.Key;
            _windows.Remove(oldKey);
            window.Key = file;
            _windows.Add(file, window);
            SessionRebound?.Invoke(oldKey, file);
            TerminalWindow.Log($"标签绑定 tag={window.Tag} session={file}");
        }
        ScanExternalTerms(force: forceExternalScan, allowAutoKill: allowAutoKill);
        CheckDuplicates();
        PublishState();
    }

    private sealed record TermStatus(string? File, string? Cwd, string? SessionId, string? SessionName, DateTime? WorkingSince, int? Pid, long? ProcStartMs, bool Alive);

    private sealed record CachedTermFile(long Length, DateTime LastWriteTimeUtc, TermStatus? Status, bool KnownDead);

    internal static string TermStatusPath(string tag) => Path.Combine(TermsDir, tag + ".wt.json");

    private static TermStatus? ReadTermStatus(string tag) => ReadTermStatusFile(TermStatusPath(tag));

    private static TermStatus? ReadTermStatusFile(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var file = root.TryGetProperty("file", out var fileValue) && fileValue.ValueKind == JsonValueKind.String
                && fileValue.GetString() is { Length: > 0 } filePath ? Path.GetFullPath(filePath) : null;
            var cwd = root.TryGetProperty("cwd", out var cwdValue) && cwdValue.ValueKind == JsonValueKind.String
                && cwdValue.GetString() is { Length: > 0 } cwdPath ? cwdPath : null;
            var sessionId = root.TryGetProperty("sessionId", out var idValue) && idValue.ValueKind == JsonValueKind.String
                && idValue.GetString() is { Length: > 0 } sid ? sid : null;
            var sessionName = root.TryGetProperty("sessionName", out var nameValue) && nameValue.ValueKind == JsonValueKind.String
                && nameValue.GetString() is { Length: > 0 } sname ? sname : null;
            var workingSince = root.TryGetProperty("workingSince", out var started) && started.ValueKind == JsonValueKind.String
                && started.TryGetDateTimeOffset(out var time) ? (DateTime?)time.LocalDateTime : null;
            var pid = root.TryGetProperty("pid", out var pidValue) && pidValue.ValueKind == JsonValueKind.Number
                && pidValue.TryGetInt32(out var parsedPid) && parsedPid > 0 ? parsedPid : (int?)null;
            var procStartMs = root.TryGetProperty("procStartMs", out var startValue) && startValue.ValueKind == JsonValueKind.Number
                && startValue.TryGetInt64(out var parsedStart) && parsedStart > 0 ? parsedStart : (long?)null;
            var alive = !root.TryGetProperty("alive", out var aliveValue) || aliveValue.ValueKind != JsonValueKind.False;
            return new TermStatus(file, cwd, sessionId, sessionName, workingSince, pid, procStartMs, alive);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsVerifiedPiNodeProcess(int pid, long? procStartMs, DateTime statusMtimeUtc)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited || !string.Equals(proc.ProcessName, "node", StringComparison.OrdinalIgnoreCase))
                return false;
            var actualStartUtc = proc.StartTime.ToUniversalTime();
            if (procStartMs is { } expectedMs)
            {
                var expectedUtc = DateTimeOffset.FromUnixTimeMilliseconds(expectedMs).UtcDateTime;
                return Math.Abs((actualStartUtc - expectedUtc).TotalSeconds) <= 5;
            }
            // 兼容旧版状态文件（无 procStartMs）：进程启动时间必须不晚于状态文件写入时间，防止 PID 复用误认。
            return actualStartUtc <= statusMtimeUtc;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private static HashSet<string> ReadOtherLiveHostTags()
    {
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(StatePath)) return tags;
            using var doc = JsonDocument.Parse(File.ReadAllText(StatePath));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return tags;
            if (!root.TryGetProperty("pid", out var pidEl) || pidEl.ValueKind != JsonValueKind.Number || !pidEl.TryGetInt32(out var hostPid))
                return tags;
            if (hostPid <= 0 || hostPid == Environment.ProcessId) return tags;
            if (root.TryGetProperty("alive", out var aliveEl) && aliveEl.ValueKind == JsonValueKind.False)
                return tags;
            using var proc = Process.GetProcessById(hostPid);
            if (proc.HasExited || !string.Equals(proc.ProcessName, "PiDesk", StringComparison.OrdinalIgnoreCase))
                return tags;
            if (root.TryGetProperty("terminals", out var terms) && terms.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in terms.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("tag", out var tEl)
                        && tEl.ValueKind == JsonValueKind.String
                        && tEl.GetString() is { Length: > 0 } t)
                    {
                        tags.Add(t);
                    }
                }
            }
        }
        catch
        {
        }
        return tags;
    }

    public void MarkStartupComplete() => _startupComplete = true;

    private bool ScanExternalTerms(bool force = false, bool allowAutoKill = true)
    {
        var now = DateTime.UtcNow;
        if (!force && now - _lastExternalScanUtc < TimeSpan.FromSeconds(4)) return true;

        if (!Directory.Exists(TermsDir))
        {
            _lastExternalScanUtc = now;
            _externalByFile.Clear();
            return true;
        }

        List<string> paths;
        try
        {
            paths = Directory.EnumerateFiles(TermsDir, "*.wt.json").ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 枚举失败保留上次快照，不崩溃也不清空外部终端记录。
            TerminalWindow.Log($"扫描终端状态目录失败，保留上次快照：{error.Message}");
            return false;
        }

        _lastExternalScanUtc = now;
        _externalByFile.Clear();

        var trackedTags = _windows.Values
            .Concat(_closing)
            .Where(w => !w.Exited)
            .Select(w => w.Tag)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var otherHostTags = allowAutoKill ? ReadOtherLiveHostTags() : null;
        var seenTermPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            seenTermPaths.Add(path);
            var fileName = Path.GetFileName(path);
            if (!fileName.EndsWith(".wt.json", StringComparison.OrdinalIgnoreCase)) continue;
            var tag = fileName[..^".wt.json".Length];
            if (tag.Length != 32 || trackedTags.Contains(tag)) continue;

            FileInfo info;
            try
            {
                info = new FileInfo(path);
                if (!info.Exists) continue;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            TermStatus? status;
            if (_termFileCache.TryGetValue(path, out var cached)
                && cached.Length == info.Length
                && cached.LastWriteTimeUtc == info.LastWriteTimeUtc)
            {
                if (cached.KnownDead)
                {
                    if (now - info.LastWriteTimeUtc >= TimeSpan.FromHours(1))
                        TryCleanupStaleTermFile(path);
                    continue;
                }
                status = cached.Status;
            }
            else
            {
                status = ReadTermStatusFile(path);
                if (status is null)
                {
                    // 瞬时读取或半写入失败不缓存为 KnownDead，下一轮重试。
                    continue;
                }
                var deadInitially = !status.Alive || status.Pid is null || string.IsNullOrEmpty(status.File);
                _termFileCache[path] = new CachedTermFile(info.Length, info.LastWriteTimeUtc, status, deadInitially);
                if (deadInitially)
                {
                    if (now - info.LastWriteTimeUtc >= TimeSpan.FromHours(1))
                        TryCleanupStaleTermFile(path);
                    continue;
                }
            }

            if (status is null || !status.Alive || status.Pid is not { } pid || string.IsNullOrEmpty(status.File))
                continue;

            if (!IsVerifiedPiNodeProcess(pid, status.ProcStartMs, info.LastWriteTimeUtc))
            {
                _termFileCache[path] = new CachedTermFile(info.Length, info.LastWriteTimeUtc, status, KnownDead: true);
                if (now - info.LastWriteTimeUtc >= TimeSpan.FromHours(1))
                    TryCleanupStaleTermFile(path);
                continue;
            }

            // 仅在周期轮询（allowAutoKill=true）且满足全部守卫（非另一活跃宿主拥有、已过启动重接、无脱离清单、无顶层 WT 窗口、静默 >= 5s、启动时间匹配）时自动清理空闲孤儿。
            if (allowAutoKill
                && _startupComplete
                && !File.Exists(DetachedPath)
                && (otherHostTags is null || !otherHostTags.Contains(tag))
                && status.WorkingSince is null
                && now - info.LastWriteTimeUtc >= TimeSpan.FromSeconds(5)
                && TerminalWindow.FindHandle($"PiDesk:{tag}") == IntPtr.Zero)
            {
                if (TryKillNodeProcess(pid, status.ProcStartMs, info.LastWriteTimeUtc, waitForExit: false))
                {
                    TerminalWindow.Log($"自动终止空闲后台孤儿 Pi tag={tag} pid={pid} session={status.File}");
                    _termFileCache[path] = new CachedTermFile(info.Length, info.LastWriteTimeUtc, status, KnownDead: true);
                    continue;
                }
            }

            if (!_externalByFile.TryGetValue(status.File, out var list))
            {
                list = new List<ExternalTermInfo>();
                _externalByFile[status.File] = list;
            }
            list.Add(new ExternalTermInfo(tag, pid, status.File, status.Cwd, status.SessionId, status.SessionName, status.WorkingSince, status.ProcStartMs, info.LastWriteTimeUtc));
        }

        foreach (var stale in _termFileCache.Keys.Where(k => !seenTermPaths.Contains(k)).ToList())
            _termFileCache.Remove(stale);
        return true;
    }

    private void TryCleanupStaleTermFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            _termFileCache.Remove(path);
        }
        catch
        {
        }
    }

    private void CheckDuplicates()
    {
        var trackedByFile = _windows.Values
            .Where(w => !w.Exited && w.SessionFile is not null)
            .GroupBy(w => w.SessionFile!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var activeDupKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (file, group) in trackedByFile)
        {
            _externalByFile.TryGetValue(file, out var externals);
            var extCount = externals?.Count ?? 0;
            if (group.Count <= 1 && extCount == 0) continue;

            activeDupKeys.Add(file);
            if (!_warnedDuplicates.Add(file)) continue;

            var tags = string.Join(",", group.Select(w => w.Tag));
            if (extCount > 0)
            {
                var extDesc = string.Join(", ", externals!.Select(e => $"{e.Tag[..8]}(PID {e.Pid}{(e.WorkingSince is not null ? "·工作中" : "·空闲")})"));
                TerminalWindow.Log($"重复会话：{file} 上挂着内嵌终端 tag={tags}，同时后台存在未托管 Pi 进程 {extDesc}");
            }
            else
            {
                TerminalWindow.Log($"重复会话：{file} 上挂着 {group.Count} 个终端 tag={tags}");
                Alert?.Invoke("同一个会话开了多个终端（" + Path.GetFileNameWithoutExtension(file) + "）。先关掉多余的终端再继续。");
            }
        }

        _warnedDuplicates.IntersectWith(activeDupKeys);
    }

    public List<PendingTerminalInfo> PendingTerminals() =>
        _windows.Values
            .Where(w => !w.Exited && !string.Equals(w.Key, w.SessionFile, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(w => w.StartedAt)
            .Select(w => new PendingTerminalInfo(w.Key, w.Cwd, w.Kind, w.StartedAt, w.Handle == IntPtr.Zero, w.WorkingSince is not null))
            .ToList();

    public bool IsOpen(string? key) =>
        key is not null && _windows.TryGetValue(key, out var window) && !window.Exited && window.Handle != IntPtr.Zero;

    public bool IsStarting(string? key) =>
        key is not null && _windows.TryGetValue(key, out var window) && !window.Exited && window.Handle == IntPtr.Zero;

    public bool IsWorking(string? key) => WorkingSince(key) is not null;

    public DateTime? WorkingSince(string? key)
    {
        if (key is null) return null;
        DateTime? earliest = _windows.TryGetValue(key, out var window) && !window.Exited
            ? window.WorkingSince
            : null;
        if (_externalByFile.TryGetValue(key, out var externals))
        {
            foreach (var ext in externals)
            {
                if (ext.WorkingSince is { } extSince && (earliest is null || extSince < earliest.Value))
                    earliest = extSince;
            }
        }
        return earliest;
    }

    public IReadOnlyList<ExternalTermInfo> ExternalTermsFor(string? sessionFile) =>
        sessionFile is not null && _externalByFile.TryGetValue(sessionFile, out var list)
            ? list
            : Array.Empty<ExternalTermInfo>();

    public IReadOnlyList<ExternalTermInfo> AllExternalTerms() =>
        _externalByFile.Values.SelectMany(list => list).ToList();

    public bool HasExternalLive(string? sessionFile) =>
        sessionFile is not null && _externalByFile.TryGetValue(sessionFile, out var list) && list.Count > 0;

    public IEnumerable<string> ExternalSignatureParts() =>
        _externalByFile
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair =>
            {
                var summary = string.Join(",", pair.Value.OrderBy(e => e.Tag, StringComparer.OrdinalIgnoreCase)
                    .Select(e => $"{e.Tag}:{e.Pid}:{e.WorkingSince?.Ticks ?? 0}:{e.SessionName ?? ""}"));
                return $"ext:{pair.Key}:{summary}";
            });

    private static bool TryKillNodeProcess(int pid, long? procStartMs, DateTime statusMtimeUtc, bool waitForExit)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!IsVerifiedPiNodeProcess(pid, procStartMs, statusMtimeUtc))
                return false;
            proc.Kill(entireProcessTree: true);
            if (waitForExit)
            {
                try { return proc.WaitForExit(1500); } catch { return false; }
            }
            return true;
        }
        catch (ArgumentException)
        {
            // 进程已不存在
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    public bool HasExternalWorking(string? sessionFile) =>
        sessionFile is not null
        && _externalByFile.TryGetValue(sessionFile, out var list)
        && list.Any(e => e.WorkingSince is not null);

    /// 打开前统一做一次纯只读发现 + 实时所有权复核：
    /// 绝不在核验阶段顺带杀其他无关会话；状态不可读、仍有活窗口、目标仍在工作或终止未确认退出时明确阻止打开。
    public ExternalTakeoverResult RevalidateExternalsBeforeOpen(string sessionFile, bool allowKillWorking)
    {
        if (!ScanExternalTerms(force: true, allowAutoKill: false))
            return ExternalTakeoverResult.UnknownError;

        if (!_externalByFile.TryGetValue(sessionFile, out var list) || list.Count == 0)
            return ExternalTakeoverResult.Clear;

        var otherHostTags = ReadOtherLiveHostTags();
        var liveTargets = new List<(ExternalTermInfo Info, TermStatus Status, DateTime MtimeUtc)>();
        foreach (var ext in list.ToList())
        {
            if (otherHostTags.Contains(ext.Tag))
                return ExternalTakeoverResult.HasLiveWindow;

            var statusPath = TermStatusPath(ext.Tag);
            FileInfo info;
            try
            {
                info = new FileInfo(statusPath);
            }
            catch
            {
                return ExternalTakeoverResult.UnknownError;
            }
            if (!info.Exists) continue;
            var fresh = ReadTermStatusFile(statusPath);
            if (fresh is null)
                return ExternalTakeoverResult.UnknownError;
            if (!fresh.Alive || fresh.Pid is not { } pid) continue;
            var mtime = info.LastWriteTimeUtc;
            if (!IsVerifiedPiNodeProcess(pid, fresh.ProcStartMs, mtime)) continue;
            if (!string.Equals(fresh.File, sessionFile, StringComparison.OrdinalIgnoreCase)) continue;

            if (TerminalWindow.FindHandle($"PiDesk:{ext.Tag}") != IntPtr.Zero)
                return ExternalTakeoverResult.HasLiveWindow;
            if (!allowKillWorking && fresh.WorkingSince is not null)
                return ExternalTakeoverResult.HasWorking;

            liveTargets.Add((ext, fresh, mtime));
        }

        foreach (var (ext, fresh, mtime) in liveTargets)
        {
            if (fresh.Pid is { } pid)
            {
                if (!TryKillNodeProcess(pid, fresh.ProcStartMs, mtime, waitForExit: true))
                    return ExternalTakeoverResult.KillFailed;
                TerminalWindow.Log($"接管会话前已终止孤儿 Pi 进程 tag={ext.Tag} pid={pid} session={sessionFile}");
            }
        }
        ScanExternalTerms(force: true, allowAutoKill: false);
        return ExternalTakeoverResult.Clear;
    }

    public int TerminateExternalFor(string sessionFile)
    {
        if (!ScanExternalTerms(force: true, allowAutoKill: false)) return 0;
        if (!_externalByFile.TryGetValue(sessionFile, out var list) || list.Count == 0) return 0;
        var killed = 0;
        foreach (var ext in list.ToList())
        {
            var statusPath = TermStatusPath(ext.Tag);
            var info = new FileInfo(statusPath);
            var fresh = info.Exists ? ReadTermStatusFile(statusPath) : null;
            var pid = fresh?.Pid ?? ext.Pid;
            var procStartMs = fresh?.ProcStartMs ?? ext.ProcStartMs;
            var mtime = info.Exists ? info.LastWriteTimeUtc : ext.StatusMtimeUtc;
            if (TryKillNodeProcess(pid, procStartMs, mtime, waitForExit: true))
            {
                killed += 1;
                TerminalWindow.Log($"已终止后台未托管 Pi 进程 tag={ext.Tag} pid={pid} session={sessionFile}");
            }
        }
        ScanExternalTerms(force: true, allowAutoKill: false);
        return killed;
    }

    public HashSet<string> OpenSessionFiles() =>
        _windows.Values.Concat(_closing).Where(w => w.SessionFile is not null && !w.Exited)
            .Select(w => w.SessionFile!)
            .Concat(_externalByFile.Keys)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public RebuildSession[] CaptureRebuildSessions() =>
        _windows.Values.Where(window => !window.Exited && File.Exists(window.SessionFile))
            .Select(window => new RebuildSession(window.SessionFile!, window.Cwd, window.Title)).ToArray();

    public IEnumerable<string> OpenKeys() => _windows.Keys;

    public string? GetTag(string key) =>
        _windows.TryGetValue(key, out var window) && !window.Exited ? window.Tag : null;

    public string? FindKeyByTarget(string? tag, string? key, string? sessionFile)
    {
        // 请求携带 tag 时严格按该终端实例匹配，绝不回退到同文件的新终端实例，避免误关/误聚焦重启后的新终端。
        if (!string.IsNullOrWhiteSpace(tag))
        {
            var trimmedTag = tag.Trim();
            var exactTag = _windows.Values.FirstOrDefault(w => !w.Exited && string.Equals(w.Tag, trimmedTag, StringComparison.OrdinalIgnoreCase));
            TerminalWindow? matched = exactTag;
            if (matched is null)
            {
                var prefixMatches = _windows.Values.Where(w => !w.Exited && w.Tag.StartsWith(trimmedTag, StringComparison.OrdinalIgnoreCase)).ToList();
                if (prefixMatches.Count == 1) matched = prefixMatches[0];
            }
            if (matched is null) return null;
            if (!string.IsNullOrWhiteSpace(sessionFile)
                && matched.SessionFile is not null
                && !string.Equals(matched.SessionFile, sessionFile, StringComparison.OrdinalIgnoreCase))
                return null;
            return matched.Key;
        }

        if (!string.IsNullOrWhiteSpace(key) && _windows.TryGetValue(key, out var byKey) && !byKey.Exited)
            return byKey.Key;

        if (!string.IsNullOrWhiteSpace(sessionFile))
        {
            var byFile = _windows.Values.FirstOrDefault(w => !w.Exited && string.Equals(w.SessionFile, sessionFile, StringComparison.OrdinalIgnoreCase));
            if (byFile is not null) return byFile.Key;
        }

        return null;
    }

    public bool TryGetWindowInfo(string key, out string tag, out string cwd, out string? sessionFile, out bool starting, out bool open, out bool active)
    {
        if (_windows.TryGetValue(key, out var window) && !window.Exited)
        {
            tag = window.Tag;
            cwd = window.Cwd;
            sessionFile = window.SessionFile;
            starting = window.Handle == IntPtr.Zero;
            open = window.Handle != IntPtr.Zero;
            active = ReferenceEquals(_active, window);
            return true;
        }
        tag = "";
        cwd = "";
        sessionFile = null;
        starting = false;
        open = false;
        active = false;
        return false;
    }

    public (bool Success, string? Error, RebuildSession[] Fallback) DetachAll(string? activeKey)
    {
        if (_windows.Count == 0 && _closing.Count == 0)
            return (true, null, Array.Empty<RebuildSession>());

        _attachTimer.Stop();
        HideActive();

        foreach (var closing in _closing)
        {
            if (!TryCloseWindow(closing)) closing.ReleaseLauncher();
        }
        _closing.Clear();

        var detachedEntries = new List<DetachedTerminal>();
        var detachedWindows = new List<TerminalWindow>();
        var deadKeys = new List<string>();
        var failedTags = new List<string>();
        var fallbackRebuild = new List<RebuildSession>();

        foreach (var window in _windows.Values.ToList())
        {
            if (window.Handle == IntPtr.Zero) window.Handle = window.FindHandle();
            var hwnd = window.Handle;
            if (hwnd != IntPtr.Zero && Native.IsWindow(hwnd))
            {
                const uint hideFlags = Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_HIDEWINDOW;
                Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, hideFlags);
                if (window.Container != IntPtr.Zero)
                    Native.SetWindowPos(window.Container, IntPtr.Zero, 0, 0, 0, 0, hideFlags);

                // 先趁 WS_CHILD 状态脱离父容器，再恢复顶层样式，避免 cross-process 所有者关系牵连销毁 WT 窗口。
                for (var attempt = 0; attempt < 3 && Native.GetParent(hwnd) != IntPtr.Zero; attempt++)
                {
                    Native.SetParent(hwnd, IntPtr.Zero);
                    if (Native.GetParent(hwnd) != IntPtr.Zero) Thread.Sleep(30);
                }

                var exStyle = (Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE) & ~Native.WS_EX_APPWINDOW) | Native.WS_EX_TOOLWINDOW;
                Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, exStyle);

                var style = (Native.GetWindowLong(hwnd, Native.GWL_STYLE) & ~(Native.WS_CHILD | Native.WS_VISIBLE)) | Native.WS_POPUP;
                Native.SetWindowLong(hwnd, Native.GWL_STYLE, style);

                Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                    Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED | Native.SWP_HIDEWINDOW);

                var stillOwned = Native.GetParent(hwnd) != IntPtr.Zero || Native.GetWindow(hwnd, Native.GW_OWNER) != IntPtr.Zero;
                if (stillOwned)
                {
                    TerminalWindow.Log($"错误：脱离失败，WT 仍关联父容器/所有者，中止关闭 tag={window.Tag} hwnd=0x{hwnd:X}");
                    failedTags.Add(window.Tag);
                    continue;
                }

                detachedWindows.Add(window);
                detachedEntries.Add(new DetachedTerminal(
                    hwnd.ToInt64(), window.Tag, window.Key, window.Cwd, window.Kind, window.SessionFile, window.StartedAt));
            }
            else
            {
                window.ReleaseLauncher();
                deadKeys.Add(window.Key);
                if (window.Kind == TerminalKind.Session && File.Exists(window.SessionFile))
                    fallbackRebuild.Add(new RebuildSession(window.SessionFile!, window.Cwd, window.Title));
            }
        }

        // 先合并任何既有未消费的 detached.json，防止多次尝试关闭互相覆盖；且任一项失败时回滚已脱离的窗口并保留 _windows。
        var merged = MergeWithExistingDetached(detachedEntries);
        var saveFailed = failedTags.Count == 0 && merged.Count > 0 && !SaveDetachedState(new DetachedState(merged.ToArray(), activeKey));

        if (failedTags.Count > 0 || saveFailed)
        {
            foreach (var w in detachedWindows)
            {
                try
                {
                    if (w.Container != IntPtr.Zero)
                    {
                        Native.DestroyWindow(w.Container);
                        w.Container = IntPtr.Zero;
                    }
                    if (w.Handle != IntPtr.Zero && Native.IsWindow(w.Handle))
                        EmbedHandle(w, w.Handle);
                }
                catch (Exception error)
                {
                    TerminalWindow.Log($"取消关闭后回嵌终端失败 tag={w.Tag}：{error.Message}");
                }
            }
            if (activeKey is not null && _windows.ContainsKey(activeKey))
                ActivateKey(activeKey);
            var errMsg = failedTags.Count > 0
                ? $"有 {failedTags.Count} 个终端未能安全脱离主窗口，已中止关闭并保留运行中的终端。"
                : "保存后台保活终端清单（detached.json）失败，已中止关闭以保护运行中的终端。";
            return (false, errMsg, fallbackRebuild.ToArray());
        }

        if (merged.Count == 0)
            SaveDetachedState(null);

        foreach (var w in detachedWindows)
        {
            if (w.Container != IntPtr.Zero)
            {
                Native.DestroyWindow(w.Container);
                w.Container = IntPtr.Zero;
            }
            w.ReleaseLauncher();
            _windows.Remove(w.Key);
            TerminalWindow.Log($"脱离 Windows Terminal tag={w.Tag} hwnd=0x{w.Handle:X}");
        }
        foreach (var k in deadKeys) _windows.Remove(k);

        PublishState(alive: false);
        return (true, null, fallbackRebuild.ToArray());
    }

    private static List<DetachedTerminal> MergeWithExistingDetached(List<DetachedTerminal> newlyDetached)
    {
        var byTag = new Dictionary<string, DetachedTerminal>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(DetachedPath))
            {
                var existing = JsonSerializer.Deserialize<DetachedState>(File.ReadAllText(DetachedPath));
                if (existing?.Terminals is not null)
                {
                    foreach (var item in existing.Terminals)
                        byTag[item.Tag] = item;
                }
            }
        }
        catch
        {
        }
        foreach (var item in newlyDetached)
            byTag[item.Tag] = item;
        return byTag.Values.ToList();
    }

    public (int Count, string? ActiveKey) ReattachDetached()
    {
        if (_surface == IntPtr.Zero || !File.Exists(DetachedPath)) return (0, null);

        DetachedState? state;
        try
        {
            state = JsonSerializer.Deserialize<DetachedState>(File.ReadAllText(DetachedPath));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 瞬时读取失败保留原清单，不销毁恢复入口。
            TerminalWindow.Log($"读取脱离终端状态失败（保留原文件以便重试）：{error.Message}");
            return (0, null);
        }
        catch (JsonException error)
        {
            TerminalWindow.Log($"脱离终端状态 JSON 损坏，清理：{error.Message}");
            DeleteFileQuiet(DetachedPath);
            return (0, null);
        }

        if (state is null || state.Terminals.Length == 0)
        {
            DeleteFileQuiet(DetachedPath);
            return (0, null);
        }

        var remaining = new List<DetachedTerminal>();
        foreach (var item in state.Terminals)
        {
            var hwnd = TerminalWindow.ResolveLiveDetachedHandle(item.Hwnd, item.Tag);
            if (hwnd == IntPtr.Zero)
            {
                TerminalWindow.Log($"忽略已退出的脱离终端 tag={item.Tag}");
                continue;
            }
            if (_windows.ContainsKey(item.Key)) continue;

            var window = TerminalWindow.AttachExisting(
                item.Key, item.Cwd, item.Kind, item.SessionFile, item.Tag, item.StartedAt, hwnd);
            try
            {
                EmbedHandle(window, hwnd);
                window.NeedsInitialFocus = true;
                _windows.Add(window.Key, window);
                TerminalWindow.Log($"重新接管 Windows Terminal tag={window.Tag} hwnd=0x{hwnd:X}");
            }
            catch (Win32Exception error)
            {
                TerminalWindow.Log($"重新接管失败（保留清单项） tag={item.Tag}（{error.NativeErrorCode}）：{error.Message}");
                remaining.Add(item);
            }
        }

        if (remaining.Count > 0)
            SaveDetachedState(new DetachedState(remaining.ToArray(), state.ActiveKey));
        else
            DeleteFileQuiet(DetachedPath);

        SyncWindows();

        string? resolvedActive = null;
        if (state.ActiveKey is { Length: > 0 } savedActive)
        {
            if (_windows.ContainsKey(savedActive))
                resolvedActive = savedActive;
            else
                resolvedActive = _windows.Values.FirstOrDefault(w =>
                    string.Equals(w.SessionFile, savedActive, StringComparison.OrdinalIgnoreCase))?.Key;
        }
        if (resolvedActive is null && _windows.Count > 0)
            resolvedActive = _windows.Keys.First();

        PublishState();
        return (_windows.Count, resolvedActive);
    }

    private static bool SaveDetachedState(DetachedState? state)
    {
        if (state is null)
        {
            DeleteFileQuiet(DetachedPath);
            return true;
        }
        try
        {
            var dir = Path.GetDirectoryName(DetachedPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var temp = $"{DetachedPath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state));
            File.Move(temp, DetachedPath, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            TerminalWindow.Log($"保存脱离终端状态失败：{error.Message}");
            return false;
        }
    }

    private static void DeleteFileQuiet(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            TerminalWindow.Log($"清理状态文件失败 {path}：{error.Message}");
        }
    }

    public void Shutdown(bool clearDetached = false)
    {
        _attachTimer.Stop();
        HideActive();
        foreach (var window in _windows.Values.Concat(_closing))
        {
            if (!TryCloseWindow(window)) window.ReleaseLauncher();
        }
        _windows.Clear();
        _closing.Clear();
        if (clearDetached) DeleteFileQuiet(DetachedPath);
        PublishState(alive: false);
    }

    private void PublishState(bool alive = true)
    {
        try
        {
            var terminals = _windows.Values
                .Where(w => !w.Exited)
                .OrderBy(w => w.StartedAt)
                .Select(w => new
                {
                    tag = w.Tag,
                    key = w.Key,
                    kind = w.Kind.ToString(),
                    cwd = w.Cwd,
                    sessionFile = w.SessionFile,
                    startedAt = w.StartedAt,
                    starting = w.Handle == IntPtr.Zero,
                    open = w.Handle != IntPtr.Zero,
                    workingSince = w.WorkingSince,
                    active = !_hostMinimized && ReferenceEquals(_active, w),
                })
                .ToArray();

            var payload = new
            {
                pid = Environment.ProcessId,
                alive,
                hostMinimized = _hostMinimized,
                activeKey = _active?.Key,
                terminals,
            };
            var json = JsonSerializer.Serialize(payload);
            if (alive && string.Equals(json, _lastStateJson, StringComparison.Ordinal)) return;

            var dir = Path.GetDirectoryName(StatePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var temp = $"{StatePath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, StatePath, overwrite: true);
            _lastStateJson = json;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 保留上一次写成功的快照，让下一次发布能重试写入。
        }
    }
}
