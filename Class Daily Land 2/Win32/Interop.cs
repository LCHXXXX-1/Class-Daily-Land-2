using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;

namespace ClassDailyLand2.App.Win32;

/// <summary>
/// 全部 Win32 互操作集中在此：置顶、WS_EX_NOACTIVATE、前台窗口/全屏检测、Office 前台检测。
/// 其它文件不得再出现 DllImport。
/// </summary>
/// <summary>窗口背板实际套上了什么（决定调用方用哪套底色分层）。</summary>
public enum WindowBackdrop
{
    /// <summary>没有背板：用不透明底色，保证可读。</summary>
    None = 0,
    /// <summary>Win10 亚克力/模糊。</summary>
    Acrylic = 1,
    /// <summary>Win11 云母。</summary>
    Mica = 2,
}

internal static class Interop
{
    // ————————————————————— 常量 —————————————————————

    public static readonly IntPtr HWND_TOPMOST = new(-1);
    public static readonly IntPtr HWND_NOTOPMOST = new(-2);
    public static readonly IntPtr HWND_BOTTOM = new(1);

    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_SHOWWINDOW = 0x0040;
    public const uint SWP_NOZORDER = 0x0004;

    const int GWL_EXSTYLE = -20;
    const int WS_EX_DLGMODALFRAME = 0x0001;
    const int WS_EX_NOPARENTNOTIFY = 0x0004;
    const int WS_EX_TOPMOST = 0x0008;
    const int WS_EX_TRANSPARENT = 0x0020;
    const int WS_EX_TOOLWINDOW = 0x0080;
    const int WS_EX_WINDOWEDGE = 0x0100;
    const int WS_EX_NOACTIVATE = 0x08000000;
    const int WS_EX_LAYERED = 0x00080000;
    const int WS_EX_APPWINDOW = 0x40000;

    const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    /// <summary>Office / WPS 前台进程名（小写、含 .exe）。</summary>
    public static readonly HashSet<string> OfficeProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "wps.exe", "et.exe", "wpp.exe", "wppnt.exe", "wpsoffice.exe",
        "winword.exe", "excel.exe", "powerpnt.exe", "powerpoint.exe",
    };

    // ————————————————————— P/Invoke —————————————————————

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
    [DllImport("user32.dll", SetLastError = true)] static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    static extern int DwmGetWindowAttributeInt(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextLength(IntPtr hWnd);
    const int SPI_GETDESKWALLPAPER = 0x0014;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool SystemParametersInfo(int action, int param, StringBuilder value, int winIni);

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);
    [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

    // ——— kernel32：取前台进程名 ———
    // 不用 System.Diagnostics.Process.GetProcessById：它对高权限/受保护进程（svchost、
    // 任务管理器、其它用户的进程）会抛 Win32Exception，外面 try-catch 虽然兜得住，
    // 但调试器每次都会停在异常处，而这个方法一秒调一次 —— 等于没法调试。
    // OpenProcess 失败只是返回 0，QueryFullProcessImageName 失败只是返回 false，都不抛。

    /// <summary>只查询、不读写进程内存：Vista+ 的进程上基本都能拿到，权限要求最低。</summary>
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint processAccess, bool bInheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    struct MARGINS { public int Left; public int Right; public int Top; public int Bottom; }

    // ——— Win10 亚克力（未公开 API，但 1803 起一直可用） ———
    [DllImport("user32.dll")]
    static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    [StructLayout(LayoutKind.Sequential)]
    struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public int GradientColor;   // AABBGGRR
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X; public int Y; }

    /// <summary>WM_GETMINMAXINFO 的载荷：改 ptMaxSize / ptMaxPosition 就能决定"最大化"到底多大。</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;        // 最大化后的尺寸
        public POINT ptMaxPosition;    // 最大化后的位置（相对显示器左上角）
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    const int WM_GETMINMAXINFO = 0x0024;

    // ——— 显示器工作区（多显示器定位用） ———

    /// <summary>系统 DPI 缩放（物理像素 / WPF DIP），进程内取一次就缓存。</summary>
    static double _systemDpiScale;

    static double SystemDpiScale()
    {
        if (_systemDpiScale > 0) return _systemDpiScale;
        try
        {
            // WPF 的 DIP 与 Win32 物理像素之间就是这个比例：
            // SystemParameters.PrimaryScreenWidth 是 WPF 自己换算好的 DIP，
            // GetSystemMetrics(0) 是同一件事的物理像素，两者相除 = WPF 用的那把尺。
            var dip = SystemParameters.PrimaryScreenWidth;
            var px = GetSystemMetrics(0);
            _systemDpiScale = dip > 1 && px > 1 ? px / dip : 1.0;
        }
        catch { _systemDpiScale = 1.0; }
        return _systemDpiScale;
    }

    /// <summary>
    /// 取 <paramref name="hwnd"/> 所在显示器的**工作区**（已排除任务栏，物理像素）
    /// 与换算成 WPF DIP 要用的缩放系数。
    ///
    /// <para>★ 主显示器之外的屏也走这里：原来所有窗口几何都读 SystemParameters.WorkArea /
    /// PrimaryScreenWidth，多显示器下主窗、灵动岛、下拉面板会全部钉死在主屏上。</para>
    /// </summary>
    public static bool TryGetWorkArea(IntPtr hwnd, out RECT work, out double scale)
    {
        work = default;
        scale = SystemDpiScale();
        try
        {
            if (hwnd == IntPtr.Zero) return false;
            var hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (hMon == IntPtr.Zero) return false;
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(hMon, ref mi)) return false;
            work = mi.rcWork;
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// 无边框窗口「最大化」时只铺满工作区，不盖任务栏。需在 SourceInitialized 之后调用。
    /// </summary>
    /// <remarks>
    /// 病根：<c>WindowStyle=None</c> 的窗口拿到的是"整块屏幕"的 WM_GETMINMAXINFO，
    /// 最大化就一路铺到屏幕边缘、把任务栏压在下面（带边框的普通窗口由系统按工作区算，
    /// 所以没这毛病）。这里挂消息钩子把 ptMaxSize / ptMaxPosition 换成当前显示器的
    /// **工作区**（任务栏在左/右/上、多显示器、不同缩放都按窗口此刻所在那块屏算），
    /// 并置 handled —— 否则 WPF 的 WindowChrome 会按整屏再覆盖回来。
    /// </remarks>
    public static void ClampMaximizedToWorkArea(Window window)
    {
        try
        {
            if (PresentationSource.FromVisual(window) is not HwndSource src) return;

            src.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (msg != WM_GETMINMAXINFO) return IntPtr.Zero;

                var hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                if (hMon == IntPtr.Zero) return IntPtr.Zero;
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (!GetMonitorInfo(hMon, ref mi)) return IntPtr.Zero;

                // 这两个字段的单位是物理像素，坐标系原点是显示器左上角
                var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                mmi.ptMaxPosition.X = mi.rcWork.Left - mi.rcMonitor.Left;
                mmi.ptMaxPosition.Y = mi.rcWork.Top - mi.rcMonitor.Top;
                mmi.ptMaxSize.X = mi.rcWork.Right - mi.rcWork.Left;
                mmi.ptMaxSize.Y = mi.rcWork.Bottom - mi.rcWork.Top;
                // ptMaxTrackSize 不动：手动拖大/跨屏还是老样子，这里只改"最大化"的结果
                Marshal.StructureToPtr(mmi, lParam, true);

                handled = true;
                return IntPtr.Zero;
            });
        }
        catch { /* 句柄还没建好就跳过（SourceInitialized 只来一次，正常情况下都能挂上） */ }
    }

    // ————————————————————— 扩展样式 —————————————————————

    static IntPtr GetExStyle(IntPtr hwnd) =>
        IntPtr.Size == 8 ? GetWindowLongPtr(hwnd, GWL_EXSTYLE) : new IntPtr(GetWindowLong(hwnd, GWL_EXSTYLE));

    static void SetExStyle(IntPtr hwnd, IntPtr style)
    {
        if (IntPtr.Size == 8) SetWindowLongPtr(hwnd, GWL_EXSTYLE, style);
        else SetWindowLong(hwnd, GWL_EXSTYLE, style.ToInt32());
    }

    /// <summary>
    /// 让窗口不抢焦点、不出现在 Alt-Tab（灵动岛 / 副岛必须）。
    /// 需在窗口 SourceInitialized 之后调用。
    /// </summary>
    /// <param name="layered">
    /// 是否顺手叠上 WS_EX_LAYERED。带淡入淡出（Opacity&lt;1）的窗口必须有它，否则
    /// Opacity 动画直接不生效；但**用云母/亚克力背板的窗口必须没有它** —— 分层窗口
    /// 会让 DWM 背板失效（主窗自己就写着"Opacity 不能小于 1，否则云母失效"），
    /// 这种窗口的不透明度需求由 WPF 在真正需要时自己加，不用我们预先叠上。
    /// </param>
    public static void MakeToolWindowNoActivate(Window window, bool hideFromAltTab = true, bool layered = true)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        var style = GetExStyle(hwnd).ToInt64();
        style |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
        if (layered) style |= WS_EX_LAYERED;
        style &= ~WS_EX_APPWINDOW;
        if (hideFromAltTab) style |= WS_EX_DLGMODALFRAME;   // 双保险：不显示任务栏按钮
        style &= ~WS_EX_WINDOWEDGE;
        SetExStyle(hwnd, new IntPtr(style));
        // 样式改变后需要重新定位一次才生效
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    /// <summary>强制置顶（灵动岛每秒调一次，避免被其它 TOPMOST 窗口压住）。</summary>
    public static void KeepTopmost(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public static void SetTopmost(Window window, bool topmost)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        SetWindowPos(hwnd, topmost ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>沉到所有窗口最底下（岛被标题栏重叠时的"让位"）。</summary>
    public static void SendToBottom(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>
    /// 把岛排到某个窗口的下一层：只让这一个窗口压住岛，别的窗口照旧在岛下面。
    /// 用于"标题栏压到灵动岛"的让位 —— 比沉到整个桌面最底层更准确，
    /// 不会因为后面还开着一个最大化窗口就把岛藏到它后面去。
    /// </summary>
    public static void PlaceBelow(Window window, IntPtr below)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || below == IntPtr.Zero || hwnd == below) return;
        SetWindowPos(hwnd, below, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>点击穿透（WS_EX_TRANSPARENT）：岛渐隐期间让它挡住的地方能被点到。</summary>
    public static void SetClickThrough(Window window, bool on)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        var style = GetExStyle(hwnd).ToInt64();
        style = on ? style | WS_EX_TRANSPARENT : style & ~WS_EX_TRANSPARENT;
        SetExStyle(hwnd, new IntPtr(style));
    }

    /// <summary>鼠标屏幕坐标（物理像素）。</summary>
    public static bool TryGetCursorPos(out int x, out int y)
    {
        var ok = GetCursorPos(out var p);
        x = p.X; y = p.Y;
        return ok;
    }

    /// <summary>鼠标左键当前是否按住（拖窗口 / 拖文件的判定）。</summary>
    public static bool IsLeftButtonDown() => (GetAsyncKeyState(0x01) & 0x8000) != 0;

    /// <summary>
    /// 前台窗口信息（防挡用）：可见、非最小化、不是桌面、不是本进程的窗口才算数。
    /// <paramref name="maximized"/> 区分最大化（岛要缩回紧凑）与普通窗口（标题栏重叠才沉底）。
    /// 矩形取 DWM 扩展边框（不含不可见边框），物理像素。
    /// </summary>
    public static bool TryGetForegroundNormalWindow(out RECT rect, out bool maximized)
    {
        return TryGetForegroundNormalWindow(out rect, out maximized, out _);
    }

    /// <summary>同上，额外带回前台窗口句柄（沉底时要精确排在它下面，而不是沉到整个桌面底部）。</summary>
    public static bool TryGetForegroundNormalWindow(out RECT rect, out bool maximized, out IntPtr hwnd)
    {
        rect = default; maximized = false; hwnd = IntPtr.Zero;
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == GetShellWindow()) return false;
        if (!IsWindowVisible(fg) || IsIconic(fg)) return false;
        GetWindowThreadProcessId(fg, out var pid);
        if (pid == (uint)Environment.ProcessId) return false;
        maximized = IsZoomed(fg);
        rect = ForegroundRect(fg) ?? default;
        if (rect.Right <= rect.Left || rect.Bottom <= rect.Top) return false;
        hwnd = fg;
        return true;
    }

    // ————————————————————— 前台窗口检测 —————————————————————
    /// <summary>
    /// 找出 z 序最靠前、且"标题栏横带"与岛相交的普通窗口。**与谁持有焦点无关**：
    /// 沉底要一直沉在那扇窗下面，不能焦点一挪开就弹回来，所以这里枚举所有顶层窗口。
    /// 过滤掉：桌面/托盘等无标题窗口、最小化、最大化、本进程、cloaked（虚拟桌面里的隐藏窗）、
    /// 太小的浮层、以及铺满整块显示器的全屏窗口（那类交给全屏隐藏逻辑）。
    /// </summary>
    public static bool TryFindTitleBarOverlap(RECT island, int titleBarPx, out IntPtr hwnd)
        => TryFindTitleBarOverlap(island, titleBarPx, out hwnd, out _);

    /// <summary>
    /// 同上，另外给出**这一轮为什么没沉**的简短说明（<paramref name="why"/>）。
    /// 判沉底要连过五道闸（可见/非最小化/非最大化/有标题/非 cloaked/非小窗/非全屏 + 标题栏带相交），
    /// 任一道不过就是"不沉"，而现象上全都是"标题栏压在岛上面，岛却纹丝不动"——
    /// 光看屏幕分不出是哪一条，所以这里把被拒原因带出去给 IslandGuard 记一行日志。
    /// 注意：<c>IsZoomed</c> 的判定被挪到相交测试之后，命中结果与原来完全一致，
    /// 只是这样才能区分"压根没窗压着"和"压着的窗被最大化规则踢掉了"。
    /// </summary>
    public static bool TryFindTitleBarOverlap(RECT island, int titleBarPx, out IntPtr hwnd, out string why)
    {
        IntPtr found = IntPtr.Zero;
        int scanned = 0;          // 过了前置过滤、真的量过矩形的窗口数
        bool zoomedHit = false;   // 有一扇最大化的窗正压着岛（被规则排除）
        bool fullHit = false;     // 有一扇铺满整屏的窗正压着岛（交给全屏隐藏逻辑）
        bool tinyHit = false;     // 压着岛的是小浮层（输入法候选/提示条）
        bool topmostHit = false;  // 命中窗口本身是 TOPMOST：排到它下面等于没沉

        EnumWindows((h, _) =>
        {
            if (found != IntPtr.Zero) return false;       // 已经找到 z 序最靠前的那扇，收工
            if (h == GetShellWindow()) return true;
            // IsZoomed 挪到下面量完矩形、判完相交之后再排除，才能给出原因
            if (!IsWindowVisible(h) || IsIconic(h)) return true;
            GetWindowThreadProcessId(h, out var pid);
            if (pid == (uint)Environment.ProcessId) return true;
            if (GetWindowTextLength(h) <= 0) return true;
            // DWMWA_CLOAKED = 14：UWP 挂起 / 别的虚拟桌面上的窗口虽然"可见"但实际没画出来
            if (DwmGetWindowAttributeInt(h, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;

            var rect = WindowRectOf(h);
            scanned++;
            var w = rect.Right - rect.Left;
            var ht = rect.Bottom - rect.Top;
            var titleBottom = rect.Top + titleBarPx;
            var hits = rect.Left < island.Right && rect.Right > island.Left
                    && rect.Top < island.Bottom && titleBottom > island.Top;

            if (!hits) return true;                       // 标题栏带没压到岛，不参与判定

            if (w < 80 || ht < 40) { tinyHit = true; return true; }   // 输入法候选、提示条之类的小窗
            if (IsZoomed(h)) { zoomedHit = true; return true; }       // 最大化窗：走"缩回紧凑"那条路
            if (TryMonitorRect(h, out var mon)
                && rect.Left <= mon.Left + 2 && rect.Top <= mon.Top + 2
                && rect.Right >= mon.Right - 2 && rect.Bottom >= mon.Bottom - 2)
            { fullHit = true; return true; }              // 铺满整屏，交给全屏隐藏逻辑

            // 命中。若对方自己就是 TOPMOST 窗口，把它当锚点等于把岛抬回置顶带 —— 沉不下去
            var ex = GetExStyle(h);
            topmostHit = (ex.ToInt64() & WS_EX_TOPMOST) != 0;

            found = h;
            return false;
        }, IntPtr.Zero);

        hwnd = found;
        why = found != IntPtr.Zero
            ? $"沉到 hwnd=0x{found.ToInt64():X}" + (topmostHit ? "（注意：对方是 TOPMOST 窗口，岛会被抬回置顶带）" : "")
            : zoomedHit ? "压着岛的窗口处于最大化态，被 IsZoomed 规则排除（这条本应走「缩回紧凑」）"
            : fullHit ? "压着岛的窗口铺满整块屏幕，按全屏规则排除"
            : tinyHit ? "压着岛的是无标题/小浮层窗口，按尺寸规则排除"
            : $"没有窗口的标题栏带与岛相交（岛矩形 L{island.Left},T{island.Top},R{island.Right},B{island.Bottom}；扫了 {scanned} 个候选）";
        return found != IntPtr.Zero;
    }

    /// <summary>该窗口是否带 TOPMOST 扩展样式（沉底锚点用它判断"排下去有没有意义"）。</summary>
    public static bool IsTopmostWindow(IntPtr h)
    {
        if (h == IntPtr.Zero) return false;
        try { return (GetExStyle(h).ToInt64() & WS_EX_TOPMOST) != 0; }
        catch { return false; }
    }

    static RECT WindowRectOf(IntPtr hwnd)
    {
        if (DwmGetWindowAttribute(hwnd, 9, out var rect, Marshal.SizeOf<RECT>()) == 0) return rect;
        return GetWindowRect(hwnd, out var fallback) ? fallback : default;
    }

    static string _cachedProcName = "";
    static uint _cachedPid;
    static DateTime _cachedAt;

    /// <summary>前台窗口所属进程名（小写，含 .exe）；拿不到返回 ""。带 200ms 缓存。**绝不抛异常**。</summary>
    public static string ForegroundProcessName()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return "";
        if (Math.Abs((DateTime.UtcNow - _cachedAt).TotalMilliseconds) < 200) return _cachedProcName;

        GetWindowThreadProcessId(hwnd, out var pid);
        string name = "";

        if (pid != 0)
        {
            // PROCESS_QUERY_LIMITED_INFORMATION (0x1000)：只要进程名，不碰内存，权限要求最低
            IntPtr hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (int)pid);
            if (hProcess != IntPtr.Zero)
            {
                try
                {
                    var sb = new StringBuilder(1024);
                    int size = sb.Capacity;
                    if (QueryFullProcessImageName(hProcess, 0, sb, ref size))
                    {
                        name = Path.GetFileName(sb.ToString()).ToLowerInvariant();
                    }
                }
                finally
                {
                    CloseHandle(hProcess);
                }
            }
            // else：没权限打开（受保护进程 / 其它用户）→ 名字留空，不抛异常
        }

        _cachedProcName = name;
        _cachedPid = pid;
        _cachedAt = DateTime.UtcNow;
        return _cachedProcName;
    }

    public static bool IsOfficeForeground() => OfficeProcesses.Contains(ForegroundProcessName());

    static RECT? ForegroundRect(IntPtr hwnd)
    {
        // DWM 扩展边框更准确（不含不可见边框）。DWMWA_EXTENDED_FRAME_BOUNDS = 9
        if (DwmGetWindowAttribute(hwnd, 9, out var rect, Marshal.SizeOf<RECT>()) == 0)
            return rect;
        return GetWindowRect(hwnd, out var r) ? r : null;
    }

    /// <summary>
    /// 前台窗口是否全屏覆盖其所在显示器（PPT 放映、全屏视频、全屏游戏）。
    /// 排除桌面窗口与自身的窗口（主窗/岛都是 TOPMOST，但面积远小于整屏）。
    /// </summary>
    public static bool IsForegroundFullscreen()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return false;
        if (hwnd == GetShellWindow()) return false;
        if (!IsWindowVisible(hwnd)) return false;
        if (!TryMonitorRect(hwnd, out var monitor)) return false;
        var rect = ForegroundRect(hwnd) ?? default;
        var w = rect.Right - rect.Left;
        var h = rect.Bottom - rect.Top;
        var mw = monitor.Right - monitor.Left;
        var mh = monitor.Bottom - monitor.Top;
        if (w <= 0 || h <= 0) return false;

        // 允许 2px 误差（DWM 边框）
        bool covers = rect.Left <= monitor.Left + 2 && rect.Top <= monitor.Top + 2
            && rect.Right >= monitor.Right - 2 && rect.Bottom >= monitor.Bottom - 2;
        if (!covers) return false;

        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == (uint)Environment.ProcessId) return false;   // 自己的窗口不算
        return true;
    }

    static bool TryMonitorRect(IntPtr hwnd, out RECT monitor)
    {
        monitor = default;
        var hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (hMon == IntPtr.Zero) return false;
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(hMon, ref mi)) return false;
        monitor = mi.rcMonitor;
        return true;
    }

    /// <summary>前台窗口是否属于本进程（用于面板“点外面就收起”的判断）。</summary>
    public static bool IsForegroundOurs()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    /// <summary>窗口在屏幕坐标系（物理像素）中的矩形；句柄还没创建时返回 false。</summary>
    public static bool TryGetWindowScreenRect(Window window, out RECT rect)
    {
        rect = default;
        var hwnd = new WindowInteropHelper(window).Handle;
        return hwnd != IntPtr.Zero && GetWindowRect(hwnd, out rect);
    }

    /// <summary>鼠标屏幕坐标（物理像素）是否落在窗口内。</summary>
    public static bool WindowContainsScreenPoint(Window window, int x, int y)
    {
        if (!TryGetWindowScreenRect(window, out var r)) return false;
        return x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom;
    }

    // ————————————————————— 云母材质 / 圆角 —————————————————————

    const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    const int DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19;   // Win10 1809~2004
    const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    const int DWMWA_MICA_EFFECT = 1029;      // Win11 21H2 的私有属性

    const int DWMWCP_ROUND = 2;              // 圆角
    const int DWMWCP_DONOTROUND = 1;         // 直角（主窗要贴屏幕边缘，不能有圆角）
    const int DWMSBT_NONE = 1;               // 无背板
    const int DWMSBT_MAINWINDOW = 2;         // Mica（主窗口云母）
    const int DWMSBT_TRANSIENTWINDOW = 3;    // 亚克力（Desktop Acrylic），Win11 22H2+

    const int WCA_ACCENT_POLICY = 19;
    const int ACCENT_ENABLE_BLURBEHIND = 3;
    const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;

    /// <summary>当前系统是不是 Win11（原生圆角与云母只在这上面有）。</summary>
    public static bool IsWindows11 => Environment.OSVersion.Version.Build >= 22000;

    /// <summary>Win10 1803 起才有亚克力模糊。</summary>
    public static bool SupportsAcrylic => Environment.OSVersion.Version.Build >= 17134;

    /// <summary>这台机器能不能给窗口套一层半透明背板（Win11 云母 / Win10 亚克力）。</summary>
    public static bool SupportsBackdrop => IsWindows11 || SupportsAcrylic;

    static bool TrySetDwm(IntPtr hwnd, int attribute, int value)
    {
        try { return DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int)) == 0; }
        catch { return false; }
    }

    /// <summary>
    /// 给无边框窗口套上 Win11 的圆角 + 云母材质。返回 true 表示云母真的生效了。
    ///
    /// ★ 云母要求窗口**不能是 AllowsTransparency**（分层窗口没有 DWM 背景），
    ///   所以设置窗口得用 WindowStyle=None + 透明 Background + 扩展帧到客户区这套写法。
    ///   Win10 上这两个 API 都返回非 0，调用方据此回退成不透明底色。
    /// </summary>
    public static WindowBackdrop ApplyBackdrop(Window window, bool material, bool dark)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return WindowBackdrop.None;

        // 合成面透明：否则 WPF 自己那层白底会把背板整个盖掉
        MakeSurfaceTransparent(window);

        // 深色标题栏/边框：Win10 20H1 之前是属性 19，之后是 20
        if (!TrySetDwm(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, dark ? 1 : 0))
            TrySetDwm(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, dark ? 1 : 0);

        // 圆角只有 Win11 有 —— 这里交给 DWM 自己加，不做任何手工绘制。
        // Win10 原本就是直角，保持直角就是"原生"。
        if (IsWindows11)
            TrySetDwm(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUND);

        if (!material) return WindowBackdrop.None;

        if (IsWindows11)
        {
            // 先把边框扩展到整个客户区，否则背景层只在标题栏那一条
            try
            {
                var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                DwmExtendFrameIntoClientArea(hwnd, ref margins);
            }
            catch { /* 老系统没有也不影响后面的判断 */ }

            // 22H2+：官方 SYSTEMBACKDROP_TYPE；21H2：私有 MICA_EFFECT 兜底
            if (TrySetDwm(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, DWMSBT_MAINWINDOW) ||
                TrySetDwm(hwnd, DWMWA_MICA_EFFECT, 1))
                return WindowBackdrop.Mica;
        }

        // Win10：没有云母，退到亚克力（模糊背板）
        if (SupportsAcrylic && ApplyAcrylic(hwnd, dark)) return WindowBackdrop.Acrylic;

        return WindowBackdrop.None;
    }

    /// <summary>
    /// 取当前桌面壁纸的文件路径（SPI_GETDESKWALLPAPER）。取不到返回 null。
    /// DWM 的云母在浅色主题下几乎等于白，想要"玻璃背后真有东西"，只能自己拿壁纸来铺。
    /// </summary>
    public static string? GetWallpaperPath()
    {
        // ① 注册表优先：Wallpaper Engine 这类动态壁纸会把当前帧写成一张 jpg 并写在这里，
        //    而 SPI_GETDESKWALLPAPER 在动态壁纸下经常返回空/旧路径（实测就是这么丢的）。
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            if (key?.GetValue("Wallpaper") is string reg && reg.Length > 0 && System.IO.File.Exists(reg))
                return reg;
        }
        catch { /* 读不到就往下走 */ }

        // ② 系统 API 兜底
        try
        {
            var sb = new StringBuilder(1024);
            if (SystemParametersInfo(SPI_GETDESKWALLPAPER, sb.Capacity, sb, 0) && sb.Length > 0)
            {
                var path = sb.ToString();
                return System.IO.File.Exists(path) ? path : null;
            }
        }
        catch { /* 老系统/只读桌面：当作没有 */ }
        return null;
    }

    /// <summary>
    /// 让 WPF 的合成面本身透明。
    ///
    /// ★ 只把 <see cref="Window.Background"/> 设成 Transparent 是不够的：WPF 的 HwndTarget
    ///   还有一层自己的背景色（默认不透明，实测是白的），整块 HWND 会被它刷成实心色，
    ///   DWM 的云母/亚克力就永远透不上来（表现就是"明明开了材质还是一片白"）。
    /// </summary>
    static void MakeSurfaceTransparent(Window window)
    {
        try
        {
            if (PresentationSource.FromVisual(window) is HwndSource src &&
                src.CompositionTarget is not null)
            {
                src.CompositionTarget.BackgroundColor = System.Windows.Media.Colors.Transparent;
            }
        }
        catch { /* 句柄还没建好时忽略，下一次 Apply 会补上 */ }
    }

    /// <summary>
    /// Win10 的亚克力/模糊背板（SetWindowCompositionAttribute，未公开但稳定）。
    /// 1803+ 用 ACRYLIC，更早只支持普通 BLUR。
    /// </summary>
    static bool ApplyAcrylic(IntPtr hwnd, bool dark, byte alpha = 0xC8)
    {
        // GradientColor 是 AABBGGRR；深色用深灰，浅色用近白
        var tint = unchecked((int)(((uint)alpha << 24) | (dark ? 0x202020u : 0xF5F5F5u)));
        foreach (var state in new[] { ACCENT_ENABLE_ACRYLICBLURBEHIND, ACCENT_ENABLE_BLURBEHIND })
        {
            if (SetAccent(hwnd, state, tint)) return true;
        }
        return false;
    }

    /// <summary>设置/清除 accent policy 的底层调用（state=0 即关闭）。</summary>
    static bool SetAccent(IntPtr hwnd, int state, int tint)
    {
        var policy = new AccentPolicy { AccentState = state, AccentFlags = 2, GradientColor = tint };
        var size = Marshal.SizeOf<AccentPolicy>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, buffer, false);
            var data = new WindowCompositionAttributeData
            {
                Attribute = WCA_ACCENT_POLICY,
                Data = buffer,
                SizeOfData = size,
            };
            return SetWindowCompositionAttribute(hwnd, ref data) != 0;
        }
        catch { return false; }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>
    /// 实时模糊（亚克力）：给「班级日常」这类贴壁纸的挂件用。
    ///
    /// 和 <see cref="ApplyBackdrop"/> 的区别：Mica 是**壁纸采样**，透出来基本是一层静态底色，
    /// 背后有窗口在动也不会跟着糊；亚克力是**逐帧模糊**，才是肉眼能看出来的"毛玻璃"。
    /// Win11 上两者互斥，所以先把系统背板置为 NONE 再挂 accent policy。
    /// </summary>
    public static WindowBackdrop ApplyBlur(Window window, bool dark, byte tintAlpha = 0x73)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return WindowBackdrop.None;

        MakeSurfaceTransparent(window);

        if (!TrySetDwm(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, dark ? 1 : 0))
            TrySetDwm(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, dark ? 1 : 0);

        if (IsWindows11)
        {
            TrySetDwm(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUND);
            try
            {
                var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                DwmExtendFrameIntoClientArea(hwnd, ref margins);
            }
            catch { /* 老系统没有也不影响 */ }

            // ★ Win11 22H2 起，老办法（SetWindowCompositionAttribute 的 accent 亚克力）已经
            //   **不再生效** —— 那就是"勾了亚克力但一点反应都没有"的原因。
            //   Win11 上真正的亚克力是系统背板的 DWMSBT_TRANSIENTWINDOW。
            if (TrySetDwm(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, DWMSBT_TRANSIENTWINDOW))
                return WindowBackdrop.Acrylic;

            // 21H2 及更早：系统没这档，退回 accent（先把背板置 NONE 让位）
            TrySetDwm(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, DWMSBT_NONE);
        }

        // ★ Windows 10（1803+）：没有 SYSTEMBACKDROP_TYPE、也没有云母，
        //   但 ACCENT_ENABLE_ACRYLICBLURBEHIND 一直在用，这是 Win10 唯一的"真·模糊"。
        //   失败（<1803 / 透明效果被关）才返回 None，让调用方整套退回不透明底色。
        return ApplyAcrylic(hwnd, dark, tintAlpha) ? WindowBackdrop.Acrylic : WindowBackdrop.None;
    }

    /// <summary>
    /// 撤掉系统背板（云母 / 亚克力一起关）：自定义纯色或图片背景时用，
    /// 否则 DWM 的云母会画在自己的背景前面，用户看到的还是壁纸。
    /// </summary>
    public static void ClearBackdrop(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        TrySetDwm(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, 1);   // DWMSBT_NONE
        TrySetDwm(hwnd, DWMWA_MICA_EFFECT, 0);
        SetAccent(hwnd, 0 /* ACCENT_DISABLED */, 0);
    }

    /// <summary>关掉亚克力（切回纯色时调用），否则窗口会一直保持模糊。</summary>
    public static void ClearBlur(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        SetAccent(hwnd, 0 /* ACCENT_DISABLED */, 0);
    }

    /// <summary>
    /// 把窗口提到「普通窗口层」的最前面（不动 TOPMOST 区）。
    /// 用途：设置窗口打开后要盖住贴在桌面边缘的主窗 —— 主窗不是 TOPMOST，
    /// 两边都不置顶时 z 序取决于谁先 Show，很容易被主窗压住。
    /// </summary>
    public static void RaiseToFront(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        SetWindowPos(hwnd, IntPtr.Zero /* HWND_TOP */, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>
    /// 强制直角。主窗是贴着屏幕边缘的挂件，DWM 圆角会在贴边一侧留出缝隙，
    /// 而且和原来的"整块底板"外观不一致 —— 这里明确要求不圆角。
    /// </summary>
    public static void UseSquareCorners(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || !IsWindows11) return;
        TrySetDwm(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_DONOTROUND);
    }

    /// <summary>只加圆角（岛 / 主窗这类不需要云母的窗口）。</summary>
    public static void ApplyRoundedCorners(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || !IsWindows11) return;
        TrySetDwm(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUND);
    }

    // ————————————————————— 显示器几何（物理像素） —————————————————————

    public static RECT PrimaryMonitorRect()
    {
        var desktop = GetShellWindow();
        if (TryMonitorRect(desktop, out var r)) return r;
        return new RECT { Left = 0, Top = 0, Right = GetSystemMetrics(0), Bottom = GetSystemMetrics(1) };
    }

    [DllImport("user32.dll")] static extern int GetSystemMetrics(int nIndex);
}

/// <summary>
/// 全局低级鼠标钩子：下拉面板带 WS_EX_NOACTIVATE，永远不会被激活，
/// 所以 WPF 的 Deactivated 在“点别的窗口”时并不可靠。这里用 WH_MOUSE_LL
/// 拿到所有鼠标按下，判断点是否落在面板/主岛之外。
///
/// 回调运行在安装钩子的 UI 线程上；事件处理只做分发，绝不阻塞，避免被系统超时摘钩。
/// </summary>
internal sealed class GlobalMouseHook : IDisposable
{
    const int WH_MOUSE_LL = 14;

    const int WM_LBUTTONDOWN = 0x0201;
    const int WM_RBUTTONDOWN = 0x0204;
    const int WM_MBUTTONDOWN = 0x0207;

    delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr GetModuleHandle(string? lpModuleName);

    [StructLayout(LayoutKind.Sequential)]
    struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    readonly LowLevelMouseProc _proc;
    IntPtr _hook;

    public GlobalMouseHook() => _proc = Callback;

    /// <summary>鼠标按下（左/右/中键），参数是屏幕物理像素坐标。</summary>
    public event Action<int, int>? MouseDown;

    public bool Start()
    {
        if (_hook != IntPtr.Zero) return true;

        try
        {
            _hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, GetModuleHandle(null), 0);
        }
        catch
        {
            _hook = IntPtr.Zero;
        }

        return _hook != IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_hook == IntPtr.Zero) return;

        try { UnhookWindowsHookEx(_hook); }
        catch { /* 进程退出时系统也会清理 */ }
        finally { _hook = IntPtr.Zero; }
    }

    IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var message = wParam.ToInt32();
            if (message is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
            {
                try
                {
                    var data = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                    MouseDown?.Invoke(data.pt.X, data.pt.Y);
                }
                catch
                {
                    // 钩子回调里绝不能把异常抛回系统
                }
            }
        }

        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }
}
