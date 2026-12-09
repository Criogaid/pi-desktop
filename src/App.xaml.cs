using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace PiDesk;

public partial class App : Application
{
    private Mutex? _hostMutex;

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int cmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    private static string ResolveHostMutexName()
    {
        try
        {
            var sid = WindowsIdentity.GetCurrent().User?.Value;
            if (!string.IsNullOrWhiteSpace(sid))
                return $@"Global\PiDesk.HostInstance.{sid}";
        }
        catch
        {
        }
        return @"Local\PiDesk.HostInstance";
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        bool createdNew;
        var mutexName = ResolveHostMutexName();
        try
        {
            _hostMutex = new Mutex(initiallyOwned: true, mutexName, out createdNew);
        }
        catch (AbandonedMutexException)
        {
            createdNew = true;
        }
        catch (UnauthorizedAccessException)
        {
            // Global 命名空间不可创建时说明另一会话已持有同名互斥，或权限受限回退到 Local。
            try
            {
                _hostMutex = new Mutex(initiallyOwned: true, @"Local\PiDesk.HostInstance", out createdNew);
            }
            catch (AbandonedMutexException)
            {
                createdNew = true;
            }
        }

        if (!createdNew)
        {
            TryFocusExistingInstance();
            Shutdown(0);
            return;
        }

        // WPF 默认走 D3D9 硬件渲染，在 ToDesk / 远控虚拟显卡 / 合盖无屏环境下容易整窗隐形透明；
        // PiDesk 自身只绘制静态深色侧栏与标题栏（终端由 WindowsTerminal 独立 GPU 渲染），默认软件渲染更稳且省显存。
        if (!e.Args.Contains("--hardware-render", StringComparer.OrdinalIgnoreCase))
        {
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        }
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_hostMutex is not null)
        {
            try { _hostMutex.ReleaseMutex(); } catch { }
            _hostMutex.Dispose();
            _hostMutex = null;
        }
        base.OnExit(e);
    }

    private static void TryFocusExistingInstance()
    {
        try
        {
            var currentPid = Environment.ProcessId;
            foreach (var proc in Process.GetProcessesByName("PiDesk"))
            {
                using (proc)
                {
                    if (proc.Id == currentPid) continue;
                    var hwnd = proc.MainWindowHandle;
                    if (hwnd == IntPtr.Zero) continue;
                    if (IsIconic(hwnd)) ShowWindow(hwnd, 9); // SW_RESTORE
                    Native.SetForegroundWindow(hwnd);
                    break;
                }
            }
        }
        catch
        {
            // Ignore foreground failure.
        }
    }
}
