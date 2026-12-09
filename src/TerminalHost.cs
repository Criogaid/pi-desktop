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
    string Tag, int Pid, string File, string? Cwd, string? SessionId, string? SessionName, DateTime? WorkingSince);

internal sealed record RestartTarget(string Key, string Cwd, TerminalKind Kind, string? SessionFile, bool WasActive);

internal sealed record DetachedTerminal(
    long Hwnd, string Tag, string Key, string Cwd, TerminalKind Kind, string? SessionFile, DateTime StartedAt);

internal sealed record DetachedState(DetachedTerminal[] Terminals, string? ActiveKey);

internal static class Shell
{
    public static IReadOnlyList<string> Interactive { get; } =
        [Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"), "-NoLogo"];
    public static string AgentDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pi", "agent");
    public static string Node => ResolveNode() ?? @"C:\Program Files\nodejs\node.exe";
    public static string Launcher { get; } = Path.Combine(AgentDir, "bin", "pi-launcher.js");

    public static string? ResolveNode()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pathSources = new[]
        {
            Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine),
        };
        foreach (var raw in pathSources)
        {
            if (string.IsNullOrEmpty(raw)) continue;
            foreach (var entry in raw.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var dir = entry.Trim().Trim('"');
                if (dir.Length == 0) continue;
                var candidate = Path.Combine(dir, "node.exe");
                if (seen.Add(candidate) && File.Exists(candidate)) return candidate;
            }
        }
        var programFiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        return File.Exists(programFiles) ? programFiles : null;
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
    public bool Exited => Handle != IntPtr.Zero && !Native.IsWindow(Handle);
    public int? LaunchExitCode => _launcher is { HasExited: true } proc ? proc.ExitCode : null;
    public DateTime? WorkingSince { get; set; }

    public void Start()
    {
        var alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "wt.exe");
        if (!File.Exists(alias))
            throw new FileNotFoundException("找不到 Windows Terminal。请安装 Windows Terminal 并启用 wt.exe 执行别名。", alias);

        var start = new ProcessStartInfo(alias) { UseShellExecute = false, WorkingDirectory = Cwd };
        start.Environment.Remove("PI_DESK_TERM");
        start.Environment.Remove("PI_DESK_WINDOW_TOKEN");
        var args = new List<string>
        {
            "--window", "new", "--focus", "new-tab", "--startingDirectory", Cwd,
            "--title", Title, "--suppressApplicationTitle", "--inheritEnvironment",
        };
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
                Shell.Interactive[0], "-NoLogo", "-ExecutionPolicy", "Bypass",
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
            args.AddRange(new[] { Shell.Interactive[0], "-NoLogo", "-NoExit", "-Command", script });
        }
        else
        {
            var extension = Path.Combine(AppContext.BaseDirectory, "pidesk-terminal-status.ts");
            if (!File.Exists(extension)) throw new FileNotFoundException("缺少 PiDesk 会话状态扩展，请重新发布应用。", extension);
            start.Environment["PI_DESK"] = "1";
            start.Environment["PI_OFFLINE"] = "1";
            start.Environment["PI_DESK_WINDOW_TOKEN"] = Tag;
            args.AddRange(new[] { Shell.Node, Shell.Launcher, "--extension", extension });
            if (SessionFile is not null) args.AddRange(new[] { "--session", SessionFile });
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
    private readonly DispatcherTimer _attachTimer = new() { Interval = TimeSpan.FromMilliseconds(80) };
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
        if (_closing.All(w => w.Handle != IntPtr.Zero) && _windows.Values.All(w => w.Handle != IntPtr.Zero))
            _attachTimer.Stop();
    }

    private void EmbedHandle(TerminalWindow window, IntPtr hwnd)
    {
        var container = Native.CreateWindowEx(0, "STATIC", "",
            Native.WS_CHILD | Native.WS_CLIPCHILDREN | Native.WS_CLIPSIBLINGS,
            0, 0, 0, 0, _surface, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (container == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());

        try
        {
            var exStyle = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE) & ~Native.WS_EX_TOOLWINDOW;
            Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, exStyle);

            var style = (Native.GetWindowLong(hwnd, Native.GWL_STYLE)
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

        var attached = thread != terminalThread && Native.AttachThreadInput(thread, terminalThread, true);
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
            return true;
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
        SyncWindows(sessionFile is null ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { sessionFile });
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
        if (window.CloseSent) return false;

        window.CloseSent = true;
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

    public void SyncWindows(IReadOnlySet<string>? visibleSessions = null)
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
        ScanExternalTerms(force: true);
        CheckDuplicates();
        PublishState();
    }

    private sealed record TermStatus(string? File, string? Cwd, string? SessionId, string? SessionName, DateTime? WorkingSince, int? Pid, bool Alive);

    private sealed record CachedTermFile(long Length, DateTime LastWriteTimeUtc, TermStatus? Status, bool KnownDead);

    internal static string TermStatusPath(string tag) => Path.Combine(TermsDir, tag + ".wt.json");

    private static TermStatus? ReadTermStatus(string tag) => ReadTermStatusFile(TermStatusPath(tag));

    private static TermStatus? ReadTermStatusFile(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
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
            var alive = !root.TryGetProperty("alive", out var aliveValue) || aliveValue.ValueKind != JsonValueKind.False;
            return new TermStatus(file, cwd, sessionId, sessionName, workingSince, pid, alive);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static bool IsNodeProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited && string.Equals(proc.ProcessName, "node", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    public void MarkStartupComplete() => _startupComplete = true;

    private void ScanExternalTerms(bool force = false)
    {
        var now = DateTime.UtcNow;
        if (!force && now - _lastExternalScanUtc < TimeSpan.FromSeconds(1.5)) return;
        _lastExternalScanUtc = now;

        _externalByFile.Clear();
        if (!Directory.Exists(TermsDir)) return;

        var trackedTags = _windows.Values
            .Concat(_closing)
            .Where(w => !w.Exited)
            .Select(w => w.Tag)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        IEnumerable<string> paths;
        try
        {
            paths = Directory.EnumerateFiles(TermsDir, "*.wt.json");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var path in paths)
        {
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
                if (cached.KnownDead) continue;
                status = cached.Status;
            }
            else
            {
                status = ReadTermStatusFile(path);
                var deadInitially = status is null || !status.Alive || status.Pid is null || string.IsNullOrEmpty(status.File);
                _termFileCache[path] = new CachedTermFile(info.Length, info.LastWriteTimeUtc, status, deadInitially);
                if (deadInitially) continue;
            }

            if (status is null || !status.Alive || status.Pid is not { } pid || string.IsNullOrEmpty(status.File))
                continue;

            if (!IsNodeProcessAlive(pid))
            {
                _termFileCache[path] = new CachedTermFile(info.Length, info.LastWriteTimeUtc, status, KnownDead: true);
                continue;
            }

            // 后台无窗口孤儿若处于空闲状态（且已完成启动重接、无脱离状态文件、桌面确实不存在其 WT 窗口、已过缓冲期），才自动杀掉。
            if (_startupComplete
                && !File.Exists(DetachedPath)
                && status.WorkingSince is null
                && now - info.LastWriteTimeUtc >= TimeSpan.FromSeconds(5)
                && TerminalWindow.FindHandle($"PiDesk:{tag}") == IntPtr.Zero)
            {
                if (TryKillNodeProcess(pid))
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
            list.Add(new ExternalTermInfo(tag, pid, status.File, status.Cwd, status.SessionId, status.SessionName, status.WorkingSince));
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
                    .Select(e => $"{e.Tag}:{e.Pid}:{e.WorkingSince is not null}"));
                return $"ext:{pair.Key}:{summary}";
            });

    private static bool TryKillNodeProcess(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited && string.Equals(proc.ProcessName, "node", StringComparison.OrdinalIgnoreCase))
            {
                proc.Kill(entireProcessTree: true);
                return true;
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // Already exited or inaccessible.
        }
        return false;
    }

    public bool HasExternalWorking(string? sessionFile) =>
        sessionFile is not null
        && _externalByFile.TryGetValue(sessionFile, out var list)
        && list.Any(e => e.WorkingSince is not null);

    public int TerminateExternalFor(string sessionFile)
    {
        if (!_externalByFile.TryGetValue(sessionFile, out var list) || list.Count == 0) return 0;
        var killed = 0;
        foreach (var ext in list.ToList())
        {
            if (TryKillNodeProcess(ext.Pid))
            {
                killed += 1;
                TerminalWindow.Log($"已终止后台未托管 Pi 进程 tag={ext.Tag} pid={ext.Pid} session={sessionFile}");
            }
        }
        ScanExternalTerms(force: true);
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
        if (!string.IsNullOrWhiteSpace(key) && _windows.TryGetValue(key, out var byKey) && !byKey.Exited)
            return byKey.Key;

        if (!string.IsNullOrWhiteSpace(tag))
        {
            var exactTag = _windows.Values.FirstOrDefault(w => !w.Exited && string.Equals(w.Tag, tag, StringComparison.OrdinalIgnoreCase));
            if (exactTag is not null) return exactTag.Key;

            var prefixMatches = _windows.Values.Where(w => !w.Exited && w.Tag.StartsWith(tag, StringComparison.OrdinalIgnoreCase)).ToList();
            if (prefixMatches.Count == 1) return prefixMatches[0].Key;
        }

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

    public RebuildSession[] DetachAll(string? activeKey)
    {
        if (_windows.Count == 0 && _closing.Count == 0)
            return Array.Empty<RebuildSession>();

        _attachTimer.Stop();
        HideActive();

        foreach (var closing in _closing)
        {
            if (!TryCloseWindow(closing)) closing.ReleaseLauncher();
        }
        _closing.Clear();

        var detached = new List<DetachedTerminal>();
        var fallbackRebuild = new List<RebuildSession>();
        foreach (var window in _windows.Values)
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

                if (window.Container != IntPtr.Zero)
                {
                    if (Native.GetParent(hwnd) == IntPtr.Zero && Native.GetWindow(hwnd, Native.GW_OWNER) == IntPtr.Zero)
                    {
                        Native.DestroyWindow(window.Container);
                        window.Container = IntPtr.Zero;
                    }
                    else
                    {
                        TerminalWindow.Log($"警告：脱离后 WT 仍关联容器，跳过 DestroyWindow 避免误毁 tag={window.Tag} hwnd=0x{hwnd:X}");
                    }
                }
                window.ReleaseLauncher();
                detached.Add(new DetachedTerminal(
                    hwnd.ToInt64(), window.Tag, window.Key, window.Cwd, window.Kind, window.SessionFile, window.StartedAt));
                TerminalWindow.Log($"脱离 Windows Terminal tag={window.Tag} hwnd=0x{hwnd:X}");
            }
            else
            {
                window.ReleaseLauncher();
                if (window.Kind == TerminalKind.Session && File.Exists(window.SessionFile))
                    fallbackRebuild.Add(new RebuildSession(window.SessionFile!, window.Cwd, window.Title));
            }
        }

        _windows.Clear();
        SaveDetachedState(detached.Count > 0 ? new DetachedState(detached.ToArray(), activeKey) : null);
        PublishState(alive: false);
        return fallbackRebuild.ToArray();
    }

    public (int Count, string? ActiveKey) ReattachDetached()
    {
        if (_surface == IntPtr.Zero || !File.Exists(DetachedPath)) return (0, null);

        DetachedState? state;
        try
        {
            state = JsonSerializer.Deserialize<DetachedState>(File.ReadAllText(DetachedPath));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            TerminalWindow.Log($"读取脱离终端状态失败：{error.Message}");
            state = null;
        }
        finally
        {
            DeleteFileQuiet(DetachedPath);
        }

        if (state is null || state.Terminals.Length == 0) return (0, null);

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
                TerminalWindow.Log($"重新接管失败 tag={item.Tag}（{error.NativeErrorCode}）：{error.Message}");
            }
        }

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

    private static void SaveDetachedState(DetachedState? state)
    {
        if (state is null)
        {
            DeleteFileQuiet(DetachedPath);
            return;
        }
        try
        {
            var dir = Path.GetDirectoryName(DetachedPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var temp = $"{DetachedPath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state));
            File.Move(temp, DetachedPath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            TerminalWindow.Log($"保存脱离终端状态失败：{error.Message}");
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
