using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace PiDesk;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // WPF 默认走 D3D9 硬件渲染，在 ToDesk / 远控虚拟显卡 / 合盖无屏环境下容易整窗隐形透明；
        // PiDesk 自身只绘制静态深色侧栏与标题栏（终端由 WindowsTerminal 独立 GPU 渲染），默认软件渲染更稳且省显存。
        if (!e.Args.Contains("--hardware-render", StringComparer.OrdinalIgnoreCase))
        {
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        }
        base.OnStartup(e);
    }
}
