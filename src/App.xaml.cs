using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace PiDesk;

public partial class App : Application
{
    private Mutex? _hostMutex;
    private bool _ownsHostMutex;

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int cmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    protected override void OnStartup(StartupEventArgs e)
    {
        bool createdNew;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User?.Value ?? throw new InvalidOperationException("无法读取当前用户 SID。");
            var mutexName = $@"Global\PiDesk.HostInstance.{sid}";
            _hostMutex = new Mutex(initiallyOwned: true, mutexName, out createdNew);
        }
        catch (Exception error)
        {
            TerminalWindow.Log($"宿主单实例互斥初始化异常，本次启动已取消：{error.Message}");
            Shutdown(1);
            return;
        }

        if (!createdNew)
        {
            TryFocusExistingInstance();
            Shutdown(0);
            return;
        }
        _ownsHostMutex = true;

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
            if (_ownsHostMutex)
            {
                try { _hostMutex.ReleaseMutex(); } catch { }
            }
            _ownsHostMutex = false;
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
            // 首个实例可能仍在启动、句柄尚未就绪，短时间内重试避免用户看不到任何反应。
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (true)
            {
                foreach (var proc in Process.GetProcessesByName("PiDesk"))
                {
                    using (proc)
                    {
                        if (proc.Id == currentPid) continue;
                        var hwnd = proc.MainWindowHandle;
                        if (hwnd == IntPtr.Zero) continue;
                        if (IsIconic(hwnd)) ShowWindow(hwnd, 9); // SW_RESTORE
                        Native.SetForegroundWindow(hwnd);
                        return;
                    }
                }
                if (DateTime.UtcNow >= deadline) return;
                Thread.Sleep(100);
            }
        }
        catch
        {
            // Ignore foreground failure.
        }
    }
}
