using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace SoobooFences.Helpers
{
    public static class Win32Api
    {
        public const int WM_HOTKEY = 0x0312;
        public const int MOD_WIN = 0x0008;
        public const int MOD_ALT = 0x0001;
        public const int MOD_CONTROL = 0x0002;
        public const int MOD_SHIFT = 0x0004;
        public const int VK_SPACE = 0x20;
        public const int VK_F = 0x46;

        public const int WM_NCHITTEST = 0x84;
        public const int HTCLIENT = 0x1;
        public const int HTCAPTION = 0x2;

        public const int VK_LBUTTON = 0x01;
        public const int VK_LWIN = 0x5B;
        public const int VK_RWIN = 0x5C;

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT lpPoint);

        /// <summary>左键当前是否被按住（异步状态，任意线程可调用，对硬件/注入输入均可靠）</summary>
        public static bool IsLeftButtonDown => (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;

        /// <summary>任一 Win 键当前是否被按住</summary>
        public static bool IsWinPressed =>
            (GetAsyncKeyState(VK_LWIN) & 0x8000) != 0 || (GetAsyncKeyState(VK_RWIN) & 0x8000) != 0;

        /// <summary>空格当前是否被按住。Win+Space 浮现手势期间 Win/Space 必有一个按着，
        /// 两者都没按却仍是"浮现中"说明手势状态残留，调用方据此自愈。</summary>
        public static bool IsSpacePressed => (GetAsyncKeyState(VK_SPACE) & 0x8000) != 0;

        // ---- 前台窗口变化事件：Win+D（显示桌面）会把前台交给 Progman，用它当即时触发源，
        //      不必等轮询周期（否则 Win+D 后选区会有最多一个周期的"被桌面盖住"闪烁）----
        public delegate void WinEventProc(IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

        [DllImport("user32.dll")]
        public static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
            WinEventProc lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")]
        public static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        public const uint WINEVENT_OUTOFCONTEXT = 0x0000;

        public const byte VK_MENU = 0x12;
        public const uint KEYEVENTF_KEYUP = 0x0002;

        /// <summary>
        /// 吞掉真实 Win 抬起后，系统仍认为 Win 处于按下状态（后续按键会变成 Win 组合键）。
        /// 注入 Ctrl 脉冲（让开始菜单的“无和弦”判定失效）+ 合成的 Win 抬起，清除幻影状态。
        /// 注入的事件会再次流经钩子，调用方需在时间窗内放行。
        /// </summary>
        public static void ResetWinKeyState()
        {
            keybd_event(0x11, 0, 0, UIntPtr.Zero);              // VK_CONTROL down
            keybd_event(0x11, 0, KEYEVENTF_KEYUP, UIntPtr.Zero); // VK_CONTROL up
            keybd_event(VK_LWIN, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            keybd_event(VK_RWIN, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        }

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("kernel32.dll")]
        public static extern int GetCurrentThreadId();

        [DllImport("user32.dll")]
        public static extern int GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        public static extern bool AttachThreadInput(int idAttach, int idAttachTo, bool fAttach);

        /// <summary>
        /// 弹出菜单前强制取得前台权限：后台进程直接 SetForegroundWindow 会被系统拒绝，
        /// 导致菜单显示后收不到点击、一闪而过。优先用 AttachThreadInput 绑定前台线程
        /// 输入队列（最可靠），失败再用 Alt 键技巧兜底。
        /// </summary>
        public static void ForceForeground(IntPtr hWnd, bool allowTricks = true)
        {
            if (hWnd == IntPtr.Zero || IsDesktopHostWindow(hWnd))
                return;
            var fg = GetForegroundWindow();
            if (fg == hWnd)
                return;

            // 非强抢场景（例如沉底时把前台交还给用户原来的应用）：只温和请求一次。
            // AttachThreadInput 与注入 Alt 的组合会让系统进入"等待后续输入"的状态，
            // 用户紧接着的第一次点击会被吃掉（表现为"点应用没反应"）。
            if (!allowTricks)
            {
                SetForegroundWindow(hWnd);
                return;
            }

            int thisThread = GetCurrentThreadId();
            int fgThread = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, out _);

            bool attached = false;
            if (fgThread != 0 && fgThread != thisThread)
                attached = AttachThreadInput(thisThread, fgThread, true);
            try
            {
                SetForegroundWindow(hWnd);
                BringWindowToTop(hWnd);

                if (GetForegroundWindow() != hWnd)
                {
                    // Alt 键技巧兜底：让系统认为用户正在与本进程交互
                    keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
                    keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
                    SetForegroundWindow(hWnd);
                    BringWindowToTop(hWnd);
                }
            }
            finally
            {
                if (attached)
                    AttachThreadInput(thisThread, fgThread, false);
            }
        }

        public const uint WS_EX_TOOLWINDOW = 0x00000080;
        public const int WS_EX_TOPMOST = 0x00000008;
        public const int GWL_EXSTYLE = -20;
        public const int GWL_STYLE = -16;
        public const int WS_MINIMIZEBOX = 0x00020000;

        public static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_SHOWWINDOW = 0x0040;
        public const uint SWP_FRAMECHANGED = 0x0020;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowLong(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr FindWindowEx(IntPtr parentHandle, IntPtr childAfter, string className, string? windowTitle);

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X; public int Y; }

        public struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        // PerMonitorV2 下 WPF 的 TransformToDevice 缓存可能过期（RDP/显示配置变化），
        // 改尺寸与落点必须以 Win32 物理像素为准，绕过 WPF 缩放缓存
        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);
        public const uint MONITOR_DEFAULTTONEAREST = 2;
        public const uint MONITOR_DEFAULTTONULL = 0;
        [DllImport("user32.dll")]
        public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }
        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
        private const int MDT_EFFECTIVE_DPI = 0;

        public static double GetWindowScale(IntPtr hwnd)
        {
            try
            {
                uint dpi = GetDpiForWindow(hwnd);
                if (dpi != 0) return dpi / 96.0;
            }
            catch { }
            return 1.0;
        }

        /// <summary>按物理像素点取所在显示器的缩放系数（PerMonitorV2 下每屏可能不同）</summary>
        public static double GetScaleForPoint(System.Windows.Point pixelPoint)
        {
            try
            {
                var pt = new POINT { X = (int)Math.Round(pixelPoint.X), Y = (int)Math.Round(pixelPoint.Y) };
                var hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
                if (hMon != IntPtr.Zero)
                {
                    if (GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX != 0)
                        return dpiX / 96.0;
                }
            }
            catch { }
            return 1.0;
        }

        /// <summary>按物理像素点取所在显示器的工作区（物理像素）</summary>
        public static RECT GetWorkingAreaForPoint(System.Windows.Point pixelPoint)
        {
            var pt = new POINT { X = (int)Math.Round(pixelPoint.X), Y = (int)Math.Round(pixelPoint.Y) };
            var hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (hMon != IntPtr.Zero && GetMonitorInfo(hMon, ref mi))
                return mi.rcWork;
            return GetMonitorWorkingArea(IntPtr.Zero);
        }

        public static RECT GetMonitorWorkingArea(IntPtr hwnd)
        {
            var hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (hMon != IntPtr.Zero && GetMonitorInfo(hMon, ref mi))
                return mi.rcWork;
            // 兜底：主屏工作区
            return new RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 };
        }

        [DllImport("user32.dll")]
        public static extern IntPtr WindowFromPoint(POINT pt);

        [DllImport("user32.dll")]
        public static extern IntPtr GetParent(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        public static bool IsDesktopPoint(double x, double y)
        {
            // 判定标准：命中窗口的"顶层根窗口"是桌面宿主（Progman/WorkerW）。
            // 不能沿父链找 SHELLDLL_DefView——资源管理器的文件夹视图内部
            // 同样有 SHELLDLL_DefView 子窗口，会把 Explorer 内的点误判成桌面点
            // （导致在资源管理器里拖文件/滚动条也触发框选）。
            var pt = new POINT { X = (int)x, Y = (int)y };
            var hwnd = WindowFromPoint(pt);
            if (hwnd == IntPtr.Zero) return false;

            var root = GetAncestor(hwnd, GA_ROOT);
            if (root == IntPtr.Zero) root = hwnd;
            return IsDesktopHostClass(root);
        }

        private static bool IsDesktopHostClass(IntPtr hwnd)
        {
            var sb = new System.Text.StringBuilder(32);
            GetClassName(hwnd, sb, sb.Capacity);
            var cls = sb.ToString();
            return cls == "Progman" || cls == "WorkerW";
        }

        /// <summary>屏幕坐标处的顶层根窗口（命中测试）。</summary>
        public static IntPtr RootWindowAt(double x, double y)
        {
            var h = WindowFromPoint(new POINT { X = (int)x, Y = (int)y });
            if (h == IntPtr.Zero) return IntPtr.Zero;
            var root = GetAncestor(h, GA_ROOT);
            return root == IntPtr.Zero ? h : root;
        }

        /// <summary>窗口（取其顶层根窗口）是否桌面宿主 Progman/WorkerW。</summary>
        public static bool IsDesktopHostWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            var root = GetAncestor(hwnd, GA_ROOT);
            return IsDesktopHostClass(root == IntPtr.Zero ? hwnd : root);
        }

        /// <summary>能否把前台交给它：存在、可见、未最小化、非桌面宿主、不属于本进程。
        /// 桌面宿主绝不能作为前台目标——SetForegroundWindow/BringWindowToTop 作用在 Progman 上
        /// 等于把桌面层抬到所有普通窗口之上（表现就是"应用窗口全被藏起来"）。</summary>
        public static bool IsUsableForegroundTarget(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return false;
            if (!IsWindowVisible(hwnd) || IsIconicWindow(hwnd)) return false;
            if (IsDesktopHostWindow(hwnd)) return false;
            GetWindowThreadProcessId(hwnd, out var pid);
            return pid != (uint)Environment.ProcessId;
        }

        /// <summary>z 序里最靠上的普通应用窗口（可见、未最小化、非 topmost/toolwindow、
        /// 非桌面宿主、非本进程、尺寸像正常窗口）；找不到返回 0。</summary>
        public static IntPtr FindTopApplicationWindow()
        {
            for (var h = GetTopWindow(IntPtr.Zero); h != IntPtr.Zero; h = GetWindow(h, GW_HWNDNEXT))
            {
                if (!IsWindowVisible(h) || IsIconicWindow(h)) continue;
                var ex = GetWindowLong(h, GWL_EXSTYLE).ToInt64();
                if ((ex & WS_EX_TOPMOST) != 0 || (ex & WS_EX_TOOLWINDOW) != 0) continue;
                if (IsDesktopHostClass(h)) continue;
                GetWindowThreadProcessId(h, out var pid);
                if (pid == (uint)Environment.ProcessId) continue;
                if (!GetWindowRect(h, out var r)) continue;
                if (r.Right - r.Left < 200 || r.Bottom - r.Top < 150) continue;
                return h;
            }
            return IntPtr.Zero;
        }

        /// <summary>窗口是否带 WS_EX_TOPMOST 置顶样式。</summary>
        public static bool IsTopMostWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            return (GetWindowLong(hwnd, GWL_EXSTYLE).ToInt64() & WS_EX_TOPMOST) != 0;
        }

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        /// <summary>窗口是否已最小化（诊断用）。</summary>
        public static bool IsIconicWindow(IntPtr hwnd)
        {
            return hwnd != IntPtr.Zero && IsIconic(hwnd);
        }

        /// <summary>窗口是否属于本进程（选区窗口）。</summary>
        public static bool IsOwnProcessWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            GetWindowThreadProcessId(hwnd, out var pid);
            return pid == (uint)Environment.ProcessId;
        }

        /// <summary>桌面是否被抬到所有普通窗口之上（即 Win+D 的"显示桌面"态）。O(1) 判定：
        /// 正常态 Progman 恒为 z 序最后一个顶层窗口，被抬起后它下面必然还有窗口。
        /// 实测（普通权限）：正常 False；按 Win+D True（Progman z≈28/534）；
        /// 再按一次 Win+D 或激活其它应用后又变 False。
        /// 不依赖前台窗口、不依赖选区自身 z 序，因此"第二下 Win+D 后前台落回选区自己"也能正确判定。</summary>
        public static bool IsDesktopRaised()
        {
            var progman = FindWindow("Progman", null);
            if (progman == IntPtr.Zero) return false;
            return GetWindow(progman, GW_HWNDNEXT) != IntPtr.Zero;
        }

        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowEnabled(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnableWindow(IntPtr hWnd, bool enable);

        [DllImport("user32.dll")]
        public static extern IntPtr GetTopWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        public const uint GW_HWNDNEXT = 2;

        public const uint GA_ROOT = 2;

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

        public const uint WM_CANCELMODE = 0x001F;

        [DllImport("user32.dll")]
        public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        // ---- 覆盖层鼠标穿透：覆盖层只负责显示，不参与命中测试，避免拦截图标拖放 ----

        public const int WS_EX_TRANSPARENT = 0x00000020;
        public const int WS_EX_LAYERED = 0x00080000;

        /// <summary>让窗口对鼠标命中测试透明（点击与拖放均穿透）</summary>
        public static void MakeClickThrough(Window window)
        {
            SetWindowExStyle(window, WS_EX_TRANSPARENT | WS_EX_LAYERED);
        }

        /// <summary>恢复窗口的鼠标命中与交互能力（弹出菜单前调用）</summary>
        public static void MakeInteractive(Window window)
        {
            var helper = new WindowInteropHelper(window);
            var exStyle = GetWindowLong(helper.Handle, GWL_EXSTYLE).ToInt64();
            SetWindowLong(helper.Handle, GWL_EXSTYLE,
                new IntPtr(exStyle & ~WS_EX_TRANSPARENT));
        }

        private static void SetWindowExStyle(Window window, long orMask)
        {
            var helper = new WindowInteropHelper(window);
            var exStyle = GetWindowLong(helper.Handle, GWL_EXSTYLE).ToInt64();
            SetWindowLong(helper.Handle, GWL_EXSTYLE, new IntPtr(exStyle | orMask));
        }

        [DllImport("shell32.dll")]
        public static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbSizeFileInfo, uint uFlags);

        // ---- 回收站删除 ----

        public const uint FO_DELETE = 3;
        public const uint FOF_ALLOWUNDO = 0x0040;
        public const uint FOF_NOCONFIRMATION = 0x0010;
        public const uint FOF_SILENT = 0x0004;
        public const uint FOF_NOERRORUI = 0x0400;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SHFILEOPSTRUCT
        {
            public IntPtr hwnd;
            public uint wFunc;
            public string pFrom;
            public string pTo;
            public ushort fFlags;
            public bool fAnyOperationsAborted;
            public IntPtr hNameMappings;
            public string lpszProgressTitle;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

        // ---- 清空回收站 ----
        // flags: SHERB_NOCONFIRMATION=0x1 SHERB_NOPROGRESSUI=0x2 SHERB_NOSOUND=0x4
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

        /// <summary>把文件删除到回收站</summary>
        public static bool DeleteToRecycleBin(string path)
        {
            var op = new SHFILEOPSTRUCT
            {
                hwnd = IntPtr.Zero,
                wFunc = FO_DELETE,
                pFrom = path + "\0",
                fFlags = (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI)
            };
            return SHFileOperation(ref op) == 0;
        }

        [DllImport("user32.dll")]
        public static extern int DestroyIcon(IntPtr hIcon);

        /// <summary>按"文件,序号"精确提取图标（含负数资源 ID；快捷方式需先解析出目标再调，
        /// 不直接传 .lnk）。返回取到的图标数；取出的 hIcon 由调用方 DestroyIcon。</summary>
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern uint ExtractIconEx(string lpszFile, int nIconIndex,
            out IntPtr phiconLarge, out IntPtr phiconSmall, uint nIcons);

        public const uint SHGFI_ICON = 0x000000100;
        public const uint SHGFI_LARGEICON = 0x000000000;
        public const uint SHGFI_SMALLICON = 0x000000001;
        public const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
        public const uint SHGFI_DISPLAYNAME = 0x000000200;

        [StructLayout(LayoutKind.Sequential)]
        public struct SHFILEINFO
        {
            public IntPtr hIcon;
            public int iIcon;
            public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
            public string szTypeName;
        }

        // ---- 桌面图标列表视图消息（仅 UI 线程、非拖放回调中使用，详见 DesktopIconPark） ----

        public const uint LVM_FIRST = 0x1000;
        public const uint LVM_GETITEMCOUNT = LVM_FIRST + 4;
        public const uint LVM_FINDITEM = LVM_FIRST + 13;
        public const uint LVM_SETITEMPOSITION = LVM_FIRST + 15;
        public const uint LVM_GETITEMPOSITION = LVM_FIRST + 16;
        public const uint LVM_GETITEMTEXT = LVM_FIRST + 45;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct LVFINDINFO
        {
            public uint flags;
            [MarshalAs(UnmanagedType.LPWStr)] public string psz;
            public IntPtr lParam;
            public POINT pt;
            public uint vkDirection;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct LVITEM
        {
            public uint mask;
            public int iItem;
            public int iSubItem;
            public uint state;
            public uint stateMask;
            public IntPtr pszText;
            public int cchTextMax;
            public int iImage;
            public IntPtr lParam;
        }

        [DllImport("user32.dll", EntryPoint = "SendMessageW", CharSet = CharSet.Unicode)]
        public static extern IntPtr SendMessageFind(IntPtr hWnd, uint msg, IntPtr wParam, ref LVFINDINFO lParam);

        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        public static extern IntPtr SendMessagePoint(IntPtr hWnd, uint msg, IntPtr wParam, ref POINT lParam);

        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        public static extern IntPtr SendMessagePtr(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "SendMessageW", CharSet = CharSet.Unicode)]
        public static extern IntPtr SendMessageItem(IntPtr hWnd, uint msg, IntPtr wParam, ref LVITEM lParam);

        public static void HideFromAltTab(Window window)
        {
            var helper = new WindowInteropHelper(window);
            var exStyle = GetWindowLong(helper.Handle, GWL_EXSTYLE);
            SetWindowLong(helper.Handle, GWL_EXSTYLE, new IntPtr(exStyle.ToInt64() | WS_EX_TOOLWINDOW));
        }

        /// <summary>摘掉 WS_MINIMIZEBOX。实测（Win10/11 真实 Win+D 探针）：Shell 的"显示桌面"
        /// 只最小化带标题栏且非 toolwindow 的窗口，无最小化钮的窗口一律跳过，
        /// 因此这一步让选区在系统层就不可能被最小化——即使拦截消息那条防线失效。
        /// 选区自身从不主动最小化，摘掉按钮无功能损失。</summary>
        public static void RemoveMinimizeBox(IntPtr hwnd)
        {
            var style = GetWindowLong(hwnd, GWL_STYLE);
            SetWindowLong(hwnd, GWL_STYLE, new IntPtr(style.ToInt64() & ~WS_MINIMIZEBOX));
        }

        // ---- 拖放消息的 UIPI 放行 ----
        // 进程以管理员（高完整性）运行时，UIPI 会拦截普通权限进程（资源管理器）
        // 发来的窗口消息，OLE 拖放因此失效（拖到窗口上光标显示禁止）。
        // 放行拖放链路的三条消息即可恢复（标准做法）：
        // WM_DROPFILES(0x0233)、WM_COPYDATA(0x004A)、WM_COPYGLOBALDATA(0x0049，OLE 内部用)

        private const uint WM_COPYGLOBALDATA = 0x0049;
        private const uint WM_COPYDATA = 0x004A;
        private const uint WM_DROPFILES = 0x0233;
        private const uint MSGFLT_ALLOW = 1;

        [DllImport("user32.dll")]
        private static extern bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint message, uint action, IntPtr pChangeFilterStruct);

        /// <summary>窗口接收拖放前调用：仅当进程以管理员运行时，把本窗口的
        /// 拖放相关消息设为允许来自低完整性进程。普通权限运行时不做任何事。</summary>
        public static void AllowDropMessagesWhenElevated(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                var principal = new System.Security.Principal.WindowsPrincipal(
                    System.Security.Principal.WindowsIdentity.GetCurrent());
                if (!principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
                    return;
                foreach (var msg in new[] { WM_DROPFILES, WM_COPYDATA, WM_COPYGLOBALDATA })
                    ChangeWindowMessageFilterEx(hwnd, msg, MSGFLT_ALLOW, IntPtr.Zero);
            }
            catch (Exception ex)
            {
                Trace.Dbg($"AllowDropMessagesWhenElevated failed: {ex.Message}");
            }
        }

        // ---- 进程完整性级别对比（UIPI 拖放拦截的精确判定） ----
        // 内置 Administrator 账户默认绕过 UAC，其启动的所有进程（含 Explorer）都是高完整性，
        // 此时拖入选区完全正常，不应警告。只有"本进程级别高于桌面 Shell（Explorer）"时，
        // UIPI 才真的会拦截从桌面拖放文件进来。

        private const int TOKEN_QUERY = 0x0008;
        private const int TOKEN_INTEGRITY_LEVEL = 25;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [DllImport("user32.dll")]
        private static extern IntPtr GetShellWindow();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr ProcessHandle, int DesiredAccess, out IntPtr TokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(IntPtr TokenHandle, int TokenInformationClass,
            IntPtr TokenInformation, uint TokenInformationLength, out uint ReturnLength);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern IntPtr GetSidSubAuthorityCount(IntPtr Sid);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern IntPtr GetSidSubAuthority(IntPtr Sid, uint SubAuthorityIndex);

        /// <summary>进程令牌完整性级别（Medium=0x2000、High=0x3000；取不到返回 0）。</summary>
        private static uint GetProcessIntegrityLevel(IntPtr process)
        {
            if (!OpenProcessToken(process, TOKEN_QUERY, out var token)) return 0;
            try
            {
                if (!GetTokenInformation(token, TOKEN_INTEGRITY_LEVEL, IntPtr.Zero, 0, out var len) || len == 0)
                    return 0;
                var buf = Marshal.AllocHGlobal((int)len);
                try
                {
                    if (!GetTokenInformation(token, TOKEN_INTEGRITY_LEVEL, buf, len, out _)) return 0;
                    var sid = Marshal.ReadIntPtr(buf);
                    var count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                    return (uint)Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1)));
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            finally { CloseHandle(token); }
        }

        /// <summary>桌面 Shell（Explorer）是否以低于当前进程的完整性运行——
        /// 即 UIPI 是否会真的拦截"从桌面拖放文件到本进程"。
        /// 两者同级（如内置 Administrator 账户下全都是高完整性）时返回 false，拖放正常。</summary>
        public static bool IsShellDropBlockedByUIPI()
        {
            try
            {
                var shellWnd = GetShellWindow();
                if (shellWnd == IntPtr.Zero) return true;
                GetWindowThreadProcessId(shellWnd, out uint pid);
                if (pid == 0) return true;
                var proc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (proc == IntPtr.Zero) return true;
                try
                {
                    var shellIl = GetProcessIntegrityLevel(proc);
                    var myIl = GetProcessIntegrityLevel(new IntPtr(-1)); // GetCurrentProcess 伪句柄
                    return myIl > shellIl;
                }
                finally { CloseHandle(proc); }
            }
            catch { return true; }
        }
    }
}
