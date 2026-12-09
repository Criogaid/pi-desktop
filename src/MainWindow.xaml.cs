using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Microsoft.Win32;

namespace PiDesk;

/// 工作区行右边的「处理中 / 开着」计数。
public sealed class CountsVm
{
    public string Run { get; init; } = "0";

    public string Open { get; init; } = "0";
}

public enum SessionStatus { Closed, Starting, Idle, Working }

/// 会话行（也兼容还没落盘的 PI 新会话 / SH 普通终端）。
public sealed class SessionVm : INotifyPropertyChanged
{
    private string _timeText = "";

    public required string Key { get; init; }

    public string? File { get; init; }

    public required string Cwd { get; init; }

    public string Caption { get; set; } = "";

    public string TooltipText { get; set; } = "";

    public bool Active { get; set; }

    public bool Archived { get; set; }

    public bool HasOrphanWorking { get; set; }

    public string ArchiveTip => Archived ? "取消归档" : "归档会话";

    public bool IsUtility { get; init; }

    public bool IsPending => File is null;

    public bool IsRunning => Status != SessionStatus.Closed;

    public string CloseTip => IsPending ? "关闭终端" : "关闭终端（保留会话记录）";

    public SessionStatus Status { get; set; }

    public string StateTip => Status switch
    {
        SessionStatus.Starting => "正在启动",
        SessionStatus.Working => "工作中",
        SessionStatus.Idle => "已打开 · 空闲",
        _ => "终端未打开",
    };

    public DateTime UpdatedAt { get; set; }

    public DateTime? WorkingSince { get; set; }

    public string TimeText
    {
        get => _timeText;
        set
        {
            if (_timeText == value) return;
            _timeText = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TimeText)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class WorkspaceVm
{
    public required string Cwd { get; init; }

    public required string Name { get; init; }

    public required string ChevronGeometry { get; init; }

    public CountsVm Counts { get; set; } = new();

    public bool Active { get; set; }

    public bool Expanded { get; set; } = true;
}

/// 工作区末尾的「展开更多历史会话」行。
public sealed class SessionsMoreVm
{
    public required string Cwd { get; init; }

    public required string Text { get; init; }
}

public enum ListMoreKind { Workspaces, Archived }

/// 侧栏列表末尾的「显示更多工作区 / 加载更多已归档」行。
public sealed class ListMoreVm
{
    public required ListMoreKind Kind { get; init; }

    public required string Text { get; init; }
}

public partial class MainWindow : Window
{
    private const string ChevronExpanded = "M 1.5,3.5 L 5,7 L 8.5,3.5";
    private const string ChevronCollapsed = "M 3.5,1.5 L 7,5 L 3.5,8.5";
    private const int DwmNcRenderingPolicy = 2;
    private const int DwmNcRenderingEnabled = 2;
    private const int WmNcCalcSize = 0x0083;
    private const int WmNcHitTest = 0x0084;
    private const int WmNcMouseMove = 0x00A0;
    private const int WmNcLButtonDown = 0x00A1;
    private const int WmNcLButtonUp = 0x00A2;
    private const int WmNcMouseLeave = 0x02A2;
    private const int WmMouseMove = 0x0200;
    private const int WmLButtonUp = 0x0202;
    private const int HtMaxButton = 9;
    private const int WsMaximize = 0x01000000;
    private const int WvrRedraw = 0x0300;
    private const uint TmeLeave = 0x00000002;
    private const uint TmeNonClient = 0x00000010;
    private const int SmCxSizeFrame = 32;
    private const int SmCySizeFrame = 33;
    private const int SmCxPaddedBorder = 92;

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseTracking
    {
        public uint Size;
        public uint Flags;
        public IntPtr Window;
        public uint HoverTime;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TrackMouseEvent(ref MouseTracking tracking);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly DispatcherTimer _watchDebounce = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private FileSystemWatcher? _sessionsWatcher;
    private readonly Dictionary<string, SessionVm> _vms = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _workspaceLimits = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _collapsed = new(StringComparer.OrdinalIgnoreCase);
    private const int DefaultSessionsPerWorkspace = 15;
    private const int MaxSearchResults = 60;
    private const int DefaultWorkspaceCount = 30;
    private const int WorkspacePageSize = 30;
    private int _workspaceLimit = DefaultWorkspaceCount;
    private List<string> _workOrder = new();
    private List<WorkspaceItem> _loaded = new();
    private string? _activeKey;
    private string? _activeFile;
    private string? _activeCwd;
    private string _headerCwd = "";
    private int _copyHintVersion;
    private double _savedSidebarWidth = 345;
    private string _signature = "";
    private Point? _dragStart;
    private bool _isDragging;
    private bool _maximizePressed;
    private bool _loadingSessions;
    private bool _showArchived;
    private bool _initialCollapseApplied;
    private int _archivedLimit = 50;
    private HostCommandListener? _hostCommands;

    private static readonly string StatePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PiDesk", "window.json");

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += OnWindowSourceInitialized;
        DpiChanged += (_, e) => UpdateWindowInsets(e.NewDpi);
        RestoreWindow();
        Terminal.SessionRebound += (oldKey, file) =>
        {
            _vms.Remove(oldKey);
            if (!string.Equals(_activeKey, oldKey, StringComparison.OrdinalIgnoreCase)) return;
            _activeKey = file;
            _activeFile = file;
        };
        Terminal.StartFailed += (key, message) =>
        {
            var update = key.StartsWith("update:", StringComparison.Ordinal);
            if (update)
            {
                UpdateNotice.Text = $"无法打开 Pi 更新。{message}";
                UpdateNotice.Visibility = Visibility.Visible;
            }
            if (string.Equals(_activeKey, key, StringComparison.OrdinalIgnoreCase) || _activeKey is null)
            {
                _activeKey = null;
                _activeFile = null;
                SetHeader("未打开会话", "");
                ShowHint(message);
            }
            if (update) return;
            MessageBox.Show(this, message, "终端启动失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        };
        Terminal.Alert += message =>
        {
            TerminalWindow.Log(message);
            MessageBox.Show(this, message + "\n\n建议先关掉其中一个终端再继续。", "会话重复",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        };
        // 启动时不阻塞 UI 线程扫盘：先完成首帧渲染，先重接脱离终端，再后台低优先级加载会话，绝不误杀待重接终端。
        _hostCommands = new HostCommandListener(Dispatcher, HandleHostCommand);
        _hostCommands.Start();
        _refresh.Tick += (_, _) => OnPollTick();
        _watchDebounce.Tick += (_, _) =>
        {
            _watchDebounce.Stop();
            OnPollTick();
        };
        TryStartSessionsWatcher();
        _clock.Tick += (_, _) => UpdateTimes();
        _clock.Start();
        UpdatePlaceholder();
        Closing += OnWindowClosing;
        Activated += (_, _) =>
        {
            if (_refresh.IsEnabled) OnPollTick();
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => Terminal.FocusActive());
        };
        ContentRendered += (_, _) =>
        {
            OpenFromCommandLine();
            Terminal.MarkStartupComplete();
            _refresh.Start();
            OnPollTick();
        };
    }

    private void OnWindowSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var dark = 1;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        var rendering = DwmNcRenderingEnabled;
        Native.DwmSetWindowAttribute(hwnd, DwmNcRenderingPolicy, ref rendering, sizeof(int));

        // DWM 颜色使用 COLORREF（0x00BBGGRR）。
        var captionColor = 0x00121212;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));
        var textColor = 0x00F2F2F2;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_TEXT_COLOR, ref textColor, sizeof(int));

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            ApplyWindowCorners(hwnd);
            var borderColor = 0x00333333;
            Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
            // 后注册的钩子先于 WindowChrome 处理最大化按钮的命中测试。
            HwndSource.FromHwnd(hwnd)?.AddHook(WindowChromeHook);
            Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, Native.SWP_FRAMECHANGED |
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        }
        UpdateWindowInsets(VisualTreeHelper.GetDpi(this));
    }

    private void ApplyWindowCorners(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        var preference = WindowState == WindowState.Maximized
            ? Native.DWMWCP_DONOTROUND
            : Native.DWMWCP_ROUND;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int));
    }

    private IntPtr WindowChromeHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmNcCalcSize && (Native.GetWindowLong(hwnd, Native.GWL_STYLE) & WsMaximize) == 0)
        {
            // 常态保留底部一个物理像素的非客户区，让 DWM 绘制原生窗口阴影。
            var bounds = Marshal.PtrToStructure<Native.RECT>(lParam);
            bounds.Bottom -= 1;
            Marshal.StructureToPtr(bounds, lParam, false);
            handled = true;
            return wParam == IntPtr.Zero ? IntPtr.Zero : new IntPtr(WvrRedraw);
        }

        if (message == WmNcHitTest && MaximizeWindowButton is { IsLoaded: true, IsVisible: true } button)
        {
            var packed = lParam.ToInt64();
            var screenPoint = new Point(unchecked((short)packed), unchecked((short)(packed >> 16)));
            var point = button.PointFromScreen(screenPoint);
            if (new Rect(button.RenderSize).Contains(point))
            {
                // Windows 使用 HTMAXBUTTON 显示贴靠布局并执行原生最大化或还原。
                handled = true;
                return new IntPtr(HtMaxButton);
            }
        }
        if (message == WmNcLButtonDown && wParam.ToInt32() == HtMaxButton)
        {
            _maximizePressed = true;
            MaximizeWindowButton.Tag = "Pressed";
            handled = true;
            return IntPtr.Zero;
        }
        if (message == WmNcLButtonUp && wParam.ToInt32() == HtMaxButton)
        {
            var wasPressed = _maximizePressed;
            _maximizePressed = false;
            MaximizeWindowButton.Tag = null;
            if (wasPressed) ToggleMaximizeWindow();
            handled = true;
            return IntPtr.Zero;
        }
        if (message == WmNcMouseMove && wParam.ToInt32() == HtMaxButton)
        {
            if (MaximizeWindowButton.Tag is null)
            {
                MaximizeWindowButton.Tag = _maximizePressed ? "Pressed" : "Hover";
                var tracking = new MouseTracking
                {
                    Size = (uint)Marshal.SizeOf<MouseTracking>(),
                    Flags = TmeLeave | TmeNonClient,
                    Window = hwnd,
                };
                TrackMouseEvent(ref tracking);
            }
        }
        else if (message is WmNcMouseMove or WmNcMouseLeave or WmMouseMove or WmLButtonUp)
        {
            _maximizePressed = false;
            MaximizeWindowButton.Tag = null;
        }
        return IntPtr.Zero;
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        Terminal.SetHostMinimized(WindowState == WindowState.Minimized);
        _maximizePressed = false;
        MaximizeWindowButton.Tag = null;
        ApplyWindowCorners(new WindowInteropHelper(this).Handle);
        UpdateWindowInsets(VisualTreeHelper.GetDpi(this));
    }

    private void UpdateWindowInsets(DpiScale dpi)
    {
        if (WindowState != WindowState.Maximized)
        {
            WindowLayout.Margin = new Thickness(0);
            return;
        }

        // 最大化时原生调整尺寸边框仍占据屏幕外的空间，包含系统的额外边框内衬。
        var dpiX = (uint)Math.Round(dpi.PixelsPerInchX);
        var dpiY = (uint)Math.Round(dpi.PixelsPerInchY);
        var horizontal = (GetSystemMetricsForDpi(SmCxSizeFrame, dpiX) + GetSystemMetricsForDpi(SmCxPaddedBorder, dpiX)) / dpi.DpiScaleX;
        var vertical = (GetSystemMetricsForDpi(SmCySizeFrame, dpiY) + GetSystemMetricsForDpi(SmCxPaddedBorder, dpiY)) / dpi.DpiScaleY;
        WindowLayout.Margin = new Thickness(horizontal, vertical, horizontal, vertical);
    }

    private void OnMinimizeWindow(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void OnMaximizeWindow(object sender, RoutedEventArgs e) => ToggleMaximizeWindow();

    private void ToggleMaximizeWindow()
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void OnCloseWindow(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void RestoreWindow()
    {
        try
        {
            if (!File.Exists(StatePath)) return;
            var saved = JsonSerializer.Deserialize<WindowStateData>(File.ReadAllText(StatePath));
            if (saved is null) return;
            var screen = SystemParameters.WorkArea;
            if (saved.Width >= 600 && saved.Height >= 400)
            {
                Width = Math.Min(saved.Width, screen.Width);
                Height = Math.Min(saved.Height, screen.Height);
            }
            if (saved.Left > screen.Left - 100 && saved.Top > screen.Top - 50 &&
                saved.Left < screen.Right - 200 && saved.Top < screen.Bottom - 200)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = saved.Left;
                Top = saved.Top;
            }
            if (saved.Sidebar >= 150 && saved.Sidebar <= 640)
            {
                _savedSidebarWidth = saved.Sidebar;
                SideColumn.Width = new GridLength(saved.Sidebar);
            }
            if (saved.SidebarCollapsed)
            {
                SetSidebarOpen(false);
            }
            if (saved.Collapsed is not null)
            {
                foreach (var cwd in saved.Collapsed)
                {
                    if (!string.IsNullOrWhiteSpace(cwd)) _collapsed.Add(cwd);
                }
            }
            if (saved.WorkOrder is not null)
            {
                _workOrder = saved.WorkOrder.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            }
            if (saved.Maximized) WindowState = WindowState.Maximized;
        }
        catch (Exception error)
        {
            TerminalWindow.Log($"读窗口状态失败：{error.Message}");
        }
    }

    private void SaveWindow()
    {
        try
        {
            var area = WindowState == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;
            var collapsed = SideColumn.Width.Value < 1;
            var sidebarWidth = collapsed ? _savedSidebarWidth : SideColumn.Width.Value;
            var data = new WindowStateData
            {
                Left = area.Left,
                Top = area.Top,
                Width = area.Width,
                Height = area.Height,
                Maximized = WindowState == WindowState.Maximized,
                Sidebar = sidebarWidth,
                SidebarCollapsed = collapsed,
                Collapsed = _collapsed.ToList(),
                WorkOrder = _workOrder,
            };
            Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);
            File.WriteAllText(StatePath, JsonSerializer.Serialize(data));
        }
        catch (Exception error)
        {
            TerminalWindow.Log($"写窗口状态失败：{error.Message}");
        }
    }

    private sealed class WindowStateData
    {
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public bool Maximized { get; set; }
        public double Sidebar { get; set; }
        public bool SidebarCollapsed { get; set; }
        public List<string>? Collapsed { get; set; }
        public List<string>? WorkOrder { get; set; }
    }

    private async void OpenFromCommandLine()
    {
        RestoreDetachedTerminals();
        var arguments = Environment.GetCommandLineArgs();
        for (var index = 1; index < arguments.Length - 1; index += 1)
        {
            if (arguments[index] == "--restore-rebuild")
            {
                await RestoreRebuildSessions(arguments[index + 1]);
                return;
            }
            if (arguments[index] == "--cwd")
            {
                var folder = arguments[index + 1];
                if (!Directory.Exists(folder)) return;
                var full = Path.GetFullPath(folder);
                OpenTerminal(null, full, "新会话");
                return;
            }
            if (arguments[index] != "--session") continue;
            var file = Path.GetFullPath(arguments[index + 1]);
            if (!File.Exists(file)) return;
            var session = Sessions.Load()
                .SelectMany(workspace => workspace.Sessions)
                .FirstOrDefault(item => string.Equals(item.File, file, StringComparison.OrdinalIgnoreCase));
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            OpenTerminal(session?.File ?? file, session?.Cwd ?? home, session?.Caption ?? Path.GetFileNameWithoutExtension(file));
            return;
        }
    }

    private void RestoreDetachedTerminals()
    {
        var (reattached, activeKey) = Terminal.ReattachDetached();
        if (reattached == 0) return;

        if (activeKey is not null)
        {
            _activeKey = activeKey;
            _activeFile = IsTempKey(activeKey) ? null : activeKey;
        }
        Reload(force: true);

        if (_activeKey is null || !Terminal.ActivateKey(_activeKey)) return;

        string cwd;
        string caption;
        if (_vms.TryGetValue(_activeKey, out var vm))
        {
            cwd = vm.Cwd;
            caption = vm.Caption;
        }
        else if (Terminal.TryGetWindowInfo(_activeKey, out _, out var infoCwd, out _, out _, out _, out _))
        {
            cwd = infoCwd;
            caption = _activeKey.StartsWith("shell:", StringComparison.Ordinal) ? "终端"
                : _activeKey.StartsWith("update:", StringComparison.Ordinal) ? "一键更新 Pi"
                : _activeKey.StartsWith("check:", StringComparison.Ordinal) ? "环境自检"
                : "新会话";
        }
        else
        {
            return;
        }

        _activeCwd = cwd;
        EmptyHintOverlay.Visibility = Visibility.Collapsed;
        SetHeader(caption, cwd);
    }

    private async Task RestoreRebuildSessions(string path)
    {
        RebuildMenuItem.IsEnabled = false;
        try
        {
            var state = DesktopRebuild.TakeSessions(path);
            if (state is null) return;
            var captions = _loaded.SelectMany(workspace => workspace.Sessions)
                .ToDictionary(session => session.File, session => session.Caption, StringComparer.OrdinalIgnoreCase);
            var groups = state.Sessions.GroupBy(session => session.File, StringComparer.OrdinalIgnoreCase)
                .OrderBy(group => string.Equals(group.Key, state.ActiveFile, StringComparison.OrdinalIgnoreCase));
            var skipped = new List<string>();
            var wait = Stopwatch.StartNew();
            foreach (var group in groups)
            {
                var session = group.First();
                if (Terminal.IsOpen(session.File) || Terminal.IsStarting(session.File)) continue;
                while (IsVisible && wait.Elapsed < TimeSpan.FromSeconds(12)
                    && group.Any(item => TerminalWindow.FindHandle(item.TerminalTitle) != IntPtr.Zero))
                {
                    await Task.Delay(150);
                }
                if (!IsVisible) return;
                var caption = captions.GetValueOrDefault(session.File, Path.GetFileNameWithoutExtension(session.File));
                if (!File.Exists(session.File) || !Directory.Exists(session.Cwd)
                    || group.Any(item => TerminalWindow.FindHandle(item.TerminalTitle) != IntPtr.Zero))
                {
                    skipped.Add(caption);
                    continue;
                }
                OpenTerminal(session.File, session.Cwd, caption);
                await Task.Delay(900);
            }
            if (IsVisible && skipped.Count > 0)
            {
                MessageBox.Show(this, "以下会话未重开。请检查原终端是否已关闭、工作区和会话文件是否仍可用。\n\n"
                    + string.Join("\n", skipped), "恢复 Pi 会话", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            MessageBox.Show(this, error.Message, "无法读取要恢复的会话", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            RebuildMenuItem.IsEnabled = true;
        }
    }

    private void TryStartSessionsWatcher()
    {
        if (_sessionsWatcher is not null) return;
        var root = Sessions.Root;
        if (!Directory.Exists(root)) return;
        try
        {
            var watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            FileSystemEventHandler onChanged = (_, _) => ScheduleWatchRefresh();
            RenamedEventHandler onRenamed = (_, _) => ScheduleWatchRefresh();
            watcher.Created += onChanged;
            watcher.Changed += onChanged;
            watcher.Deleted += onChanged;
            watcher.Renamed += onRenamed;
            watcher.Error += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                DisposeSessionsWatcher();
                TryStartSessionsWatcher();
                OnPollTick();
            });
            _sessionsWatcher = watcher;
        }
        catch (Exception error)
        {
            TerminalWindow.Log($"启动会话目录监听失败：{error.Message}");
        }
    }

    private void ScheduleWatchRefresh()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _watchDebounce.Stop();
            _watchDebounce.Start();
        });
    }

    private void DisposeSessionsWatcher()
    {
        if (_sessionsWatcher is null) return;
        try
        {
            _sessionsWatcher.EnableRaisingEvents = false;
            _sessionsWatcher.Dispose();
        }
        catch
        {
            // Ignore watcher dispose failure.
        }
        _sessionsWatcher = null;
    }

    private async void OnPollTick()
    {
        TryStartSessionsWatcher();
        if (_isDragging || _loadingSessions) return;
        _loadingSessions = true;
        try
        {
            var stateShifted = false;
            var loaded = await Task.Run(() =>
            {
                var prev = Thread.CurrentThread.Priority;
                try
                {
                    Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                    return Sessions.Load();
                }
                finally
                {
                    Thread.CurrentThread.Priority = prev;
                }
            });
            if (_isDragging) return;
            _loaded = loaded;
            SyncTerminals();

            // 当前看着的终端如果自己退出了（比如用户在 pi 里连按两次 Ctrl+D），回到提示态
            if (RestartAllMenuItem.IsEnabled && _activeKey is not null && !Terminal.IsOpen(_activeKey) && !Terminal.IsStarting(_activeKey))
            {
                _activeKey = null;
                _activeFile = null;
                ShowHint("进程已退出。点左侧会话可重新打开。");
                SetHeader("未打开会话", "");
                stateShifted = true;
            }

            EnsureWorkOrder();
            var signature = Signature();
            if (stateShifted || signature != _signature)
            {
                _signature = signature;
                Render();
            }
            else
            {
                foreach (var workspace in _loaded)
                {
                    foreach (var session in workspace.Sessions)
                    {
                        if (_vms.TryGetValue(session.File, out var vm))
                            vm.UpdatedAt = session.UpdatedAt;
                    }
                }
            }
            UpdateTimes();
        }
        finally
        {
            _loadingSessions = false;
        }
    }

    private void Reload(bool force = false)
    {
        if (_isDragging) return;
        _loaded = Sessions.Load();
        SyncTerminals();
        EnsureWorkOrder();
        var signature = Signature();
        if (force || signature != _signature)
        {
            _signature = signature;
            Render();
        }
        UpdateTimes();
    }

    private void SyncTerminals() => Terminal.SyncWindows(_loaded
        .SelectMany(workspace => workspace.Sessions)
        .Select(session => session.File)
        .ToHashSet(StringComparer.OrdinalIgnoreCase));

    private void EnsureWorkOrder()
    {
        var allCwds = _loaded.Select(w => w.Cwd)
            .Concat(Terminal.PendingTerminals().Where(p => p.Kind == TerminalKind.Session).Select(p => p.Cwd))
            .Concat(Terminal.AllExternalTerms().Select(e => e.Cwd).Where(c => !string.IsNullOrWhiteSpace(c)).Cast<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var known = new HashSet<string>(_workOrder, StringComparer.OrdinalIgnoreCase);
        var fresh = allCwds.Where(cwd => !known.Contains(cwd)).ToList();
        if (fresh.Count > 0)
        {
            // 新出现的工作区按最近活跃排在前面（首次启动时全部都是新的），之后沿用用户拖拽的顺序。
            var latest = _loaded.ToDictionary(
                w => w.Cwd,
                w => w.Sessions.Count > 0 ? w.Sessions.Max(s => s.UpdatedAt) : DateTime.MinValue,
                StringComparer.OrdinalIgnoreCase);
            fresh = fresh.OrderByDescending(cwd => latest.GetValueOrDefault(cwd, DateTime.MaxValue)).ToList();
            var alive = new HashSet<string>(allCwds, StringComparer.OrdinalIgnoreCase);
            _workOrder = fresh.Concat(_workOrder.Where(cwd => alive.Contains(cwd))).ToList();
        }
    }

    private List<WorkspaceItem> OrderedWorkspaces()
    {
        var byCwd = new Dictionary<string, WorkspaceItem>(StringComparer.OrdinalIgnoreCase);
        var loadedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in _loaded)
        {
            var copy = new WorkspaceItem { Cwd = w.Cwd, Name = w.Name };
            copy.Sessions.AddRange(w.Sessions);
            byCwd[w.Cwd] = copy;
            foreach (var s in w.Sessions) loadedFiles.Add(s.File);
        }
        foreach (var pending in Terminal.PendingTerminals().Where(p => p.Kind == TerminalKind.Session))
        {
            if (!byCwd.ContainsKey(pending.Cwd))
            {
                byCwd[pending.Cwd] = new WorkspaceItem { Cwd = pending.Cwd, Name = Sessions.FolderName(pending.Cwd) };
            }
        }
        foreach (var ext in Terminal.AllExternalTerms())
        {
            if (loadedFiles.Contains(ext.File) || string.IsNullOrWhiteSpace(ext.Cwd)) continue;
            loadedFiles.Add(ext.File);
            if (!byCwd.TryGetValue(ext.Cwd, out var ws))
            {
                ws = new WorkspaceItem { Cwd = ext.Cwd, Name = Sessions.FolderName(ext.Cwd) };
                byCwd[ext.Cwd] = ws;
            }
            var caption = !string.IsNullOrWhiteSpace(ext.SessionName)
                ? ext.SessionName!
                : Path.GetFileNameWithoutExtension(ext.File);
            ws.Sessions.Add(new SessionItem
            {
                File = ext.File,
                Id = ext.SessionId ?? Path.GetFileNameWithoutExtension(ext.File),
                Cwd = ext.Cwd,
                Title = ext.SessionName ?? "",
                Detail = "",
                Caption = caption,
                UpdatedAt = ext.WorkingSince ?? DateTime.Now,
            });
        }

        var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < _workOrder.Count; i++) rank[_workOrder[i]] = i;

        return byCwd.Values
            .OrderBy(w => rank.TryGetValue(w.Cwd, out var r) ? r : int.MaxValue)
            .ThenBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private void RenderCurrent()
    {
        if (_isDragging) return;
        _signature = Signature();
        Render();
        UpdateTimes();
    }

    private string Signature()
    {
        var parts = new List<string> { Filter.Text, _activeCwd ?? "", _activeKey ?? "", _activeFile ?? "", _showArchived ? $"arch:{_archivedLimit}" : "arch:0", $"ws:{_workspaceLimit}" };
        parts.AddRange(_workOrder);
        parts.AddRange(_collapsed.OrderBy(item => item, StringComparer.OrdinalIgnoreCase));
        parts.AddRange(_workspaceLimits.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => $"lim:{p.Key}:{p.Value}"));
        foreach (var workspace in _loaded)
        {
            parts.Add("w:" + workspace.Cwd);
            foreach (var session in workspace.Sessions.OrderBy(SessionRank).ThenByDescending(s => s.UpdatedAt))
            {
                parts.Add($"{session.File}|{session.Caption}|{session.Detail}|{Sessions.IsArchived(session.File)}");
            }
        }
        foreach (var key in Terminal.OpenKeys())
        {
            parts.Add($"t:{key}:{Terminal.IsStarting(key)}:{Terminal.IsOpen(key)}:{Terminal.IsWorking(key)}");
        }
        parts.AddRange(Terminal.ExternalSignatureParts());
        return string.Join("\n", parts);
    }

    private void Render()
    {
        UpdateTerminalActions();
        var query = Filter.Text.Trim();
        var temporary = Terminal.PendingTerminals();
        var pendings = temporary.Where(item => item.Kind == TerminalKind.Session).ToList();
        TerminalList.ItemsSource = temporary.Where(item => item.Kind != TerminalKind.Session).Select(ToPendingVm).ToList();
        var orderedWorkspaces = OrderedWorkspaces();
        var displayIds = ShortIds(orderedWorkspaces);
        var archivedTotal = orderedWorkspaces.SelectMany(w => w.Sessions).Count(s => Sessions.IsArchived(s.File));
        ArchivedToggleText.Text = archivedTotal > 0 ? $"已归档 {archivedTotal}" : "已归档";
        WorkspaceSectionTitle.Text = _showArchived ? "已归档" : "工作区";
        ShowArchivedToggle.IsChecked = _showArchived;

        var rows = new List<object>();
        WorkspaceVm? firstWorkspace = null;

        if (_showArchived)
        {
            var matched = new List<(WorkspaceItem Workspace, SessionItem Session)>();
            foreach (var workspace in orderedWorkspaces)
            {
                var wsMatch = query.Length == 0
                    || workspace.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || workspace.Cwd.Contains(query, StringComparison.OrdinalIgnoreCase);

                foreach (var session in workspace.Sessions)
                {
                    if (string.Equals(session.File, _activeFile, StringComparison.OrdinalIgnoreCase))
                        TitleText.Text = session.Caption;
                    if (!Sessions.IsArchived(session.File)) continue;
                    if (!wsMatch && !Matches(session, query)) continue;
                    matched.Add((workspace, session));
                }
            }

            matched.Sort((a, b) => b.Session.UpdatedAt.CompareTo(a.Session.UpdatedAt));
            var remainingArchived = Math.Max(0, matched.Count - _archivedLimit);
            var page = matched.Take(_archivedLimit).ToList();

            foreach (var group in page.GroupBy(x => x.Workspace.Cwd, StringComparer.OrdinalIgnoreCase))
            {
                var ws = group.First().Workspace;
                var runCount = group.Count(x => Terminal.IsWorking(x.Session.File));
                var openCount = group.Count(x => Terminal.IsOpen(x.Session.File) || Terminal.IsStarting(x.Session.File) || Terminal.HasExternalLive(x.Session.File));
                rows.Add(new WorkspaceVm
                {
                    Cwd = ws.Cwd,
                    Name = ws.Name,
                    ChevronGeometry = ChevronExpanded,
                    Counts = new CountsVm
                    {
                        Run = runCount.ToString(CultureInfo.InvariantCulture),
                        Open = openCount.ToString(CultureInfo.InvariantCulture),
                    },
                    Active = false,
                    Expanded = true,
                });
                rows.AddRange(group.Select(x => ToVm(x.Session, displayIds)));
            }

            if (remainingArchived > 0)
            {
                rows.Add(new ListMoreVm
                {
                    Kind = ListMoreKind.Archived,
                    Text = $"加载更多已归档（已显示 {page.Count} / {page.Count + remainingArchived}）",
                });
            }
        }
        else
        {
            if (!_initialCollapseApplied && query.Length == 0 && orderedWorkspaces.Count > 0)
            {
                _initialCollapseApplied = true;
                var totalUnarchived = orderedWorkspaces.Sum(w => w.Sessions.Count(s => !Sessions.IsArchived(s.File)));
                if (_collapsed.Count == 0 && totalUnarchived > 80 && orderedWorkspaces.Count > 5)
                {
                    var keepOpen = orderedWorkspaces
                        .OrderByDescending(w => w.Sessions.Any(s => Terminal.IsOpen(s.File) || Terminal.IsStarting(s.File) || Terminal.HasExternalLive(s.File)) ? 1 : 0)
                        .ThenByDescending(w => w.Sessions.Count > 0 ? w.Sessions.Max(s => s.UpdatedAt) : DateTime.MinValue)
                        .Take(5)
                        .Select(w => w.Cwd)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var w in orderedWorkspaces)
                    {
                        if (!keepOpen.Contains(w.Cwd)) _collapsed.Add(w.Cwd);
                    }
                }
            }
            // 第一遍只做轻量筛选，再决定本页显示哪些工作区，避免为看不见的工作区生成会话行。
            var candidates = new List<(WorkspaceItem Workspace, bool WsMatch, List<SessionItem> ViewSessions,
                List<SessionItem> Matched, List<SessionVm> Pendings, bool Pinned, DateTime LastActive)>();
            foreach (var workspace in orderedWorkspaces)
            {
                var wsMatch = query.Length == 0
                    || workspace.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || workspace.Cwd.Contains(query, StringComparison.OrdinalIgnoreCase);

                var wsPendings = pendings
                    .Where(p => string.Equals(p.Cwd, workspace.Cwd, StringComparison.OrdinalIgnoreCase))
                    .Select(ToPendingVm)
                    .ToList();

                var viewSessions = workspace.Sessions
                    .Where(s => !Sessions.IsArchived(s.File))
                    .OrderBy(SessionRank)
                    .ThenByDescending(s => s.UpdatedAt)
                    .ToList();

                foreach (var session in workspace.Sessions)
                {
                    if (string.Equals(session.File, _activeFile, StringComparison.OrdinalIgnoreCase))
                        TitleText.Text = session.Caption;
                }

                var matchedSessions = new List<SessionItem>();
                foreach (var session in viewSessions)
                {
                    if (!wsMatch && !Matches(session, query)) continue;
                    matchedSessions.Add(session);
                }

                if (matchedSessions.Count == 0 && wsPendings.Count == 0) continue;

                var pinned = wsPendings.Count > 0
                    || string.Equals(workspace.Cwd, _activeCwd, StringComparison.OrdinalIgnoreCase)
                    || viewSessions.Any(s => Terminal.IsOpen(s.File) || Terminal.IsStarting(s.File) || Terminal.HasExternalLive(s.File)
                        || string.Equals(s.File, _activeFile, StringComparison.OrdinalIgnoreCase));
                var lastActive = viewSessions.Count > 0 ? viewSessions.Max(s => s.UpdatedAt) : DateTime.MaxValue;
                candidates.Add((workspace, wsMatch, viewSessions, matchedSessions, wsPendings, pinned, lastActive));
            }

            // 工作区默认只显示最近活跃的前 N 个（开着终端、正在启动或当前选中的始终保留），
            // 显示顺序仍沿用用户拖拽排序；其余通过列表底部「显示更多工作区」分批展开。
            var pinnedCount = candidates.Count(c => c.Pinned);
            var visible = candidates
                .OrderByDescending(c => c.Pinned)
                .ThenByDescending(c => c.LastActive)
                .Take(Math.Max(_workspaceLimit, pinnedCount))
                .Select(c => c.Workspace.Cwd)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var hiddenWorkspaces = candidates.Count - visible.Count;

            var searchBudget = query.Length > 0 ? MaxSearchResults : int.MaxValue;
            foreach (var (workspace, wsMatch, viewSessions, matchedSessions, wsPendings, _, _) in candidates)
            {
                if (!visible.Contains(workspace.Cwd)) continue;

                var expanded = query.Length > 0 || !_collapsed.Contains(workspace.Cwd);
                var wsLimit = _workspaceLimits.GetValueOrDefault(workspace.Cwd, DefaultSessionsPerWorkspace);
                var effectiveLimit = query.Length > 0 ? Math.Min(searchBudget, wsLimit) : wsLimit;

                var sessions = new List<SessionVm>();
                if (wsMatch) sessions.AddRange(wsPendings);
                var shownFromDisk = 0;
                if (expanded)
                {
                    foreach (var session in matchedSessions)
                    {
                        var mustShow = Terminal.IsOpen(session.File)
                            || Terminal.IsStarting(session.File)
                            || Terminal.HasExternalLive(session.File)
                            || string.Equals(session.File, _activeFile, StringComparison.OrdinalIgnoreCase);
                        if (!mustShow && shownFromDisk >= effectiveLimit) continue;
                        sessions.Add(ToVm(session, displayIds));
                        shownFromDisk += 1;
                    }
                    if (query.Length > 0) searchBudget = Math.Max(0, searchBudget - shownFromDisk);
                }
                var remaining = expanded ? Math.Max(0, matchedSessions.Count - shownFromDisk) : 0;

                var hasActiveChild = sessions.Any(s => s.Active);
                var runCount = viewSessions.Count(s => Terminal.IsWorking(s.File))
                               + pendings.Count(p => string.Equals(p.Cwd, workspace.Cwd, StringComparison.OrdinalIgnoreCase) && Terminal.IsWorking(p.Key));
                var openCount = viewSessions.Count(s => Terminal.IsOpen(s.File) || Terminal.IsStarting(s.File) || Terminal.HasExternalLive(s.File)) + wsPendings.Count;
                var header = new WorkspaceVm
                {
                    Cwd = workspace.Cwd,
                    Name = workspace.Name,
                    ChevronGeometry = expanded ? ChevronExpanded : ChevronCollapsed,
                    Counts = new CountsVm
                    {
                        Run = runCount.ToString(CultureInfo.InvariantCulture),
                        Open = openCount.ToString(CultureInfo.InvariantCulture),
                    },
                    Active = string.Equals(workspace.Cwd, _activeCwd, StringComparison.OrdinalIgnoreCase) && (!expanded || !hasActiveChild),
                    Expanded = expanded,
                };
                rows.Add(header);
                firstWorkspace ??= header;
                rows.AddRange(sessions);
                if (remaining > 0)
                {
                    rows.Add(new SessionsMoreVm { Cwd = workspace.Cwd, Text = $"展开更多历史会话（还有 {remaining} 条）" });
                }
            }

            if (hiddenWorkspaces > 0)
            {
                rows.Add(new ListMoreVm
                {
                    Kind = ListMoreKind.Workspaces,
                    Text = $"显示更多工作区（还有 {hiddenWorkspaces} 个）",
                });
            }
        }

        if (!_showArchived && _activeCwd is null && _activeKey is null && firstWorkspace is not null)
        {
            firstWorkspace.Active = true;
            _activeCwd = firstWorkspace.Cwd;
        }

        ArchivedEmptyHint.Visibility = _showArchived && rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var scroll = ListScroll;
        var offset = scroll?.VerticalOffset ?? 0;
        WorkspaceList.ItemsSource = rows;
        if (offset > 0) scroll!.ScrollToVerticalOffset(offset);

        // Render 自身会改 _activeCwd / _collapsed，这里同步签名，避免下一轮轮询把同一份列表再完整重画一遍。
        _signature = Signature();
        LogSlowLayout(rows.Count);
    }

    private ScrollViewer? ListScroll => WorkspaceList.Template?.FindName("ListScroll", WorkspaceList) as ScrollViewer;

    /// 在 ContextIdle 记录侧栏重画后的布局与绘制耗时，超过 1 秒写入 log.txt，便于发现列表过大导致的卡顿。
    private void LogSlowLayout(int rowCount)
    {
        var clock = Stopwatch.StartNew();
        Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            if (clock.ElapsedMilliseconds >= 1000)
                TerminalWindow.Log($"侧栏布局耗时 {clock.ElapsedMilliseconds} ms（{rowCount} 行）");
        });
    }

    private int SessionRank(SessionItem session)
    {
        if (Terminal.IsWorking(session.File)) return 0;
        if (Terminal.IsOpen(session.File) || Terminal.IsStarting(session.File) || Terminal.HasExternalLive(session.File)) return 1;
        return 2;
    }

    private static bool Matches(SessionItem session, string query) =>
        session.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
        || session.Caption.Contains(query, StringComparison.OrdinalIgnoreCase)
        || session.Detail.Contains(query, StringComparison.OrdinalIgnoreCase)
        || session.Cwd.Contains(query, StringComparison.OrdinalIgnoreCase);

    private SessionVm ToPendingVm(PendingTerminalInfo pending)
    {
        if (!_vms.TryGetValue(pending.Key, out var vm))
        {
            vm = new SessionVm
            {
                Key = pending.Key,
                Cwd = pending.Cwd,
                IsUtility = pending.Kind != TerminalKind.Session,
            };
            _vms[pending.Key] = vm;
        }
        vm.Caption = pending.Kind switch
        {
            TerminalKind.Update => "Pi 更新",
            TerminalKind.Check => "环境自检",
            TerminalKind.Shell => "终端",
            _ => "新会话",
        };
        vm.Status = pending.Starting ? SessionStatus.Starting : pending.Working ? SessionStatus.Working : SessionStatus.Idle;
        vm.TooltipText = $"{vm.Caption}\n{vm.StateTip}\n\n工作目录  {pending.Cwd}";
        vm.UpdatedAt = pending.StartedAt;
        vm.WorkingSince = vm.Status == SessionStatus.Working ? Terminal.WorkingSince(pending.Key) : null;
        vm.Active = string.Equals(pending.Key, _activeKey, StringComparison.OrdinalIgnoreCase);
        return vm;
    }

    /// 会话 id 是 UUIDv7，前 8 位是毫秒时间戳的高位，同一分钟不到建的会话前 8 位完全相同；
    /// 后 8 位是随机段，所以显示后 8 位，撞了再往左多取几位。
    private static Dictionary<string, string> ShortIds(List<WorkspaceItem> workspaces)
    {
        var ids = workspaces
            .SelectMany(w => w.Sessions)
            .Select(s => s.Id)
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var suffixCounts = new Dictionary<string, int>(ids.Count, StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var len = Math.Min(8, id.Length);
            var key = id[^len..];
            suffixCounts[key] = suffixCounts.GetValueOrDefault(key) + 1;
        }

        var map = new Dictionary<string, string>(ids.Count, StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var length = Math.Min(8, id.Length);
            var text = id[^length..];
            if (suffixCounts.GetValueOrDefault(text) > 1)
            {
                while (length < id.Length && length < 13
                       && ids.Any(other => other != id && other.EndsWith(id[^length..], StringComparison.Ordinal)))
                {
                    length += 1;
                }
                text = id[^length..];
                if (ids.Any(other => other != id && other.EndsWith(text, StringComparison.Ordinal)))
                {
                    text = (id.Length > 4 ? id[..4] : "") + "…" + text;
                }
            }
            map[id] = text;
        }
        return map;
    }

    private static string ShortIdFor(SessionItem session, Dictionary<string, string> displayIds)
    {
        if (displayIds.TryGetValue(session.Id, out var shortId)) return shortId;
        return session.Id.Length > 8 ? session.Id[^8..] : session.Id;
    }

    private SessionVm ToVm(SessionItem session, Dictionary<string, string> displayIds)
    {
        if (!_vms.TryGetValue(session.File, out var vm))
        {
            vm = new SessionVm
            {
                Key = session.File,
                File = session.File,
                Cwd = session.Cwd,
            };
            _vms[session.File] = vm;
        }

        var starting = Terminal.IsStarting(session.File);
        var open = Terminal.IsOpen(session.File);
        var external = Terminal.ExternalTermsFor(session.File);
        var orphanWorking = external.Any(e => e.WorkingSince is not null);
        var since = Terminal.WorkingSince(session.File);
        vm.Status = starting ? SessionStatus.Starting
            : since is not null ? SessionStatus.Working
            : (open || external.Count > 0) ? SessionStatus.Idle : SessionStatus.Closed;
        vm.HasOrphanWorking = orphanWorking;
        vm.Caption = session.Caption;
        var shortId = ShortIdFor(session, displayIds);
        var summary = string.IsNullOrWhiteSpace(session.Detail) ? "" : $"\n\n首句  {session.Detail}";
        var externalHint = external.Count == 0
            ? ""
            : "\n\n⚠ 异常终端（后台无窗口孤儿 Pi 仍在工作）："
              + string.Join("，", external.Select(e => $"{e.Tag[..8]} (PID {e.Pid} · {(e.WorkingSince is not null ? "工作中" : "空闲")})"))
              + "\n该终端已脱离 PiDesk 窗口托管；任务结束后会自动清理，或点击右侧停止按钮立即终止。";
        vm.TooltipText = $"{session.Caption}\n会话 ID  {shortId} · {vm.StateTip}{summary}{externalHint}\n\n工作目录  {session.Cwd}\n会话文件  {session.File}";
        vm.UpdatedAt = session.UpdatedAt;
        vm.WorkingSince = since;
        vm.Archived = Sessions.IsArchived(session.File);
        vm.Active = string.Equals(session.File, _activeFile, StringComparison.OrdinalIgnoreCase);
        return vm;
    }

    private void UpdateTimes()
    {
        var now = DateTime.Now;
        var anyWorking = false;
        foreach (var vm in _vms.Values)
        {
            if (vm.WorkingSince is { } started)
            {
                anyWorking = true;
                vm.TimeText = FormatWorkingDuration(now - started);
            }
            else
            {
                vm.TimeText = FormatRelativeAge(now - vm.UpdatedAt);
            }
        }
        var targetInterval = anyWorking ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(15);
        if (_clock.Interval != targetInterval) _clock.Interval = targetInterval;
    }

    private static string FormatRelativeAge(TimeSpan span)
    {
        var seconds = Math.Max(0, (int)span.TotalSeconds);
        if (seconds < 60) return "刚刚";
        var minutes = seconds / 60;
        if (minutes < 60) return $"{minutes}分钟前";
        var hours = minutes / 60;
        if (hours < 24) return $"{hours}小时前";
        var days = hours / 24;
        if (days < 30) return $"{days}天前";
        if (days < 365) return $"{days / 30}个月前";
        return $"{days / 365}年前";
    }

    private static string FormatWorkingDuration(TimeSpan span)
    {
        var seconds = Math.Max(0, (int)span.TotalSeconds);
        if (seconds < 60) return $"{seconds}秒";
        var minutes = seconds / 60;
        if (minutes < 60) return $"{minutes}分{seconds % 60}秒";
        var hours = minutes / 60;
        if (hours < 24) return $"{hours}时{minutes % 60}分";
        return $"{hours / 24}天{hours % 24}时";
    }

    private void SetHeader(string title, string cwd)
    {
        TitleText.Text = title;
        _headerCwd = cwd;
        var hasWorkspace = cwd.Length > 0;
        WorkspaceText.Text = hasWorkspace ? Sessions.FolderName(cwd) : "";
        WorkspaceText.Visibility = WorkspaceSeparator.Visibility = hasWorkspace ? Visibility.Visible : Visibility.Collapsed;
        Breadcrumb.Cursor = hasWorkspace ? Cursors.Hand : Cursors.Arrow;
        Breadcrumb.ToolTip = hasWorkspace ? $"{cwd}\n点击复制路径" : null;
        if (!hasWorkspace) CopyPathHint.Visibility = Visibility.Collapsed;
        UpdateTerminalActions();
    }

    private async void OnBreadcrumbClick(object sender, MouseButtonEventArgs e)
    {
        if (string.IsNullOrEmpty(_headerCwd)) return;
        try
        {
            Clipboard.SetText(_headerCwd);
            var version = ++_copyHintVersion;
            CopyPathHint.Visibility = Visibility.Visible;
            await Task.Delay(1500);
            if (_copyHintVersion == version) CopyPathHint.Visibility = Visibility.Collapsed;
        }
        catch
        {
            // 剪贴板被占用时忽略提示
        }
    }

    private void UpdateTerminalActions()
    {
        var key = _activeKey;
        var hasTerminal = Terminal.IsOpen(key) || Terminal.IsStarting(key);
        CloseTerminalButton.IsEnabled = hasTerminal;
        RestartTerminalButton.IsEnabled = key is not null && hasTerminal
            && RestartAllMenuItem.IsEnabled && Terminal.CanRestart(key);
    }

    private void ShowHint(string message)
    {
        EmptyHint.Text = message;
        EmptyHintOverlay.Visibility = Visibility.Visible;
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e)
    {
        UpdatePlaceholder();
        _archivedLimit = 50;
        _workspaceLimit = DefaultWorkspaceCount;
        RenderCurrent();
    }

    private void UpdatePlaceholder()
    {
        var empty = Filter.Text.Length == 0;
        if (SearchPlaceholder is not null)
        {
            SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        }
        if (ClearFilterButton is not null)
        {
            ClearFilterButton.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void OnClearFilterClick(object sender, RoutedEventArgs e)
    {
        Filter.Text = "";
        Filter.Focus();
    }

    private void OnDropdownButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private async void OnRebuildClick(object sender, RoutedEventArgs e)
    {
        RebuildMenuItem.IsEnabled = false;
        RebuildMenuItem.Header = "正在编译…";
        try
        {
            using var process = DesktopRebuild.Start();
            await process.WaitForExitAsync();
            if (IsVisible && process.ExitCode != 0)
            {
                var message = DesktopRebuild.ReadFailure() ?? $"脚本退出码为 {process.ExitCode}。";
                MessageBox.Show(this, message, "编译并重开失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception)
        {
            if (IsVisible)
                MessageBox.Show(this, error.Message, "无法启动编译脚本", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            RebuildMenuItem.Header = "编译并重开";
            RebuildMenuItem.IsEnabled = true;
        }
    }

    private void OnUpdatePi(object sender, RoutedEventArgs e)
    {
        UpdateNotice.Visibility = Visibility.Collapsed;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (SideColumn.Width.Value < 1) SetSidebarOpen(true);
        var key = Terminal.OpenUpdate(home);
        if (key.Length == 0) return;
        SelectTemporaryTerminal(key, home, "Pi 更新");
        ListScroll?.ScrollToTop();
    }

    private void OnImportConfig(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 Pi 配置复刻包",
            Filter = "Pi 配置包 (*.zip)|*.zip|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        var defaultDir = MigrationManager.DefaultConfigExportDir();
        if (Directory.Exists(defaultDir)) dialog.InitialDirectory = defaultDir;
        if (dialog.ShowDialog(this) != true) return;

        ImportConfigMenuItem.IsEnabled = false;
        ImportConfigMenuItem.Header = "正在导入配置…";

        try
        {
            var result = MigrationManager.ImportConfig(dialog.FileName);
            var backupText = result.BackupDir is not null ? $"\n覆盖前已备份旧文件到：\n{result.BackupDir}" : "";
            var authHint = result.CpaAuthStatus switch
            {
                CpaAuthSeedStatus.Seeded => $"\n\n已自动从本地 CLIProxyAPI 配置（{result.CpaAuthSource}）写入 auth.json，打开 Pi 即可直接使用模型。",
                CpaAuthSeedStatus.NotFound => "\n\n注意：配置包不含凭据文件 auth.json，且未在本机检测到 CLIProxyAPI 配置。首次打开 Pi 后请运行 /login custom 填入本地 CPA API Key（或复制旧机 auth.json），否则会提示 No models available。",
                _ => "",
            };
            var answer = MessageBox.Show(
                this,
                $"已导入 {result.ImportedCount} 个配置文件到 {Shell.AgentDir}（跳过 {result.SkippedPrivateCount} 个私有条目）。{backupText}{authHint}\n\n是否立即运行「一键更新」安装 Pi 与全部工具？",
                "导入配置成功",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information);
            if (answer == MessageBoxResult.Yes)
                OnUpdatePi(sender, e);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            MessageBox.Show(this, error.Message, "导入配置失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            ImportConfigMenuItem.Header = "导入配置…";
            ImportConfigMenuItem.IsEnabled = true;
        }
    }

    private async void OnExportConfig(object sender, RoutedEventArgs e)
    {
        var initialDir = MigrationManager.DefaultConfigExportDir();
        var dialog = new OpenFolderDialog
        {
            Title = "选择配置导出目录",
        };
        if (Directory.Exists(initialDir)) dialog.InitialDirectory = initialDir;
        if (dialog.ShowDialog(this) != true) return;

        ExportConfigMenuItem.IsEnabled = false;
        ExportConfigMenuItem.Header = "正在导出配置…";
        try
        {
            var result = await MigrationManager.ExportConfigAsync(dialog.FolderName);
            PromptOpenExportFolder(
                "导出配置成功",
                $"配置复刻包已生成（{result.FileCount} 个文件）：\n{result.ZipPath}\n\n是否打开所在文件夹？",
                result.ZipPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            MessageBox.Show(this, error.Message, "导出配置失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            ExportConfigMenuItem.Header = "导出配置…";
            ExportConfigMenuItem.IsEnabled = true;
        }
    }

    private void OnExportExe(object sender, RoutedEventArgs e)
    {
        var initialDir = MigrationManager.DefaultExeExportDir();
        var dialog = new OpenFolderDialog
        {
            Title = "选择 PiDesk EXE 导出目录",
        };
        if (Directory.Exists(initialDir)) dialog.InitialDirectory = initialDir;
        if (dialog.ShowDialog(this) != true) return;

        ExportExeMenuItem.IsEnabled = false;
        ExportExeMenuItem.Header = "正在导出 EXE…";
        try
        {
            var result = MigrationManager.ExportExe(dialog.FolderName);
            PromptOpenExportFolder(
                "导出 EXE 成功",
                $"PiDesk 迁移包已生成（{result.FileCount} 个文件）：\n{result.ZipPath}\n\n是否打开所在文件夹？",
                result.ZipPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            MessageBox.Show(this, error.Message, "导出 EXE 失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            ExportExeMenuItem.Header = "导出 EXE…";
            ExportExeMenuItem.IsEnabled = true;
        }
    }

    private void PromptOpenExportFolder(string title, string message, string filePath)
    {
        if (MessageBox.Show(this, message, title, MessageBoxButton.YesNo, MessageBoxImage.Information) != MessageBoxResult.Yes)
            return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
        }
        catch (Win32Exception)
        {
        }
    }

    private void OnNewShell(object sender, RoutedEventArgs e)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        OpenShell(home);
    }

    private void OpenShell(string cwd)
    {
        var key = Terminal.OpenShell(cwd);
        if (key.Length == 0) return;
        SelectTemporaryTerminal(key, cwd, "终端");
        ListScroll?.ScrollToTop();
    }

    private void SelectTemporaryTerminal(string key, string cwd, string title)
    {
        EmptyHintOverlay.Visibility = Visibility.Collapsed;
        _activeKey = key;
        _activeFile = null;
        _activeCwd = key.StartsWith("new:", StringComparison.Ordinal) ? cwd : null;
        SetHeader(title, cwd);
        Reload(force: true);
    }

    /// 丢掉缓存并按磁盘现状重画侧栏，不动终端。
    private void Refresh()
    {
        _vms.Clear();
        Sessions.ClearCache();
        _signature = "";
        Reload(force: true);
    }

    private void OnToggleArchivedView(object sender, RoutedEventArgs e)
    {
        _showArchived = ShowArchivedToggle.IsChecked == true;
        _archivedLimit = 50;
        RenderCurrent();
        ListScroll?.ScrollToTop();
    }

    private void OnListLoadMore(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ListMoreVm more }) return;
        e.Handled = true;
        if (more.Kind == ListMoreKind.Archived) _archivedLimit += 100;
        else _workspaceLimit += WorkspacePageSize;
        RenderCurrent();
    }

    private void OnPruneClick(object sender, RoutedEventArgs e)
    {
        var openFiles = Terminal.OpenSessionFiles();
        var dialog = new BatchSessionDialog(_loaded, openFiles) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.SelectedTargets.Count == 0) return;

        if (dialog.IsPermanentDelete)
        {
            var (deleted, failed) = Sessions.DeleteManyPermanently(dialog.SelectedTargets);
            foreach (var target in dialog.SelectedTargets)
            {
                _vms.Remove(target.File);
                if (string.Equals(_activeFile, target.File, StringComparison.OrdinalIgnoreCase))
                {
                    _activeKey = null;
                    _activeFile = null;
                    SetHeader("未打开会话", "");
                }
            }
            Reload(force: true);
            var msg = failed > 0
                ? $"已永久删除 {deleted} 个旧会话，{failed} 个删除失败。"
                : $"已永久删除 {deleted} 个 {dialog.SelectedDays} 天前的会话文件。";
            if (_activeKey is null) ShowHint(msg);
        }
        else
        {
            var archived = Sessions.ArchiveMany(dialog.SelectedTargets);
            RenderCurrent();
            if (_activeKey is null)
                ShowHint($"已归档 {archived} 个 {dialog.SelectedDays} 天前的会话（可在「已归档」中查看）。");
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.B)
        {
            if (Keyboard.FocusedElement is DependencyObject focused && InsideTerminal(focused)) return;
            e.Handled = true;
            SetSidebarOpen(SideColumn.Width.Value < 1);
        }
    }

    private void OnToggleSidebar(object sender, RoutedEventArgs e)
    {
        SetSidebarOpen(SideColumn.Width.Value < 1);
    }

    private void SetSidebarOpen(bool open)
    {
        if (open)
        {
            SideColumn.MinWidth = 150;
            SideColumn.Width = new GridLength(_savedSidebarWidth >= 150 ? _savedSidebarWidth : 345);
            Splitter.Visibility = Visibility.Visible;
            ToggleSidebar.ToolTip = "隐藏侧栏（Ctrl+B）";
        }
        else
        {
            if (SideColumn.Width.Value >= 150) _savedSidebarWidth = SideColumn.Width.Value;
            SideColumn.MinWidth = 0;
            SideColumn.Width = new GridLength(0);
            Splitter.Visibility = Visibility.Collapsed;
            ToggleSidebar.ToolTip = "显示侧栏（Ctrl+B）";
        }
    }

    /// 网页版「重启服务」的等价物：把开着的终端逐个关掉再按原会话重开。
    /// 必须串行，一次拉起一堆 pi 会把机器拖死。
    private async void OnRestartAllTerminals(object sender, RoutedEventArgs e)
    {
        var targets = Terminal.CaptureRestartTargets();
        if (targets.Count == 0)
        {
            ShowHint("现在没有开着的终端。");
            return;
        }

        var busy = targets.Count(target => Terminal.IsWorking(target.Key));
        if (busy > 0)
        {
            var answer = MessageBox.Show(
                this,
                $"有 {busy} 个终端正在干活，重启会打断它们。已经落盘的消息不会丢，正在生成的那条会丢。\n\n继续？",
                "重启终端",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Warning);
            if (answer != MessageBoxResult.OK) return;
        }

        RestartAllMenuItem.IsEnabled = false;
        UpdateTerminalActions();
        try
        {
            RestartAllMenuItem.Header = "正在关闭全部终端…";
            foreach (var target in targets)
                Terminal.CloseKey(target.Key);

            var closeWait = Stopwatch.StartNew();
            while (IsVisible && !Terminal.FlushClosing() && closeWait.Elapsed < TimeSpan.FromSeconds(6))
                await Task.Delay(100);
            if (IsVisible)
                await Task.Delay(300);

            for (var index = 0; index < targets.Count && IsVisible; index++)
            {
                RestartAllMenuItem.Header = $"正在重启终端 {index + 1}/{targets.Count}…";
                var target = targets[index];
                var nextKey = target.Kind == TerminalKind.Shell
                    ? Terminal.OpenShell(target.Cwd, activate: target.WasActive)
                    : Terminal.OpenSession(target.SessionFile, target.Cwd, activate: target.WasActive);
                if (target.WasActive && nextKey.Length > 0)
                {
                    _activeKey = nextKey;
                    _activeFile = IsTempKey(nextKey) ? null : nextKey;
                    EmptyHintOverlay.Visibility = Visibility.Collapsed;
                }

                var startWait = Stopwatch.StartNew();
                while (IsVisible && nextKey.Length > 0 && Terminal.IsStarting(nextKey) && startWait.Elapsed < TimeSpan.FromSeconds(4))
                    await Task.Delay(100);
                if (index + 1 < targets.Count)
                    await Task.Delay(200);
            }
        }
        finally
        {
            RestartAllMenuItem.Header = "重启全部终端";
            RestartAllMenuItem.IsEnabled = true;
            if (IsVisible) UpdateTerminalActions();
        }
        if (!IsVisible) return;
        if (_activeKey is { Length: > 0 } active && Terminal.ActivateKey(active))
            Terminal.FocusActive();
        Refresh();
    }

    private void OnRestartTerminal(object sender, RoutedEventArgs e)
    {
        if (_activeKey is not { } key || !RestartTerminalButton.IsEnabled) return;
        if (Terminal.RestartKey(key) is { Length: > 0 } nextKey)
        {
            _activeKey = nextKey;
            _activeFile = IsTempKey(nextKey) ? null : nextKey;
            EmptyHintOverlay.Visibility = Visibility.Collapsed;
        }
        Reload(force: true);
    }

    private static bool IsTempKey(string key) =>
        key.StartsWith("new:", StringComparison.Ordinal)
        || key.StartsWith("shell:", StringComparison.Ordinal)
        || key.StartsWith("update:", StringComparison.Ordinal)
        || key.StartsWith("check:", StringComparison.Ordinal);

    private void OnCloseTerminal(object sender, RoutedEventArgs e)
    {
        if (_activeKey is null) return;
        Terminal.CloseKey(_activeKey);
        _activeKey = null;
        _activeFile = null;
        SetHeader("未打开会话", "");
        ShowHint("终端已关闭，会话记录保留，点它还能继续。");
        Reload(force: true);
    }

    private void OnAddWorkspace(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择文件夹，新建工作区并开会话" };
        if (!string.IsNullOrEmpty(_activeCwd) && Directory.Exists(_activeCwd))
        {
            dialog.InitialDirectory = _activeCwd;
        }
        if (dialog.ShowDialog(this) != true) return;
        OpenTerminal(null, dialog.FolderName, "新会话");
    }

    private void OnWorkspaceMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (InsideButton(e.OriginalSource)) return;
        _dragStart = e.GetPosition(this);
    }

    private void OnWorkspaceMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragStart is null || _isDragging) return;
        if (InsideButton(e.OriginalSource)) return;
        if (sender is not FrameworkElement { DataContext: WorkspaceVm workspace }) return;

        var delta = e.GetPosition(this) - _dragStart.Value;
        if (Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance * 1.5) return;

        _dragStart = null;
        _isDragging = true;
        try
        {
            DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(DataFormats.UnicodeText, workspace.Cwd), DragDropEffects.Move);
        }
        finally
        {
            _isDragging = false;
            Reload(force: true);
        }
    }

    private void OnWorkspaceDragOver(object sender, DragEventArgs e)
    {
        if (sender is not Border border || border.DataContext is not WorkspaceVm target) return;
        if (!e.Data.GetDataPresent(DataFormats.UnicodeText)) return;
        var fromCwd = e.Data.GetData(DataFormats.UnicodeText) as string;
        if (string.IsNullOrEmpty(fromCwd) || string.Equals(fromCwd, target.Cwd, StringComparison.OrdinalIgnoreCase))
        {
            border.BorderThickness = new Thickness(0);
            return;
        }
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
        var pos = e.GetPosition(border);
        var after = pos.Y > border.ActualHeight / 2;
        border.BorderBrush = (Brush)FindResource("Accent");
        border.BorderThickness = after ? new Thickness(0, 0, 0, 2) : new Thickness(0, 2, 0, 0);
    }

    private void OnWorkspaceDragLeave(object sender, DragEventArgs e)
    {
        if (sender is Border border) border.BorderThickness = new Thickness(0);
    }

    private void OnWorkspaceDrop(object sender, DragEventArgs e)
    {
        if (sender is not Border border || border.DataContext is not WorkspaceVm target) return;
        var pos = e.GetPosition(border);
        var after = pos.Y > border.ActualHeight / 2;
        border.BorderThickness = new Thickness(0);
        if (!e.Data.GetDataPresent(DataFormats.UnicodeText)) return;
        var fromCwd = e.Data.GetData(DataFormats.UnicodeText) as string;
        if (string.IsNullOrEmpty(fromCwd)) return;
        e.Handled = true;
        MoveWorkspace(fromCwd, target.Cwd, after);
    }

    private void MoveWorkspace(string fromCwd, string toCwd, bool after)
    {
        if (string.Equals(fromCwd, toCwd, StringComparison.OrdinalIgnoreCase)) return;
        var order = OrderedWorkspaces().Select(w => w.Cwd).ToList();
        var from = order.FindIndex(c => string.Equals(c, fromCwd, StringComparison.OrdinalIgnoreCase));
        if (from < 0) return;
        order.RemoveAt(from);
        var to = order.FindIndex(c => string.Equals(c, toCwd, StringComparison.OrdinalIgnoreCase));
        if (to < 0) to = order.Count - 1;
        if (after) to += 1;
        to = Math.Clamp(to, 0, order.Count);
        order.Insert(to, fromCwd);
        _workOrder = order;
        SaveWindow();
    }

    private void OnWorkspaceClick(object sender, MouseButtonEventArgs e)
    {
        _dragStart = null;
        if (InsideButton(e.OriginalSource)) return;
        if (sender is not FrameworkElement { DataContext: WorkspaceVm workspace }) return;
        _activeCwd = workspace.Cwd;
        if (!_collapsed.Remove(workspace.Cwd)) _collapsed.Add(workspace.Cwd);
        RenderCurrent();
    }

    private void OnWorkspaceShell(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: WorkspaceVm workspace }) return;
        e.Handled = true;
        OpenShell(workspace.Cwd);
    }

    private void OnWorkspaceNew(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: WorkspaceVm workspace }) return;
        e.Handled = true;
        OpenTerminal(null, workspace.Cwd, "新会话");
    }

    private void OnWorkspaceLoadMore(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SessionsMoreVm more }) return;
        e.Handled = true;
        var current = _workspaceLimits.GetValueOrDefault(more.Cwd, DefaultSessionsPerWorkspace);
        _workspaceLimits[more.Cwd] = current + 40;
        RenderCurrent();
    }

    private void OnSessionClick(object sender, MouseButtonEventArgs e)
    {
        if (InsideButton(e.OriginalSource)) return;
        if (sender is not FrameworkElement { DataContext: SessionVm session }) return;
        if (session.IsPending)
        {
            if (Terminal.ActivateKey(session.Key)) SelectTemporaryTerminal(session.Key, session.Cwd, session.Caption);
            return;
        }
        OpenTerminal(session.File, session.Cwd, session.Caption);
    }

    private void OnSessionStopClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SessionVm session }) return;
        e.Handled = true;
        CloseSession(session);
    }

    private void CloseSession(SessionVm session)
    {
        var tracked = Terminal.IsOpen(session.Key) || Terminal.IsStarting(session.Key);
        if (!tracked && session.File is { } extFile)
        {
            var externals = Terminal.ExternalTermsFor(extFile);
            if (externals.Count > 0)
            {
                var detail = string.Join("\n", externals.Select(e => $"• tag {e.Tag[..8]}（PID {e.Pid}，{(e.WorkingSince is not null ? "工作中" : "空闲")}）"));
                var warnText = externals.Any(e => e.WorkingSince is not null)
                    ? $"该会话存在正在工作的后台未托管 Pi 进程：\n{detail}\n\n强行终止会打断正在执行的任务，确定要终止吗？"
                    : $"该会话存在后台未托管 Pi 进程（无嵌入窗口）：\n{detail}\n\n确定要终止这些后台进程吗？";
                if (MessageBox.Show(this, warnText, "终止后台未托管 Pi", MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK)
                {
                    Terminal.TerminateExternalFor(extFile);
                    Reload(force: true);
                }
                return;
            }
        }
        Terminal.CloseKey(session.Key);
        if (string.Equals(_activeKey, session.Key, StringComparison.OrdinalIgnoreCase)
            || (session.File is not null && string.Equals(_activeFile, session.File, StringComparison.OrdinalIgnoreCase)))
        {
            _activeKey = null;
            _activeFile = null;
            SetHeader("未打开会话", "");
            ShowHint(session.IsPending ? "终端已关闭。" : "终端已关闭，点左侧会话可继续。");
        }
        Reload(force: true);
    }

    private void OnSessionContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { PlacementTarget: FrameworkElement { DataContext: SessionVm session } } menu) return;
        foreach (var item in menu.Items)
        {
            if (item is MenuItem { Tag: "ToggleArchive" } mi)
            {
                mi.Header = session.Archived ? "取消归档" : "归档会话";
                break;
            }
        }
    }

    private void OnSessionArchiveClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SessionVm session }) return;
        e.Handled = true;
        ToggleArchiveSession(session);
    }

    private void ToggleArchiveSession(SessionVm session)
    {
        if (session.File is not { } file)
        {
            CloseSession(session);
            return;
        }
        var nextArchived = !Sessions.IsArchived(file);
        Sessions.SetArchived(file, nextArchived, session.UpdatedAt);
        Reload(force: true);
    }

    private void DeleteSessionPermanently(SessionVm session)
    {
        if (session.File is not { } file)
        {
            CloseSession(session);
            return;
        }
        if (Terminal.IsOpen(file) || Terminal.IsStarting(file) || Terminal.HasExternalLive(file))
        {
            MessageBox.Show(this, "该会话仍有正在运行的 Pi 终端或后台进程，请先关闭后再永久删除。", "无法删除", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var answer = MessageBox.Show(
            this,
            $"确定要永久删除会话「{session.Caption}」吗？\n\n磁盘文件将被直接删除，此操作无法撤销：\n{file}",
            "永久删除会话",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.OK) return;

        try
        {
            Sessions.DeletePermanently(file);
            _vms.Remove(file);
            if (string.Equals(_activeFile, file, StringComparison.OrdinalIgnoreCase))
            {
                _activeKey = null;
                _activeFile = null;
                SetHeader("未打开会话", "");
                ShowHint("会话已永久删除。");
            }
            Reload(force: true);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, $"删除失败：{error.Message}", "Pi 面板", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static SessionVm? MenuSession(object sender) =>
        (sender as MenuItem)?.Parent is ContextMenu { PlacementTarget: FrameworkElement { DataContext: SessionVm session } }
            ? session
            : null;

    private void OnSessionMenuRestart(object sender, RoutedEventArgs e)
    {
        if (MenuSession(sender) is not { } session) return;
        var nextKey = Terminal.RestartKey(session.Key);
        if (nextKey is not { Length: > 0 })
        {
            // 没开着就没有可重启的，当成「打开」处理
            if (session.IsPending)
            {
                Terminal.ActivateKey(session.Key);
                EmptyHintOverlay.Visibility = Visibility.Collapsed;
                return;
            }
            OpenTerminal(session.File, session.Cwd, session.Caption);
            return;
        }

        _activeKey = nextKey;
        _activeFile = IsTempKey(nextKey) ? null : nextKey;
        _activeCwd = session.Cwd;
        EmptyHintOverlay.Visibility = Visibility.Collapsed;
        SetHeader(session.Caption, session.Cwd);
        Reload(force: true);
    }

    private void OnSessionMenuClose(object sender, RoutedEventArgs e)
    {
        if (MenuSession(sender) is not { } session) return;
        CloseSession(session);
    }

    private void OnSessionMenuArchive(object sender, RoutedEventArgs e)
    {
        if (MenuSession(sender) is not { } session) return;
        ToggleArchiveSession(session);
    }

    private void OnSessionMenuDelete(object sender, RoutedEventArgs e)
    {
        if (MenuSession(sender) is not { } session) return;
        DeleteSessionPermanently(session);
    }

    private void OnSessionMenuCopyPath(object sender, RoutedEventArgs e)
    {
        if (MenuSession(sender) is not { } session) return;
        if (session.File is not { } text) return;
        try
        {
            Clipboard.SetText(text);
            ShowHint("已复制：" + text);
        }
        catch (Exception error)
        {
            ShowHint("复制失败：" + error.Message);
        }
    }

    private void OpenTerminal(string? sessionFile, string cwd, string title)
    {
        if (sessionFile is not null && !Terminal.IsOpen(sessionFile) && !Terminal.IsStarting(sessionFile))
        {
            var externals = Terminal.ExternalTermsFor(sessionFile);
            if (externals.Count > 0)
            {
                var busy = externals.Where(e => e.WorkingSince is not null).ToList();
                if (busy.Count > 0)
                {
                    var desc = string.Join("\n", busy.Select(e => $"• tag {e.Tag[..8]}（PID {e.Pid}，工作中）"));
                    var answer = MessageBox.Show(
                        this,
                        $"该会话存在正在后台工作的未托管 Pi 进程（无嵌入窗口）：\n{desc}\n\n是否先终止后台进程并在当前窗口重新打开？\n（选「否」则保持后台继续运行）",
                        "后台会话正在工作",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);
                    if (answer != MessageBoxResult.Yes) return;
                }
                // 空闲的后台无窗口孤儿进程直接清理接管，不再弹出阻断警告。
                Terminal.TerminateExternalFor(sessionFile);
            }
        }
        var key = Terminal.OpenSession(sessionFile, cwd);
        if (key.Length == 0) return;
        EmptyHintOverlay.Visibility = Visibility.Collapsed;
        _activeCwd = cwd;
        _activeKey = key;
        _activeFile = sessionFile;
        _collapsed.Remove(cwd);
        SetHeader(title, cwd);
        Reload(force: true);
    }

    private static bool InsideButton(object? source)
    {
        var element = source as DependencyObject;
        while (element is not null)
        {
            if (element is Button) return true;
            element = GetParentSafe(element);
        }
        return false;
    }

    private static bool InsideTerminal(DependencyObject? source)
    {
        var element = source;
        while (element is not null)
        {
            if (element is TerminalHost) return true;
            element = GetParentSafe(element);
        }
        return false;
    }

    private static DependencyObject? GetParentSafe(DependencyObject element) =>
        element is Visual or Visual3D ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);

    private void OnExitAndCloseAll(object sender, RoutedEventArgs e)
    {
        var live = Terminal.OpenKeys()
            .Where(key => Terminal.IsOpen(key) || Terminal.IsStarting(key))
            .ToList();
        if (live.Count > 0)
        {
            var busy = live.Count(key => Terminal.IsWorking(key));
            var prompt = busy > 0
                ? $"当前有 {live.Count} 个打开的终端（其中 {busy} 个正在工作中）。退出并关闭全部终端会直接结束它们，未落盘的生成内容会丢失。\n\n继续？"
                : $"当前有 {live.Count} 个打开的终端，确定要全部关闭并退出 Pi 面板吗？";
            if (MessageBox.Show(this, prompt, "退出并关闭全部终端", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
                return;
        }
        Terminal.CloseAllOnExit = true;
        Close();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (!Terminal.CloseAllOnExit)
        {
            Terminal.SyncWindows();
            var fallback = Terminal.DetachAll(_activeKey);
            if (DesktopRebuild.IsRequested && fallback.Length > 0)
            {
                try
                {
                    DesktopRebuild.SaveSessions(new RebuildSessions(fallback, _activeFile));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    e.Cancel = true;
                    TerminalWindow.Log($"写重开会话列表失败：{error.Message}");
                    MessageBox.Show(this, error.Message, "无法保存重开会话列表", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
        }
        SaveWindow();
    }

    protected override void OnClosed(EventArgs e)
    {
        _hostCommands?.Dispose();
        DisposeSessionsWatcher();
        _watchDebounce.Stop();
        _refresh.Stop();
        _clock.Stop();
        if (Terminal.CloseAllOnExit) Terminal.Shutdown(clearDetached: true);
        else Terminal.DetachAll(_activeKey);
        base.OnClosed(e);
    }

    private HostCommandResult HandleHostCommand(HostCommandRequest req)
    {
        var action = (req.Action ?? "").Trim().ToLowerInvariant();
        if (action == "list_state")
        {
            Terminal.SyncWindows();
            return new HostCommandResult
            {
                Ok = true,
                Action = "list_state",
                ActiveKey = _activeKey,
                OpenCount = Terminal.OpenKeys().Count(),
            };
        }

        if (action == "open_session")
        {
            SessionItem? matchedSession = null;
            string? resolvedFile = null;

            if (!string.IsNullOrWhiteSpace(req.SessionFile))
            {
                var fullPath = Path.GetFullPath(req.SessionFile.Trim());
                if (!File.Exists(fullPath))
                {
                    return new HostCommandResult { Ok = false, Action = "open_session", Error = $"session_file_not_found: {fullPath}" };
                }
                resolvedFile = fullPath;
                matchedSession = Sessions.Load()
                    .SelectMany(w => w.Sessions)
                    .FirstOrDefault(s => string.Equals(s.File, fullPath, StringComparison.OrdinalIgnoreCase));
            }
            else if (!string.IsNullOrWhiteSpace(req.SessionId))
            {
                var targetId = req.SessionId.Trim();
                var allSessions = Sessions.Load().SelectMany(w => w.Sessions).ToList();
                matchedSession = allSessions.FirstOrDefault(s => string.Equals(s.Id, targetId, StringComparison.OrdinalIgnoreCase));
                if (matchedSession is null && targetId.Length >= 8)
                {
                    var suffixMatches = allSessions
                        .Where(s => s.Id.EndsWith(targetId, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (suffixMatches.Count == 1) matchedSession = suffixMatches[0];
                    else if (suffixMatches.Count > 1)
                    {
                        return new HostCommandResult { Ok = false, Action = "open_session", Error = $"ambiguous_session_id: {targetId}" };
                    }
                }
                if (matchedSession is null)
                {
                    return new HostCommandResult { Ok = false, Action = "open_session", Error = $"session_not_found: {targetId}" };
                }
                resolvedFile = matchedSession.File;
            }

            var rawCwd = !string.IsNullOrWhiteSpace(req.Cwd) ? req.Cwd!.Trim() : matchedSession?.Cwd;
            if (string.IsNullOrWhiteSpace(rawCwd) || !Directory.Exists(rawCwd))
            {
                return new HostCommandResult { Ok = false, Action = "open_session", Error = $"cwd_not_found: {rawCwd ?? ""}" };
            }

            var cwd = Path.GetFullPath(rawCwd);
            var activate = req.Activate ?? false;
            var alreadyOpen = resolvedFile is not null && (Terminal.IsOpen(resolvedFile) || Terminal.IsStarting(resolvedFile));
            var key = Terminal.OpenSession(resolvedFile, cwd, activate);
            if (key.Length == 0)
            {
                return new HostCommandResult { Ok = false, Action = "open_session", Error = "open_failed" };
            }

            _collapsed.Remove(cwd);
            if (activate)
            {
                EmptyHintOverlay.Visibility = Visibility.Collapsed;
                _activeCwd = cwd;
                _activeKey = key;
                _activeFile = resolvedFile;
                SetHeader(matchedSession?.Caption ?? "新会话", cwd);
            }
            Reload(force: true);

            return new HostCommandResult
            {
                Ok = true,
                Action = "open_session",
                Key = key,
                Tag = Terminal.GetTag(key),
                Cwd = cwd,
                SessionFile = resolvedFile,
                SessionId = matchedSession?.Id,
                Activated = activate,
                AlreadyOpen = alreadyOpen,
                ActiveKey = _activeKey,
                OpenCount = Terminal.OpenKeys().Count(),
            };
        }

        if (action is "focus_session" or "close_session")
        {
            string? resolvedFile = null;
            if (!string.IsNullOrWhiteSpace(req.SessionFile))
            {
                resolvedFile = Path.GetFullPath(req.SessionFile.Trim());
            }
            else if (!string.IsNullOrWhiteSpace(req.SessionId))
            {
                var targetId = req.SessionId.Trim();
                var allSessions = Sessions.Load().SelectMany(w => w.Sessions).ToList();
                var matched = allSessions.FirstOrDefault(s => string.Equals(s.Id, targetId, StringComparison.OrdinalIgnoreCase))
                    ?? (targetId.Length >= 8
                        ? allSessions.FirstOrDefault(s => s.Id.EndsWith(targetId, StringComparison.OrdinalIgnoreCase))
                        : null);
                resolvedFile = matched?.File;
            }

            var foundKey = Terminal.FindKeyByTarget(req.Tag, req.Key, resolvedFile);
            if (foundKey is null)
            {
                return new HostCommandResult { Ok = false, Action = action, Error = "session_not_open" };
            }

            Terminal.TryGetWindowInfo(foundKey, out var tag, out var cwd, out var sessionFile, out _, out _, out _);

            if (action == "focus_session")
            {
                if (!Terminal.ActivateKey(foundKey))
                {
                    return new HostCommandResult { Ok = false, Action = "focus_session", Error = "activate_failed" };
                }
                EmptyHintOverlay.Visibility = Visibility.Collapsed;
                _activeKey = foundKey;
                _activeFile = sessionFile;
                _activeCwd = cwd;
                var title = sessionFile is null
                    ? "新会话"
                    : (_loaded.SelectMany(w => w.Sessions).FirstOrDefault(s => string.Equals(s.File, sessionFile, StringComparison.OrdinalIgnoreCase))?.Caption
                        ?? Path.GetFileNameWithoutExtension(sessionFile));
                SetHeader(title, cwd);
                Reload(force: true);

                return new HostCommandResult
                {
                    Ok = true,
                    Action = "focus_session",
                    Key = foundKey,
                    Tag = tag,
                    Cwd = cwd,
                    SessionFile = sessionFile,
                    Activated = true,
                    ActiveKey = _activeKey,
                };
            }

            Terminal.CloseKey(foundKey);
            if (string.Equals(_activeKey, foundKey, StringComparison.OrdinalIgnoreCase)
                || (sessionFile is not null && string.Equals(_activeFile, sessionFile, StringComparison.OrdinalIgnoreCase)))
            {
                _activeKey = null;
                _activeFile = null;
                SetHeader("未打开会话", "");
                ShowHint(sessionFile is null ? "终端已关闭。" : "终端已关闭，点左侧会话可继续。");
            }
            Reload(force: true);

            return new HostCommandResult
            {
                Ok = true,
                Action = "close_session",
                Key = foundKey,
                Tag = tag,
                Cwd = cwd,
                SessionFile = sessionFile,
                ActiveKey = _activeKey,
                OpenCount = Terminal.OpenKeys().Count(),
            };
        }

        return new HostCommandResult
        {
            Ok = false,
            Action = req.Action,
            Error = $"unsupported_action: {req.Action ?? ""}",
        };
    }
}
