using System.ComponentModel;
using System.Runtime.InteropServices;

namespace PiDesk;

/// 终端区贴着窗口外边时，嵌入的 WT 是跨进程子窗口，落在它上面的命中测试到不了 WindowChrome，这些边无法拖动改尺寸。
/// 在这些边上叠放透明的分层子窗口：命中测试转交主窗口判定，按下时让主窗口进入系统缩放循环。
/// 不改用系统边框：保留非客户区会让客户区相对窗口偏移，DWM 缩放时合成跨进程的 WT 内容会左右跳动。
internal sealed class ResizeGrips
{
    private const string ClassName = "PiDeskResizeGrip";
    private const int WsExLayered = 0x00080000;
    private const uint LwaAlpha = 0x2;
    private const int SwHide = 0;
    private const int WmPaint = 0x000F;
    private const int WmEraseBkgnd = 0x0014;
    private const int WmSetCursor = 0x0020;
    private const int WmNcHitTest = 0x0084;
    private const int WmNcLButtonDown = 0x00A1;
    private const int WmSysCommand = 0x0112;
    private const int ScSize = 0xF000;
    private const int HtClient = 1;
    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtTop = 12;
    private const int HtTopLeft = 13;
    private const int HtTopRight = 14;
    private const int HtBottom = 15;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;
    private const int IdcSizeNwse = 32642;
    private const int IdcSizeNesw = 32643;
    private const int IdcSizeWe = 32644;
    private const int IdcSizeNs = 32645;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public int Size;
        public int Style;
        public IntPtr WndProc;
        public int ClassExtra;
        public int WindowExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public string? MenuName;
        public string ClassName;
        public IntPtr SmallIcon;
    }

    [DllImport("user32.dll", EntryPoint = "RegisterClassExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WindowClass windowClass);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ValidateRect(IntPtr hwnd, IntPtr rect);

    [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr cursor);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    // 委托必须常驻，窗口过程指针才不会被回收。
    private static readonly WndProcDelegate Proc = WndProc;
    private static bool _registered;

    // 依次为左、上、右、下。父窗口销毁时随之销毁，只需在 Reset 中丢弃句柄。
    private readonly IntPtr[] _grips = new IntPtr[4];

    /// thickness 为各边抓手的物理像素宽度，为 0 的边隐藏。width/height 为父窗口客户区尺寸。
    public void Update(IntPtr parent, int width, int height, Native.RECT thickness)
    {
        Place(0, parent, thickness.Left, 0, 0, thickness.Left, height);
        Place(1, parent, thickness.Top, 0, 0, width, thickness.Top);
        Place(2, parent, thickness.Right, width - thickness.Right, 0, thickness.Right, height);
        Place(3, parent, thickness.Bottom, 0, height - thickness.Bottom, width, thickness.Bottom);
    }

    /// 兄弟容器被提到最上层后调用，让抓手保持在终端之上。
    public void Raise()
    {
        const uint flags = Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE;
        foreach (var grip in _grips)
            if (grip != IntPtr.Zero && Native.IsWindowVisible(grip))
                Native.SetWindowPos(grip, IntPtr.Zero, 0, 0, 0, 0, flags);
    }

    public void Reset() => Array.Clear(_grips);

    private void Place(int index, IntPtr parent, int size, int x, int y, int width, int height)
    {
        var grip = _grips[index];
        if (size <= 0 || width <= 0 || height <= 0)
        {
            if (grip != IntPtr.Zero) ShowWindow(grip, SwHide);
            return;
        }
        if (grip == IntPtr.Zero) grip = _grips[index] = Create(parent);
        Native.SetWindowPos(grip, IntPtr.Zero, x, y, width, height, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }

    private static IntPtr Create(IntPtr parent)
    {
        var instance = GetModuleHandle(null);
        if (!_registered)
        {
            var windowClass = new WindowClass
            {
                Size = Marshal.SizeOf<WindowClass>(),
                WndProc = Marshal.GetFunctionPointerForDelegate(Proc),
                Instance = instance,
                ClassName = ClassName,
            };
            if (RegisterClassEx(ref windowClass) == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            _registered = true;
        }
        var grip = Native.CreateWindowEx(WsExLayered, ClassName, "", Native.WS_CHILD,
            0, 0, 0, 0, parent, IntPtr.Zero, instance, IntPtr.Zero);
        if (grip == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        // alpha 为 0 的分层窗口不接收鼠标，取 1 既能命中又看不见。
        SetLayeredWindowAttributes(grip, 0, 1, LwaAlpha);
        return grip;
    }

    private static IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam)
    {
        switch (message)
        {
            case WmNcHitTest:
            {
                var root = Native.GetAncestor(hwnd, Native.GA_ROOT);
                var hit = root == IntPtr.Zero ? HtClient : SendMessage(root, WmNcHitTest, IntPtr.Zero, lParam).ToInt32();
                return new IntPtr(hit is >= HtLeft and <= HtBottomRight ? hit : HtClient);
            }
            case WmSetCursor:
            {
                var cursor = unchecked((short)lParam.ToInt64()) switch
                {
                    HtLeft or HtRight => IdcSizeWe,
                    HtTop or HtBottom => IdcSizeNs,
                    HtTopLeft or HtBottomRight => IdcSizeNwse,
                    HtTopRight or HtBottomLeft => IdcSizeNesw,
                    _ => 0,
                };
                if (cursor == 0) break;
                SetCursor(LoadCursor(IntPtr.Zero, new IntPtr(cursor)));
                return new IntPtr(1);
            }
            case WmNcLButtonDown when wParam.ToInt32() is >= HtLeft and <= HtBottomRight:
            {
                var root = Native.GetAncestor(hwnd, Native.GA_ROOT);
                if (root == IntPtr.Zero) break;
                // 与 DefWindowProc 处理顶层边框按下相同：SC_SIZE 低 4 位是 WMSZ_* 方向，数值为 HT* - 9。
                SendMessage(root, WmSysCommand, new IntPtr(ScSize | (wParam.ToInt32() - 9)), lParam);
                return IntPtr.Zero;
            }
            case WmEraseBkgnd:
                return new IntPtr(1);
            case WmPaint:
                ValidateRect(hwnd, IntPtr.Zero);
                return IntPtr.Zero;
        }
        return DefWindowProc(hwnd, message, wParam, lParam);
    }
}
