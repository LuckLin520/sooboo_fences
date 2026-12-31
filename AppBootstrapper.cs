using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SoobooFences.Helpers;
using SoobooFences.Models;
using SoobooFences.Services;
using Gma.System.MouseKeyHook;
using WinForms = System.Windows.Forms;

namespace SoobooFences
{
    /// <summary>
    /// 应用引导类：后台运行 + 托盘 + 全局框选选区 + 全局热键
    /// 选区拖动全程由全局鼠标钩子跟踪，覆盖层只负责显示矩形。
    /// </summary>
    public class AppBootstrapper
    {
        private static Mutex? _mutex;
        private static WinForms.NotifyIcon? _trayIcon;
        private static IKeyboardMouseEvents? _globalHook;

        private static SelectionOverlayWindow? _activeOverlay;
        private static System.Windows.Point? _selectStartPx;
        private static double _overlayScale = 1.0;
        /// <summary>本次框选的物理像素矩形（用于新建选区时直接以物理落位，避免 DIU 中转误差）</summary>
        private static System.Windows.Rect _lastBandPx;
        private static bool _hasLastBandPx;
        // 钩子线程与 UI 线程之间标记"本次框选已取消"，防止覆盖层被异步创建后卡在桌面
        private static volatile bool _selectAborted;
        // 本次手势起点是桌面图标（UIA 判定）：松手后绝不能弹"创建选区"菜单
        private static volatile bool _selectIconGesture;
        private static System.Windows.Threading.DispatcherTimer? _parkWatchdog;
        private static System.Windows.Threading.DispatcherTimer? _proRefreshTimer;
        private static bool _parkCheckRunning;  // 看门狗后台检查防重入
        /// <summary>看门狗缺失宽限：路径→连续不可见轮数。U盘拔掉/网络盘断开/
        /// OneDrive 未同步只会抖一两轮，连续达标才删条目（删前先过卷可达闸）。</summary>
        private static readonly System.Collections.Generic.Dictionary<string, int> _missingStrikes =
            new(System.StringComparer.OrdinalIgnoreCase);
        private const int MissingStrikeLimit = 4; // 约 1 分钟（15s/轮）
        private static Helpers.RecycleBinWatcher? _recycleWatcher;
        private static Windows.WelcomeWindow? _welcome;

        public void Run()
        {
            Helpers.Trace.Reset();

            // 单实例
            _mutex = new Mutex(true, "SoobooFences_SingleInstance", out bool createdNew);
            if (!createdNew)
            {
                Application.Current.Shutdown();
                return;
            }

            // 加载已有选区
            FenceManager.Instance.Load();
            // 开机首屏加速：图标提取（IShellLink 解析 + 缩略图工厂 + ExtractIconEx，
            // 图标多时在 UI 线程会堵住首帧几百毫秒到数秒）挪到后台 STA 线程预热；
            // 窗口先画框和标题，图标就绪后补刷。提取路径与 UI 线程完全一致，
            // 缓存 Freeze 后跨线程安全；失败不缓存，看门狗重试逻辑不变。
            try
            {
                var bootPaths = FenceManager.Instance.Windows
                    .SelectMany(w => w.FenceInfo.Items)
                    .Select(i => i.Path)
                    .Where(p => !string.IsNullOrEmpty(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (bootPaths.Count > 0)
                {
                    Helpers.IconHelper.PreloadAsync(bootPaths, ready =>
                    {
                        if (ready.Count == 0) return;
                        var readySet = new System.Collections.Generic.HashSet<string>(
                            ready, StringComparer.OrdinalIgnoreCase);
                        Application.Current?.Dispatcher.BeginInvoke((Action)(() =>
                        {
                            foreach (var w in FenceManager.Instance.Windows.ToList())
                            {
                                foreach (var item in w.FenceInfo.Items.ToList())
                                {
                                    try
                                    {
                                        if (readySet.Contains(item.Path))
                                            item.RaiseIconRefresh();
                                    }
                                    catch { }
                                }
                            }
                        }));
                    });
                }
            }
            catch (Exception ex) { Helpers.Trace.Dbg($"Icon preload kickoff failed: {ex.Message}"); }
            // 启动即非 PRO（过期/未登录/离线宽限超期）时，超额选区自动还原到桌面
            AuthService.EnforceProFenceLimit();
            // 裁剪发生时给托盘气泡提示（还原的文件都在桌面上，不会丢失）
            AuthService.ProFencesTrimmed += count =>
            {
                try
                {
                    _trayIcon?.ShowBalloonTip(6000, "SooBoo Fences",
                        $"PRO 已过期或状态获取失败（断网），超出免费限额的 {count} 个选区已自动还原到桌面（联网校验成功后自动恢复）",
                        WinForms.ToolTipIcon.Warning);
                }
                catch { }
            };

            // 创建托盘图标
            SetupTray();
            AuthService.AuthChanged += RebuildTrayMenu;

            // 自愈：历史版本异常关机可能已把 settings.json 清空，而图标仍处于停泊态
            // （Hidden|System，桌面上看不见）。此时选区为 0 但桌面残留停泊孤儿，
            // 对用户就是"选区和图标一起丢了"，弹一次确认框帮用户恢复显示。
            // Idle 时再跑孤儿自愈：先让各窗口 Loaded→SyncWithDesktop 完成收养
            // （改名替身优先回选区），兜底只捞真正无人认领的隐藏文件
            Application.Current.Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                (Action)RecoverOrphanedParkedIcons);

            // 管理员运行检测：Windows 设计上禁止向高完整性窗口 OLE 拖放
            // （ChangeWindowMessageFilterEx 也只对 WM_DROPFILES 旧式拖放有效）。
            // 仅当本进程完整性级别真的高于 Explorer（拖入会被拦）时警告——
            // 内置 Administrator 账户下所有进程同为高完整性，拖放正常，不警告
            try
            {
                var principal = new System.Security.Principal.WindowsPrincipal(
                    System.Security.Principal.WindowsIdentity.GetCurrent());
                if (principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)
                    && Win32Api.IsShellDropBlockedByUIPI())
                {
                    _trayIcon?.ShowBalloonTip(8000, "SooBoo Fences",
                        "当前以管理员身份运行，而资源管理器是普通权限：Windows 会阻止向选区拖入文件（光标显示禁止）。请用普通权限运行本程序；收纳公共桌面图标时会单独弹出授权。",
                        WinForms.ToolTipIcon.Warning);
                }
            }
            catch { }

            // 全局鼠标/键盘监听（框选选区 + Win+Space 浮现）
            SetupGlobalMouseHook();
            Helpers.Trace.Dbg("Win+Space taken over via low-level keyboard hook");

            // 显示桌面（Win+D）即时同步：Win+D 会把前台交给 Progman，
            // 用前台变化事件当触发源，不必等轮询周期（否则 Win+D 后选区会短暂被桌面盖住再弹回）
            SetupForegroundWatch();

            // 弹窗不会让选区失效：模态弹窗会禁用选区窗口的输入（见 StartModalInputGuard）
            StartModalInputGuard();

            // 锁屏/解锁会打断 Win+Space 手势（锁屏期间键盘事件不再送达钩子），会话切换时重置
            SetupSessionWatch();

            // 回收站状态监听：选区内回收站图标的空/满随系统实时刷新
            _recycleWatcher = new Helpers.RecycleBinWatcher();
            _recycleWatcher.RecycleBinChanged += RefreshRecycleBinIcons;
            _recycleWatcher.Start();

            // 后台静默刷新用户信息（若已登录）
            if (!string.IsNullOrEmpty(FenceManager.Instance.AuthToken))
            {
                Task.Run(async () =>
                {
                    try { await AuthService.RefreshUserInfoAsync(); }
                    catch (Exception ex) { Helpers.Trace.Dbg($"Startup refresh failed: {ex.Message}"); }
                });
            }

            // 停泊看门狗：属性被外部改动则重新隐藏；文件被删则移除条目
            // （属性方案无 COM 调用，无 Explorer 崩溃风险）。
            // 磁盘检查必须在后台线程做：低级键盘钩子(Win+Space)回调运行在 UI 线程，
            // 钩子回调一旦超时(默认~300ms)系统会静默拔掉钩子且无通知——
            // 此前看门狗在 UI 线程同步做 File 属性 IO，遇到杀毒扫描/磁盘慢就会踩中
            _parkWatchdog = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(15)
            };
            _parkWatchdog.Tick += (s, e) =>
            {
                if (_parkCheckRunning) return; // 上一轮后台检查未完成，跳过本轮
                var snapshot = FenceManager.Instance.Windows
                    .Select(w => (Window: w, Items: w.FenceInfo.Items
                        .Where(i => i.OrigAttrs >= 0 || i.IsVirtual).ToList()))
                    .Where(x => x.Items.Count > 0)
                    .ToList();
                if (snapshot.Count == 0) return;

                _parkCheckRunning = true;
                System.Threading.Tasks.Task.Run(() =>
                {
                    var removed = new List<(FenceWindow Window, FenceItem Item)>();
                    var missingIcons = new List<(FenceWindow Window, FenceItem Item)>();
                    // 本轮卷可达缓存：同一卷只查一次 IsReady/UNC 根
                    var volumeCache = new System.Collections.Generic.Dictionary<string, bool>(
                        System.StringComparer.OrdinalIgnoreCase);
                    bool VolumeOK(string p)
                    {
                        try
                        {
                            var root = System.IO.Path.GetPathRoot(p) ?? string.Empty;
                            if (!volumeCache.TryGetValue(root, out var ok))
                            {
                                ok = Services.DesktopIconService.IsVolumeAvailable(p);
                                volumeCache[root] = ok;
                            }
                            return ok;
                        }
                        catch { return false; }
                    }
                    foreach (var (window, items) in snapshot)
                    {
                        foreach (var item in items)
                        {
                            try
                            {
                                // 虚拟条目：校验注册表值，被外部还原则重新停泊；失败不摘除条目
                                if (item.IsVirtual)
                                {
                                    if (Helpers.ShellVirtualItem.IsParseName(item.Path)
                                        && !Services.DesktopIconPark.IsParkedVirtual(item.Path.Substring(2)))
                                    {
                                        Helpers.Trace.Dbg($"Watchdog repark(virtual): {item.Path}");
                                        Services.DesktopIconPark.EnsureParkedVirtual(item.Path.Substring(2));
                                    }
                                    continue;
                                }
                                // 图标自愈：上次提取失败的条目（IconHelper 不再缓存失败）每轮重试一次，
                                // 成功后在 UI 线程刷新显示——自动更新类应用替换目标瞬间导致的白纸图标可自愈，无需重启
                                if (!Helpers.IconHelper.TryGetCached(item.Path, out var cachedIcon) || cachedIcon == null)
                                    missingIcons.Add((window, item));
                                // 公共桌面且当前无属性写权限的条目：等用户授权（提权辅助进程），
                                // 不反复尝试停泊（每轮都会失败且刷日志）
                                if (!Services.DesktopIconPark.IsParked(item.Path)
                                    && Services.DesktopIconService.IsUnderCommonDesktop(item.Path)
                                    && !Services.DesktopIconPark.CanModify(item.Path))
                                    continue;
                                // 看门狗动作留痕：被重新停泊的条目记日志（排查"拖出后图标又消失"）
                                if (!Services.DesktopIconPark.IsParked(item.Path))
                                    Helpers.Trace.Dbg($"Watchdog repark: {item.Path}");
                                var ok = Services.DesktopIconPark.EnsureParked(item.Path);
                                if (!ok && !System.IO.File.Exists(item.Path) && !System.IO.Directory.Exists(item.Path))
                                {
                                    // 卷没在（外接盘/网络盘断开）不断言、不计数，等盘回来；
                                    // 卷在但文件没了，连续多轮才删，防单轮抖动误删
                                    if (!VolumeOK(item.Path))
                                    {
                                        lock (_missingStrikes) _missingStrikes.Remove(item.Path);
                                        continue;
                                    }
                                    int strikes;
                                    lock (_missingStrikes)
                                    {
                                        strikes = _missingStrikes.TryGetValue(item.Path, out var c) ? c + 1 : 1;
                                        _missingStrikes[item.Path] = strikes;
                                    }
                                    if (strikes >= MissingStrikeLimit)
                                        removed.Add((window, item));
                                }
                                else
                                {
                                    lock (_missingStrikes) _missingStrikes.Remove(item.Path);
                                }
                            }
                            catch { }
                        }
                    }
                    // 无图标条目回 UI 线程重试刷新（提取在 UI/STA 线程执行，与绑定求值一致）
                    if (missingIcons.Count > 0)
                    {
                        var pendingIcons = missingIcons;
                        Application.Current.Dispatcher.BeginInvoke((Action)(() =>
                        {
                            foreach (var (window, item) in pendingIcons)
                            {
                                // 本轮可能已被移除：仍在选区才刷新
                                if (!window.FenceInfo.Items.Contains(item)) continue;
                                try
                                {
                                    Helpers.IconHelper.Invalidate(item.Path);
                                    item.RaiseIconRefresh();
                                }
                                catch { }
                            }
                        }));
                    }
                    // 集合修改与落盘回 UI 线程（ObservableCollection 非线程安全）
                    if (removed.Count > 0)
                    {
                        Application.Current.Dispatcher.BeginInvoke((Action)(() =>
                        {
                            // 删除前先对账（丢图标根治）：外部改名（如 IDEA 升级重命名 lnk）
                            // 会让新文件继承停泊属性，直接删条目会遗弃"继承隐藏的替身"。
                            // 1. 先收养（1 缺失对 1 孤儿且扩展名相同）；
                            // 2. 收养不了的曾停泊条目删除后，还原同扩展名停泊孤儿。
                            var orphans = Services.FenceReconciler.FindParkedOrphans(
                                Services.FenceReconciler.GetTrackedPaths());
                            var removedParked = new List<FenceItem>();
                            int adopted = 0;
                            foreach (var (window, item) in removed)
                            {
                                if (Services.FenceReconciler.TryAdoptSingle(item, orphans))
                                {
                                    adopted++;
                                    lock (_missingStrikes) _missingStrikes.Remove(item.Path);
                                    continue;
                                }
                                window.FenceInfo.Items.Remove(item);
                                lock (_missingStrikes) _missingStrikes.Remove(item.Path);
                                if (item.OrigAttrs >= 0) removedParked.Add(item);
                            }
                            int salvaged = 0;
                            if (removedParked.Count > 0)
                                salvaged = Services.FenceReconciler.SalvageAfterRemove(
                                    removedParked, Services.FenceReconciler.GetTrackedPaths());
                            if (adopted > 0 || salvaged > 0)
                            {
                                // 自动找回属于利好，静默处理（仅记日志，不打扰用户）
                                Helpers.Trace.Dbg($"Watchdog reconcile: adopted={adopted} salvaged={salvaged}");
                            }
                            FenceManager.Instance.Save();
                        }));
                    }
                    _parkCheckRunning = false;
                });
            };
            _parkWatchdog.Start();
            Helpers.Trace.Dbg("Parking watchdog started (15s, background IO)");

            // PRO 状态静默周期刷新：主进程内 DispatcherTimer，与进程同生命周期
            // （无独立进程/服务，用户无法单独终止；退出应用即一并结束）。
            // 仅已登录时发起，失败静默等下一轮；间隔见 AppConfig.ProRefreshIntervalMinutes。
            var proRefreshMinutes = Math.Max(5, Services.AppConfig.ProRefreshIntervalMinutes);
            _proRefreshTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMinutes(proRefreshMinutes)
            };
            _proRefreshTimer.Tick += (s, e) =>
            {
                if (!AuthService.IsLoggedIn) return;
                System.Threading.Tasks.Task.Run(async () =>
                {
                    try { await AuthService.RefreshUserInfoAsync(); }
                    catch (Exception ex) { Helpers.Trace.Dbg($"Pro auto refresh failed: {ex.Message}"); }
                    // 无论刷新成功与否都评估一次：覆盖"离线宽限超期"这类不经过服务端的翻转
                    AuthService.EnforceProFenceLimit();
                });
            };
            _proRefreshTimer.Start();
            Helpers.Trace.Dbg($"Pro refresh timer started ({proRefreshMinutes}min)");

            // 首次安装自动弹一次欢迎页（托盘已就绪，故底部提示的"托盘菜单可再次打开"成立）
            ShowWelcomeIfFirstRun();
        }

        /// <summary>首次安装（此前不存在 settings.json）后自动弹一次欢迎页；之后只从托盘进入。</summary>
        private static void ShowWelcomeIfFirstRun()
        {
            try
            {
                if (!FenceManager.Instance.ShouldShowWelcome) return;
                // 先标记（含落盘）：之后即使本进程异常退出也不再重复打扰
                FenceManager.Instance.MarkWelcomeSeen();
                OpenWelcome();
            }
            catch (Exception ex) { Helpers.Trace.Dbg($"ShowWelcome failed: {ex.Message}"); }
        }

        /// <summary>打开欢迎页（已在显示则前置）。不设 Owner——owned 窗口会被钉在垫底的选区之上；
        /// 位置由 XAML CenterScreen 固定居中，与登录/注册/升级弹窗同一套约定。</summary>
        private static void OpenWelcome()
        {
            if (_welcome != null)
            {
                try
                {
                    if (_welcome.WindowState == WindowState.Minimized) _welcome.WindowState = WindowState.Normal;
                    _welcome.Activate();
                    return;
                }
                catch { _welcome = null; }
            }

            var w = new Windows.WelcomeWindow();
            w.Closed += (_, _) => _welcome = null;
            _welcome = w;
            w.Show();
        }

        private static void SetupTray()
        {
            _trayIcon = new WinForms.NotifyIcon
            {
                Text = "SooBoo Fences",
                Visible = true
            };

            try
            {
                // 优先从 WPF 资源加载打包的图标（Assets/icon.ico 已作为 Resource 嵌入）
                var uri = new Uri("pack://application:,,,/Assets/icon.ico", UriKind.Absolute);
                var streamInfo = Application.GetResourceStream(uri);
                if (streamInfo != null)
                    _trayIcon.Icon = new System.Drawing.Icon(streamInfo.Stream);
                else
                    _trayIcon.Icon = System.Drawing.Icon.ExtractAssociatedIcon(
                        Environment.ProcessPath ?? System.Reflection.Assembly.GetExecutingAssembly().Location)!;
            }
            catch
            {
                try
                {
                    _trayIcon.Icon = System.Drawing.Icon.ExtractAssociatedIcon(
                        Environment.ProcessPath ?? System.Reflection.Assembly.GetExecutingAssembly().Location)!;
                }
                catch
                {
                    _trayIcon.Icon = System.Drawing.SystemIcons.Application;
                }
            }

            RebuildTrayMenu();

            _trayIcon.MouseDoubleClick += (s, e) =>
            {
                if (e.Button == WinForms.MouseButtons.Left)
                    BringAllToFront();
            };
        }

        /// <summary>
        /// 自动排列入口：存在锁定选区时先弹确认——继续则解锁全部并重排，取消则不动。
        /// Pro 状态未确认时本入口也是"解锁全部"，故先判冻结并弹升级窗（否则冻结形同虚设）；
        /// 判定放在自己的确认框之前，避免"先确认再弹墙"的割裂流程。
        /// </summary>
        private static void AutoArrangeWithUnlockConfirm()
        {
            try
            {
                if (FenceManager.Instance.ProLockActive)
                {
                    AuthService.ShowProWall();
                    return;
                }
                if (FenceManager.Instance.AnyLocked)
                {
                    var answer = System.Windows.MessageBox.Show(
                        "将解锁所有选区进行重新排列，确认继续？",
                        "自动排列选区",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);
                    if (answer != MessageBoxResult.Yes)
                        return;
                    FenceManager.Instance.SetAllLocked(false);
                }
                FenceManager.Instance.ArrangeAllOnPrimary();
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"Auto arrange failed: {ex}");
            }
        }

        public static void RebuildTrayMenu()
        {
            if (_trayIcon == null) return;

            // Ensure on UI thread
            if (Application.Current?.Dispatcher != null && !Application.Current.Dispatcher.CheckAccess())
            {
                Application.Current.Dispatcher.Invoke(RebuildTrayMenu);
                return;
            }

            var menu = new WinForms.ContextMenuStrip();
            // 与"快捷方式小箭头"同一模式：文案 = 将要执行的动作，按当前可见态动态显示
            bool anyFenceVisible = FenceManager.Instance.Windows.Any(w => w.IsVisible);
            menu.Items.Add(anyFenceVisible ? "隐藏选区" : "显示选区", null, (s, e) => BringAllToFront());
            menu.Items.Add("自动排列选区", null, (s, e) => AutoArrangeWithUnlockConfirm());

            // 锁定聚合控制：全部已锁定→显示"解锁选区"；否则显示"锁定选区"（一键全锁）
            bool allLocked = FenceManager.Instance.AllLocked;
            menu.Items.Add(allLocked ? "解锁选区" : "锁定选区", null, (s, e) =>
            {
                try
                {
                    // Pro 状态未确认期间全部选区被冻结：解锁入口直接弹升级窗（与选区右键菜单一致）
                    if (allLocked && FenceManager.Instance.ProLockActive)
                    {
                        AuthService.ShowProWall();
                        return;
                    }
                    bool lockedNow = !allLocked;
                    FenceManager.Instance.SetAllLocked(lockedNow);
                    RebuildTrayMenu();
                }
                catch (Exception ex) { Helpers.Trace.Dbg($"Lock all failed: {ex}"); }
            });
            // 快捷方式小箭头显隐（写 HKLM 需管理员，执行时弹 UAC；文案按当前注册表状态动态显示）
            bool arrowsHidden = Services.ShortcutArrowService.IsHidden();
            menu.Items.Add(arrowsHidden ? "显示快捷方式小箭头" : "隐藏快捷方式小箭头",
                null, async (s, e) => await ToggleShortcutArrowsAsync(!arrowsHidden));

            menu.Items.Add(new WinForms.ToolStripSeparator());

            bool loggedIn = AuthService.IsLoggedIn;
            if (!loggedIn)
            {
                menu.Items.Add("登录", null, (s, e) => ShowLogin());
                menu.Items.Add("注册", null, (s, e) => ShowRegister());
            }
            else
            {
                var statusItem = new WinForms.ToolStripMenuItem($"PRO状态：{AuthService.CurrentProStatusDisplay}") { Enabled = false };
                menu.Items.Add(statusItem);

                var proStatus = AuthService.CurrentProStatus;
                if (proStatus != ProStatus.NotActive)
                {
                    // Unknown（断网未获取到）时到期时间显示"获取失败"
                    var expireItem = new WinForms.ToolStripMenuItem($"PRO到期时间: {AuthService.ProExpireDisplayText}") { Enabled = false };
                    menu.Items.Add(expireItem);
                }

                // 非 PRO 有效态都提供升级/续费入口，保证用户始终有手动恢复通道
                if (!AuthService.IsPermanent || AuthService.CurrentProStatus != ProStatus.Active)
                {
                    menu.Items.Add("升级/续费PRO版本", null, (s, e) => AuthService.ShowProWall());
                }

                menu.Items.Add("刷新PRO状态", null, async (s, e) => await DoRefreshProAsync());

                menu.Items.Add("退出登录", null, async (s, e) => await DoLogoutAsync());
            }

            menu.Items.Add(new WinForms.ToolStripSeparator());
            bool autoStartEnabled = Services.AutoStartupService.IsEnabled();
            menu.Items.Add(autoStartEnabled ? "开机自启：开" : "开机自启：关",
                null, (s, e) => ToggleAutoStartup(!autoStartEnabled));
            // 欢迎页只在首次安装自动弹；此处是无门槛的再次入口
            menu.Items.Add("使用帮助", null, (s, e) => OpenWelcome());
            menu.Items.Add("检查更新", null, async (s, e) => await CheckForUpdateAsync());
            var version = GetAppVersion();
            var versionItem = new WinForms.ToolStripMenuItem($"版本 v{version}") { Enabled = false };
            menu.Items.Add(versionItem);

            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add("退出", null, (s, e) => Exit());
            _trayIcon.ContextMenuStrip = menu;
        }

        private static void ShowLogin()
        {
            CloseAllAuthWindows();
            var w = new Windows.LoginWindow();
            // 不设 Owner（owned 窗口会把垫底的选区拉到顶层）；位置由 XAML CenterScreen 固定居中
            w.ShowDialog();
        }

        private static void ShowRegister()
        {
            CloseAllAuthWindows();
            var w = new Windows.RegisterWindow();
            w.ShowDialog();
        }

        /// <summary>托盘「登录/注册」入口互斥：打开前先关掉所有已打开的登录/注册窗口，
        /// 防止连点托盘或弹窗切换路径残留导致出现两个同类窗口。
        /// 经 Application.Current.Windows 查找，覆盖任意路径打开的窗口。</summary>
        private static void CloseAllAuthWindows()
        {
            foreach (var w in Application.Current.Windows.OfType<System.Windows.Window>().ToArray())
            {
                if (w is Windows.LoginWindow || w is Windows.RegisterWindow)
                {
                    try { w.Close(); }
                    catch (Exception ex) { Helpers.Trace.Dbg($"Close auth window failed: {ex.Message}"); }
                }
            }
        }

        private static async Task DoLogoutAsync()
        {
            try { await AuthService.LogoutAsync(); }
            catch (Exception ex) { Helpers.Trace.Dbg($"DoLogout failed: {ex.Message}"); }
        }

        private static async Task DoRefreshProAsync()
        {
            if (!AuthService.IsLoggedIn) return;
            try
            {
                Helpers.Trace.Dbg("Manual Pro refresh triggered");
                await AuthService.RefreshUserInfoAsync();
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"Manual Pro refresh failed: {ex.Message}");
            }
        }

        /// <summary>切换开机自启动（写 HKCU Run，无需提权，弹窗确认后执行）。</summary>
        private static void ToggleAutoStartup(bool enable)
        {
            var action = enable ? "开启" : "关闭";
            var answer = System.Windows.MessageBox.Show(
                $"是否{action}开机自启动？",
                $"开机自启",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;

            try
            {
                Services.AutoStartupService.SetEnabled(enable);
                Helpers.Trace.Dbg($"Auto startup toggled: enable={enable}");
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"Auto startup toggle failed: {ex.Message}");
                System.Windows.MessageBox.Show($"{action}失败：{ex.Message}", "开机自启",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            RebuildTrayMenu();
        }

        /// <summary>切换快捷方式小箭头显隐（写 HKLM + 重启资源管理器，需 UAC 提权）。</summary>
        private static async Task ToggleShortcutArrowsAsync(bool hide)
        {
            var action = hide ? "隐藏" : "显示";
            var answer = System.Windows.MessageBox.Show(
                $"{action}快捷方式小箭头需要重启资源管理器（任务栏会短暂消失后自动恢复，且仅对桌面图标生效），是否继续？",
                $"{action}快捷方式小箭头",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;

            try
            {
                // WaitForExit 可能达 30s（等 explorer 重启），放后台线程避免卡 UI
                await System.Threading.Tasks.Task.Run(() => Services.ShortcutArrowService.Apply(hide));
                Helpers.Trace.Dbg($"Shortcut arrows toggled: hide={hide}");
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"Shortcut arrow toggle failed: {ex.Message}");
                System.Windows.MessageBox.Show($"{action}失败：{ex.Message}", $"{action}快捷方式小箭头",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            RebuildTrayMenu();
        }

        /// <summary>更新流程（检查→确认→下载）进行中标记：防止重复点击托盘"检查更新"并发多条流程</summary>
        private static bool _updateFlowRunning;
        private static Windows.UpdateDownloadWindow? _updateWindow;

        /// <summary>检查更新：对比 GitHub 最新 Release 与当前版本，弹窗确认后下载安装并自动退出。
        /// 重复触发时不发起新流程：下载窗口开着则置前，否则托盘气泡提示进行中。</summary>
        private static async Task CheckForUpdateAsync()
        {
            if (_updateFlowRunning)
            {
                var open = _updateWindow;
                if (open != null)
                {
                    try { open.Activate(); } catch { /* 窗口可能正在关闭 */ }
                }
                else
                {
                    _trayIcon?.ShowBalloonTip(3000, "SooBoo Fences", "正在检查更新，请稍候…", WinForms.ToolTipIcon.Info);
                }
                return;
            }
            _updateFlowRunning = true;
            try
            {
                Services.UpdateService.ReleaseInfo? release;
                try
                {
                    release = await Services.UpdateService.CheckLatestAsync();
                }
                catch (Exception ex)
                {
                    Helpers.Trace.Dbg($"Update check failed: {ex.Message}");
                    System.Windows.MessageBox.Show($"检查更新失败：{ex.Message}", "检查更新",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (release == null || !Services.UpdateService.IsNewer(Services.AppConfig.AppVersion, release.Version))
                {
                    System.Windows.MessageBox.Show($"当前已是最新版（v{Services.AppConfig.AppVersion}）", "检查更新");
                    return;
                }

                var answer = System.Windows.MessageBox.Show(
                    $"检测到新版本 v{release.Version}，是否更新？", "检查更新",
                    MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes) return;

                var dlg = new Windows.UpdateDownloadWindow(release);
                _updateWindow = dlg;
                dlg.ShowDialog();
            }
            finally
            {
                _updateWindow = null;
                _updateFlowRunning = false;
            }
        }

        private static string GetAppVersion()
        {
            try
            {
                var cfg = Services.AppConfig.AppVersion;
                if (!string.IsNullOrWhiteSpace(cfg))
                    return cfg.Trim().TrimStart('v', 'V');
            }
            catch { }
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                var ver = asm.GetName().Version;
                if (ver != null) return $"{ver.Major}.{ver.Minor}.{ver.Build}";
                var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(asm.Location);
                if (!string.IsNullOrWhiteSpace(info.FileVersion)) return info.FileVersion!;
            }
            catch { }
            return "1.0.0";
        }

        // 浮起前的原前台窗口：沉底时把活动窗口身份还给它。
        // 不记录的话选区沉底后仍是"活动窗口"，之后开始菜单等关闭时
        // Windows 会把前台还给选区并把它拉回顶部（表现为单个选区莫名浮现）
        private static IntPtr _prevForeground;

        private static void SetAllFloating(bool floating)
        {
            var windows = FenceManager.Instance.Windows;

            if (floating)
            {
                // 记下"浮起前用户正在用的窗口"，沉底时交还。
                // 只接受可用应用窗口：桌面宿主（Progman/WorkerW）、最小化或不可见窗口都不接前台，
                // 否则沉底时把桌面层抬起来（所有应用被盖住）。退化为 z 序最顶的应用窗口。
                var fg = Win32Api.GetForegroundWindow();
                bool fgIsFence = windows.Any(w =>
                    new System.Windows.Interop.WindowInteropHelper(w).Handle == fg);
                _prevForeground = (!fgIsFence && Win32Api.IsUsableForegroundTarget(fg))
                    ? fg
                    : Win32Api.FindTopApplicationWindow();
                Helpers.Trace.Dbg($"float-on: 浮起前前台=「{fg.ToInt64():X}」 交还目标=「{_prevForeground.ToInt64():X}」");
            }

            foreach (var w in windows)
            {
                if (floating && !w.IsVisible)
                    w.Show();
                w.SetFloating(floating);
            }

            // 沉底时交还前台（浮现不再抢前台：抢前台会让当前应用失焦，全屏窗口会退出全屏、
            // 部分应用会把自己的窗口收起来，表现为"Win+Space 后应用窗口被隐藏"）
            if (!floating)
            {
                // 沉底后把前台还给浮起前的窗口，选区不再残留"活动窗口"身份。
                // 交还只用温和请求（allowTricks:false）——强抢时的 AttachThreadInput + 注入 Alt
                // 会让用户紧接着的第一次点击被系统吃掉。目标失效时退回 z 序最顶的应用窗口。
                var target = Win32Api.IsUsableForegroundTarget(_prevForeground)
                    ? _prevForeground
                    : Win32Api.FindTopApplicationWindow();
                Helpers.Trace.Dbg($"float-off: 交还前台目标=「{target.ToInt64():X}」 原记录=「{_prevForeground.ToInt64():X}」");
                _prevForeground = IntPtr.Zero;
                if (target != IntPtr.Zero)
                    Win32Api.ForceForeground(target, allowTricks: false);
            }
            // Win+Space 浮现/沉底也会改变可见态，托盘"隐藏/显示选区"文案跟着刷新
            RebuildTrayMenu();
        }

        private static void BringAllToFront()
        {
            // 有任一可见则全部隐藏，否则全部显示。
            // 显示后一律压到 z 序最底，与其它所有路径统一（除 Win+Space 浮现外，选区永远在所有应用之下）。
            // 注意不能只做 SetTopmost(false)：Show() 本身会把窗口设为前台窗口，循环里逐个 Show 会让
            // 最后一个显示完的选区一直停在前台（压在所有应用之上，直到用户点别处才回底）。
            // 这里逐个显示并显式压底，最后把前台交还给原来的应用（温和请求，见 ForceForeground）。
            bool anyVisible = FenceManager.Instance.Windows.Any(w => w.IsVisible);
            if (anyVisible)
            {
                foreach (var w in FenceManager.Instance.Windows)
                    w.Hide();
            }
            else
            {
                var prevFg = Win32Api.GetForegroundWindow();
                foreach (var w in FenceManager.Instance.Windows)
                {
                    w.Show();
                    w.SetTopmost(false);
                    w.DropToBottom();
                }
                var target = Win32Api.IsUsableForegroundTarget(prevFg)
                    ? prevFg
                    : Win32Api.FindTopApplicationWindow();
                Helpers.Trace.Dbg($"tray-show: 选区已贴底显示，交还前台目标=「{target.ToInt64():X}」");
                if (target != IntPtr.Zero)
                    Win32Api.ForceForeground(target, allowTricks: false);
            }
            // 同步托盘菜单文案（隐藏/显示选区按当前可见态显示）
            RebuildTrayMenu();
        }

        private static Helpers.Win32Api.WinEventProc? _fgHookProc;
        private static IntPtr _fgHook;

        /// <summary>前台窗口变化 → 立即重算所有选区的"显示桌面态置顶"。Win+D 会把前台交给 Progman，
        /// 后台事件回调挂在安装线程的消息循环上（本方法由 UI 线程调用），故转 UI 线程操作窗口。</summary>
        private static void SetupForegroundWatch()
        {
            _fgHookProc = (_, evt, _, _, _, _, _) =>
            {
                if (evt != Helpers.Win32Api.EVENT_SYSTEM_FOREGROUND) return;
                var app = Application.Current;
                if (app == null) return;
                app.Dispatcher.BeginInvoke((Action)(() =>
                {
                    // 顺手起一小段同步档：前台事件常常先于桌面 z 序更新到达，
                    // 单次同步会扑空，靠 12ms 档在随后几个 tick 内跟上。
                    foreach (var w in FenceManager.Instance.Windows) { w.SyncDesktopCover(); w.PulseDesktopSync(250); }
                }));
            };
            _fgHook = Helpers.Win32Api.SetWinEventHook(
                Helpers.Win32Api.EVENT_SYSTEM_FOREGROUND, Helpers.Win32Api.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero, _fgHookProc, 0, 0, Helpers.Win32Api.WINEVENT_OUTOFCONTEXT);
            Helpers.Trace.Dbg($"foreground watch installed hook=0x{_fgHook.ToInt64():X}");
        }

        private static System.Windows.Threading.DispatcherTimer? _modalInputGuard;

        /// <summary>弹窗输入看守。本进程的模态弹窗会禁用其它窗口的输入——MessageBox 禁用"当时活动
        /// 的那一个"，WPF 的 ShowDialog 禁用本进程全部其它窗口（实测）。被禁用的窗口收不到任何鼠标
        /// 输入，表现为"弹窗一出现，选区就点不动、拖不动、图标打不开"。选区是桌面级 UI，不应被应用内
        /// 弹窗锁定，故常驻看守把 enabled 恢复（实测恢复后系统不会重新禁用；锁定功能走
        /// IsHitTestVisible，不受影响）。</summary>
        private static void StartModalInputGuard()
        {
            _modalInputGuard = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(150)
            };
            _modalInputGuard.Tick += (s, e) =>
            {
                foreach (var w in FenceManager.Instance.Windows) w.EnsureInteractive();
            };
            _modalInputGuard.Start();
        }

        private static void SetupGlobalMouseHook()
        {            _globalHook = Hook.GlobalEvents();
            _globalHook.MouseDownExt += GlobalHook_MouseDownExt;
            _globalHook.MouseMoveExt += GlobalHook_MouseMoveExt;
            _globalHook.MouseUpExt += GlobalHook_MouseUpExt;

            // Win+Space 为系统保留（输入法切换），RegisterHotKey 注册不上，
            // 用低级键盘钩子直接接管：触发浮现并吞掉按键
            _globalHook.KeyDown += GlobalHook_KeyDown;
            _globalHook.KeyUp += GlobalHook_KeyUp;
        }

        /// <summary>锁屏/解锁会打断 Win/Space 手势：锁屏期间键盘事件不再送达低级钩子，手势的"按下"
        /// 状态（以及系统侧的 Win 幻影）会残留到解锁之后——表现就是解锁后按 Space 被当成本手势吞掉
        /// （空格打不出来）、选区闪一下，且要再按一次 Win 才清除。会话切换时把两侧状态一起清干净；
        /// 回到会话时若手势残留，再清系统侧幻影并把可能浮着的选区收回沉底。</summary>
        private static void SetupSessionWatch()
        {
            Microsoft.Win32.SystemEvents.SessionSwitch += (_, e) =>
            {
                bool unlocking = e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock;
                if (!unlocking && e.Reason != Microsoft.Win32.SessionSwitchReason.SessionLock) return;

                bool inFlight = _winDownAt != 0 || _winSpaceActive || _awaitingWinRelease || _winDPreempted;
                Helpers.Trace.Dbg(
                    $"session: {(unlocking ? "解锁" : "锁屏")} 重置手势状态 inFlight={inFlight} winDownAt={_winDownAt} winSpaceActive={_winSpaceActive} awaiting={_awaitingWinRelease}");

                _winDownAt = 0;
                _spaceDownAt = 0;
                _winSpaceActive = false;
                _awaitingWinRelease = false;
                _winDPreempted = false;

                if (!unlocking)
                {
                    _gestureInFlightAtLock = inFlight;
                    return;   // 锁屏瞬间不做动作：会话正在切走，注入合成键、操作窗口都没有意义
                }

                if (!inFlight && !_gestureInFlightAtLock) return;
                _gestureInFlightAtLock = false;
                _ignoreInjectedUntil = Environment.TickCount64 + 300;
                Win32Api.ResetWinKeyState();
                Application.Current?.Dispatcher.BeginInvoke((Action)(() =>
                {
                    foreach (var w in FenceManager.Instance.Windows) w.SetFloating(false);
                }));
            };
            Helpers.Trace.Dbg("session watch installed (lock/unlock 重置 Win+Space 手势状态)");
        }

        private static bool _winDPreempted;       // 本轮 Win 手势里已为 Win+D 起过同步档（防自动重复）
        private static bool _winSpaceActive;      // 本轮 Win+Space 浮现中
        private static bool _awaitingWinRelease;  // 手势以"先松 Space"结束，等手势尾巴的 Win 抬起（只吞这一次）
        private static long _ignoreInjectedUntil; // 注入合成按键的时间窗，期间放行 LWin/RWin 抬起
        private static long _winDownAt;            // 最近一次 Win 按下时刻（顺序判定用）
        private static long _spaceDownAt;          // 最近一次 Space 按下时刻（自动重复过滤用）
        private static bool _gestureInFlightAtLock; // 锁屏那一刻手势未完（抬起不会再送达钩子，解锁时补清）

        // 按住 Win+Space = 浮现查看；松开任一键 = 恢复沉底。
        //
        // 吞键纪律（实测教训）：
        //  - Space 只吞 KeyDown（防输入法切换）。绝不能吞 KeyUp——系统收不到
        //    Space 抬起会残留"Space 按着"的幻影状态，之后单独按 Win 时
        //    幻影 Space 与 Win 误配对，双击 Win 也会误触浮现；
        //  - Win 抬起只吞"手势结束的那一次"（Space 先松手后紧跟的 trailing 抬起，
        //    或 Space 还按着时的抬起），且吞后必须注入合成 Win 抬起补偿——
        //    否则系统认为 Win 一直按着，打字全变成 Win+字母。
        //    手势结束后再独立按 Win 完全放行（开始菜单等原生功能正常）。
        private static long _lastSpaceDiagAt;     // Space 诊断日志限流（正常打字也会走到）
        private static long _lastSpaceEatDiagAt;  // 吞键诊断日志限流（与 _lastSpaceDiagAt 同节奏）
        /// <summary>上一窗口内被限流吞掉的 Space 次数（随下一行日志一起报出，信息不丢）</summary>
        private static int _spaceDiagSuppressed;
        private static long _lastWinDiagAt;       // Win 键诊断日志限流（同 Space）
        private static int _winDiagSuppressed;

        private static void GlobalHook_KeyDown(object? sender, WinForms.KeyEventArgs e)
        {
            if (e.KeyCode == WinForms.Keys.LWin || e.KeyCode == WinForms.Keys.RWin)
            {
                _winDownAt = Environment.TickCount64;
                // Win 手势期间把同步拉到 12ms 档：只提高"发现桌面翻转"的频率，不改任何行为
                // （桌面没抬起时同步是空操作）。Win+D 的桌面翻转需要在几十毫秒内跟上。
                var app = Application.Current;
                if (app != null)
                {
                    app.Dispatcher.BeginInvoke((Action)(() =>
                    {
                        foreach (var w in FenceManager.Instance.Windows) w.PulseDesktopSync(2000);
                    }));
                }
                // 诊断：确认钩子在该前台应用下能否收到 Win 键（UIPI 隔离时收不到）。
                // 与 Space 同样限流（30s 一行 + 期间被吞次数）——按 Win 组合键很频繁
                var nowWinDiag = Environment.TickCount64;
                if (nowWinDiag - _lastWinDiagAt >= 30000)
                {
                    Helpers.Trace.Dbg($"{e.KeyCode} down (fg hook alive) suppressed={_winDiagSuppressed}");
                    _lastWinDiagAt = nowWinDiag;
                    _winDiagSuppressed = 0;
                }
                else
                {
                    _winDiagSuppressed++;
                }
                return;
            }

            if (e.KeyCode != WinForms.Keys.Space)
            {
                // Win+D：Shell 会翻转"显示桌面"（把桌面层抬到所有普通窗口之上）。
                // 钩子回调内不能改 z 序（回调期间输入被 hook 卡住，SetWindowPos 返回成功但不生效），
                // 因此只交回消息循环，由窗口起 12ms 同步档跟随真实桌面状态切换。
                if (e.KeyCode == WinForms.Keys.D && Win32Api.IsWinPressed && !_winDPreempted)
                {
                    _winDPreempted = true;   // 按住 Win+D 的自动重复只处理一次
                    var app = Application.Current;
                    if (app != null)
                    {
                        app.Dispatcher.BeginInvoke((Action)(() =>
                        {
                            Helpers.Trace.Dbg($"Win+D: 12ms 同步档启动 raised={Win32Api.IsDesktopRaised()}");
                            foreach (var w in FenceManager.Instance.Windows) w.PulseDesktopSync(1500);
                        }));
                    }
                }
                return;
            }

            // Win 手势判定：只要本轮收到过 Win 按下（_winDownAt != 0）就成立，不依赖 GetAsyncKeyState
            // —— Win 键的实时状态在某些前台应用下读不到，只按它判断会漏接管，
            // 让 Win+Space 落到系统手里（切输入法 + 弹全屏的"Windows 输入体验"浮层，盖住应用并吞掉点击）。
            bool winHand = _winDownAt != 0 || _winSpaceActive || Win32Api.IsWinPressed;
            if (!winHand)
            {
                // 无 Win 的普通 Space（打字）：限流记录（30s 一行 + 期间被吞掉的次数），
                // 用于排查"键没到钩子/状态丢失"，同时避免打字时把日志刷满
                var nowDiag = Environment.TickCount64;
                if (nowDiag - _lastSpaceDiagAt >= 30000)
                {
                    Helpers.Trace.Dbg($"Space down w/o win hand: winDownAt={_winDownAt} winPressed={Win32Api.IsWinPressed} suppressed={_spaceDiagSuppressed}");
                    _lastSpaceDiagAt = nowDiag;
                    _spaceDiagSuppressed = 0;
                }
                else
                {
                    _spaceDiagSuppressed++;
                }
                return;
            }

            e.Handled = true;            // 阻止系统的输入法切换（仅 KeyDown）
            e.SuppressKeyPress = true;

            // 吞键诊断（30s 一行，与"no win hand"同节奏）：被吞的 Space 处在什么手势状态。
            // 后面两条分支都是静默 return（自动重复、winDownAt=0 的幻影判定），
            // 一旦手势状态残留（如锁屏丢了抬起事件），只有这行能定位"Space 为何打不出来"。
            var nowEatDiag = Environment.TickCount64;
            if (nowEatDiag - _lastSpaceEatDiagAt >= 30000)
            {
                Helpers.Trace.Dbg($"Space eaten: winDownAt={_winDownAt} winSpaceActive={_winSpaceActive} awaitingWinRelease={_awaitingWinRelease} winPressed={Win32Api.IsWinPressed}");
                _lastSpaceEatDiagAt = nowEatDiag;
            }

            // Space 自动重复（按住期间每秒几十次）：只吞不处理
            if (_winSpaceActive) { _spaceDownAt = Environment.TickCount64; return; }

            // 顺序判定：Win 物理按着未松（KeyUp 已清零 _winDownAt）即可触发，
            // 不限时长——按住 Win 反复按 Space 应该每次都浮现。
            // 幻影防护靠 KeyUp 放行（系统 Space 状态不残留）+ 这里的顺序要求
            if (_winDownAt == 0) return;

            _spaceDownAt = Environment.TickCount64;
            _winSpaceActive = true;
            // 新一轮浮现开始，清掉上一轮"等 Win 尾巴"标记
            // （否则松 Win 时会被当尾巴吞除、注入多余的合成键）
            _awaitingWinRelease = false;
            Helpers.Trace.Dbg("Win+Space hold -> float on");
            Application.Current.Dispatcher.BeginInvoke((Action)(() => SetAllFloating(true)));
        }

        private static void GlobalHook_KeyUp(object? sender, WinForms.KeyEventArgs e)
        {
            // Space 抬起：放行给系统（防幻影状态），但若浮现中则沉底
            if (e.KeyCode == WinForms.Keys.Space)
            {
                _spaceDownAt = 0;
                if (_winSpaceActive)
                {
                    _winSpaceActive = false;
                    // 手势以"先松 Space"结束：Win 可能还按着，其下一次抬起
                    // 是本手势的尾巴，标记等待吞除（只吞这一次）
                    _awaitingWinRelease = true;
                    Application.Current.Dispatcher.BeginInvoke((Action)(() => SetAllFloating(false)));
                }
                return;
            }

            bool winKey = e.KeyCode == WinForms.Keys.LWin || e.KeyCode == WinForms.Keys.RWin;
            if (!winKey) return;

            // 合成 Win 抬起（我们为清除幻影注入的）不能清状态：它不代表真实手势结束
            if (Environment.TickCount64 < _ignoreInjectedUntil)
                return;

            _winDownAt = 0;
            _winDPreempted = false;   // Win 抬起，下一轮手势重新触发

            if (_winSpaceActive)
            {
                // 松开 Win（Space 还按着）：手势结束。
                // 吞掉真实抬起（防开始菜单）并注入合成序列清除幻影
                e.Handled = true;
                _winSpaceActive = false;
                _spaceDownAt = 0;
                Helpers.Trace.Dbg("Win+Space release -> float off + reset win state");
                Application.Current.Dispatcher.BeginInvoke((Action)(() => SetAllFloating(false)));

                _ignoreInjectedUntil = Environment.TickCount64 + 300;
                Win32Api.ResetWinKeyState();
                return;
            }

            if (_awaitingWinRelease)
            {
                // 手势尾巴的 Win 抬起（Space 已先松）：吞掉防开始菜单。
                // 必须注入合成 Win 抬起补偿（否则系统认为 Win 按着，字母全变快捷键）
                e.Handled = true;
                _awaitingWinRelease = false;
                _ignoreInjectedUntil = Environment.TickCount64 + 300;
                Win32Api.ResetWinKeyState();
                return;
            }

            // 手势早已结束的独立 Win 按下/抬起：完全放行（原生开始菜单等正常）
        }

        private static long _lastOwnHitLogAt;   // "点击落在本程序窗口上"最多 1s 记一行

        private static void GlobalHook_MouseDownExt(object? sender, MouseEventExtArgs e)
        {
            var hitRoot = Win32Api.RootWindowAt(e.X, e.Y);
            bool ownHit = hitRoot != IntPtr.Zero && Win32Api.IsOwnProcessWindow(hitRoot);

            // 点在选区之外（桌面空白处/其它应用/任务栏）：清掉所有选区的图标选中态，与资源管理器一致
            if (!ownHit)
                ClearAllItemSelection();

            if (e.Button != WinForms.MouseButtons.Left)
                return;

            // 诊断：点击落在本程序窗口（选区）上时，下面的应用收不到这次点击——
            // 排查"点应用没反应/无法置顶"时靠这行确证是不是选区挡住了落点
            if (ownHit && Environment.TickCount64 - _lastOwnHitLogAt > 1000)
            {
                _lastOwnHitLogAt = Environment.TickCount64;
                Helpers.Trace.Dbg($"mouse down ({e.X},{e.Y}) 命中本程序窗口，下面的应用收不到本次点击");
            }

            // 仅在桌面区域触发框选
            if (!Win32Api.IsDesktopPoint(e.X, e.Y))
                return;

            if (_activeOverlay != null || _selectStartPx != null)
                return;

            _selectAborted = false;
            _selectIconGesture = false;
            _selectStartPx = new System.Windows.Point(e.X, e.Y);
            _hasLastBandPx = false;
            // 多屏 DPI：起点的缩放决定本次框选的 DIU 换算基准，避免用上一屏的旧 _overlayScale 导致新建位置偏移
            _overlayScale = Helpers.Win32Api.GetScaleForPoint(_selectStartPx.Value);
            if (_overlayScale <= 0) _overlayScale = 1.0;
            // 注：按下不记日志（每次桌面点击都会走到，纯噪声）；真正有动作时在 MouseUp 侧记一行

            // 异步判断按下处是否为桌面图标（UI Automation，排队在 UI 线程执行。
            // 用 Normal 优先级：与本手势后续的覆盖层/菜单任务同队列、FIFO 先执行，
            // 保证菜单任务运行时判定结果一定已就绪）
            Application.Current.Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Normal, (Action)(() =>
            {
                if (_selectStartPx == null || _selectAborted)
                {
                    Helpers.Trace.Dbg("UIA check skipped (selection ended)");
                    return;
                }
                bool icon = DesktopHitTest.IsIconAtPoint(e.X, e.Y);
                if (icon)
                {
                    _selectAborted = true; // 按在图标上：不框选；若覆盖层已创建，会在下次移动时关闭
                    _selectIconGesture = true;
                }
            }));
        }

        /// <summary>清除所有选区图标的选中态（钩子回调不在 UI 线程，需切回）。</summary>
        private static void ClearAllItemSelection()
        {
            var app = Application.Current;
            if (app == null) return;
            app.Dispatcher.BeginInvoke((Action)(() =>
            {
                foreach (var w in FenceManager.Instance.Windows)
                    w.ClearItemSelection();
            }), System.Windows.Threading.DispatcherPriority.Normal);
        }

        private static Rect BuildSelectionRect(int x, int y)
        {
            // 用 MouseDown 时缓存的起点 DPI，避免每帧 P/Invoke 导致卡顿；_overlayScale 在 MouseDown 已按起点实时设置
            var scale = _overlayScale > 0 ? _overlayScale : 1.0;
            var start = DpiHelper.PixelToDiu(_selectStartPx!.Value, scale);
            var current = DpiHelper.PixelToDiu(new System.Windows.Point(x, y), scale);
            return new Rect(
                Math.Min(start.X, current.X),
                Math.Min(start.Y, current.Y),
                Math.Abs(current.X - start.X),
                Math.Abs(current.Y - start.Y));
        }

        private static void GlobalHook_MouseMoveExt(object? sender, MouseEventExtArgs e)
        {
            if (_selectStartPx == null)
                return;
            // 移动事件自带的 Button 状态不可靠（硬件/注入输入携带方式不同），
            // 用异步键状态判断左键是否仍按住
            if (!Win32Api.IsLeftButtonDown)
                return;

            if (_selectAborted)
            {
                // 按在图标上拖动文件：确保误建的覆盖层被关闭
                if (_activeOverlay != null)
                    Application.Current.Dispatcher.BeginInvoke((Action)(() => _activeOverlay?.Close()));
                return;
            }

            var rect = BuildSelectionRect(e.X, e.Y);
            if (rect.Width < 4 && rect.Height < 4)
                return;

            // 钩子回调在非 UI 线程，创建/更新覆盖层均调度回主线程（懒创建：拖动开始后才出现）
            Application.Current.Dispatcher.BeginInvoke((Action)(() =>
            {
                if (_selectStartPx == null)
                    return;
                if (_selectAborted)
                {
                    Helpers.Trace.Dbg("MoveTask: aborted -> close overlay");
                    _activeOverlay?.Close();
                    return;
                }
                if (_activeOverlay == null)
                {
                    Helpers.Trace.Dbg($"MoveTask: create overlay rect=({rect.Width:F0}x{rect.Height:F0})");
                    CreateOverlay(_selectStartPx.Value);
                }
                _activeOverlay?.UpdateSelection(rect);
            }));
        }

        private static void GlobalHook_MouseUpExt(object? sender, MouseEventExtArgs e)
        {
            if (_selectStartPx == null)
                return;
            if (e.Button != WinForms.MouseButtons.Left)
                return;

            var rect = BuildSelectionRect(e.X, e.Y);
            var endPx = new System.Windows.Point(e.X, e.Y);
            // 框选范围的物理像素矩形（供图标命中判定）
            var bandPx = new System.Windows.Rect(_selectStartPx!.Value, endPx);
            // 松开前若已判定"按下的是桌面图标"（拖动图标摆位/拖入选区），
            // 本次手势不算框选，不弹创建菜单（_selectAborted 稍后被覆盖作废排队任务）
            bool iconGesture = _selectAborted || _selectIconGesture;
            _selectStartPx = null;
            _selectAborted = true; // 使尚未执行的创建/更新任务全部失效
            // 注：这里不记日志——普通点击/图标拖动都会走到（纯噪声）。
            // 真正有动作（框选、创建菜单、拖影）在下面的任务里各记一行，并带上几何信息。

            if (iconGesture)
            {
                Application.Current.Dispatcher.BeginInvoke((Action)(() => _activeOverlay?.Close()));
                return;
            }

            if (rect.Width < 30 || rect.Height < 30)
            {
                // 视为误操作，关闭覆盖层（正常点击走这里，不记日志）
                Application.Current.Dispatcher.BeginInvoke((Action)(() => _activeOverlay?.Close()));
                return;
            }

            // 在结束位置弹出"在此处创建选区"菜单；若松手点在选区窗口上（拖文件进选区）则静默关闭
            Application.Current.Dispatcher.BeginInvoke((Action)(() =>
            {
                // 复核图标手势判定（UIA 任务与本任务同队列且更早，此处结果已就绪）
                if (_selectIconGesture)
                {
                    Helpers.Trace.Dbg("MouseUp task: icon gesture -> close");
                    _hasLastBandPx = false;
                    _activeOverlay?.Close();
                    return;
                }

                // 与原生桌面一致：框到任意图标 = 多选语义（Explorer 已原生选中），
                // 不弹创建菜单。仅扫描桌面图标层，不受本应用选区/资源管理器影响
                if (DesktopHitTest.HasIconInRect(bandPx))
                {
                    Helpers.Trace.Dbg($"MouseUp task: band hits icons -> close (native selection) end=({e.X},{e.Y}) band=({bandPx.Width:F0}x{bandPx.Height:F0})");
                    _hasLastBandPx = false;
                    _activeOverlay?.Close();
                    return;
                }

                var overlay = _activeOverlay;
                if (overlay == null)
                {
                    overlay = CreateOverlay(endPx);
                    if (overlay == null)
                        return;
                }

                bool fenceDrag = FenceManager.Instance.IsPointOverFence(endPx);
                Helpers.Trace.Dbg($"MouseUp task: fenceDrag={fenceDrag} end=({e.X},{e.Y}) band=({bandPx.Width:F0}x{bandPx.Height:F0}) scale={_overlayScale:F2}");

                if (fenceDrag)
                {
                    _hasLastBandPx = false;
                    overlay.Close();
                    return;
                }
                // 记录物理矩形供新建时直接以物理落位，避免 DIU 中转误差（多屏 DPI 实时最准）
                // bandPx 已在外层捕获，此处不可再用 _selectStartPx（已置空），直接复用
                _lastBandPx = bandPx;
                _hasLastBandPx = true;
                overlay.ShowCreateMenu(rect);
            }));
        }

        private static SelectionOverlayWindow? CreateOverlay(System.Windows.Point mousePx)
        {
            if (_activeOverlay != null)
                return _activeOverlay;

            var overlay = new SelectionOverlayWindow();
            _activeOverlay = overlay;
            overlay.Closed += (s, args) =>
            {
                if (ReferenceEquals(_activeOverlay, overlay))
                {
                    _activeOverlay = null;
                    _selectStartPx = null;
                    _hasLastBandPx = false;
                }
            };
            overlay.SelectionConfirmed += async rect =>
            {
                try
                {
                    // PRO 限制：非 PRO 最多 2 个选区（放行前在线复核，防本地缓存被篡改白嫖）
                    if (!await AuthService.RequireProOrShowWallAsync(true))
                    {
                        _hasLastBandPx = false;
                        return;
                    }
                    // 优先使用物理矩形（实时最准，多屏 DPI 无误差），回退为 DIU 换算
                    FenceInfo info;
                    if (_hasLastBandPx)
                    {
                        double scale = _overlayScale > 0 ? _overlayScale : Helpers.Win32Api.GetScaleForPoint(new System.Windows.Point(_lastBandPx.X, _lastBandPx.Y));
                        if (scale <= 0) scale = 1.0;
                        info = new FenceInfo
                        {
                            Name = "New Fence",
                            X = _lastBandPx.X / scale,
                            Y = _lastBandPx.Y / scale,
                            Width = _lastBandPx.Width / scale,
                            Height = _lastBandPx.Height / scale,
                            PhysX = _lastBandPx.X,
                            PhysY = _lastBandPx.Y,
                            PhysW = _lastBandPx.Width,
                            PhysH = _lastBandPx.Height,
                            DpiScale = scale
                        };
                        Helpers.Trace.Dbg($"SelectionConfirmed(phys): bandPx=({_lastBandPx.X:F0},{_lastBandPx.Y:F0},{_lastBandPx.Width:F0}x{_lastBandPx.Height:F0}) scale={scale:F2} -> DIU=({info.X:F0},{info.Y:F0})");
                    }
                    else
                    {
                        var scale = _overlayScale > 0 ? _overlayScale : 1.0;
                        info = new FenceInfo
                        {
                            Name = "New Fence",
                            X = rect.X,
                            Y = rect.Y,
                            Width = rect.Width,
                            Height = rect.Height,
                            PhysX = rect.X * scale,
                            PhysY = rect.Y * scale,
                            PhysW = rect.Width * scale,
                            PhysH = rect.Height * scale,
                            DpiScale = scale
                        };
                    }
                    _hasLastBandPx = false;
                    FenceManager.Instance.Create(info, info.DpiScale ?? _overlayScale);
                }
                catch (Exception ex)
                {
                    Helpers.Trace.Dbg($"SelectionConfirmed failed: {ex}");
                    _hasLastBandPx = false;
                }
            };

            // 多屏 DPI：以 mousePx 所在屏的工作区定位覆盖层，避免跨屏时 DIU 换算到错误显示器
            var waPx = Helpers.Win32Api.GetWorkingAreaForPoint(mousePx);
            var targetScale = Helpers.Win32Api.GetScaleForPoint(mousePx);
            if (targetScale <= 0) targetScale = 1.0;
            _overlayScale = targetScale;
            overlay.Show();
            overlay.SetWorkingArea(new Rect(
                waPx.Left / targetScale, waPx.Top / targetScale,
                (waPx.Right - waPx.Left) / targetScale, (waPx.Bottom - waPx.Top) / targetScale));
            overlay.UpdateLayout();
            // 校验：若窗口因 WPF 缓存被放到错误 DPI，再以窗口实际 DPI 二次校正（兼容 RDP 场景）
            var winScale = DpiHelper.DeviceScale(overlay);
            if (winScale > 0 && Math.Abs(winScale - targetScale) > 0.01)
            {
                Helpers.Trace.Dbg($"CreateOverlay: targetScale={targetScale:F2} winScale={winScale:F2} mismatch -> re-apply");
                _overlayScale = winScale;
                overlay.SetWorkingArea(new Rect(
                    waPx.Left / winScale, waPx.Top / winScale,
                    (waPx.Right - waPx.Left) / winScale, (waPx.Bottom - waPx.Top) / winScale));
                overlay.UpdateLayout();
            }
            Helpers.Trace.Dbg($"CreateOverlay done at ({overlay.Left:F0},{overlay.Top:F0}) scale={_overlayScale:F2} waPx=({waPx.Left},{waPx.Top},{waPx.Right - waPx.Left}x{waPx.Bottom - waPx.Top})");
            return overlay;
        }

        /// <summary>回收站变化后刷新所有选区内回收站条目的图标（清缓存 + 通知重绑）。</summary>
        private static void RefreshRecycleBinIcons()
        {
            var parseName = "::" + Helpers.RecycleBinWatcher.RecycleBinGuid;
            foreach (var w in FenceManager.Instance.Windows)
            {
                foreach (var i in w.FenceInfo.Items)
                {
                    if (!i.IsVirtual ||
                        !string.Equals(i.Path, parseName, StringComparison.OrdinalIgnoreCase)) continue;
                    IconHelper.Invalidate(i.Path);
                    i.RaiseIconRefresh();
                }
            }
        }

        /// <summary>
        /// 启动自愈（丢图标的最后一道网）：无条件扫描用户桌面与公共桌面顶层，
        /// 把处于停泊态（Hidden|System）却未被任何选区跟踪的孤儿文件恢复显示。
        /// 不限选区数：收养/对账之外的任何路径（停泊后 Save 前崩溃、断电、未知 bug）
        /// 遗弃的隐藏文件都在这里兜底——宁可见勿丢（Hidden+System 组合几乎只有
        /// 本程序的停泊会产生，desktop.ini 已排除）。
        /// 调度在 ApplicationIdle：先让各窗口 SyncWithDesktop 完成收养（改名替身
        /// 回选区），此处只捞真正无人认领的。恢复成功一律静默（利好不打扰）；
        /// 恢复前先做一次 ACL 授权（永久免提示），仍恢复不了的才气泡具名提示。
        /// 不做"名字与选区条目相同就跳过"的抑制：各桌面位置的同名副本也要还原显示
        /// （宁可见勿丢——宁可桌面上多出可删的重复图标，也不能让用户的文件永久不可见）。
        /// </summary>
        private static void RecoverOrphanedParkedIcons()
        {
            try
            {
                var orphans = Services.FenceReconciler.FindParkedOrphans(
                    Services.FenceReconciler.GetTrackedPaths());
                if (orphans.Count == 0) return;

                // 预检：公共桌面孤儿且当前无属性写权限时，先做一次性 ACL 授权
                // （单次 UAC，此后永久免提示），授权成功则下面直接静默恢复
                string? grantProbe = null;
                foreach (var p in orphans)
                {
                    try
                    {
                        if (Services.DesktopIconService.IsUnderCommonDesktop(p)
                            && !Services.DesktopIconPark.CanModify(p))
                        {
                            grantProbe = p;
                            break;
                        }
                    }
                    catch { }
                }
                if (grantProbe != null)
                    FenceWindow.EnsureCommonDesktopWritable(grantProbe);

                var stuckPaths = new List<string>();
                foreach (var p in orphans)
                {
                    try
                    {
                        var a = System.IO.File.GetAttributes(p);
                        var target = a & ~(System.IO.FileAttributes.Hidden | System.IO.FileAttributes.System);
                        if (a == target) continue;
                        // ForceSetAttributes 自带 Shell 变更通知，恢复后桌面立即显示
                        if (!Services.DesktopIconPark.ForceSetAttributes(p, target)) stuckPaths.Add(p);
                    }
                    catch { stuckPaths.Add(p); }
                }
                Helpers.Trace.Dbg($"Orphan recovery: restored {orphans.Count - stuckPaths.Count}/{orphans.Count}");
                // 仍卡住的（无对应条目可留、桌面也看不见）才气泡具名提示
                if (stuckPaths.Count > 0)
                {
                    const int maxList = 5;
                    var names = new List<string>();
                    foreach (var p in stuckPaths)
                    {
                        var n = System.IO.Path.GetFileName(p);
                        if (!string.IsNullOrEmpty(n) && !names.Contains(n))
                            names.Add(n);
                        if (names.Count >= maxList) break;
                    }
                    var more = stuckPaths.Count > names.Count ? $"\n等共 {stuckPaths.Count} 个" : string.Empty;
                    try
                    {
                        _trayIcon?.ShowBalloonTip(8000, "SooBoo Fences",
                            "以下桌面图标未能自动恢复显示（文件未受影响）：\n"
                            + string.Join("\n", names) + more
                            + "\n可在文件属性中手动去掉\"隐藏/系统\"（公共桌面文件需要管理员权限）。",
                            WinForms.ToolTipIcon.Warning);
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"Orphan recovery failed: {ex.Message}");
            }
        }

        internal static void Exit()
        {
            // 抑制退出过程中的所有 Save，避免逐个 Close 把空列表写盘导致重启后选区丢失
            FenceManager.Instance.IsShuttingDown = true;
            _parkWatchdog?.Stop();
            AuthService.AuthChanged -= RebuildTrayMenu;

            // 退出前取消全部停泊，桌面图标还原
            foreach (var w in FenceManager.Instance.Windows)
                w.ReleaseAllItems();

            foreach (var w in FenceManager.Instance.Windows.ToList())
                w.Close();

            _globalHook?.Dispose();
            _trayIcon?.Dispose();
            _recycleWatcher?.Dispose();
            try { _mutex?.ReleaseMutex(); } catch { /* 未持有则忽略 */ }
            Application.Current.Shutdown();
        }

        public static void Shutdown()
        {
            try { AuthService.AuthChanged -= RebuildTrayMenu; } catch { }
            _globalHook?.Dispose();
            _trayIcon?.Dispose();
            _recycleWatcher?.Dispose();
        }
    }
}
