using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using SoobooFences.Helpers;
using SoobooFences.Models;
using SoobooFences.Services;

namespace SoobooFences
{
    /// <summary>
    /// 选区窗口：自绘 Fences 风格。图标支持单击选中/Ctrl、Shift 多选、空白处框选、
    /// 拖动自由摆位（网格吸附）、F2 原地重命名、Delete 删除到回收站、原生右键菜单、
    /// 拖入收纳 / 拖出还原。
    /// </summary>
    public partial class FenceWindow : Window
    {
        private const double CellW = 73;   // 摆放网格单元宽（条目宽 71 + 水平间距 2）
        private const double CellH = 77;   // 摆放网格单元高（最高条目 75 + 垂直间距 2，实测校准）
        private const double ItemW = 71;
        // 条目高度自适应（单行名称 ~60，两行名称最高 75，实测校准值）：
        // 8(padding) + 36(图标) + 3(名称上边距) + 28(两行文字实际行高)
        private const double ItemH = 75;
        private const double DragThreshold = 5;
        // 边缘吸附：与其它选区的垂直/水平边自动对齐（物理像素，拖动与改尺寸共用）
        private const double SnapThresholdPx = 10;  // 吸附判定阈值
        private const double SnapGapPx = 4;         // 并排吸附留隙，与 PushOut/ClampResizeAgainstFences 的 4px 一致

        public FenceInfo FenceInfo { get; }

        // 图标拖动（摆位 / 拖出）
        private Point _itemDragStart;
        private readonly List<FenceItem> _dragItems = new();
        private readonly Dictionary<FenceItem, (double X, double Y)> _dragOrigins = new();
        private bool _itemDragging;
        /// <summary>指针相对条目左上角的实测偏移（GetCursorPos - PointToScreen，物理像素）</summary>
        private Point _dragCursorGrabOffset;
        /// <summary>接管时刻：图标本体实测屏幕位置 与 指针真值（后续移动按指针差值推算）</summary>
        private Point _dragBodyAtTakeover, _dragCursorAtTakeover;
        private bool _dragTakeoverActive;
        private bool _itemDragExited;      // 已转换为拖出选区
        private FenceItem? _pendingDragItem;
        private FenceItem? _dragSourceItem;

        // 空白框选
        private Point _bandStart;
        private bool _banding;

        public FenceWindow(FenceInfo info)
        {
            FenceInfo = info;
            InitializeComponent();
            DataContext = this;

            Title = info.Name;
            Left = info.X;
            Top = info.Y;
            Width = info.Width;
            Height = info.Height;

            Loaded += OnLoaded;
            LocationChanged += FenceWindow_LocationChanged;
            SizeChanged += FenceWindow_SizeChanged;
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Win32Api.HideFromAltTab(this);
            ApplyTheme(FenceManager.Instance.ResolveTheme(FenceInfo));
            // 还原启动前的锁定态（关闭缩放手柄命中）
            ApplyLockedState();
            StartDesktopCoverWatch();
            // 启动加速：停泊/对账/迁移/落盘挪到首帧之后——窗口先画出来，
            // 磁盘 IO 与 Shell 调用随后跟上。顺序安全：EnforceProFenceLimit 与
            // 孤儿自愈（ApplicationIdle，比 Background 更晚）只依赖窗口与条目列表。
            Dispatcher.BeginInvoke((Action)SyncWithDesktop,
                System.Windows.Threading.DispatcherPriority.Background);
            // 启动即贴底：选区默认就在所有应用之下（浮现/显示桌面态由同步逻辑接管）
            Dispatcher.BeginInvoke((Action)(() =>
            {
                var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (h != IntPtr.Zero && !_floating && !Win32Api.IsDesktopRaised()) SinkToBottom(h);
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            // 管理员运行时放行来自普通权限 Explorer 的拖放消息（否则光标显示禁止、无法拖入）
            Win32Api.AllowDropMessagesWhenElevated(hwnd);
            // 摘掉最小化钮：Win+D 只最小化「带标题栏且非 toolwindow」的窗口（见 WndProcAntiMinimize）
            Win32Api.RemoveMinimizeBox(hwnd);
            // Win+D / Win+M 免疫（见 WndProcAntiMinimize）
            System.Windows.Interop.HwndSource.FromHwnd(hwnd)?.AddHook(WndProcAntiMinimize);
        }

        /// <summary>Win+D（显示桌面）/ Win+M（全部最小化）免疫。
        /// 选区是桌面的视觉替代（桌面原图标已隐藏），不能被系统的"显示桌面"从桌面上去掉。
        /// 三道防线：①选区是 WindowStyle=None 的无边框弹窗且带 WS_EX_TOOLWINDOW（HideFromAltTab）——
        /// 实测 Shell 只最小化带标题栏的普通窗口，这类窗口被整体跳过；②摘掉 WS_MINIMIZEBOX
        /// （RemoveMinimizeBox），无最小化钮的窗口同样被跳过；③万一仍收到最小化（Win+M 等），
        /// SC_MINIMIZE 吞掉、SIZE_MINIMIZED 立即恢复。本程序从不主动最小化选区，
        /// 因此任何最小化都来自外部，一律拒绝。Win+D 的主路径其实是"抬高桌面层"而非最小化，
        /// 由 SyncDesktopCover 处理。</summary>
        private IntPtr WndProcAntiMinimize(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_SYSCOMMAND = 0x0112;
            const int SC_MINIMIZE = 0xF020;
            const int WM_SIZE = 0x0005;
            const int SIZE_MINIMIZED = 1;
            if (msg == WM_SYSCOMMAND && (wParam.ToInt32() & 0xFFF0) == SC_MINIMIZE)
            {
                // Win+M 走这条：直接吞掉
                Helpers.Trace.Dbg("anti-minimize: 吞掉 SC_MINIMIZE");
                handled = true;
                return IntPtr.Zero;
            }
            if (msg == WM_SIZE && wParam.ToInt32() == SIZE_MINIMIZED)
            {
                // Win+D 走 ShowWindow(SW_MINIMIZE)，不经过 SYSCOMMAND：异步恢复，避免重入
                Helpers.Trace.Dbg("anti-minimize: SIZE_MINIMIZED，恢复 Normal");
                Dispatcher.BeginInvoke((Action)(() =>
                {
                    if (WindowState == WindowState.Minimized)
                        WindowState = WindowState.Normal;
                }));
            }
            return IntPtr.Zero;
        }

        private System.Windows.Threading.DispatcherTimer? _desktopCoverTimer;

        /// <summary>Win+Space 浮现中：置顶/沉底由手势接管，轮询不干预。</summary>
        private bool _floating;

        private void StartDesktopCoverWatch()
        {
            if (_desktopCoverTimer != null) return;
            _desktopCoverTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(40)
            };
            _desktopCoverTimer.Tick += (_, _) => SyncDesktopCover();
            _desktopCoverTimer.Start();
            // 定时器持有本窗口引用，窗口关闭必须停掉，否则选区删掉后仍会空转
            // （40ms 是无 Win 键参与的触发路径——任务栏"显示桌面"按钮、鼠标手势——的兜底）
            Closed += (_, _) =>
            {
                _desktopCoverTimer?.Stop();
                _desktopCoverTimer = null;
            };
        }

        /// <summary>Win+D（显示桌面）免疫：让选区在"显示桌面"期间仍留在桌面上，其余时间保持普通层。
        /// 真实机制：Shell 不是最小化选区，而是把桌面宿主（Progman）抬到所有普通窗口之上——
        /// **普通窗口此时必然被盖住，唯一办法是临时置顶**（选区是 ShowInTaskbar=False 的 WPF 窗口，
        /// 被隐藏 owner 钉住 z 序，实测 SetWindowPos(HWND_TOP) 对它返回成功但位置不变，抬 z 序无效）。
        /// 期望状态由 Win32Api.IsDesktopRaised（O(1)：Progman 是否仍是最后一个顶层窗口）决定，
        /// 实际状态直接读窗口自身的 WS_EX_TOPMOST——不缓存状态，避免"标记残留 → 该置顶时不动、
        /// 该取消时不取消"。</summary>
        public void SyncDesktopCover()
        {
            try
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero) return;

                // Win+Space 浮现期间由手势托管；若手势状态残留（Win/Space 都没按着却仍是浮现中）则自愈
                if (_floating && !Win32Api.IsWinPressed && !Win32Api.IsSpacePressed)
                {
                    _floating = false;
                    Helpers.Trace.Dbg("desktop-cover: 浮现状态残留，已重置");
                }
                if (_floating)
                {
                    // 浮动期间持续看护置顶：按下那一刻只设一次不牢靠——实测 SetWindowPos(HWND_TOPMOST)
                    // 会返回成功而样式位未生效（连三轮兜底都不行），该选区整段按住期间都停在下面，
                    // 表现为"这次浮现它没置顶"。掉了就补，补不动会让 SetTopmost 自己打失败日志。
                    if (!Win32Api.IsTopMostWindow(hwnd)) SetTopmost(true);
                    return;
                }

                bool raised = Win32Api.IsDesktopRaised();
                if (Win32Api.IsTopMostWindow(hwnd) == raised) return;   // 实际状态与期望一致
                ApplyDesktopTopmost(raised);
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"desktop-cover failed: {ex.Message}");
            }
        }

        /// <summary>Win+D 等 z 序变动的瞬间把同步拉到 12ms 档跑一小段：桌面翻转后置顶只需一次 API
        /// （实测 16ms 内成功），瓶颈是"发现翻转"——常驻轮询 100ms，前台事件在"第二下 Win+D 后
        /// 前台落回选区自己"时不产生。</summary>
        public void PulseDesktopSync(int durationMs = 1500)
        {
            if (_pulseTimer == null)
            {
                _pulseTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(12)
                };
                _pulseTimer.Tick += (_, _) =>
                {
                    if (Environment.TickCount64 >= _pulseUntil)
                    {
                        _pulseTimer.Stop();
                        return;
                    }
                    SyncDesktopCover();
                };
                Closed += (_, _) =>
                {
                    _pulseTimer?.Stop();
                    _pulseTimer = null;
                };
            }
            _pulseUntil = Environment.TickCount64 + durationMs;
            if (!_pulseTimer.IsEnabled) _pulseTimer.Start();
            SyncDesktopCover();   // 先立刻试一次：翻转已完成时零延迟
        }

        private System.Windows.Threading.DispatcherTimer? _pulseTimer;
        private long _pulseUntil;
        /// <summary>置顶失败日志限流：同步档 12ms 一次，持续失败会刷满 trace。</summary>
        private long _lastTopmostFailLogAt;

        private void ApplyDesktopTopmost(bool top)
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (top)
            {
                SetTopmost(true);
                Helpers.Trace.Dbg($"desktop-cover: 显示桌面态，选区置顶 (os={Win32Api.IsTopMostWindow(hwnd)})");
            }
            else
            {
                SetTopmost(false);
                SinkToBottom(hwnd);
                Helpers.Trace.Dbg($"desktop-cover: 桌面已落回，取消置顶 (os={Win32Api.IsTopMostWindow(hwnd)})");
            }
        }

        /// <summary>置顶/取消置顶：先走 Win32 的 HWND_TOPMOST/HWND_NOTOPMOST；实测偶发"调用返回成功但
        /// 样式位没变"（尤其窗口是当前前台、或刚被 SetWindowPos 插到别的窗口之下时），
        /// 所以补一条直接改 WS_EX_TOPMOST 样式位的兜底。最后同步 WPF 的 Topmost 属性，
        /// 否则 WPF 内部状态与实际样式位不一致时它的 setter 会认为"值没变"而空转。</summary>
        public void SetTopmost(bool on)
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && Win32Api.IsTopMostWindow(hwnd) != on)
            {
                const uint flags = Win32Api.SWP_NOMOVE | Win32Api.SWP_NOSIZE | Win32Api.SWP_NOACTIVATE;
                bool ok = Win32Api.SetWindowPos(hwnd, on ? Win32Api.HWND_TOPMOST : Win32Api.HWND_NOTOPMOST,
                    0, 0, 0, 0, flags);
                bool after1 = Win32Api.IsTopMostWindow(hwnd);
                bool logNow = after1 == on || Environment.TickCount64 - _lastTopmostFailLogAt > 1000;
                if (after1 == on)
                {
                    Helpers.Trace.Dbg($"SetTopmost({on}) 一次生效");
                }
                else if (logNow)
                {
                    _lastTopmostFailLogAt = Environment.TickCount64;
                    Helpers.Trace.Dbg($"SetTopmost({on}) ①未生效 ok={ok} err={System.Runtime.InteropServices.Marshal.GetLastWin32Error()} os={after1} iconic={Win32Api.IsIconicWindow(hwnd)} vis={IsVisible}");
                }

                if (after1 != on)
                {
                    var ex = Win32Api.GetWindowLong(hwnd, Win32Api.GWL_EXSTYLE).ToInt64();
                    var want = on ? ex | Win32Api.WS_EX_TOPMOST : ex & ~(long)Win32Api.WS_EX_TOPMOST;
                    Win32Api.SetWindowLong(hwnd, Win32Api.GWL_EXSTYLE, new IntPtr(want));
                    Win32Api.SetWindowPos(hwnd, on ? Win32Api.HWND_TOPMOST : Win32Api.HWND_NOTOPMOST,
                        0, 0, 0, 0, flags | Win32Api.SWP_FRAMECHANGED);
                }

                // ③ 先离开"紧贴桌面之下"的相邻位置再置顶：实测刚被 Shell 抬起的桌面压在选区之上时，
                // 前两条都会被系统挡掉（返回成功但位被抹掉），挪一下位置再设就能生效
                if (on && Win32Api.IsTopMostWindow(hwnd) != on)
                {
                    Win32Api.SetWindowPos(hwnd, Win32Api.HWND_BOTTOM, 0, 0, 0, 0, flags);
                    Win32Api.SetWindowPos(hwnd, Win32Api.HWND_TOPMOST, 0, 0, 0, 0, flags);
                }

                if (logNow && Win32Api.IsTopMostWindow(hwnd) != on)
                {
                    Helpers.Trace.Dbg($"SetTopmost({on}) 兜底后仍未生效 os={Win32Api.IsTopMostWindow(hwnd)}");
                }
            }
            if (Topmost != on) Topmost = on;
        }

        /// <summary>把窗口压到 z 序最底（紧贴桌面、位于所有应用之下）。
        /// 不用"插到当前前台应用之下"——多窗口堆叠时那只沉一层，仍会压住更下层的应用
        /// （用户报"第二次 Win+D 后选区在底层应用之上"）。选区在非浮现时刻一律在全部应用之下。</summary>
        private static void SinkToBottom(IntPtr hwnd)
        {
            Win32Api.SetWindowPos(hwnd, Win32Api.HWND_BOTTOM, 0, 0, 0, 0,
                Win32Api.SWP_NOMOVE | Win32Api.SWP_NOSIZE | Win32Api.SWP_NOACTIVATE);
            Helpers.Trace.Dbg("desktop-cover: 落点压到 z 序最底（所有应用之下）");
        }

        /// <summary>把本窗口压到 z 序最底，供托盘"显示选区"使用。
        /// 必须显式压底：WPF 的 Show() 会把窗口设为前台窗口（z 序上压在所有应用之上），
        /// 只有压回最底才能保持"除 Win+Space 浮现外，选区始终在所有应用之下"。</summary>
        public void DropToBottom()
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero) SinkToBottom(hwnd);
        }

        public void ApplyTheme(FenceTheme theme)
        {
            try
            {
                OuterBorder.Background = FenceTheme.MakeBrush(theme.FenceBackground, theme.FenceBackgroundOpacity);
                OuterBorder.BorderBrush = FenceTheme.MakeBrush(theme.BorderColor, theme.BorderOpacity);
                OuterBorder.BorderThickness = new Thickness(theme.BorderThickness);
                OuterBorder.CornerRadius = new CornerRadius(theme.BorderCornerRadius);
                TitleBarBorder.Background = FenceTheme.MakeBrush(theme.TitleBackground, theme.TitleBackgroundOpacity);
                TitleText.Foreground = FenceTheme.MakeBrush(theme.TitleForeground, 1.0);
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"ApplyTheme failed: {ex.Message}");
            }
        }

        private void ThemeConfigMenu_Click(object sender, RoutedEventArgs e)
        {
            // 不设 Owner：owner 是恒定压到 z 序最底的选区，owned 弹窗被系统钉在其正上方＝所有应用之下
            var dlg = new ThemeConfigWindow(this);
            dlg.ShowDialog();
        }

        // ---------- 位置 / 尺寸持久化 ----------

        // 本次拖动起点（DragMove 前记录）：松手时按总位移方向做重叠推离
        private Point _moveDragOrigin;
        private bool _moveDragging;
        // 手动拖动（替代 Window.DragMove，避免分层窗口首帧模态+合成卡顿）
        private bool _manualMove;
        private Point _moveStartCursorPx;
        private Rect _moveStartRectPx;
        // 尺寸调整中（n/w 手柄会改 Top/Left 触发 LocationChanged，期间必须放行不干预）
        private bool _resizing;
        // 本次尺寸调整开始前的矩形（新越过判定基准）
        private Rect _resizeOriginRect;
        // 位置归位/钳制期间禁止 LocationChanged 的防重叠弹回（避免连锁复位）
        private bool _suppressLocationGuard;

        /// <summary>
        /// 用物理像素强制校正窗口位置尺寸（绕过 WPF 的多屏 DIU 映射）。
        /// RDP 显示配置变化后 WPF 的监视器 DPI 缓存可能过期（实测把 100% 的
        /// 右屏当成 150%），DIU 位置会被映射到错误的物理坐标——此方法直接
        /// 以物理像素落位，不受缓存影响。
        /// </summary>
        public void ForcePhysicalPlacement(double xPx, double yPx, double wPx, double hPx)
        {
            _suppressLocationGuard = true;
            try
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero) return;
                Win32Api.SetWindowPos(hwnd, IntPtr.Zero,
                    (int)Math.Round(xPx), (int)Math.Round(yPx),
                    (int)Math.Round(wPx), (int)Math.Round(hPx),
                    Win32Api.SWP_NOZORDER | Win32Api.SWP_NOACTIVATE);
                // 不回写 Left/Top：若 WPF 的缩放认知本身是错的（缓存过期），
                // 除以它的 scale 会再次引入错误换算。WPF 会从 WM_MOVE/WM_SIZE
                // 消息自动同步内部位置缓存
            }
            finally
            {
                _suppressLocationGuard = false;
            }
        }

        internal void SyncLogicalAfterPhysical(double xPx, double yPx, double wPx, double hPx, double scale)
        {
            _suppressLocationGuard = true;
            try
            {
                Left = xPx / scale;
                Top = yPx / scale;
                Width = wPx / scale;
                Height = hPx / scale;
                FenceInfo.X = Left;
                FenceInfo.Y = Top;
                FenceInfo.Width = Width;
                FenceInfo.Height = Height;
            }
            finally { _suppressLocationGuard = false; }
        }

        private void FenceWindow_LocationChanged(object? sender, EventArgs e)
        {
            if (_resizing || _suppressLocationGuard) return;

            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            double scale = 1.0;
            if (hwnd != IntPtr.Zero)
            {
                scale = Win32Api.GetWindowScale(hwnd);
                if (scale <= 0) scale = DpiHelper.DeviceScale(this);
            }
            else scale = DpiHelper.DeviceScale(this);
            if (scale <= 0) scale = 1.0;
            var newPos = new Point(Left, Top);
            var size = new Size(Width, Height);
            // 优先走物理像素钳位，避免 WPF 缓存把 DIU 映射到错的显示器
            Point constrained;
            if (hwnd != IntPtr.Zero && Win32Api.GetWindowRect(hwnd, out var curRect))
            {
                var wa = Win32Api.GetMonitorWorkingArea(hwnd);
                int curWpx = curRect.Right - curRect.Left;
                int curHpx = curRect.Bottom - curRect.Top;
                int leftPx = (int)Math.Round(newPos.X * scale);
                int topPx = (int)Math.Round(newPos.Y * scale);
                int clampedLeftPx = Math.Max(wa.Left, Math.Min(leftPx, wa.Right - curWpx));
                int clampedTopPx = Math.Max(wa.Top, Math.Min(topPx, wa.Bottom - curHpx));
                constrained = new Point(clampedLeftPx / scale, clampedTopPx / scale);
            }
            else
            {
                constrained = ScreenService.ConstrainToWorkingArea(newPos, size, scale);
            }

            if (_moveDragging)
            {
                // 手动拖动期：窗口已由 SetWindowPos 驱动，此处不再二次设置 Left/Top
                // 避免与系统移动打架产生首帧抖动
                return;
            }

            if (!FenceManager.Instance.WouldOverlap(this, new Rect(constrained, size)))
            {
                Helpers.Trace.Dbg($"LocChanged: ok ({Left:F0},{Top:F0}) -> ({constrained.X:F0},{constrained.Y:F0}) scale={scale:F2}");
                Left = constrained.X;
                Top = constrained.Y;
                FenceInfo.X = constrained.X;
                FenceInfo.Y = constrained.Y;
                FenceManager.Instance.Save();
            }
            else
            {
                Helpers.Trace.Dbg($"LocChanged: overlap at ({Left:F0},{Top:F0}) -> snapback ({FenceInfo.X:F0},{FenceInfo.Y:F0})");
                Left = FenceInfo.X;
                Top = FenceInfo.Y;
            }
        }

        /// <summary>拖动结束后：与其它选区重叠则推到越过那侧的外侧（留 4px）。</summary>
        private void ResolveOverlapAfterDrag(double deltaX, double deltaY)
        {
            var scale = DpiHelper.DeviceScale(this);
            var size = new Size(Width, Height);
            var rect = new Rect(new Point(Left, Top), size);

            // 方向优先级：①按拖动方向"回到来处"的外侧 ②反向 ③重叠最浅方向。
            // 首选方向可能没有空间（推离目标落在工作区外），故逐个试探。
            var attempts = new[] { (deltaX, deltaY), (-deltaX, -deltaY), (0d, 0d) };
            foreach (var (tryDx, tryDy) in attempts)
            {
                var pushed = FenceManager.Instance.PushOut(this, rect, tryDx, tryDy);
                if (pushed == null) return; // 与其它选区无重叠

                // 推离目标先钳回工作区再判定：贴边（如顶边外的 -2px）时目标必然越界，
                // 此时钳位修正坐标属正常，采纳与否只看钳回后是否还与别的选区相交。
                var pos = ScreenService.ConstrainToWorkingArea(
                    new Point(pushed.Value.X, pushed.Value.Y), size, scale);
                if (FenceManager.Instance.WouldOverlap(this, new Rect(pos, size))) continue;

                // 落点设置期间禁止 LocationChanged 的防重叠弹回（避免连锁复位）
                _suppressLocationGuard = true;
                try
                {
                    Left = pos.X;
                    Top = pos.Y;
                }
                finally
                {
                    _suppressLocationGuard = false;
                }
                FenceInfo.X = pos.X;
                FenceInfo.Y = pos.Y;
                return;
            }

            Helpers.Trace.Dbg(
                $"ResolveOverlap: 三个方向均无空间 rect=({rect.X:F0},{rect.Y:F0},{rect.Width:F0}x{rect.Height:F0}) delta=({deltaX:F0},{deltaY:F0})");
        }

        private void FenceWindow_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            FenceInfo.Width = Width;
            FenceInfo.Height = Height;
            if (Mouse.LeftButton != MouseButtonState.Pressed)
                FenceManager.Instance.Save();
        }

        public void SetFloating(bool floating)
        {
            // Win+Space 手势接管置顶/沉底：期间显示桌面同步让位，避免两者互相拉扯
            _floating = floating;
            SetTopmost(floating);
            if (floating)
            {
                // 只置顶，不 Activate/Focus：浮现不需要前台身份，抢前台会让当前应用失焦
            }
            else
            {
                // 真正沉底：仅取消 Topmost 时窗口仍停在普通层顶端（依旧盖着其它应用），
                // 必须显式压到 Z 序底部（紧贴桌面、位于所有应用窗口之下）
                var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    Win32Api.SetWindowPos(hwnd, Win32Api.HWND_BOTTOM, 0, 0, 0, 0,
                        Win32Api.SWP_NOMOVE | Win32Api.SWP_NOSIZE | Win32Api.SWP_NOACTIVATE);
                    // 沉底同时取消仍在打开的右键菜单（浮层期间弹出的菜单不应残留）
                    Win32Api.PostMessage(hwnd, Win32Api.WM_CANCELMODE, IntPtr.Zero, IntPtr.Zero);
                }
                var titleMenu = TitleBarBorder.ContextMenu; // WPF 标题栏菜单
                if (titleMenu != null) titleMenu.IsOpen = false;
            }
        }

        // ---------- 锁定 ----------

        /// <summary>Pro 未确认（断网/启动刷新未完成）期间的运行时冻结位，不落盘。
        /// 与 FenceInfo.Locked 分离：用户自己的锁定态照旧持久化，Pro 确认后清掉此位即还原。</summary>
        public bool ProLocked { get; set; }

        /// <summary>有效锁定 = 用户锁定 或 Pro 冻结。拖动/缩放/菜单文案一律看这个。</summary>
        public bool IsEffectivelyLocked => FenceInfo.Locked || ProLocked;

        /// <summary>切换当前选区锁定态，并同步托盘菜单文案。</summary>
        public void LockToggleMenu_Click(object sender, RoutedEventArgs e)
        {
            // Pro 未确认期间选区被冻结：解锁需先升级或恢复联网校验
            if (ProLocked)
            {
                AuthService.ShowProWall();
                return;
            }
            SetLocked(!FenceInfo.Locked);
        }

        /// <summary>菜单打开时刷新"锁定选区/解锁选区"文案。</summary>
        public void FenceContextMenu_Opened(object? sender, RoutedEventArgs e)
        {
            if (sender is ContextMenu menu &&
                menu.Items.OfType<MenuItem>().FirstOrDefault(m => Equals(m.Tag, "lock-toggle")) is MenuItem mi)
                mi.Header = IsEffectivelyLocked ? "解锁选区" : "锁定选区";
        }

        /// <summary>设置锁定态并应用 UI 效果 + 落盘 + 刷新托盘。</summary>
        public void SetLocked(bool locked)
        {
            FenceInfo.Locked = locked;
            ApplyLockedState();
            FenceManager.Instance.Save();
            AppBootstrapper.RebuildTrayMenu();
        }

        /// <summary>
        /// 应用锁定态的 UI 效果：关闭尺寸调整手柄命中测试——手柄收不到鼠标事件，
        /// 光标悬停边框不再显示拖动尺寸光标。拖动由 TitleBar 按下处拦截。
        /// </summary>
        public void ApplyLockedState()
        {
            SetResizeThumbsHitTest(!IsEffectivelyLocked);
        }

        // ---------- 标题栏 ----------

        // 标题栏内联重命名
        private bool _isTitleEditing;

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_isTitleEditing) { CommitTitleRename(true); return; }
            CommitActiveEdit();
            if (e.ClickCount == 2)
            {
                BeginTitleRename();
                return;
            }

            // 锁定态禁止拖动移动（双击重命名已放行）
            if (IsEffectivelyLocked) { e.Handled = true; return; }

            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            Win32Api.GetCursorPos(out var cpt);
            if (!Win32Api.GetWindowRect(hwnd, out var rc)) return;

            _moveDragOrigin = new Point(Left, Top);
            _moveStartCursorPx = new Point(cpt.X, cpt.Y);
            _moveStartRectPx = new Rect(rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top);

            _manualMove = true;
            _moveDragging = true;
            _suppressLocationGuard = true;
            SetResizeThumbsHitTest(false);
            TitleBarBorder.CaptureMouse();
            e.Handled = true;
        }

        private void TitleBar_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_manualMove) return;
            if (e.LeftButton != MouseButtonState.Pressed) return;

            Win32Api.GetCursorPos(out var cpt);
            int dx = cpt.X - (int)_moveStartCursorPx.X;
            int dy = cpt.Y - (int)_moveStartCursorPx.Y;

            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            int newLeft = (int)_moveStartRectPx.X + dx;
            int newTop = (int)_moveStartRectPx.Y + dy;
            int w = (int)_moveStartRectPx.Width;
            int h = (int)_moveStartRectPx.Height;

            // 边缘吸附：与其它选区的垂直/水平边自动对齐（同坐标对齐或并排留 4px）
            var (snapDx, snapDy) = ComputeMoveSnapDelta(newLeft, newTop, w, h);
            newLeft += snapDx;
            newTop += snapDy;

            // 跨屏拖动：只要候选矩形与任一显示器有交集就放行（允许整窗拖到另一块屏）。
            // 旧逻辑按"当前屏工作区"钳位——窗口还压在本屏上时 nearest monitor 就是本屏，
            // 右/下缘永远被锁在本屏边线上，导致选区无法拖去副屏。
            // 仅当候选完全脱离所有显示器时，钳回光标当前所在屏的工作区（防拖丢）。
            var candidate = new Rect(newLeft, newTop, w, h);
            if (!ScreenService.IsRectVisibleOnAnyScreen(candidate))
            {
                var wa = Win32Api.GetMonitorWorkingArea(hwnd);
                newLeft = Math.Max(wa.Left, Math.Min(newLeft, wa.Right - w));
                newTop = Math.Max(wa.Top, Math.Min(newTop, wa.Bottom - h));
            }

            Win32Api.SetWindowPos(hwnd, IntPtr.Zero, newLeft, newTop, 0, 0,
                Win32Api.SWP_NOSIZE | Win32Api.SWP_NOZORDER | Win32Api.SWP_NOACTIVATE);
            // 拖动期间绝不写 Left/Top：WPF 的 Left/Top setter 会按它"当前"监视器 DPI
            // 反向 SetWindowPos。同屏时与缩放缓存一致是幂等的；跨屏瞬间 WPF 的 DPI
            // 已切到目标屏，而这里若除以按下时缓存的源屏 scale，WPF 会把窗口踢到
            // scale 倍远处（跨屏漂移的根因）。物理位置以 SetWindowPos 为唯一驱动，
            // WPF 从 WM_WINDOWPOSCHANGED 自动同步内部缓存；DIU 回写在 FinishManualMove。
        }

        private void TitleBar_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_manualMove) return;
            FinishManualMove();
        }

        private void FinishManualMove()
        {
            if (!_manualMove) return;
            try { TitleBarBorder.ReleaseMouseCapture(); } catch { }
            _manualMove = false;
            _moveDragging = false;

            // 拖动期间未写 Left/Top（防跨屏 DPI 踢飞），松手时以物理真值回写。
            // scale 取窗口当前实时 DPI——跨屏后系统已把它换成落点屏的真实缩放。
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && Win32Api.GetWindowRect(hwnd, out var finalRc))
            {
                double s = Win32Api.GetWindowScale(hwnd);
                if (s <= 0) s = 1.0;
                _suppressLocationGuard = true;
                try
                {
                    Left = finalRc.Left / s;
                    Top = finalRc.Top / s;
                }
                finally { _suppressLocationGuard = false; }
                FenceInfo.X = Left;
                FenceInfo.Y = Top;
            }
            _suppressLocationGuard = false;
            // 按当前锁定态恢复（拖动期间若被 Pro 冻结，不能无条件放回可缩放）
            SetResizeThumbsHitTest(!IsEffectivelyLocked);
            ResolveOverlapAfterDrag(Left - _moveDragOrigin.X, Top - _moveDragOrigin.Y);
            FenceManager.Instance.Save();
            System.Windows.Input.Mouse.OverrideCursor = null;
            Cursor = null;
            Dispatcher.BeginInvoke((Action)(() => System.Windows.Input.Mouse.UpdateCursor()), System.Windows.Threading.DispatcherPriority.Input);
        }

        /// <summary>弹窗期间恢复选区输入。本进程的模态弹窗会禁用其它窗口：
        /// MessageBox 禁用"当时活动的那一个"，WPF 的 ShowDialog 禁用本进程全部其它窗口。
        /// 被禁用的窗口收不到任何鼠标输入——表现为"弹窗一出现，选区就点不动、拖不动、图标打不开"。
        /// 选区是桌面级 UI，不该被应用内弹窗锁死，故把 enabled 恢复（实测恢复后不会被重新禁用）。
        /// 锁定功能走 IsHitTestVisible，与此无关。</summary>
        public void EnsureInteractive()
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero || !IsVisible) return;
            if (Win32Api.IsWindowEnabled(hwnd)) return;

            Win32Api.EnableWindow(hwnd, true);
            if (!IsEnabled) IsEnabled = true;

            if (Environment.TickCount64 - _lastModalGuardLogAt > 1000)
            {
                _lastModalGuardLogAt = Environment.TickCount64;
                Helpers.Trace.Dbg("modal-guard: 弹窗禁用了选区输入，已恢复 enabled");
            }
        }

        private long _lastModalGuardLogAt;   // 恢复日志限流（避免反复禁用时刷屏）

        protected override void OnDeactivated(EventArgs e)
        {
            base.OnDeactivated(e);
            // 切换到其他程序时提交重命名（与原生一致）
            CommitActiveEdit();
            if (_isTitleEditing) CommitTitleRename(true);
            // 失活后贴回最底：用户操作过选区（点它/改尺寸）之后，它不该继续停在应用之上
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero && !_floating && !Win32Api.IsDesktopRaised())
                Dispatcher.BeginInvoke((Action)(() => SinkToBottom(hwnd)),
                    System.Windows.Threading.DispatcherPriority.Background);
        }

        private void BeginTitleRename()
        {
            CommitActiveEdit();
            _isTitleEditing = true;
            TitleText.Visibility = Visibility.Collapsed;
            TitleEdit.Text = FenceInfo.Name;
            TitleEdit.Visibility = Visibility.Visible;
        }

        private void CommitTitleRename(bool save)
        {
            if (!_isTitleEditing) return;
            _isTitleEditing = false;
            TitleEdit.Visibility = Visibility.Collapsed;
            TitleText.Visibility = Visibility.Visible;
            if (!save) { Focus(); return; }
            var newName = (TitleEdit.Text ?? string.Empty).Trim();
            if (newName.Length == 0 || newName == FenceInfo.Name) { Focus(); return; }
            FenceInfo.Name = newName;
            Title = newName;
            FenceManager.Instance.Save();
            Focus();
        }

        private void TitleEdit_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (sender is System.Windows.Controls.TextBox box && box.IsVisible)
            {
                box.Dispatcher.BeginInvoke((Action)(() =>
                {
                    box.Focus();
                    box.SelectAll();
                }), System.Windows.Threading.DispatcherPriority.Input);
            }
        }

        private void TitleEdit_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Enter)
            {
                e.Handled = true;
                CommitTitleRename(true);
            }
            else if (e.Key == System.Windows.Input.Key.Escape)
            {
                e.Handled = true;
                CommitTitleRename(false);
            }
        }

        private void TitleEdit_LostFocus(object sender, RoutedEventArgs e)
        {
            CommitTitleRename(true);
        }

        private void RenameFence() => BeginTitleRename();

        private void RenameMenuItem_Click(object sender, RoutedEventArgs e) => BeginTitleRename();

        private void CloseMenuItem_Click(object sender, RoutedEventArgs e) => FenceManager.Instance.Remove(this);

        // ---------- 边缘吸附（拖动 / 改尺寸） ----------

        /// <summary>其它选区的物理像素矩形（GetWindowRect 实测，混合 DPI 下不依赖 WPF 换算；
        /// 不按 IsVisible 过滤——隐藏仅是临时视觉状态，占位仍参与对齐）。</summary>
        private List<Rect> GetOtherFenceRectsPx()
        {
            var list = new List<Rect>();
            foreach (var w in FenceManager.Instance.Windows)
            {
                if (ReferenceEquals(w, this)) continue;
                try
                {
                    var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
                    if (hwnd != IntPtr.Zero && Win32Api.GetWindowRect(hwnd, out var rc))
                    {
                        int rw = rc.Right - rc.Left, rh = rc.Bottom - rc.Top;
                        if (rw > 0 && rh > 0)
                            list.Add(new Rect(rc.Left, rc.Top, rw, rh));
                    }
                }
                catch { /* 窗口未初始化等，跳过 */ }
            }
            return list;
        }

        /// <summary>value 在阈值内吸附到 targets 中最近的一个；无近邻原样返回。</summary>
        private static int SnapToNearest(int value, double[] targets)
        {
            double best = value, bestDist = SnapThresholdPx;
            foreach (var t in targets)
            {
                double d = Math.Abs(t - value);
                if (d < bestDist) { bestDist = d; best = t; }
            }
            return (int)Math.Round(best);
        }

        /// <summary>
        /// 拖动吸附：本选区四条边在阈值内对齐其它选区的边，返回吸附后的位置修正量。
        /// 候选：左对左/右对右（同坐标对齐），左贴对方右、右贴对方左（并排留 4px），
        /// 垂直方向同理。同坐标对齐若压在对方上方，松手仍由 PushOut 按既有规则推离。
        /// </summary>
        private (int dx, int dy) ComputeMoveSnapDelta(int newLeft, int newTop, int w, int h)
        {
            double bestX = 0, bestXDist = SnapThresholdPx;
            double bestY = 0, bestYDist = SnapThresholdPx;

            foreach (var o in GetOtherFenceRectsPx())
            {
                // 垂直边（X 方向）：本窗口左缘的吸附目标
                foreach (var target in new[] { o.Left, o.Right + SnapGapPx, o.Left - SnapGapPx - w, o.Right - w })
                {
                    double d = Math.Abs(target - newLeft);
                    if (d < bestXDist) { bestXDist = d; bestX = target - newLeft; }
                }
                // 水平边（Y 方向）：本窗口上缘的吸附目标
                foreach (var target in new[] { o.Top, o.Bottom + SnapGapPx, o.Top - SnapGapPx - h, o.Bottom - h })
                {
                    double d = Math.Abs(target - newTop);
                    if (d < bestYDist) { bestYDist = d; bestY = target - newTop; }
                }
            }
            return ((int)Math.Round(bestX), (int)Math.Round(bestY));
        }

        /// <summary>
        /// 改尺寸吸附：只吸附本次拖动的边（东手柄吸附右缘、西手柄吸附左缘……）。
        /// 该方向区间与对方相交（会真重叠）→ 吸附到相邻边（并排留 4px，
        /// 与 ClampResizeAgainstFences 的钳制间隙一致，松手不会被再拉开）；
        /// 不相交（上下/左右错开摆放）→ 吸附到同侧边（右对右、底对底，等宽/等高对齐）。
        /// 吸附结果仍保证最小宽高。
        /// </summary>
        private void ApplyResizeSnap(string dir, List<Rect> others,
            ref int newLeft, ref int newTop, ref int newRight, ref int newBottom, int minWpx, int minHpx)
        {
            foreach (var o in others)
            {
                bool vertIntersect = newTop < o.Bottom && newBottom > o.Top;
                bool horizIntersect = newLeft < o.Right && newRight > o.Left;

                if (dir.Contains('e'))
                {
                    int t = vertIntersect
                        ? SnapToNearest(newRight, new[] { o.Left - SnapGapPx })
                        : SnapToNearest(newRight, new[] { o.Right, o.Left - SnapGapPx });
                    if (t - newLeft >= minWpx) newRight = t;
                }
                if (dir.Contains('w'))
                {
                    int t = vertIntersect
                        ? SnapToNearest(newLeft, new[] { o.Right + SnapGapPx })
                        : SnapToNearest(newLeft, new[] { o.Left, o.Right + SnapGapPx });
                    if (newRight - t >= minWpx) newLeft = t;
                }
                if (dir.Contains('s'))
                {
                    int t = horizIntersect
                        ? SnapToNearest(newBottom, new[] { o.Top - SnapGapPx })
                        : SnapToNearest(newBottom, new[] { o.Bottom, o.Top - SnapGapPx });
                    if (t - newTop >= minHpx) newBottom = t;
                }
                if (dir.Contains('n'))
                {
                    int t = horizIntersect
                        ? SnapToNearest(newTop, new[] { o.Bottom + SnapGapPx })
                        : SnapToNearest(newTop, new[] { o.Top, o.Bottom + SnapGapPx });
                    if (newBottom - t >= minHpx) newTop = t;
                }
            }
        }

        // ---------- 选中与框选 ----------

        private void SetSelection(IEnumerable<FenceItem> items)
        {
            foreach (var it in FenceInfo.Items)
                it.IsSelected = false;
            foreach (var it in items)
                it.IsSelected = true;
        }

        /// <summary>清除本选区图标的选中态（点在选区之外时由全局鼠标钩子调用）。</summary>
        public void ClearItemSelection()
        {
            if (FenceInfo.Items.Any(i => i.IsSelected))
                SetSelection(Array.Empty<FenceItem>());
        }

        private void Item_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not FrameworkElement element || element.DataContext is not FenceItem item)
                return;
            e.Handled = true;
            Focus();

            // 与原生一致：点击时先提交正在进行的重命名
            CommitActiveEdit();

            if (e.ClickCount == 2)
            {
                OpenItem(item);
                return;
            }

            if (Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl))
            {
                item.IsSelected = !item.IsSelected;
            }
            else if (Keyboard.IsKeyDown(Key.LeftShift) || Keyboard.IsKeyDown(Key.RightShift))
            {
                var anchor = FenceInfo.Items.LastOrDefault(i => i.IsSelected);
                if (anchor != null)
                {
                    // 按 Y 再按 X 的顺序做范围选择
                    var ys = FenceInfo.Items.OrderBy(i => i.Y).ThenBy(i => i.X).ToList();
                    int a = ys.IndexOf(anchor), b = ys.IndexOf(item);
                    SetSelection(GetRangeBetween(ys, a, b));
                }
                else
                {
                    SetSelection(new[] { item });
                }
            }
            else if (!item.IsSelected)
            {
                SetSelection(new[] { item });
            }

            _pendingDragItem = item;
            _itemDragStart = element.PointToScreen(e.GetPosition(element));
        }

        private static List<FenceItem> GetRangeBetween(List<FenceItem> list, int a, int b)
        {
            if (a > b) (a, b) = (b, a);
            return list.GetRange(a, b - a + 1);
        }

        private void Canvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // 空白处按下：提交重命名、清除选中并开始框选
            Focus();
            CommitActiveEdit();
            if (!(Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl)))
                SetSelection(Array.Empty<FenceItem>());
            _bandStart = e.GetPosition(IconCanvas);
            _banding = true;
            // 捕获鼠标：保证拖到窗口外松开也能收到 Up，否则橡皮筋会卡住
            Mouse.Capture(IconCanvas);
        }

        private void Canvas_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (!_banding) return;
            // 保险：左键已不在按下状态（捕获意外丢失等）则立即收尾
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndBanding();
                return;
            }
            var pos = e.GetPosition(IconCanvas);
            var rect = new Rect(
                Math.Min(_bandStart.X, pos.X), Math.Min(_bandStart.Y, pos.Y),
                Math.Abs(pos.X - _bandStart.X), Math.Abs(pos.Y - _bandStart.Y));
            Canvas.SetLeft(RubberBand, rect.X);
            Canvas.SetTop(RubberBand, rect.Y);
            RubberBand.Width = rect.Width;
            RubberBand.Height = rect.Height;
            RubberBand.Visibility = Visibility.Visible;
        }

        private void EndBanding()
        {
            _banding = false;
            RubberBand.Visibility = Visibility.Collapsed;
        }

        private void Canvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_banding) return;
            Mouse.Capture(null);
            EndBanding();

            var pos = e.GetPosition(IconCanvas);
            var band = new Rect(
                Math.Min(_bandStart.X, pos.X), Math.Min(_bandStart.Y, pos.Y),
                Math.Abs(pos.X - _bandStart.X), Math.Abs(pos.Y - _bandStart.Y));

            var hit = FenceInfo.Items.Where(i => band.IntersectsWith(new Rect(i.X, i.Y, ItemW, ItemH)));
            if (Keyboard.IsKeyDown(Key.LeftCtrl) || Keyboard.IsKeyDown(Key.RightCtrl))
                foreach (var i in hit) i.IsSelected = true;
            else
                SetSelection(hit);
        }

        // ---------- 图标拖动：摆位 / 拖出 ----------

        private void Item_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (_pendingDragItem == null || e.LeftButton != MouseButtonState.Pressed || _itemDragging)
                return;

            var pos = (sender as FrameworkElement)!.PointToScreen(e.GetPosition((IInputElement)sender));
            if (Math.Abs(pos.X - _itemDragStart.X) <= DragThreshold &&
                Math.Abs(pos.Y - _itemDragStart.Y) <= DragThreshold)
                return;

            var item = _pendingDragItem;
            _pendingDragItem = null;

            // 拖动对象 = 选中的全部图标（若拖的是未选中项则只拖它本身——前面按下时已选中）
            _dragItems.Clear();
            _dragItems.AddRange(item.IsSelected
                ? FenceInfo.Items.Where(i => i.IsSelected && !i.IsEditing)
                : new[] { item });
            if (_dragItems.Count == 0) return;

            _dragOrigins.Clear();
            foreach (var i in _dragItems)
                _dragOrigins[i] = (i.X, i.Y);

            _itemDragging = true;
            _itemDragExited = false;
            _dragTakeoverActive = false;
            _dragSourceItem = item;
            // 抓取偏移 = 鼠标在条目内的相对位置（物理像素）
            // 用 e.GetPosition * scale 而非 PointToScreen 差值，避免布局未提交时 PointToScreen 取到旧位置导致固定偏移 1-2 行
            var hwndTmp = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            double s = 1.0;
            if (hwndTmp != IntPtr.Zero) s = Win32Api.GetWindowScale(hwndTmp);
            if (s <= 0) s = DpiHelper.DeviceScale(this);
            if (s <= 0) s = 1.0;
            var inner = e.GetPosition((IInputElement)sender);
            var offsetByInner = new Point(inner.X * s, inner.Y * s);
            // 同时计算旧方法作对比诊断
            var itemOrigin = ((FrameworkElement)sender).PointToScreen(new Point(0, 0));
            Win32Api.GetCursorPos(out var cptDbg);
            var offsetByScreen = new Point(cptDbg.X - itemOrigin.X, cptDbg.Y - itemOrigin.Y);
            _dragCursorGrabOffset = offsetByInner;
            Helpers.Trace.Dbg($"DragStart '{item.FileName}' inner=({inner.X:F1},{inner.Y:F1}) scale={s:F2} offsetByInner=({offsetByInner.X:F0},{offsetByInner.Y:F0}) offsetByScreen=({offsetByScreen.X:F0},{offsetByScreen.Y:F0}) delta=({offsetByInner.X - offsetByScreen.X:F0},{offsetByInner.Y - offsetByScreen.Y:F0}) itemOrigin=({itemOrigin.X:F0},{itemOrigin.Y:F0}) cursor=({cptDbg.X},{cptDbg.Y}) i.X/Y=({item.X:F0},{item.Y:F0})");
            Mouse.Capture((IInputElement)sender, CaptureMode.SubTree);
        }

        private void Item_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_itemDragging)
            {
                Mouse.Capture(null);
                FinishItemDrag();
            }
            _pendingDragItem = null;
        }

        // 捕获被系统夺走（窗口失活等）时收尾，避免卡在拖拽态
        protected override void OnLostMouseCapture(System.Windows.Input.MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            if (_manualMove)
                FinishManualMove();
            if (_itemDragging)
                FinishItemDrag();
        }

        private void FinishItemDrag()
        {
            if (!_itemDragging) return;
            _itemDragging = false;
            Helpers.DragGhost.TryHide();

            // 拖出窗口后松手：按松手位置分派（其它选区=转移，桌面=还原显示）
            if (_itemDragExited)
            {
                _itemDragExited = false;

                // 统一用物理像素（GetCursorPos），避免 PointToScreen/WPF DPI 缓存把坐标算到错的显示器
                Win32Api.GetCursorPos(out var cpt);
                var cursor = new Point(cpt.X, cpt.Y);
                bool insideSelf;
                try
                {
                    // 物理命中判定：PointFromScreen 依赖 WPF 的监视器缩放缓存，
                    // 跨屏（尤其不同 DPI）时会映射到错误的显示器导致误判"拖到了桌面"
                    var hwndSelf = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                    if (hwndSelf != IntPtr.Zero && Win32Api.GetWindowRect(hwndSelf, out var selfRc))
                    {
                        insideSelf = cursor.X >= selfRc.Left && cursor.X < selfRc.Right &&
                                     cursor.Y >= selfRc.Top && cursor.Y < selfRc.Bottom;
                    }
                    else
                    {
                        var rel = PointFromScreen(cursor);
                        insideSelf = rel.X >= 0 && rel.Y >= 0 && rel.X <= ActualWidth && rel.Y <= ActualHeight;
                    }
                }
                catch { insideSelf = false; }

                if (!insideSelf)
                {
                    CompleteDragOut(cursor);
                    _dragSourceItem = null;
                    return;
                }
                // 拖出后又拖回本选区松手：按原地摆位收尾
            }

            // 摆位：吸附网格 → 钳入画布 → 解决占位冲突。
            // 钳制必须在冲突解决之前：贴近边缘松手时多个条目会被钳到同一边缘格，
            // 先钳后解才能把它们依次推到就近空位，否则永久重叠堆放
            foreach (var i in _dragItems)
            {
                i.X = SnapX(i.X);
                i.Y = SnapY(i.Y);
            }
            ClampItemsIntoCanvas(_dragItems);
            ResolveCellConflicts();
            _dragSourceItem = null;
            FenceManager.Instance.Save();
        }

        /// <summary>
        /// 光标物理像素相对目标选区左上角的 DIU 偏移。
        /// 优先用 Win32 实测矩形 + 目标屏实时 DPI 换算——PointFromScreen 依赖
        /// WPF 的监视器缩放缓存，跨屏（尤其主副屏 DPI 不同）时会算到错误显示器。
        /// </summary>
        private static Point HitRelativeToTarget(FenceWindow target, Point cursorScreenPx)
        {
            try
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(target).Handle;
                if (hwnd != IntPtr.Zero && Helpers.Win32Api.GetWindowRect(hwnd, out var rc))
                {
                    double s = Helpers.Win32Api.GetScaleForPoint(new System.Windows.Point(
                        (rc.Left + rc.Right) / 2.0, (rc.Top + rc.Bottom) / 2.0));
                    if (s <= 0) s = 1.0;
                    return new Point((cursorScreenPx.X - rc.Left) / s, (cursorScreenPx.Y - rc.Top) / s);
                }
            }
            catch { /* 回退 WPF 路径 */ }
            return target.PointFromScreen(cursorScreenPx);
        }

        /// <summary>
        /// 拖出选区后松手：
        /// 光标在其它选区上 → 条目转移过去（保持停泊不动）；
        /// 在桌面上 → 取消停泊，图标出现在松手位置。
        /// </summary>
        private void CompleteDragOut(Point cursorScreenPx)
        {
            // 找光标所在的目标选区（物理像素命中，多屏 DPI 下比 PointFromScreen 更可靠）
            FenceWindow? target = null;
            foreach (var w in FenceManager.Instance.Windows)
            {
                if (ReferenceEquals(w, this) || !w.IsVisible) continue;
                try
                {
                    var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
                    if (hwnd != IntPtr.Zero && Helpers.Win32Api.GetWindowRect(hwnd, out var rc))
                    {
                        if (cursorScreenPx.X >= rc.Left && cursorScreenPx.X < rc.Right &&
                            cursorScreenPx.Y >= rc.Top && cursorScreenPx.Y < rc.Bottom)
                        {
                            target = w;
                            break;
                        }
                    }
                    else
                    {
                        // 回退：WPF 命中
                        var rel = w.PointFromScreen(cursorScreenPx);
                        if (rel.X >= 0 && rel.Y >= 0 && rel.X <= w.ActualWidth && rel.Y <= w.ActualHeight)
                        {
                            target = w;
                            break;
                        }
                    }
                }
                catch { /* 窗口未渲染等，跳过 */ }
            }

            if (target != null && !target.HasFreeCells(_dragItems.Count))
            {
                // 目标选区空间不足：静默取消转移，条目回本选区原位（避免溢出叠放）
                Helpers.Trace.Dbg($"Transfer to '{target.FenceInfo.Name}' rejected: no free cells for {_dragItems.Count} items");
                foreach (var i in _dragItems)
                {
                    if (_dragOrigins.TryGetValue(i, out var o)) { i.X = o.X; i.Y = o.Y; }
                }
            }
            else if (target != null)
            {
                foreach (var i in _dragItems.ToList())
                {
                    FenceInfo.Items.Remove(i);
                    var rel = HitRelativeToTarget(target, cursorScreenPx);
                    var pos = target.FindFreeCell(Math.Max(0, rel.X - ItemW / 2.0), Math.Max(0, rel.Y - ItemH / 2.0));
                    i.X = pos.X;
                    i.Y = pos.Y;
                    // 已停泊的条目转移时保持停泊（属性不变），避免闪烁
                    target.FenceInfo.Items.Add(i);
                }
            }
            else
            {
                // 物理像素落点：指针物理坐标 - 抓取偏移（物理），组内其余条目按原始相对偏移转物理后放置
                var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                double scale = 1.0;
                if (hwnd != IntPtr.Zero) scale = Win32Api.GetWindowScale(hwnd);
                if (scale <= 0) scale = DpiHelper.DeviceScale(this);
                if (scale <= 0) scale = 1.0;
                var dropX = cursorScreenPx.X - _dragCursorGrabOffset.X;
                var dropY = cursorScreenPx.Y - _dragCursorGrabOffset.Y;
                Helpers.Trace.Dbg($"CompleteDragOut cursor=({cursorScreenPx.X:F0},{cursorScreenPx.Y:F0}) offset=({_dragCursorGrabOffset.X:F0},{_dragCursorGrabOffset.Y:F0}) drop=({dropX:F0},{dropY:F0}) source='{_dragSourceItem?.FileName}'");
                // 相对偏移基准必须是实际被拖动的条目，而非选中列表的首项，
                // 否则拖动组内非首项时整组会整体偏移一个身位/两身位
                var originSource = _dragSourceItem != null && _dragOrigins.TryGetValue(_dragSourceItem, out var so) ? so : default;
                bool hasOriginSource = _dragSourceItem != null && _dragOrigins.ContainsKey(_dragSourceItem);
                var fallbackSource = _dragItems.FirstOrDefault();
                // 先全部取消停泊并从选区移除，批量刷新后再逐个定位，避免 2 文件时第二个仍在隐藏枚举中找不到。
                // 还原失败的条目（公共桌面未授权）不摘除、继续留在选区显示：图标要么在选区要么在桌面，绝不两头不见
                var toPlace = new List<(string name, double px, double py)>();
                foreach (var i in _dragItems.ToList())
                {
                    double relX, relY;
                    if (hasOriginSource && _dragOrigins.TryGetValue(i, out var oi))
                    {
                        relX = (oi.X - originSource.X) * scale;
                        relY = (oi.Y - originSource.Y) * scale;
                    }
                    else
                    {
                        // 兜底：以当前 DIU 差值估算（旧逻辑，仅在异常路径）
                        double sx = (hasOriginSource ? originSource.X : (fallbackSource != null && _dragOrigins.TryGetValue(fallbackSource, out var fb) ? fb.X : 0));
                        double sy = (hasOriginSource ? originSource.Y : (fallbackSource != null && _dragOrigins.TryGetValue(fallbackSource, out var fb2) ? fb2.Y : 0));
                        // 若仍无基准则用实时坐标差
                        if (!hasOriginSource && fallbackSource != null)
                        {
                            relX = (i.X - fallbackSource.X) * scale;
                            relY = (i.Y - fallbackSource.Y) * scale;
                        }
                        else
                        {
                            relX = (i.X - sx) * scale;
                            relY = (i.Y - sy) * scale;
                        }
                    }

                    // 虚拟条目：无文件属性可还原/兜底，仅还原注册表；
                    // 定位走 PlaceIconAt 的解析名匹配，与文件条目一样落到松手位置
                    if (i.IsVirtual)
                    {
                        UnparkItem(i);
                        FenceInfo.Items.Remove(i);
                        toPlace.Add((i.Path, dropX + relX, dropY + relY));
                        continue;
                    }

                    var name = System.IO.Path.GetFileName(i.Path);
                    if (!UnparkItem(i))
                    {
                        // 还原失败：留在选区继续显示，不提示（重试时再给授权机会）
                        Helpers.Trace.Dbg($"DragOut keep in fence (unpark failed): '{name}'");
                        continue;
                    }
                    // 兜底：若属性仍含 H|S（外部占用/延迟），强制剥掉保证可见
                    try
                    {
                        var attrs = System.IO.File.GetAttributes(i.Path);
                        if (attrs.HasFlag(System.IO.FileAttributes.Hidden) || attrs.HasFlag(System.IO.FileAttributes.System))
                        {
                            System.IO.File.SetAttributes(i.Path, attrs & ~(System.IO.FileAttributes.Hidden | System.IO.FileAttributes.System));
                            // 补发一次条目通知，Explorer 才能立即纳入枚举
                            DesktopIconPark.Unpark(i.Path, -1);
                        }
                    }
                    catch { }
                    Helpers.Trace.Dbg($"DragOut unpark '{name}' -> attrs now {System.IO.File.GetAttributes(i.Path)} scale={scale:F2} drop=({dropX:F0},{dropY:F0}) rel=({relX:F0},{relY:F0})");
                    FenceInfo.Items.Remove(i);
                    toPlace.Add((name, dropX + relX, dropY + relY));
                }
                // 批量定位：每项错开起步，避免 IFolderView 并发查询同一视图时的竞态导致一个定位不到
                for (int idx = 0; idx < toPlace.Count; idx++)
                {
                    var captured = toPlace[idx];
                    int delayMs = 80 + idx * 150;
                    var starter = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
                    { Interval = TimeSpan.FromMilliseconds(delayMs) };
                    starter.Tick += (s, e) =>
                    {
                        starter.Stop();
                        ScheduleDropPlacement(captured.name, captured.px, captured.py);
                    };
                    starter.Start();
                }
            }

            _dragItems.Clear();
            _dragOrigins.Clear();
            _dragSourceItem = null;
            FenceManager.Instance.Save();
        }

        /// <summary>
        /// 取消停泊后图标要过一小会儿才重新进入桌面视图枚举，
        /// 用短周期重试把图标放到松手位置（探测验证：可见状态下定位必成）。
        /// 增加重试次数与错峰，解决 2 文件同时拖出时一个不可见的竞态
        /// </summary>
        private void ScheduleDropPlacement(string fileName, double px, double py)
        {
            var attempts = 20;
            var started = Environment.TickCount64;
            var timer = new System.Windows.Threading.DispatcherTimer(
                System.Windows.Threading.DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };
            timer.Tick += (s, e) =>
            {
                // 若文件仍被标记为停泊（属性未清），先尝试再次剥掉 H|S
                // （虚拟条目无文件属性，跳过；其可见性由注册表值 + ASSOCCHANGED 保证）
                try
                {
                    if (!Helpers.ShellVirtualItem.IsParseName(fileName))
                    {
                        var p = System.IO.Path.Combine(Services.DesktopIconService.DesktopPath, fileName);
                        if (System.IO.File.Exists(p) || System.IO.Directory.Exists(p))
                        {
                            var a = System.IO.File.GetAttributes(p);
                            if (a.HasFlag(System.IO.FileAttributes.Hidden) && a.HasFlag(System.IO.FileAttributes.System))
                            {
                                System.IO.File.SetAttributes(p, a & ~(System.IO.FileAttributes.Hidden | System.IO.FileAttributes.System));
                                DesktopIconPark.Unpark(p, -1);
                            }
                        }
                    }
                }
                catch { }
                var ok = DesktopIconPark.PlaceIconAt(fileName, px, py);
                if (ok || --attempts <= 0)
                {
                    Helpers.Trace.Dbg($"DropPlacement '{fileName}': {(ok ? "placed" : "GIVE-UP")} at ({px:F0},{py:F0}) after {Environment.TickCount64 - started}ms attemptsLeft={attempts}");
                    timer.Stop();
                }
            };
            timer.Start();
        }

        private double SnapX(double x) => Math.Round(x / CellW) * CellW;
        private double SnapY(double y) => Math.Round(y / CellH) * CellH;

        private string CellKey(double x, double y) => $"{(int)Math.Round(x / CellW)}:{(int)Math.Round(y / CellH)}";

        /// <summary>当前画布网格尺寸（行列公式唯一出处，其余三处调用必须走这里）。
        /// 格子只要有半格以上可见即计入：选区高 147px 时第二排露出 70px，
        /// 肉眼就是两排、落位必须认；反之只露 33px 的半列不计入。
        /// 之前要求整格全容下（(H-ItemH)/CellH），146px 的框明明摆着第二排，
        /// rows 却算出 1，锚点行被钳到 0，松手第二排必落第一排末尾。</summary>
        private void GetGridSize(out int cols, out int rows)
        {
            cols = Math.Max(1, (int)((IconCanvas.ActualWidth - CellW / 2.0) / CellW) + 1);
            rows = Math.Max(1, (int)((IconCanvas.ActualHeight - CellH / 2.0) / CellH) + 1);
        }

        private void ResolveCellConflicts()
        {
            var occupied = new HashSet<string>(
                FenceInfo.Items.Where(i => !_dragItems.Contains(i)).Select(i => CellKey(i.X, i.Y)));

            foreach (var i in _dragItems)
            {
                var key = CellKey(i.X, i.Y);
                if (!occupied.Contains(key))
                {
                    occupied.Add(key);
                    continue;
                }
                var free = FindFreeCell(i.X, i.Y, occupied);
                i.X = free.X;
                i.Y = free.Y;
                occupied.Add(CellKey(i.X, i.Y));
            }
        }

        /// <summary>把条目钳入画布范围。只对被拖动的条目调用——缩小选区后被
        /// ClipToBounds 裁剪的越界条目必须保持原坐标（拉大后原样回来），
        /// 任何全量钳制都会让它们重新堆放。</summary>
        private void ClampItemsIntoCanvas(IEnumerable<FenceItem> items)
        {
            var w = Math.Max(ItemW, IconCanvas.ActualWidth - ItemW);
            var h = Math.Max(ItemH, IconCanvas.ActualHeight - ItemH);
            foreach (var i in items)
            {
                i.X = Math.Clamp(i.X, 0, SnapX(w));
                i.Y = Math.Clamp(i.Y, 0, SnapY(h));
            }
        }

        /// <summary>画布当前空闲格子数是否 ≥ n。用于移入/转移前的容量检查：
        /// 空间不足时静默失败（不移动、不停泊），避免 FindFreeCell 溢出时叠放。
        /// 只统计当前网格内的格子：缩小选区后越界的条目会被 ClipToBounds 裁掉
        /// （保持原坐标、拉大后原样回来），它们不占可见容量——否则明明有空位
        /// 也会被这些看不见的条目挡掉拖入。安全性：越界条目的 key 本来就在网格
        /// 之外，新条目只能落在网格内，两者 key 永不相同，拉大后不会叠放。</summary>
        public bool HasFreeCells(int n)
        {
            GetGridSize(out int cols, out int rows);
            var occupied = new HashSet<string>();
            foreach (var i in FenceInfo.Items)
            {
                int cx = (int)Math.Round(i.X / CellW), cy = (int)Math.Round(i.Y / CellH);
                if (cx >= 0 && cy >= 0 && cx < cols && cy < rows)
                    occupied.Add($"{cx}:{cy}");
            }
            return cols * rows - occupied.Count >= n;
        }

        private Point FindFreeCell(double nearX, double nearY, HashSet<string>? occupied = null)
        {
            occupied ??= new HashSet<string>(FenceInfo.Items.Select(i => CellKey(i.X, i.Y)));
            GetGridSize(out int cols, out int rows);
            int cx = (int)Math.Round(nearX / CellW);
            int cy = (int)Math.Round(nearY / CellH);

            // 螺旋向外找最近的空闲格；同一环内优先同行、再上下（阅读顺序）、
            // 最后对角——旧的"dx 外层递增"顺序上偏，锚点被占时落点系统性
            // 上漂到第一排
            for (int r = 0; r < Math.Max(cols, rows) + 2; r++)
            {
                var ring = new List<(int dx, int dy)>();
                for (int dx = -r; dx <= r; dx++)
                for (int dy = -r; dy <= r; dy++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                    ring.Add((dx, dy));
                }
                ring.Sort((a, b) =>
                {
                    int c = Math.Abs(a.dy).CompareTo(Math.Abs(b.dy));
                    if (c != 0) return c;
                    c = Math.Abs(a.dx).CompareTo(Math.Abs(b.dx));
                    if (c != 0) return c;
                    c = a.dy.CompareTo(b.dy);
                    if (c != 0) return c;
                    return a.dx.CompareTo(b.dx);
                });
                foreach (var (dx, dy) in ring)
                {
                    int x = cx + dx, y = cy + dy;
                    if (x < 0 || y < 0 || x >= cols || y >= rows) continue;
                    if (!occupied.Contains($"{x}:{y}"))
                        return new Point(x * CellW, y * CellH);
                }
            }
            return new Point(cx * CellW, cy * CellH);
        }

        // 窗口级移动处理：拖动中的图标跟随 / 越界转换为拖出
        protected override void OnPreviewMouseMove(System.Windows.Input.MouseEventArgs e)
        {
            base.OnPreviewMouseMove(e);
            if (!_itemDragging) return;

            // 物理像素差转 DIU 后再叠加到 i.X/Y（DIU），否则高 DPI 下图标移动速度会快于鼠标
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            double scale = 1.0;
            if (hwnd != IntPtr.Zero) scale = Win32Api.GetWindowScale(hwnd);
            if (scale <= 0) scale = DpiHelper.DeviceScale(this);
            if (scale <= 0) scale = 1.0;

            var now = _itemDragStart; // 屏幕坐标参考点
            var cur = this.PointToScreen(e.GetPosition(this));
            double dx = (cur.X - now.X) / scale, dy = (cur.Y - now.Y) / scale;

            foreach (var i in _dragItems)
            {
                i.X = _dragOrigins[i].X + dx;
                i.Y = _dragOrigins[i].Y + dy;
            }

            // 出界判定每次移动都重算：拖出又拖回时，拖影与本体即时切换显示
            var rel = e.GetPosition(this);
            _itemDragExited = rel.X < 0 || rel.Y < 0 || rel.X > ActualWidth || rel.Y > ActualHeight;

            if (_itemDragExited)
            {
                // 本体被窗口边界裁剪，拖影接管（整组保持选区内相对排列）。
                // 首次接管：实测包围盒左上角——拖影与本体像素级重合，零跳变；
                // 后续移动：包围盒起点 + 指针差值（全程 GetCursorPos 真值）
                var first = _dragItems.FirstOrDefault();
                if (first != null)
                {
                    Win32Api.GetCursorPos(out var cpt);
                    Point topLeft;
                    if (!_dragTakeoverActive)
                    {
                        _dragTakeoverActive = true;
                        var minX = _dragItems.Min(i => i.X);
                        var minY = _dragItems.Min(i => i.Y);
                        _dragBodyAtTakeover = IconCanvas.PointToScreen(new Point(minX, minY));
                        _dragCursorAtTakeover = new Point(cpt.X, cpt.Y);
                        topLeft = _dragBodyAtTakeover;
                    }
                    else
                    {
                        topLeft = new Point(
                            _dragBodyAtTakeover.X + (cpt.X - _dragCursorAtTakeover.X),
                            _dragBodyAtTakeover.Y + (cpt.Y - _dragCursorAtTakeover.Y));
                    }

                    if (Helpers.DragGhost.Instance.IsVisible)
                        Helpers.DragGhost.Instance.MoveTo(topLeft.X, topLeft.Y);
                    else
                        Helpers.DragGhost.Instance.Begin(_dragItems, topLeft.X, topLeft.Y);
                }
            }
            else
            {
                _dragTakeoverActive = false;
                Helpers.DragGhost.TryHide();
            }
        }

        // ---------- 原地重命名 ----------

        /// <summary>当前处于编辑态的文本框（用于提交时读取最新输入）</summary>
        private TextBox? _activeEdit;

        private FenceItem? EditingItem => FenceInfo.Items.FirstOrDefault(i => i.IsEditing);

        private void BeginRename(FenceItem item)
        {
            if (item.IsVirtual) return; // 虚拟条目名称由 Shell 决定，不可重命名
            CommitActiveEdit();
            foreach (var i in FenceInfo.Items)
                i.IsEditing = ReferenceEquals(i, item);
        }

        /// <summary>提交正在进行的重命名（点击空白/其他图标/标题栏、窗口失活时调用）</summary>
        private void CommitActiveEdit()
        {
            var item = EditingItem;
            if (item == null) return;
            CommitRename(item, _activeEdit?.Text);
        }

        private void NameEdit_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            // 模板里编辑框从 Collapsed 变 Visible 时：先把内容重置为当前文件名
            // （绑定是 Explicit 更新，上次放弃的输入会残留在文本框里），再自动聚焦全选
            if (sender is TextBox box && box.IsVisible && box.DataContext is FenceItem item)
            {
                _activeEdit = box;
                box.Text = item.FileName;
                box.Dispatcher.BeginInvoke((Action)(() =>
                {
                    box.Focus();
                    box.SelectAll();
                }), System.Windows.Threading.DispatcherPriority.Input);
            }
        }

        private void NameEdit_KeyDown(object sender, KeyEventArgs e)
        {
            if (sender is not TextBox box || box.DataContext is not FenceItem item) return;
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                CommitRename(item, box.Text);
                Focus();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                item.IsEditing = false;
                _activeEdit = null;
                Focus();
            }
        }

        private void NameEdit_LostFocus(object sender, RoutedEventArgs e)
        {
            if (sender is TextBox box && box.DataContext is FenceItem item)
                CommitRename(item, box.Text);
        }

        private void CommitRename(FenceItem item, string? rawName)
        {
            if (!item.IsEditing) return;
            item.IsEditing = false;
            _activeEdit = null;

            var newName = (rawName ?? string.Empty).Trim();
            foreach (var c in Path.GetInvalidFileNameChars())
                newName = newName.Replace(c, '_');
            if (newName.Length == 0 || newName == item.FileName) return;

            // 显示名可能隐藏后缀（.lnk 永远隐藏；其余按系统设置）：
            // 编辑文本没写后缀且该后缀在显示名中不可见时，沿用物理文件原后缀，
            // 否则改名会把 .lnk 快捷方式变成无后缀文件（与原生行为一致）
            var physicalExt = Path.GetExtension(item.Path);
            bool extHiddenInDisplay =
                physicalExt.Length > 0 &&
                !item.FileName.EndsWith(physicalExt, StringComparison.OrdinalIgnoreCase) &&
                Path.GetExtension(newName).Length == 0;
            if (extHiddenInDisplay)
                newName += physicalExt;

            // 与原生一致：更改扩展名时提示确认（按物理名比较）
            var oldExt = physicalExt.ToLowerInvariant();
            var newExt = Path.GetExtension(newName).ToLowerInvariant();
            if (oldExt != newExt)
            {
                var answer = MessageBox.Show(
                    "如果更改文件扩展名，可能导致文件不可用。\n确实要更改吗？",
                    "重命名", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes)
                    return; // 保留原名
            }

            try
            {
                var dir = Path.GetDirectoryName(item.Path)!;
                var target = Path.Combine(dir, newName);
                if (File.Exists(target) || Directory.Exists(target))
                    target = Path.Combine(dir,
                        Path.GetFileNameWithoutExtension(newName)
                        + "_" + Guid.NewGuid().ToString("N").Substring(0, 8)
                        + Path.GetExtension(newName));

                if (File.Exists(item.Path))
                    File.Move(item.Path, target);
                else
                    Directory.Move(item.Path, target);

                // 桌面原地改名：图标在列表里的停泊坐标不受影响
                item.Path = target;
                item.FileName = Services.DesktopIconService.GetShellDisplayName(target);
                FenceManager.Instance.Save();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"重命名失败: {ex.Message}");
            }
        }

        // ---------- 键盘 ----------

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            var selected = FenceInfo.Items.Where(i => i.IsSelected).ToList();
            if (e.Key == Key.F2 && selected.Count > 0)
            {
                e.Handled = true;
                BeginRename(selected[0]);
            }
            else if (e.Key == Key.Delete && selected.Count > 0)
            {
                e.Handled = true;
                foreach (var i in selected)
                {
                    // 虚拟条目：从选区移出并还原注册表（图标回到桌面），无"删除"语义
                    if (i.IsVirtual)
                    {
                        UnparkItem(i);
                        FenceInfo.Items.Remove(i);
                        continue;
                    }
                    // 真实删除到回收站：图标随文件一起从桌面列表消失，无需取消停泊
                    if (Win32Api.DeleteToRecycleBin(i.Path))
                        FenceInfo.Items.Remove(i);
                }
                FenceManager.Instance.Save();
            }
            else if (e.Key == Key.Escape)
            {
                SetSelection(Array.Empty<FenceItem>());
            }
        }

        // ---------- 打开 / 右键菜单 ----------

        private void OpenItem(FenceItem item)
        {
            // 统一委托 explorer.exe 代理打开（"explorer.exe 文件路径" = 用关联程序打开，
            // 与桌面双击走同一条 Shell 路径）。此前由本进程直接 ShellExecute 打开时，
            // 系统的前台移交/启动反馈不走 Shell 特权路径，会把 AppStarting 光标挂在
            // 新进程窗口上等待 2-3 秒（表现为鼠标放到记事本标题栏转圈）；
            // 由 Explorer 代理后与桌面双击体验一致。
            // 仍在后台线程调用，避免任何残余阻塞波及 UI。
            var path = item.Path;
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = "\"" + path + "\"",
                        UseShellExecute = true
                    });
                }
                catch (Exception ex)
                {
                    // 后台线程不能直接弹窗，调度回 UI 线程
                    Dispatcher.BeginInvoke((Action)(() => MessageBox.Show($"无法打开: {ex.Message}")));
                }
            });
        }

        private void Item_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            // 只拦截（阻止选区菜单），菜单在松开时弹出
            e.Handled = true;
            if (sender is FrameworkElement element && element.DataContext is FenceItem item && !item.IsSelected)
                SetSelection(new[] { item });
        }

        private void Item_PreviewMouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is not FrameworkElement element || element.DataContext is not FenceItem item)
                return;
            e.Handled = true;

            // 虚拟条目：IContextMenu 需要 PIDL，原生菜单另链路；给精简菜单
            if (item.IsVirtual)
            {
                var menu = new ContextMenu();
                var open = new MenuItem { Header = "打开" };
                open.Click += (s, a) => OpenItem(item);
                var moveOut = new MenuItem { Header = "移出选区" };
                moveOut.Click += (s, a) =>
                {
                    UnparkItem(item);
                    FenceInfo.Items.Remove(item);
                    FenceManager.Instance.Save();
                };
                menu.Items.Add(open);
                // 回收站专属：清空（SHERB_NOCONFIRMATION 不弹系统确认框，
                // 图标空/满状态由 RecycleBinWatcher 通知自动刷新）
                if (string.Equals(item.Path, "::" + Helpers.RecycleBinWatcher.RecycleBinGuid,
                        StringComparison.OrdinalIgnoreCase))
                {
                    menu.Items.Add(new Separator());
                    var empty = new MenuItem { Header = "清空回收站" };
                    empty.Click += (s, a) =>
                    {
                        try
                        {
                            if (Win32Api.SHEmptyRecycleBin(IntPtr.Zero, null, 0))
                                Helpers.Trace.Dbg("Recycle bin emptied");
                        }
                        catch (Exception ex)
                        {
                            Helpers.Trace.Dbg($"SHEmptyRecycleBin failed: {ex.Message}");
                        }
                    };
                    menu.Items.Add(empty);
                }
                menu.Items.Add(new Separator());
                menu.Items.Add(moveOut);
                menu.PlacementTarget = element;
                menu.IsOpen = true;
                return;
            }

            if (!File.Exists(item.Path) && !Directory.Exists(item.Path))
            {
                // 卷没就绪（外接盘/网络盘断开）不断言删除，等盘回来；卷在但文件没了才是真删
                if (Services.DesktopIconService.IsVolumeAvailable(item.Path))
                {
                    FenceInfo.Items.Remove(item);
                    FenceManager.Instance.Save();
                }
                return;
            }

            uint cmd = ShellContextMenu.Show(this, item.Path);
            if (cmd == ShellContextMenu.IdRename)
            {
                BeginRename(item);
            }
            else if (cmd == ShellContextMenu.IdMoveOut)
            {
                foreach (var i in FenceInfo.Items.Where(i => i.IsSelected).ToList())
                {
                    // 还原失败则留在选区继续显示，不提示（重试时再给授权机会）
                    if (UnparkItem(i))
                        FenceInfo.Items.Remove(i);
                }
                FenceManager.Instance.Save();
            }
            else if (cmd != 0)
            {
                // Shell 命令（删除/剪切/原生重命名等）执行后按停泊点对账
                ReconcileAfterShellMenu();
            }
        }

        /// <summary>
        /// 原生菜单执行后：文件可能被删除/改名。
        /// 对账规则统一走 FenceReconciler（丢图标根治）：改名替身收养（1 缺失对 1 孤儿
        /// 且扩展名相同），认不了的删条目——曾停泊条目删除后还原同扩展名停泊孤儿，
        /// 绝不遗弃"继承隐藏的替身"。desktop.ini / 虚拟条目不参与。
        /// </summary>
        private void ReconcileAfterShellMenu()
        {
            var missing = FenceInfo.Items
                .Where(i => !i.IsVirtual
                    && (string.IsNullOrEmpty(i.Path)
                        || (!File.Exists(i.Path) && !Directory.Exists(i.Path)
                            && Services.DesktopIconService.IsVolumeAvailable(i.Path))))
                .ToList();
            if (missing.Count > 0)
            {
                var tracked = Services.FenceReconciler.GetTrackedPaths();
                var orphans = Services.FenceReconciler.FindParkedOrphans(tracked);
                var removedParked = new List<FenceItem>();
                foreach (var i in missing)
                {
                    if (Services.FenceReconciler.TryAdoptSingle(i, orphans))
                        continue;
                    removedParked.Add(i);
                }
                foreach (var i in removedParked)
                    FenceInfo.Items.Remove(i);
                var parkedGone = removedParked.Where(i => i.OrigAttrs >= 0).ToList();
                if (parkedGone.Count > 0)
                {
                    var salvaged = Services.FenceReconciler.SalvageAfterRemove(
                        parkedGone, Services.FenceReconciler.GetTrackedPaths());
                    if (salvaged > 0)
                        Helpers.Trace.Dbg($"ReconcileAfterShellMenu salvaged={salvaged}");
                }
            }
            FenceManager.Instance.Save();
        }

        // ---------- 选区空白右键：桌面系统菜单（新建/粘贴） ----------

        private void Canvas_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            // 只拦截（阻止默认行为），菜单在松开时弹出（与图标右键一致）。
            // 图标上的右键已在 Item_PreviewMouseRightButtonDown 置 Handled，
            // 冒泡到这里的只有空白处的点击。
            e.Handled = true;
        }

        private void Canvas_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            // 与空白左键一致：提交正在进行的重命名；不清除已有选中
            // （桌面空白右键不影响图标选中态）
            Focus();
            CommitActiveEdit();
            ShowFenceBackgroundMenu(e.GetPosition(IconCanvas));
        }

        /// <summary>
        /// 选区空白处右键：弹出与桌面空白处一致的系统菜单（查看/排序/刷新/粘贴/新建…），
        /// 支持在选区内直接新建文件夹/文件。新建与粘贴的落点均为用户桌面文件系统，
        /// 返回后把本次新增的桌面文件收养进本选区（停泊隐藏桌面原图标）；无空位
        /// 的留在桌面可见（FindFreeCell 溢出会叠放，不可接受）。
        /// </summary>
        private void ShowFenceBackgroundMenu(Point anchor)
        {
            var before = SnapshotDesktopTopLevel();
            uint cmd = ShellContextMenu.ShowDesktopBackground(this);
            if (cmd == 0) return;
            try
            {
                var adopted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                AdoptDesktopNewcomers(before, anchor, adopted);
                ReconcileAfterShellMenu();
                // Shell 的新建/粘贴可能异步落盘：延迟再补捞两次（已收养的去重，不重复建条目）
                foreach (int delay in new[] { 400, 1200 })
                {
                    var timer = new System.Windows.Threading.DispatcherTimer(
                        System.Windows.Threading.DispatcherPriority.Background)
                    {
                        Interval = TimeSpan.FromMilliseconds(delay)
                    };
                    timer.Tick += (s, e) =>
                    {
                        timer.Stop();
                        try { AdoptDesktopNewcomers(before, anchor, adopted); }
                        catch (Exception ex) { Helpers.Trace.Dbg($"AdoptDesktopNewcomers(delayed) failed: {ex.Message}"); }
                    };
                    timer.Start();
                }
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"ShowFenceBackgroundMenu adopt failed: {ex.Message}");
            }
        }

        /// <summary>用户桌面 + 公共桌面顶层全量快照（完整路径）。菜单前后各取一份，差集即本次新增。</summary>
        private static HashSet<string> SnapshotDesktopTopLevel()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in new[] { Services.DesktopIconService.DesktopPath, Services.DesktopIconService.CommonDesktopPath })
            {
                if (string.IsNullOrEmpty(dir)) continue;
                string[] entries;
                try { entries = Directory.GetFileSystemEntries(dir); }
                catch { continue; }
                foreach (var p in entries) set.Add(p);
            }
            return set;
        }

        /// <summary>
        /// 把快照之后新增的桌面文件收养进本选区：FindFreeCell 逐个就近落格，
        /// 停泊隐藏桌面原图标并落盘。desktop.ini / 已被其它选区跟踪的不收；
        /// 收过的经 adopted 去重（延迟补捞不重复建条目）。
        /// </summary>
        private void AdoptDesktopNewcomers(HashSet<string> before, Point anchor, HashSet<string> adopted)
        {
            List<string> current;
            try
            {
                current = SnapshotDesktopTopLevel().ToList();
            }
            catch { return; }
            var tracked = Services.FenceReconciler.GetTrackedPaths();
            var newcomers = current
                .Where(p => !before.Contains(p) && !adopted.Contains(p))
                .Where(p => !string.Equals(Path.GetFileName(p), "desktop.ini", StringComparison.OrdinalIgnoreCase))
                .Where(p => !tracked.Contains(p))
                .Where(p =>
                {
                    try { return File.Exists(p) || Directory.Exists(p); }
                    catch { return false; }
                })
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (newcomers.Count == 0) return;

            foreach (var path in newcomers)
            {
                // 无空位：剩下的留在桌面可见
                if (!HasFreeCells(1))
                {
                    Helpers.Trace.Dbg($"AdoptDesktopNewcomers: no free cells, '{Path.GetFileName(path)}' stays on desktop");
                    continue;
                }
                var cell = FindFreeCell(anchor.X, anchor.Y);
                var item = new FenceItem
                {
                    Path = path,
                    FileName = Services.DesktopIconService.GetShellDisplayName(path),
                    X = cell.X,
                    Y = cell.Y
                };
                FenceInfo.Items.Add(item);
                adopted.Add(path);
                ParkItem(item);
                Helpers.Trace.Dbg($"AdoptDesktopNewcomers: '{Path.GetFileName(path)}' -> cell ({cell.X:F0},{cell.Y:F0})");
            }
            FenceManager.Instance.Save();
        }

        // ---------- 拖入 / 拖出 ----------

        private static bool CanAcceptDrop(System.Windows.IDataObject data)
        {
            if (data.GetDataPresent(DataFormats.FileDrop)) return true;
            // 虚拟 Shell 条目（此电脑/回收站等）：白名单内的才接受（含批量中的任一虚拟项）
            if (data.GetDataPresent(Helpers.ShellVirtualItem.ShellIdListFormat))
                return Helpers.ShellVirtualItem.TryGetKnownGuids(data).Count > 0;
            return false;
        }

        /// <summary>诊断：Dump 拖拽数据对象提供的全部格式名（DragEnter/Drop 各一次）</summary>
        private static void TraceDropFormats(System.Windows.IDataObject data, string stage)
        {
            try
            {
                var formats = data.GetFormats();
                Helpers.Trace.Dbg($"{stage} formats=[{string.Join(", ", formats)}] " +
                    $"fileDrop={data.GetDataPresent(DataFormats.FileDrop)} " +
                    $"shellIdList={data.GetDataPresent(Helpers.ShellVirtualItem.ShellIdListFormat)}");
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"{stage} formats dump failed: {ex.Message}");
            }
        }

        /// <summary>本次拖动是否已记过 DragEnter 格式（OLE 悬停会高频重复触发，
        /// 每个子元素各来一次；只记首次，Drop/DragLeave 时复位）</summary>
        private bool _dragFormatsLogged;

        private void Window_DragEnter(object sender, System.Windows.DragEventArgs e)
        {
            if (!_dragFormatsLogged)
            {
                _dragFormatsLogged = true;
                TraceDropFormats(e.Data, "DragEnter");
            }
            if (CanAcceptDrop(e.Data))
            {
                e.Effects = DragDropEffects.Move;
                e.Handled = true;
            }
            else
                e.Effects = DragDropEffects.None;
            // 让 Shell 原生拖影（跟随指针的半透明图标）在本窗口上继续显示
            Helpers.DropTargetHelper.Enter(this, e);
        }

        private void Window_DragOver(object sender, System.Windows.DragEventArgs e)
        {
            if (CanAcceptDrop(e.Data))
            {
                e.Effects = DragDropEffects.Move;
                e.Handled = true;
            }
            else
                e.Effects = DragDropEffects.None;
            Helpers.DropTargetHelper.Over(this, e);
        }

        private void Window_DragLeave(object sender, System.Windows.DragEventArgs e)
        {
            _dragFormatsLogged = false;
            Helpers.DropTargetHelper.Leave();
        }

        private void Window_Drop(object sender, System.Windows.DragEventArgs e)
        {
            Helpers.DropTargetHelper.Drop(this, e);
            _dragFormatsLogged = false;
            TraceDropFormats(e.Data, "Drop");

            // 落位锚点：松手位置（减半个图标让条目中心对准指针），钳制在画布内；
            // FindFreeCell 从锚点起找，格子空闲即就地放置，被占则螺旋外扩就近落下
            var dropPt = e.GetPosition(IconCanvas);
            var anchor = new Point(
                Math.Clamp(dropPt.X - ItemW / 2.0, 0, Math.Max(0, IconCanvas.ActualWidth - ItemW)),
                Math.Clamp(dropPt.Y - ItemH / 2.0, 0, Math.Max(0, IconCanvas.ActualHeight - ItemH)));

            // 批量拖拽可能是"文件 + 虚拟项（此电脑/回收站等）"混合：
            // 混合批量时 Explorer 不提供 CF_HDROP，全部条目（含文件路径）只在 ShellIdList 里；
            // 纯文件批量则两条通道都有。以 ShellIdList 顺序为基础，CF_HDROP 去重后补尾
            var dropItems = Helpers.ShellVirtualItem.TryParseDropItems(e.Data, trace: true);
            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ordered = new List<(bool IsVirtual, string Value)>();
            foreach (var di in dropItems)
            {
                if (di.IsVirtual) ordered.Add((true, di.Value));
                else if (seenFiles.Add(di.Value)) ordered.Add((false, di.Value));
            }
            if (e.Data.GetData(DataFormats.FileDrop) is string[] dropped)
            {
                foreach (var f in dropped)
                    if (seenFiles.Add(f)) ordered.Add((false, f));
            }
            if (ordered.Count == 0) return;

            // 容量检查：空间不足时静默失败——不建条目、不搬文件、不停泊，
            // 桌面图标保持原位可见（FindFreeCell 溢出时会叠放，不可接受）
            if (!HasFreeCells(ordered.Count))
            {
                Helpers.Trace.Dbg($"Drop rejected: free cells < {ordered.Count} items, desktop icons untouched");
                return;
            }

            // 先建条目（占位坐标 0,0），落位与停泊统一延后：
            // Drop 仍在 Explorer 拖放调用栈内，查询/操作其列表视图会死锁
            var pending = new List<FenceItem>();
            foreach (var (isVirtual, value) in ordered)
            {
                FenceItem? item = isVirtual ? CreateVirtualItem(value) : AddDroppedFileItem(value);
                if (item != null) pending.Add(item);
            }
            FenceManager.Instance.Save();

            if (pending.Count > 0)
            {
                Dispatcher.BeginInvoke((Action)(() =>
                {
                    // ShellIdList/CF_HDROP 给出的是列表视图内部顺序（枚举/插入顺序），
                    // 图标被拖动摆放后并不跟随变化；以图标当前桌面坐标重排
                    // （阅读顺序：先上后下、先左后右），形状整体平移到松手位置落格。
                    // 包络原点预钳制保证贴边不打散顺序（见 ArrangeByDesktopOrder）。
                    ArrangeByDesktopOrder(pending, anchor);
                    FenceManager.Instance.Save();
                    foreach (var item in pending)
                        ParkItem(item);
                    // ParkItem 会写入 OrigAttrs/OrigVirtualValue，需在停泊完成后二次落盘
                    FenceManager.Instance.Save();

                    // 公共桌面条目停泊失败（无属性写权限）：弹一次授权，
                    // 用提权辅助进程隐藏；拒绝授权则这些条目不入区
                    var needElevation = pending
                        .Where(i => !i.IsVirtual
                            && DesktopIconService.IsUnderCommonDesktop(i.Path)
                            && !DesktopIconPark.IsParked(i.Path))
                        .ToList();
                    if (needElevation.Count > 0)
                        OfferElevationToHide(needElevation);
                }));
            }
        }

        /// <summary>一次性公共桌面 ACL 授权是否已尝试（无论成败），每次会话最多弹一次 UAC</summary>
        private static bool _commonDesktopGrantAttempted;

        /// <summary>确保当前进程可修改公共桌面文件属性：无权限时做一次性 ACL 授权
        /// （单次 UAC，授予用户对公共桌面目录的"写入属性"权限；成功后收纳/还原
        /// 公共桌面图标永久免提示，Fences 式静默体验）。探测文件已可写则直接返回 true。
        /// internal：启动孤儿自愈（AppBootstrapper）复用同一份"每会话最多一次"配额。</summary>
        internal static bool EnsureCommonDesktopWritable(string probeFile)
        {
            if (DesktopIconPark.CanModify(probeFile)) return true;
            if (_commonDesktopGrantAttempted) return false;
            _commonDesktopGrantAttempted = true;
            return ElevateGrantPublicDesktop() && DesktopIconPark.CanModify(probeFile);
        }

        /// <summary>以管理员拉起自身 --grant-public-desktop 授予公共桌面写属性权限（单次 UAC）。</summary>
        private static bool ElevateGrantPublicDesktop()
        {
            try
            {
                var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
                var dir = DesktopIconService.CommonDesktopPath;
                if (string.IsNullOrEmpty(sid) || string.IsNullOrEmpty(dir)) return false;
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = Environment.ProcessPath
                        ?? System.Reflection.Assembly.GetExecutingAssembly().Location,
                    Arguments = $"--grant-public-desktop \"{dir}\" \"{sid}\"",
                    Verb = "runas",
                    UseShellExecute = true,
                    CreateNoWindow = true,
                };
                using var p = System.Diagnostics.Process.Start(psi)
                    ?? throw new InvalidOperationException("无法启动提权辅助进程");
                p.WaitForExit(30000);
                return p.ExitCode == 0;
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"ElevateGrantPublicDesktop failed/cancelled: {ex.Message}");
                return false;
            }
        }

        /// <summary>公共桌面条目停泊需要属性写权限：优先做一次性 ACL 授权
        /// （单次 UAC，此后永久免提示），授权后按普通流程停泊；
        /// 未授权则退回按次提权隐藏（--set-attrs），再拒绝则条目不入区
        /// （避免"进区了但桌面图标还在"的困惑状态）。</summary>
        private void OfferElevationToHide(List<FenceItem> items)
        {
            var probe = items.FirstOrDefault()?.Path;
            if (probe != null && EnsureCommonDesktopWritable(probe))
            {
                foreach (var i in items)
                    ParkItem(i);
                FenceManager.Instance.Save();
                return;
            }

            var ops = new List<(string Path, System.IO.FileAttributes Attrs)>();
            foreach (var i in items)
            {
                try
                {
                    var a = File.GetAttributes(i.Path);
                    ops.Add((i.Path, a | System.IO.FileAttributes.Hidden | System.IO.FileAttributes.System));
                }
                catch { }
            }
            if (ops.Count == 0) return;

            if (!ElevateSetAttrs(ops))
            {
                Helpers.Trace.Dbg($"Elevated park declined/cancelled: {ops.Count} item(s) not added");
                foreach (var i in items)
                    FenceInfo.Items.Remove(i);
                FenceManager.Instance.Save();
            }
        }

        /// <summary>以管理员拉起自身 --set-attrs 辅助进程批量设置文件属性（单次 UAC）。
        /// 返回是否成功启动并完成（用户取消授权返回 false）。</summary>
        internal static bool ElevateSetAttrs(List<(string Path, System.IO.FileAttributes Attrs)> ops)
        {
            try
            {
                // 辅助进程参数按"属性值 + 路径列表"组织；不同目标属性值分多次拉起
                foreach (var group in ops.GroupBy(o => o.Attrs))
                {
                    var paths = string.Join(" ",
                        group.Select(o => "\"" + o.Path.Replace("\"", "") + "\""));
                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = Environment.ProcessPath
                            ?? System.Reflection.Assembly.GetExecutingAssembly().Location,
                        Arguments = $"--set-attrs {(int)group.Key} {paths}",
                        Verb = "runas",
                        UseShellExecute = true,
                        CreateNoWindow = true,
                    };
                    using var p = System.Diagnostics.Process.Start(psi)
                        ?? throw new InvalidOperationException("无法启动提权辅助进程");
                    // 超时或非零退出都算失败（之前无条件 return true，会误判停泊成功）
                    if (!p.WaitForExit(30000) || p.ExitCode != 0)
                    {
                        Helpers.Trace.Dbg($"ElevateSetAttrs group failed (exit={p.ExitCode})");
                        return false;
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"ElevateSetAttrs failed/cancelled: {ex.Message}");
                return false;
            }
        }

        /// <summary>新入区条目在 GetIconPositions 里的查表键：虚拟条目为解析名，文件为文件名。</summary>
        private static string DesktopKey(FenceItem i)
            => i.IsVirtual ? i.Path : System.IO.Path.GetFileName(i.Path);

        /// <summary>按桌面图标当前视觉排布，把新入区条目"空间平移"到锚点处：
        /// 保持桌面上的相对网格形状（几行几列原样），顺序为阅读顺序（先上后下、先左后右）。
        /// 分列/分行用坐标轴聚类而非 GetSpacing（其返回值与实际网格不总一致，
        /// 实测约为 2 倍导致并格；同列图标坐标相同、相邻列差一个网格，
        /// 以最小正间距的 0.55 倍为阈值可稳健分割）。查不到桌面位置的条目
        /// （如从资源管理器新拖入的）按原顺序排末尾就近落位。
        /// 调用时图标尚未停泊（仍可见），必须在 ParkItem 之前执行。</summary>
        private void ArrangeByDesktopOrder(List<FenceItem> pending, Point anchor)
        {
            try
            {
                var positions = DesktopIconPark.GetIconPositions();
                var found = new List<(FenceItem Item, int Seq, double X, double Y)>();
                var missing = new List<FenceItem>();
                for (int k = 0; k < pending.Count; k++)
                {
                    var it = pending[k];
                    if (positions.TryGetValue(DesktopKey(it), out var p))
                        found.Add((it, k, p.X, p.Y));
                    else
                        missing.Add(it);
                }

                GetGridSize(out int cols, out int rows);
                int ac = (int)Math.Clamp(Math.Round(anchor.X / CellW), 0, cols - 1);
                int ar = (int)Math.Clamp(Math.Round(anchor.Y / CellH), 0, rows - 1);

                // 既有条目占位视为已占用；pending 条目分配后即时登记
                var occupied = new HashSet<string>(
                    FenceInfo.Items.Where(i => !pending.Contains(i)).Select(i => CellKey(i.X, i.Y)));

                // 阅读顺序处理：先按（行、列）排序，再把桌面网格形状整体平移到
                // 锚点格。包络原点先钳进网格（而非逐格钳），既跟随松手位置，
                // 贴边时也不打散相对顺序；多个条目挤同格时由 FindFreeCell 依次就近外扩，
                // 处理顺序即最终顺序，相对关系保持
                if (found.Count > 0)
                {
                    var colIdx = ClusterAxis(found.Select(t => t.X).ToArray());
                    var rowIdx = ClusterAxis(found.Select(t => t.Y).ToArray());
                    var decorated = new (FenceItem Item, int Seq, int C, int R)[found.Count];
                    for (int i = 0; i < found.Count; i++)
                        decorated[i] = (found[i].Item, found[i].Seq, colIdx[i], rowIdx[i]);
                    var sorted = decorated.OrderBy(t => t.R).ThenBy(t => t.C).ThenBy(t => t.Seq).ToList();

                    int minC = colIdx.Min();
                    int minR = rowIdx.Min();
                    int shapeW = colIdx.Max() - minC + 1;
                    int shapeH = rowIdx.Max() - minR + 1;
                    // 形状比网格大时无法整体容纳，退回左上原点逐格钳制（与之前一致）
                    int ac0 = shapeW >= cols ? 0 : Math.Clamp(ac, 0, cols - shapeW);
                    int ar0 = shapeH >= rows ? 0 : Math.Clamp(ar, 0, rows - shapeH);
                    foreach (var t in sorted)
                    {
                        int tc = (int)Math.Clamp(ac0 + t.C - minC, 0, cols - 1);
                        int tr = (int)Math.Clamp(ar0 + t.R - minR, 0, rows - 1);
                        var cell = FindFreeCell(tc * CellW, tr * CellH, occupied);
                        t.Item.X = cell.X;
                        t.Item.Y = cell.Y;
                        occupied.Add(CellKey(cell.X, cell.Y));
                        Helpers.Trace.Dbg($"Arrange '{DesktopKey(t.Item)}' desktop={t.C}c{t.R}r -> cell ({cell.X:F0},{cell.Y:F0})");
                    }
                }

                foreach (var item in missing)
                {
                    var cell = FindFreeCell(anchor.X, anchor.Y, occupied);
                    item.X = cell.X;
                    item.Y = cell.Y;
                    occupied.Add(CellKey(cell.X, cell.Y));
                    Helpers.Trace.Dbg($"Arrange '{DesktopKey(item)}' desktop=not-found -> cell ({cell.X:F0},{cell.Y:F0})");
                }
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"ArrangeByDesktopOrder failed: {ex.Message}");
                // 兜底：逐个就近螺旋落位，保证条目不至于全挤在 (0,0)
                foreach (var item in pending)
                {
                    var cell = FindFreeCell(anchor.X, anchor.Y);
                    item.X = cell.X;
                    item.Y = cell.Y;
                }
            }
        }

        /// <summary>把一组坐标值聚类成网格索引（0 起）。桌面图标吸附网格：
        /// 同列/同行坐标完全相同（差 ~0），相邻列/行至少差一个网格；
        /// 取最小正间距（&gt;8px 过滤抖动）的 0.55 倍为阈值分割。</summary>
        private static int[] ClusterAxis(double[] vals)
        {
            int n = vals.Length;
            var order = Enumerable.Range(0, n).OrderBy(i => vals[i]).ToArray();
            double minGap = double.MaxValue;
            for (int i = 1; i < n; i++)
            {
                double g = vals[order[i]] - vals[order[i - 1]];
                if (g > 8 && g < minGap) minGap = g;
            }
            // 无正间距（全部同列）时不分割
            double threshold = minGap == double.MaxValue ? double.MaxValue : minGap * 0.55;
            var result = new int[n];
            int cluster = 0;
            result[order[0]] = 0;
            for (int i = 1; i < n; i++)
            {
                if (vals[order[i]] - vals[order[i - 1]] > threshold) cluster++;
                result[order[i]] = cluster;
            }
            return result;
        }

        /// <summary>单个拖入文件建条目入区（桌面文件原地停泊；非桌面文件真实搬入桌面；
        /// 已属其它选区的转移归属）。坐标为占位 0,0，由 ArrangeByDesktopOrder 统一落位。
        /// 无法处理（重名/移动失败/已在区）返回 null。</summary>
        private FenceItem? AddDroppedFileItem(string file)
        {
            var path = file;

            // 从桌面以外的位置拖入（如资源管理器窗口）：真实移动到桌面文件夹
            // （与 Fences 一致：选区属于桌面），桌面文件则原地不动。
            // 公共桌面（所有用户桌面）的快捷方式与用户桌面同等对待：原地停泊、绝不搬移；
            // 无属性写权限的照常入区，停泊阶段统一弹授权（提权辅助进程）
            if (!DesktopIconService.IsOnDesktop(path))
            {
                try
                {
                    var target = System.IO.Path.Combine(DesktopIconService.DesktopPath, System.IO.Path.GetFileName(path));
                    if (File.Exists(target) || Directory.Exists(target))
                        return null;
                    if (File.Exists(path)) File.Move(path, target);
                    else if (Directory.Exists(path)) Directory.Move(path, target);
                    else return null;
                    path = target;
                }
                catch (Exception ex)
                {
                    // 文件被占用/无权限等：跳过该文件，不中断其余拖入
                    Helpers.Trace.Dbg($"Drop move failed ({path}): {ex.Message}");
                    return null;
                }
            }

            // 已属于其它选区的只做转移归属（图标保持停泊状态）
            foreach (var other in FenceManager.Instance.Windows)
            {
                if (ReferenceEquals(other, this)) continue;
                var existing = other.FenceInfo.Items.FirstOrDefault(i =>
                    string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                    other.FenceInfo.Items.Remove(existing);
            }
            if (FenceInfo.Items.Any(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase)))
                return null;

            var pos = new Point(0, 0); // 占位，ArrangeByDesktopOrder 统一落位
            var item = new FenceItem
            {
                Path = path,
                FileName = Services.DesktopIconService.GetShellDisplayName(path),
                X = pos.X,
                Y = pos.Y
            };
            FenceInfo.Items.Add(item);
            return item;
        }

        /// <summary>虚拟 Shell 条目（此电脑/回收站等）拖入建条目：解析名入条目，注册表停泊
        /// 由调用方延后统一执行。已在区内（重复拖入）返回 null。</summary>
        private FenceItem? CreateVirtualItem(string guid)
        {
            var path = "::" + guid;
            if (FenceInfo.Items.Any(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase)))
                return null;

            var item = new FenceItem
            {
                IsVirtual = true,
                Path = path,
                FileName = Services.DesktopIconService.GetShellDisplayName(path),
                X = 0, // 占位，ArrangeByDesktopOrder 统一落位
                Y = 0
            };
            FenceInfo.Items.Add(item);
            return item;
        }

        // ---------- 停泊（隐藏桌面原图标，文件不动） ----------

        /// <summary>停泊条目对应的桌面图标（加隐藏属性），并记录原属性。
        /// 虚拟条目走注册表 HideDesktopIcons 通道。
        /// 已有记录（从其它选区转移来的，文件仍处于停泊）不覆盖，
        /// 否则 H|S 会被当成"原属性"，移出时图标将无法恢复显示。</summary>
        public void ParkItem(FenceItem item)
        {
            if (item.IsVirtual)
            {
                var guid = Helpers.ShellVirtualItem.IsParseName(item.Path) ? item.Path.Substring(2) : null;
                if (guid != null && DesktopIconPark.ParkVirtual(guid, out var vOrig))
                {
                    if (item.OrigVirtualValue == -1 && vOrig != -1)
                        item.OrigVirtualValue = vOrig;
                }
                else
                    Helpers.Trace.Dbg($"ParkVirtual failed: {item.Path}");
                return;
            }

            if (DesktopIconPark.Park(item.Path, out var orig))
            {
                if (item.OrigAttrs < 0 && orig >= 0)
                    item.OrigAttrs = orig;
            }
            else
                Helpers.Trace.Dbg($"Park failed: {item.Path}");
        }

        /// <summary>取消停泊，还原文件属性/注册表值，图标回到桌面原位置。
        /// 返回 false 表示未能还原（公共桌面文件无属性写权限且未授权）——
        /// 图标此时仍处于隐藏状态，调用方应把条目保留在选区继续显示（不提示，重试时再给授权机会）。</summary>
        public bool UnparkItem(FenceItem item) => UnparkItem(item, interactive: true);

        public bool UnparkItem(FenceItem item, bool interactive)
        {
            if (item.IsVirtual)
            {
                if (Helpers.ShellVirtualItem.IsParseName(item.Path))
                    DesktopIconPark.UnparkVirtual(item.Path.Substring(2), item.OrigVirtualValue);
                item.OrigVirtualValue = -1;
                return true;
            }

            // 原属性先留局部变量：确认还原成功才清 item.OrigAttrs，
            // 失败重试用的还是同一份（提前清零会导致重试按 -1 剥离，丢 ReadOnly 等位）
            int origAttrs = item.OrigAttrs;
            DesktopIconPark.Unpark(item.Path, origAttrs);

            // 公共桌面文件还原属性需要管理员权限：优先一次性 ACL 授权（此后免提示），
            // 已可写则普通还原；否则退回按次提权（--set-attrs）
            if (DesktopIconPark.IsParked(item.Path) && DesktopIconService.IsUnderCommonDesktop(item.Path))
            {
                if (interactive && EnsureCommonDesktopWritable(item.Path))
                {
                    DesktopIconPark.Unpark(item.Path, origAttrs);
                    if (!DesktopIconPark.IsParked(item.Path))
                    {
                        item.OrigAttrs = -1;
                        return true;
                    }
                    return false;
                }
                if (!interactive) return false;
                try
                {
                    var a = File.GetAttributes(item.Path);
                    var target = a & ~(System.IO.FileAttributes.Hidden | System.IO.FileAttributes.System);
                    if (ElevateSetAttrs(new List<(string, System.IO.FileAttributes)> { (item.Path, target) }))
                    {
                        item.OrigAttrs = -1;
                        return true;
                    }
                    return false;
                }
                catch { return false; }
            }
            item.OrigAttrs = -1;
            return !DesktopIconPark.IsParked(item.Path);
        }

        /// <summary>取消本选区全部条目的停泊（删除选区/退出程序时调用）。
        /// interactive=true 时对无权限还原的公共桌面条目先弹一次授权；
        /// 返回仍处于隐藏状态（未能还原显示）的条目路径列表（删除选区无处可留时由调用方具名提示）。</summary>
        public List<string> ReleaseAllItems(bool interactive = false)
        {
            if (FenceInfo.Items.Count == 0) return new List<string>();

            // 预检：公共桌面且无属性写权限的条目，一次授权批量还原（避免逐条弹 UAC）
            if (interactive)
            {
                var blocked = new List<FenceItem>();
                foreach (var i in FenceInfo.Items.ToList())
                {
                    if (i.IsVirtual) continue;
                    try
                    {
                        if (DesktopIconService.IsUnderCommonDesktop(i.Path)
                            && DesktopIconPark.IsParked(i.Path)
                            && !DesktopIconPark.CanModify(i.Path))
                            blocked.Add(i);
                    }
                    catch { }
                }
                if (blocked.Count > 0 && !EnsureCommonDesktopWritable(blocked[0].Path))
                {
                    var ops = new List<(string Path, System.IO.FileAttributes Attrs)>();
                    foreach (var i in blocked)
                    {
                        try
                        {
                            var a = File.GetAttributes(i.Path);
                            ops.Add((i.Path, a & ~(System.IO.FileAttributes.Hidden | System.IO.FileAttributes.System)));
                        }
                        catch { }
                    }
                    // 未能一次性授权：退回按次提权（--set-attrs）
                    ElevateSetAttrs(ops);
                }
            }

            DesktopIconPark.BeginBatch();
            try
            {
                foreach (var i in FenceInfo.Items.ToList())
                    UnparkItem(i, interactive: false);
            }
            finally
            {
                DesktopIconPark.EndBatch();
            }

            var stuck = new List<string>();
            foreach (var i in FenceInfo.Items.ToList())
            {
                if (!i.IsVirtual && DesktopIconPark.IsParked(i.Path))
                    stuck.Add(i.Path);
            }
            return stuck;
        }

        /// <summary>
        /// 与桌面状态同步：迁移旧版本数据（文件曾在存储目录，搬回桌面），
        /// 清理已不存在的条目，并停泊全部条目。
        /// </summary>
        public void SyncWithDesktop()
        {
            // 延后执行（首帧之后）期间窗口可能已被删除/关闭：不再被跟踪的选区不同步，
            // 否则会把已还原显示的文件重新停泊成无人认领的孤儿
            if (!FenceManager.Instance.Windows.Contains(this)) return;

            var desktop = DesktopIconService.DesktopPath;
            var missingSync = new List<FenceItem>();

            foreach (var item in FenceInfo.Items.ToList())
            {
                // 旧版本迁移：文件在存储目录里 → 搬回桌面
                if (string.IsNullOrEmpty(item.Path) && !string.IsNullOrEmpty(item.StoredPath))
                {
                    try
                    {
                        var name = System.IO.Path.GetFileName(item.StoredPath);
                        var target = System.IO.Path.Combine(desktop, name);
                        if (File.Exists(target) || Directory.Exists(target))
                            target = System.IO.Path.Combine(desktop,
                                System.IO.Path.GetFileNameWithoutExtension(name)
                                + "_" + Guid.NewGuid().ToString("N").Substring(0, 8)
                                + System.IO.Path.GetExtension(name));

                        if (File.Exists(item.StoredPath))
                            File.Move(item.StoredPath, target);
                        else
                            Directory.Move(item.StoredPath, target);

                        item.Path = target;
                        item.FileName = name;
                    }
                    catch (Exception ex)
                    {
                        Helpers.Trace.Dbg($"Migrate failed: {ex.Message}");
                    }
                    item.StoredPath = null;
                    item.OriginalPath = null;
                }

                if (item.IsVirtual)
                {
                    // 虚拟条目：校验解析名在白名单内（不校验文件系统）
                    var g = Helpers.ShellVirtualItem.IsParseName(item.Path)
                        ? item.Path.Substring(2) : null;
                    if (g == null || !Helpers.ShellVirtualItem.KnownGuids.Any(
                            k => string.Equals(k, g, StringComparison.OrdinalIgnoreCase)))
                    {
                        FenceInfo.Items.Remove(item);
                        continue;
                    }
                    item.IsVirtual = true;
                }
                else if (string.IsNullOrEmpty(item.Path) ||
                    (!File.Exists(item.Path) && !Directory.Exists(item.Path)))
                {
                    // 卷没就绪（外接盘/网络盘断开、开机时盘还没挂上）不断言删除，
                    // 盘回来条目还在；卷在但文件没了才是真删——但也不直接删，
                    // 收进 missingSync 走循环后的对账（先收养改名替身，见 FenceReconciler）
                    if (!string.IsNullOrEmpty(item.Path)
                        && !Services.DesktopIconService.IsVolumeAvailable(item.Path))
                        continue;
                    missingSync.Add(item);
                    continue;
                }

                // 名称规范化为 Shell 显示名（旧数据可能存了带 .lnk 的原始名）
                var displayName = DesktopIconService.GetShellDisplayName(item.Path);
                if (!string.Equals(item.FileName, displayName, StringComparison.Ordinal))
                    item.FileName = displayName;
            }

            // 启动对账（丢图标根治，见 FenceReconciler）：文件消失的条目先收养
            // 改名替身（外部升级重命名 lnk 会继承停泊属性），认不了的才删除，
            // 删除曾停泊条目后还原同扩展名停泊孤儿——绝不遗弃"继承隐藏的替身"。
            if (missingSync.Count > 0)
            {
                var orphans = Services.FenceReconciler.FindParkedOrphans(
                    Services.FenceReconciler.GetTrackedPaths());
                var removedParked = new List<FenceItem>();
                foreach (var m in missingSync)
                {
                    if (!Services.FenceReconciler.TryAdoptSingle(m, orphans))
                        removedParked.Add(m);
                }
                foreach (var m in removedParked)
                    FenceInfo.Items.Remove(m);
                var parkedGone = removedParked.Where(i => i.OrigAttrs >= 0).ToList();
                if (parkedGone.Count > 0)
                {
                    var salvaged = Services.FenceReconciler.SalvageAfterRemove(
                        parkedGone, Services.FenceReconciler.GetTrackedPaths());
                    if (salvaged > 0)
                        Helpers.Trace.Dbg($"SyncWithDesktop salvaged={salvaged}");
                }
                Helpers.Trace.Dbg($"SyncWithDesktop reconcile: missing={missingSync.Count} adopted={missingSync.Count - removedParked.Count} removed={removedParked.Count}");
            }

            // 全部停泊（坐标复位后重新停泊也走这里）；批量模式合并桌面刷新
            DesktopIconPark.BeginBatch();
            try
            {
                foreach (var item in FenceInfo.Items)
                    ParkItem(item);
            }
            finally
            {
                DesktopIconPark.EndBatch();
            }

            // 停泊会写入 OrigAttrs，需在批量停泊完成后落盘（含迁移/清理的变更）
            FenceManager.Instance.Save();
        }

        // ---------- 尺寸调整 ----------

        private void ResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
        {
            // 锁定态双保险：手柄命中已关，正常不会触发
            if (IsEffectivelyLocked) return;
            if (sender is not Thumb thumb || thumb.Tag is not string dir)
                return;

            if (!_resizing)
            {
                _resizing = true;
                _resizeOriginRect = new Rect(Left, Top, Width, Height);
            }

            // 物理像素直算：绕过 WPF 的 DPI 缓存，避免 RDP/多屏 DPI 变化后
            // DiuToPixel 映射到错误的显示器导致西/北边框一拖即钳位到主屏中间
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            if (!Win32Api.GetWindowRect(hwnd, out var cur)) return;
            var wa = Win32Api.GetMonitorWorkingArea(hwnd);
            double scale;
            try { scale = Win32Api.GetWindowScale(hwnd); if (scale <= 0) scale = DpiHelper.DeviceScale(this); }
            catch { scale = DpiHelper.DeviceScale(this); }
            if (scale <= 0) scale = 1.0;

            int minWpx = (int)Math.Round(MinWidth * scale);
            int minHpx = (int)Math.Round(MinHeight * scale);
            int curLeft = cur.Left, curTop = cur.Top, curRight = cur.Right, curBottom = cur.Bottom;

            // Thumb 增量是 DIU，需转像素；w/n 方向靠 Left/Top 移动实现 Right/Bottom 不动的约定
            int dxPx = (int)Math.Round(e.HorizontalChange * scale);
            int dyPx = (int)Math.Round(e.VerticalChange * scale);

            int newLeft = curLeft, newTop = curTop, newRight = curRight, newBottom = curBottom;

            if (dir.Contains('e'))
                newRight = curRight + dxPx;
            if (dir.Contains('s'))
                newBottom = curBottom + dyPx;
            if (dir.Contains('w'))
                newLeft = curLeft + dxPx;
            if (dir.Contains('n'))
                newTop = curTop + dyPx;

            // 钳位到工作区与最小尺寸（像素域内一次性完成，避免分步钳位相互推挤）
            // 东/南：Right/Bottom 不越过 wa
            if (dir.Contains('e'))
                newRight = Math.Min(newRight, wa.Right);
            if (dir.Contains('s'))
                newBottom = Math.Min(newBottom, wa.Bottom);
            // 西/北：Left/Top 不小于 wa，且保证宽高 >= 最小
            if (dir.Contains('w'))
            {
                newLeft = Math.Max(newLeft, wa.Left);
                if (newRight - newLeft < minWpx) newLeft = newRight - minWpx;
            }
            if (dir.Contains('n'))
            {
                newTop = Math.Max(newTop, wa.Top);
                if (newBottom - newTop < minHpx) newTop = newBottom - minHpx;
            }
            // 非 west/north 方向也需保证最小宽高（右/下越界已限，仍需再限宽高）
            if (!dir.Contains('w') && newRight - newLeft < minWpx) newRight = newLeft + minWpx;
            if (!dir.Contains('n') && newBottom - newTop < minHpx) newBottom = newTop + minHpx;

            int newW = newRight - newLeft;
            int newH = newBottom - newTop;
            if (newW < minWpx || newH < minHpx) return;

            // 边缘吸附：仅吸附本次拖动的边，与其它选区同侧边对齐（等宽/等高）或相邻边并排留 4px
            ApplyResizeSnap(dir, GetOtherFenceRectsPx(),
                ref newLeft, ref newTop, ref newRight, ref newBottom, minWpx, minHpx);
            newW = newRight - newLeft;
            newH = newBottom - newTop;
            if (newW < minWpx || newH < minHpx) return;
            // SetWindowPos 走物理像素，无 WPF DIU 二次换算
            _suppressLocationGuard = true;
            try
            {
                Win32Api.SetWindowPos(hwnd, IntPtr.Zero, newLeft, newTop, newW, newH,
                    Win32Api.SWP_NOZORDER | Win32Api.SWP_NOACTIVATE);
                // 同步回 WPF 侧的 DIU 状态，避免下一帧 DragDelta 的增量在错误基准上累积
                Left = newLeft / scale;
                Top = newTop / scale;
                Width = newW / scale;
                Height = newH / scale;
            }
            finally { _suppressLocationGuard = false; }
            // 尺寸重叠处理统一在 DragCompleted（实时钳制会与拖拽手感冲突）
        }

        private void SetResizeThumbsHitTest(bool enabled)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(this))
            {
                if (child is System.Windows.Controls.Grid grid)
                {
                    foreach (var gc in grid.Children)
                    {
                        if (gc is System.Windows.Controls.Primitives.Thumb th)
                            th.IsHitTestVisible = enabled;
                    }
                }
            }
        }

        private void ResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            // 改尺寸结束：只收回"本次拖动新越过"的那条边（留 4px）；
            // _resizing 保持 true 直到钳制完成，防止其中的 Top/Left 修改被弹回
            try
            {
                if (sender is Thumb thumb && thumb.Tag is string dir)
                    ClampResizeAgainstFences(dir);
            }
            finally
            {
                _resizing = false;
            }

            // n/w 手柄改过 Top/Left，同步到持久化字段
            FenceInfo.X = Left;
            FenceInfo.Y = Top;
            // 注意：不钳制条目回画布——缩小选区导致空间不足时，越界图标保持
            // 原坐标被 Canvas 的 ClipToBounds 裁掉（拉大后原样回来），而不是重新堆放
            FenceManager.Instance.Save();
        }

        /// <summary>
        /// 松手时按手柄方向做逐边钳制（留 4px 间隙）。
        /// 只有"本次拖动新越过"的边才收回：对方选区整体位于本窗口原始矩形
        /// 该方向之外、且拖完后确实压进去。并排选区共享水平带导致的固有
        /// 垂直区间相交不算数——那是水平方向的问题，不该砸掉本次的高度。
        /// 宽高两维独立判定，未越界的维保持拖出的尺寸。
        /// </summary>
        private void ClampResizeAgainstFences(string dir)
        {
            const double Gap = 4;
            var r0 = _resizeOriginRect; // 拖动前矩形

            foreach (var w in FenceManager.Instance.Windows)
            {
                if (ReferenceEquals(w, this)) continue;
                var other = new Rect(w.Left, w.Top, w.Width, w.Height);

                bool vertIntersect = Top < other.Bottom && Top + Height > other.Top;

                // 东手柄：对方原本整体在右缘之外，本次右缘压进了对方
                if (dir.Contains('e') &&
                    other.Left >= r0.Right - 0.5 &&          // 对方左缘在我原始右缘外
                    Left + Width > other.Left - Gap &&       // 现在压到了
                    vertIntersect)
                {
                    var clamped = Math.Max(MinWidth, other.Left - Gap - Left);
                    if (clamped < Width) Width = clamped;
                }

                // 西手柄：对方原本整体在左缘之外，本次左缘压进了对方
                if (dir.Contains('w') &&
                    other.Right <= r0.Left + 0.5 &&
                    Left < other.Right + Gap &&
                    vertIntersect)
                {
                    var newW = Math.Max(MinWidth, Left + Width - (other.Right + Gap));
                    if (newW < Width)
                    {
                        Left = Left + Width - newW;
                        Width = newW;
                    }
                }

                bool horizIntersect = Left < other.Right && Left + Width > other.Left;

                // 南手柄：对方原本整体在下缘之外，本次下缘压进了对方
                if (dir.Contains('s') &&
                    other.Top >= r0.Bottom - 0.5 &&
                    Top + Height > other.Top - Gap &&
                    horizIntersect)
                {
                    var clamped = Math.Max(MinHeight, other.Top - Gap - Top);
                    if (clamped < Height) Height = clamped;
                }

                // 北手柄：对方原本整体在上缘之外，本次上缘压进了对方
                if (dir.Contains('n') &&
                    other.Bottom <= r0.Top + 0.5 &&
                    Top < other.Bottom + Gap &&
                    horizIntersect)
                {
                    var newH = Math.Max(MinHeight, Top + Height - (other.Bottom + Gap));
                    if (newH < Height)
                    {
                        Top = Top + Height - newH;
                        Height = newH;
                    }
                }
            }
        }
    }
}
