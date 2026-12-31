using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SoobooFences.Helpers;
using SoobooFences.Models;

namespace SoobooFences.Services
{
    public class FenceManager
    {
        private static readonly Lazy<FenceManager> _instance = new(() => new FenceManager());
        public static FenceManager Instance => _instance.Value;

        private readonly string _settingsPath;
        private readonly string _authPath;
        /// <summary>PRO 裁剪备份：被删选区整包存这里，恢复 PRO 时自动还原（托盘气泡的承诺）。</summary>
        private readonly string _trimBackupPath;
        private readonly List<FenceWindow> _windows = new();
        /// <summary>是否已展示过欢迎页。初始 false → 无存档（全新安装）时会弹一次；有存档则由 Load 修正。</summary>
        private bool _welcomeSeen;

        public FenceTheme GlobalTheme { get; private set; } = new FenceTheme();

        // Auth state：Token 持久化于 auth.dat（DPAPI 加密，独立于 settings.json）；
        // AuthEmail 为"当前/上次登录邮箱"，登出后保留（auth.dat 仅存 email）供登录窗口回填；
        // PRO 状态仅存于进程内存（不落盘，每次启动由服务端重新下发）
        public string? AuthToken { get; private set; }
        public string? AuthEmail { get; private set; }
        public string? ProExpireTime { get; private set; }
        /// <summary>本次会话是否已从服务端成功获取过 PRO 数据（false 时按非 PRO 处理，托盘显示"获取失败"）</summary>
        public bool HasProInfo { get; private set; }

        private FenceManager()
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _settingsPath = Path.Combine(appData, "SoobooFences", "settings.json");
            _authPath = Path.Combine(appData, "SoobooFences", "auth.dat");
            _trimBackupPath = Path.Combine(appData, "SoobooFences", "trimmed-backup.json");
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);

            // 从旧版 DesktopFences 迁移配置（首次重命名后自动搬迁，用户无感知）
            try
            {
                var legacyPath = Path.Combine(appData, "DesktopFences", "settings.json");
                if (!File.Exists(_settingsPath) && File.Exists(legacyPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
                    File.Copy(legacyPath, _settingsPath);
                    // 同时迁移 trace.log 便于排障
                    var legacyTrace = Path.Combine(appData, "DesktopFences", "trace.log");
                    var newTrace = Path.Combine(appData, "SoobooFences", "trace.log");
                    if (File.Exists(legacyTrace) && !File.Exists(newTrace))
                        try { File.Copy(legacyTrace, newTrace); } catch { }
                }
            }
            catch { }
        }

        public IReadOnlyList<FenceWindow> Windows => _windows.AsReadOnly();

        /// <summary>是否需要自动弹欢迎页（全新安装且尚未展示过）。</summary>
        public bool ShouldShowWelcome => !_welcomeSeen;

        /// <summary>标记欢迎页已展示并落盘，保证只自动弹一次。</summary>
        public void MarkWelcomeSeen()
        {
            if (_welcomeSeen) return;
            _welcomeSeen = true;
            Save();
            Helpers.Trace.Dbg("Welcome: marked as seen");
        }

        /// <summary>应用退出流程中为 true，期间抑制所有 Save，避免逐个 Close 把空列表写盘</summary>
        internal bool IsShuttingDown { get; set; }

        /// <summary>
        /// Load 进行中为 true：期间抑制所有 Save（逐个窗口的创建/同步都会触发），
        /// 结束时一次落盘。抑制只影响"写盘"，内存态照常构建。
        /// </summary>
        internal bool IsLoading { get; set; }

        /// <summary>
        /// 新窗口创建/落位进行中为 true：CreateWindow 内部通过 finally 复位。
        /// 期间 Save 跳过 Phys 校准——Show 过程中 Loaded/LocationChanged 触发的 Save
        /// 会读到尚未按真确 DPI 放置的瞬态物理矩形（甚至错的监视器），
        /// 一旦回写 FenceInfo.Phys* 就会把后续的强制校正废掉（表现为新建选区漂移/跳屏）。
        /// </summary>
        internal bool IsPlacingWindow { get; set; }

        public void Load()
        {
            // 无存档 = 全新安装：_welcomeSeen 保持初始 false，启动后弹一次欢迎页
            if (!File.Exists(_settingsPath))
                return;

            // 主文件损坏（异常关机写一半/空文件）时回退到 .bak，避免重启后选区全丢
            string? json = TryReadSettings(_settingsPath);
            if (json == null)
            {
                var bakPath = _settingsPath + ".bak";
                json = TryReadSettings(bakPath);
                if (json == null) return;
                Helpers.Trace.Dbg("Load: main settings broken, recovered from .bak");
                // 用备份恢复后立即回写主文件，防止下次仍读坏档
                try { File.Copy(bakPath, _settingsPath, overwrite: true); } catch { }
            }

            // 启动加速：加载期间抑制 Save（每个窗口的创建/同步都会触发），
            // 结束时一次落盘。抑制只影响"写盘"，内存态照常构建。
            // early-return（坏档/无选区）保持"不写盘"原语义：loaded 为 false 时末尾不 Save。
            bool loaded = false;
            bool loadOk = true;
            var started = Environment.TickCount64;
            IsLoading = true;
            try
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(json);
                if (settings == null) return;
                loaded = true;

                GlobalTheme = settings.GlobalTheme ?? new FenceTheme();

                // 老档无此字段（null）视为已看过：升级到带欢迎页的版本不该被当新装打扰
                _welcomeSeen = settings.HasSeenWelcome ?? true;

                // Auth：优先 auth.dat（DPAPI 加密）；旧档 settings.json 内嵌 Auth 时自动迁移后由
                // Load 末尾的 Save() 重写为不含 Auth 的新格式
                var (token, email) = AuthStore.Load(_authPath);
                if (token != null || email != null)
                {
                    AuthToken = token;
                    AuthEmail = email;
                }
                else
                {
                    TryMigrateLegacyAuth(json);
                }

                if (settings.Fences == null) return;

                // 单条容错：某条脏数据抛了只跳过它；loadOk=false 时跳过末尾 Save
                //（盘里全量数据保留，下次启动重试），否则残缺列表落盘即永久丢失。
                foreach (var fence in settings.Fences)
                {
                    try
                    {
                        CreateWindow(fence);
                    }
                    catch (Exception ex)
                    {
                        loadOk = false;
                        Helpers.Trace.Dbg($"Load: skip broken fence '{fence?.Name}': {ex.Message}");
                    }
                }
                // 拔掉显示器后存档坐标可能在屏外：重排到最近显示器的左上角按名称依次排列
                // （原有屏内选区不动）。必须在 Save 之前执行，使重排结果直接落盘。
                try { ReallocateOffscreenFences(); } catch (Exception ex) { Helpers.Trace.Dbg($"Reallocate failed: {ex}"); }
                if (!loadOk)
                    Helpers.Trace.Dbg("Load: errors occurred, skip trailing Save to keep full data on disk");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Load failed: {ex}");
            }
            finally
            {
                IsLoading = false;
            }

            // 加载期被抑制的落盘在这里一次写完（含各窗口同步写入的 OrigAttrs、
            // DPI 物理校正后的 DIU、Auth 迁移）。残缺/坏档时不写，保留盘里全量数据。
            if (loaded && loadOk)
            {
                try { Save(); } catch { }
            }
            Helpers.Trace.Dbg($"Load done: {_windows.Count} fences in {Environment.TickCount64 - started}ms");
        }

        public void Save()
        {
            if (IsShuttingDown || IsLoading) return;
            try
            {
                // 多屏 DPI：落盘前以物理像素校准 Phys，避免 DIU 在不同 DPI 屏间换算误差。
                // 窗口落位期间跳过校准——此刻 GetWindowRect 读到的是 WPF 误判 DPI 时的
                // 瞬态矩形，回写会把 CreateWindow 待核对的期望值污染掉（导致新建漂移）
                if (!IsPlacingWindow)
                    CalibratePersistedPhysicalRects();

                var settings = new AppSettings
                {
                    Fences = _windows.Select(w => w.FenceInfo).ToList(),
                    GlobalTheme = GlobalTheme,
                    HasSeenWelcome = _welcomeSeen
                };
                var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
                // 原子落盘：先写 .tmp 再整体替换，避免断电/杀进程留下半截文件导致下次 Load 失败；
                // 替换前把旧档拷一份 .bak，供 Load 在主文件损坏时回退
                var tmpPath = _settingsPath + ".tmp";
                var bakPath = _settingsPath + ".bak";
                File.WriteAllText(tmpPath, json);
                try
                {
                    if (File.Exists(_settingsPath))
                        File.Copy(_settingsPath, bakPath, overwrite: true);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Backup settings failed: {ex}");
                }
                File.Move(tmpPath, _settingsPath, overwrite: true);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Save failed: {ex}");
            }
        }

        /// <summary>读取一份 settings 文件：不存在/空/解析失败返回 null（调用方决定回退）。</summary>
        private static string? TryReadSettings(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var json = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(json)) return null;
                // 预解析校验，坏档直接视为不可用
                if (JsonSerializer.Deserialize<AppSettings>(json) == null) return null;
                return json;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 落盘前把各窗口当前实测物理矩形校准进 FenceInfo.Phys*，
        /// 保证重启还原时以真实屏幕坐标优先。窗口落位期间（IsPlacingWindow）不得调用。
        /// </summary>
        private void CalibratePersistedPhysicalRects()
        {
            foreach (var w in _windows)
            {
                try
                {
                    var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
                    if (hwnd != IntPtr.Zero && Helpers.Win32Api.GetWindowRect(hwnd, out var rc))
                    {
                        double scale = Helpers.Win32Api.GetWindowScale(hwnd);
                        if (scale <= 0) scale = Helpers.DpiHelper.DeviceScale(w);
                        if (scale <= 0) scale = 1.0;
                        w.FenceInfo.PhysX = rc.Left;
                        w.FenceInfo.PhysY = rc.Top;
                        w.FenceInfo.PhysW = rc.Right - rc.Left;
                        w.FenceInfo.PhysH = rc.Bottom - rc.Top;
                        w.FenceInfo.DpiScale = scale;
                    }
                    else
                    {
                        // 窗口未初始化完成时，以 DIU * scale 回退
                        double scale = w.FenceInfo.DpiScale ?? 1.0;
                        if (w.FenceInfo.PhysX == null)
                        {
                            w.FenceInfo.PhysX = w.FenceInfo.X * scale;
                            w.FenceInfo.PhysY = w.FenceInfo.Y * scale;
                            w.FenceInfo.PhysW = w.FenceInfo.Width * scale;
                            w.FenceInfo.PhysH = w.FenceInfo.Height * scale;
                        }
                    }
                }
                catch { }
            }
        }

        /// <summary>
        /// 旧档迁移：新 AppSettings 已无 Auth 节（移入 auth.dat），此方法从旧 settings.json 原文
        /// 中直接提取 Auth 节写入 auth.dat。成功后由 Load 末尾的 Save() 把 settings.json 重写为新格式。
        /// </summary>
        private void TryMigrateLegacyAuth(string json)
        {
            try
            {
                if (System.Text.Json.Nodes.JsonNode.Parse(json) is not System.Text.Json.Nodes.JsonObject root ||
                    root["Auth"] is not System.Text.Json.Nodes.JsonObject authNode)
                    return;
                var token = authNode["Token"]?.GetValue<string>();
                if (string.IsNullOrEmpty(token)) return;
                AuthToken = token;
                AuthEmail = authNode["Email"]?.GetValue<string>();
                AuthStore.Save(_authPath, AuthToken, AuthEmail);
                Helpers.Trace.Dbg("AuthStore: migrated auth from legacy settings.json");
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"AuthStore legacy migration skipped: {ex.Message}");
            }
        }

        public void SetAuth(string token, string email)
        {
            AuthToken = token;
            AuthEmail = email;
            AuthStore.Save(_authPath, token, email);
            Save();
        }

        // 服务端时间（内存态）：随每次 userInfo 成功返回而刷新。
        // PRO 过期判断直接以它为"当前时间"基准，不使用本机时间，防用户改本机时钟作弊。
        // 服务端未下发/解析失败时为 null（判断处退回本机时间，兼容旧后端）
        public DateTime? ServerTime { get; private set; }

        public void SetProExpireTime(string? proExpireTime, string? serverTime = null)
        {
            ProExpireTime = proExpireTime;
            ServerTime = DateTime.TryParse(serverTime, out var st) ? st : (DateTime?)null;
            HasProInfo = true;   // 仅更新内存态，不落盘
        }

        public void ClearAuth()
        {
            AuthToken = null;
            // AuthEmail 保留为"上次登录邮箱"（内存态 + auth.dat 仅存 email），供登录窗口回填
            ProExpireTime = null;
            HasProInfo = false;
            ServerTime = null;
            AuthStore.Save(_authPath, null, AuthEmail);
            Save();
        }

        public FenceTheme ResolveTheme(FenceInfo info) => info.Theme ?? GlobalTheme;

        public void PreviewApplyToAll(FenceTheme theme)
        {
            foreach (var w in _windows.ToList())
                w.ApplyTheme(theme);
        }

        public void PreviewApplyToOne(FenceWindow w, FenceTheme theme)
        {
            w.ApplyTheme(theme);
        }

        public void CommitGlobal(FenceTheme theme)
        {
            GlobalTheme = theme.Clone();
            foreach (var w in _windows.ToList())
            {
                w.FenceInfo.Theme = null;
                w.ApplyTheme(GlobalTheme);
            }
            Save();
        }

        public void CommitToOne(FenceWindow w, FenceTheme theme)
        {
            w.FenceInfo.Theme = theme.Clone();
            w.ApplyTheme(theme);
            Save();
        }

        public void RestoreAll(Dictionary<Guid, FenceTheme?> snapshot, FenceTheme globalSnapshot)
        {
            GlobalTheme = globalSnapshot.Clone();
            foreach (var w in _windows.ToList())
            {
                if (snapshot.TryGetValue(w.FenceInfo.Id, out var th))
                    w.FenceInfo.Theme = th?.Clone();
                w.ApplyTheme(ResolveTheme(w.FenceInfo));
            }
        }

        public FenceWindow Create(FenceInfo info, double deviceScale = 1.0)
        {
            // 多屏 DPI：若调用方已提供 Phys（新建时），以物理坐标做约束与避让，避免 DIU 跨屏换算误差
            double scale = deviceScale > 0 ? deviceScale : (info.DpiScale ?? 1.0);
            if (scale <= 0) scale = 1.0;

            // 若 info 有 Phys，优先用 Phys 做屏幕约束（物理域）
            if (info.PhysX.HasValue && info.PhysY.HasValue && info.PhysW.HasValue && info.PhysH.HasValue)
            {
                var physRect = new System.Windows.Rect(info.PhysX.Value, info.PhysY.Value, info.PhysW.Value, info.PhysH.Value);
                var wa = Helpers.Win32Api.GetWorkingAreaForPoint(new System.Windows.Point(physRect.X, physRect.Y));
                // 物理域约束到工作区
                double cx = Math.Max(wa.Left, Math.Min(physRect.X, wa.Right - physRect.Width));
                double cy = Math.Max(wa.Top, Math.Min(physRect.Y, wa.Bottom - physRect.Height));
                // 转回 DIU 供 WPF 使用
                info.X = cx / scale;
                info.Y = cy / scale;
                info.Width = physRect.Width / scale;
                info.Height = physRect.Height / scale;
                // 保持 Phys 与约束后一致
                info.PhysX = cx;
                info.PhysY = cy;
                // PhysW/H 已在上面
                Helpers.Trace.Dbg($"Create(phys): in=({physRect.X:F0},{physRect.Y:F0},{physRect.Width:F0}x{physRect.Height:F0}) scale={scale:F2} -> constrained=({cx:F0},{cy:F0}) DIU=({info.X:F0},{info.Y:F0})");
            }
            else
            {
                // 兼容旧数据（无 Phys）：走 DIU 约束
                var size = new System.Windows.Size(info.Width, info.Height);
                var pos = new System.Windows.Point(info.X, info.Y);
                var constrained = ScreenService.ConstrainToWorkingArea(pos, size, scale);
                Helpers.Trace.Dbg($"Create: in=({pos.X:F0},{pos.Y:F0}) {size.Width:F0}x{size.Height:F0} scale={scale:F2} -> constrained=({constrained.X:F0},{constrained.Y:F0})");
                if (WouldOverlap(null, new System.Windows.Rect(constrained, size)))
                {
                    var before = constrained;
                    constrained = FindFreePosition(constrained, size, scale);
                    Helpers.Trace.Dbg($"Create: overlap -> free pos ({before.X:F0},{before.Y:F0}) -> ({constrained.X:F0},{constrained.Y:F0})");
                }
                info.X = constrained.X;
                info.Y = constrained.Y;
                // 回填 Phys
                info.PhysX = info.X * scale;
                info.PhysY = info.Y * scale;
                info.PhysW = info.Width * scale;
                info.PhysH = info.Height * scale;
                info.DpiScale = scale;
            }

            // 重叠避让：优先以物理像素实测矩形判定（GetWindowRect）。
            // 混合 DPI 多屏下各窗口的 WPF Left/Top 属于各自缩放空间的 DIU，
            // 直接比较会产生假阳性，导致新建被误避让而漂移；
            // 单屏/相同 DPI 时物理域与 DIU 域判定结果等价，行为不变。
            var rect = new System.Windows.Rect(info.X, info.Y, info.Width, info.Height);
            bool overlapped =
                info.PhysX.HasValue && info.PhysY.HasValue && info.PhysW.HasValue && info.PhysH.HasValue
                    ? WouldOverlapPhysical(new System.Windows.Rect(
                        info.PhysX.Value, info.PhysY.Value, info.PhysW.Value, info.PhysH.Value))
                    : WouldOverlap(null, rect);
            if (overlapped)
            {
                var free = FindFreePosition(new System.Windows.Point(info.X, info.Y), new System.Windows.Size(info.Width, info.Height), scale);
                info.X = free.X;
                info.Y = free.Y;
                info.PhysX = info.X * scale;
                info.PhysY = info.Y * scale;
            }

            var window = CreateWindow(info, scale);
            Save();
            Helpers.Trace.Dbg($"Create: window at ({window.Left:F0},{window.Top:F0}) info=({info.X:F0},{info.Y:F0}) phys=({info.PhysX:F0},{info.PhysY:F0})");
            return window;
        }

        public bool WouldOverlap(FenceWindow? self, System.Windows.Rect rect)
        {
            foreach (var w in _windows)
            {
                if (ReferenceEquals(w, self)) continue;
                var other = new System.Windows.Rect(w.Left, w.Top, w.Width, w.Height);
                if (rect.IntersectsWith(other))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 物理域重叠判定：对每个已初始化的窗口取 GetWindowRect 实测矩形比对，
        /// 不依赖各窗口所在屏的 DPI 换算。取不到句柄/矩形的窗口忽略。
        /// 仅用于新建选区的避让判定与程序化重排，不改 WouldOverlap 语义以免影响拖动/改尺寸路径。
        /// </summary>
        private bool WouldOverlapPhysical(System.Windows.Rect physRect, FenceWindow? except = null)
        {
            foreach (var w in _windows)
            {
                if (ReferenceEquals(w, except)) continue;
                try
                {
                    // 不按 IsVisible 过滤：隐藏仅是临时视觉状态，选区占位依然有效
                    var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
                    if (hwnd == IntPtr.Zero || !Helpers.Win32Api.GetWindowRect(hwnd, out var rc))
                        continue;
                    int ow = rc.Right - rc.Left, oh = rc.Bottom - rc.Top;
                    if (ow <= 0 || oh <= 0) continue;
                    var other = new System.Windows.Rect(rc.Left, rc.Top, ow, oh);
                    if (physRect.IntersectsWith(other))
                        return true;
                }
                catch { /* 窗口未初始化等，跳过 */ }
            }
            return false;
        }

        // ---------- 程序化排列：失屏恢复 / 自动排列 ----------

        /// <summary>流式排列的游标状态（物理像素，跨多个窗口连续推进）。</summary>
        private sealed class FlowLayoutState
        {
            public bool Started;
            public double X, Y, RowBottom;
        }

        private const double ArrangeMargin = 8;   // 距工作区边缘/换行间距（物理像素）
        private const double ArrangeGap = 8;      // 相邻选区间隙（物理像素）
        private const double ArrangeStep = 24;    // 避让扫描步进（物理像素）

        /// <summary>
        /// 启动还原后调用：把完全落在所有显示器之外的选区重排到
        /// "离存档坐标最近的显示器"（MonitorFromPoint TONEAREST 对屏外点返回最近屏）
        /// 工作区左上角起、按名称依次排列；该显示器上原有选区不参与排序，仅作占位避让。
        /// </summary>
        public void ReallocateOffscreenFences()
        {
            var offscreen = new List<FenceWindow>();
            foreach (var w in _windows)
            {
                try
                {
                    var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
                    if (hwnd == IntPtr.Zero || !Helpers.Win32Api.GetWindowRect(hwnd, out var rc))
                        continue;
                    int rw = rc.Right - rc.Left, rh = rc.Bottom - rc.Top;
                    if (rw <= 0 || rh <= 0) continue;
                    var r = new System.Windows.Rect(rc.Left, rc.Top, rw, rh);
                    if (!ScreenService.IsRectVisibleOnAnyScreen(r))
                    {
                        offscreen.Add(w);
                        Helpers.Trace.Dbg($"Reallocate: offscreen fence '{w.FenceInfo.Name}' at ({rc.Left},{rc.Top},{rw}x{rh})");
                    }
                }
                catch { }
            }
            if (offscreen.Count == 0) return;

            // 按名称依次处理；每个选区各自放到其"最近显示器"的流式空位上。
            // 已放置的重排结果会作为占位被后续避让（PlaceFlowing 内部排除自身），
            // 原有屏内选区的矩形不会被移动。
            foreach (var w in offscreen.OrderBy(x => x.FenceInfo.Name, StringComparer.OrdinalIgnoreCase))
            {
                var wa = NearestMonitorWorkAreaOf(w);
                var st = new FlowLayoutState();
                if (!PlaceFlowing(w, wa, st))
                    Helpers.Trace.Dbg($"Reallocate: no free slot for '{w.FenceInfo.Name}' on nearest monitor ({wa.Left},{wa.Top},{wa.Right - wa.Left}x{wa.Bottom - wa.Top})");
            }
        }

        /// <summary>是否存在任一"有效锁定"选区（含 Pro 冻结；自动排列前确认用）。</summary>
        public bool AnyLocked => _windows.Any(w => w.IsEffectivelyLocked);

        /// <summary>是否全部选区均已"有效锁定"（含 Pro 冻结；无选区时返回 false，便于显示"锁定选区"入口）。</summary>
        public bool AllLocked => _windows.Count > 0 && _windows.All(w => w.IsEffectivelyLocked);

        /// <summary>Pro 状态未确认（已登录但未取到服务端数据）期间冻结全部选区。</summary>
        public bool ProLockActive { get; private set; }

        /// <summary>推送 Pro 冻结位到全部选区。仅运行时覆盖，不动 FenceInfo.Locked——
        /// 用户自己的锁定态照旧持久化，Pro 确认后传 false 即还原。幂等；
        /// 翻转时刷新托盘，因为"锁定/解锁选区"文案取决于有效锁定态。</summary>
        public void SetProLock(bool on)
        {
            if (ProLockActive == on) return;
            ProLockActive = on;
            foreach (var w in _windows)
            {
                w.ProLocked = on;
                w.ApplyLockedState();
            }
            Helpers.Trace.Dbg($"SetProLock({on}): {_windows.Count} fences");
            AppBootstrapper.RebuildTrayMenu();
        }

        /// <summary>托盘入口：一键锁定/解锁全部选区（含 UI 效果与落盘）。</summary>
        public void SetAllLocked(bool locked)
        {
            foreach (var w in _windows.ToList())
            {
                w.FenceInfo.Locked = locked;
                w.ApplyLockedState();
            }
            Save();
            Helpers.Trace.Dbg($"SetAllLocked({locked}): {_windows.Count} fences");
        }

        /// <summary>托盘菜单入口：把全部选区从主屏左上角开始、按名称依次重新排列。</summary>
        public void ArrangeAllOnPrimary()
        {
            var waPx = ScreenService.GetPrimaryWorkArea();
            var wa = new Helpers.Win32Api.RECT
            {
                Left = (int)waPx.X,
                Top = (int)waPx.Y,
                Right = (int)(waPx.X + waPx.Width),
                Bottom = (int)(waPx.Y + waPx.Height)
            };
            var st = new FlowLayoutState();
            foreach (var w in _windows.OrderBy(x => x.FenceInfo.Name, StringComparer.OrdinalIgnoreCase))
            {
                PlaceFlowing(w, wa, st);
            }
            Save();
            Helpers.Trace.Dbg($"ArrangeAllOnPrimary: {_windows.Count} fences arranged from primary top-left");
        }

        /// <summary>选区所在（或最近的）显示器工作区。MonitorFromPoint 的
        /// MONITOR_DEFAULTTONEAREST 对屏幕外的坐标返回距离最近的显示器。</summary>
        private static Helpers.Win32Api.RECT NearestMonitorWorkAreaOf(FenceWindow w)
        {
            try
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
                if (hwnd != IntPtr.Zero && Helpers.Win32Api.GetWindowRect(hwnd, out var rc))
                {
                    return Helpers.Win32Api.GetWorkingAreaForPoint(new System.Windows.Point(
                        (rc.Left + rc.Right) / 2.0, (rc.Top + rc.Bottom) / 2.0));
                }
            }
            catch { }
            var primary = ScreenService.GetPrimaryWorkArea();
            return new Helpers.Win32Api.RECT
            {
                Left = (int)primary.X,
                Top = (int)primary.Y,
                Right = (int)(primary.X + primary.Width),
                Bottom = (int)(primary.Y + primary.Height)
            };
        }

        /// <summary>
        /// 把窗口放入指定工作区："从左上角起横向依次排开、满行换行"；候选位与
        /// 其它选区重叠时向右步进扫描（满行/超底则回卷），全屏无线性空位才放弃。
        /// 成功放置返回 true 并推进游标 st；失败保持原位。
        /// </summary>
        private bool PlaceFlowing(FenceWindow w, Helpers.Win32Api.RECT wa, FlowLayoutState st)
        {
            try
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
                if (hwnd == IntPtr.Zero || !Helpers.Win32Api.GetWindowRect(hwnd, out var rc))
                    return false;
                double wPx = rc.Right - rc.Left;
                double hPx = rc.Bottom - rc.Top;
                if (wPx <= 0 || hPx <= 0) return false;

                if (!st.Started)
                {
                    st.Started = true;
                    st.X = wa.Left + ArrangeMargin;
                    st.Y = wa.Top + ArrangeMargin;
                    st.RowBottom = st.Y;
                }

                double maxRight = wa.Right - ArrangeMargin - wPx;
                double maxBottom = wa.Bottom - ArrangeMargin - hPx;

                for (int guard = 0; guard < 100000; guard++)
                {
                    if (st.X > maxRight)
                    {
                        // 满行换行；再超出底部则视为放不下
                        st.X = wa.Left + ArrangeMargin;
                        st.Y = st.RowBottom + ArrangeGap;
                    }
                    if (st.Y > maxBottom)
                        return false;

                    var candidate = new System.Windows.Rect(st.X, st.Y, wPx, hPx);
                    if (!WouldOverlapPhysical(candidate, except: w))
                    {
                        ForcePlaceAt(w, hwnd, candidate);
                        st.X = candidate.Right + ArrangeGap;
                        st.RowBottom = Math.Max(st.RowBottom, candidate.Bottom);
                        return true;
                    }
                    st.X += ArrangeStep;
                }
                return false;
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"PlaceFlowing failed for '{w.FenceInfo.Name}': {ex.Message}");
                return false;
            }
        }

        /// <summary>以物理像素强制把窗口落到目标矩形，并同步 DIU/持久化字段与 Phys。</summary>
        private static void ForcePlaceAt(FenceWindow w, IntPtr hwnd, System.Windows.Rect candidate)
        {
            double scale = Helpers.Win32Api.GetScaleForPoint(new System.Windows.Point(
                candidate.X + candidate.Width / 2.0, candidate.Y + candidate.Height / 2.0));
            if (scale <= 0) scale = 1.0;
            w.ForcePhysicalPlacement(candidate.X, candidate.Y, candidate.Width, candidate.Height);
            w.SyncLogicalAfterPhysical(candidate.X, candidate.Y, candidate.Width, candidate.Height, scale);
            w.FenceInfo.PhysX = candidate.X;
            w.FenceInfo.PhysY = candidate.Y;
            w.FenceInfo.PhysW = candidate.Width;
            w.FenceInfo.PhysH = candidate.Height;
            w.FenceInfo.DpiScale = scale;
            Helpers.Trace.Dbg($"ForcePlace '{w.FenceInfo.Name}' -> ({candidate.X:F0},{candidate.Y:F0} {candidate.Width:F0}x{candidate.Height:F0}) scale={scale:F2}");
        }

        /// <summary>
        /// 重叠时把 rect 推到挡路选区的外侧（dragDeltaX/Y 判定从哪边越过），
        /// 对应边紧邻并留 4px 间隙。返回 null 表示与其它选区无重叠。
        /// </summary>
        public System.Windows.Rect? PushOut(FenceWindow self, System.Windows.Rect rect, double dragDeltaX, double dragDeltaY)
        {
            const double Gap = 4;

            foreach (var w in _windows)
            {
                if (ReferenceEquals(w, self)) continue;
                var other = new System.Windows.Rect(w.Left, w.Top, w.Width, w.Height);
                if (!rect.IntersectsWith(other)) continue;

                bool fromLeft = false, fromRight = false, fromTop = false, fromBottom = false;
                if (dragDeltaX == 0 && dragDeltaY == 0)
                {
                    // 无位移信息（程序化移动）：按重叠深度最浅的方向推出
                    double overLeft = rect.Right - other.Left;    // 我方右缘压入对方左侧的深度
                    double overRight = other.Right - rect.Left;
                    double overTop = rect.Bottom - other.Top;
                    double overBottom = other.Bottom - rect.Top;
                    var min = new[] { overLeft, overRight, overTop, overBottom }.Min();
                    fromLeft = min == overLeft; fromRight = min == overRight;
                    fromTop = min == overTop; fromBottom = min == overBottom;
                }
                else if (Math.Abs(dragDeltaX) >= Math.Abs(dragDeltaY))
                {
                    fromRight = dragDeltaX > 0;   // 向右拖 → 从对方左侧压入 → 贴到对方左外侧
                    fromLeft = dragDeltaX < 0;
                }
                else
                {
                    fromBottom = dragDeltaY > 0;  // 向下拖 → 从对方上侧压入 → 贴到对方上外侧
                    fromTop = dragDeltaY < 0;
                }

                double x = rect.X, y = rect.Y;
                if (fromRight) x = other.Left - Gap - rect.Width;
                else if (fromLeft) x = other.Right + Gap;
                if (fromBottom) y = other.Top - Gap - rect.Height;
                else if (fromTop) y = other.Bottom + Gap;

                return new System.Windows.Rect(x, y, rect.Width, rect.Height);
            }
            return null;
        }

        private System.Windows.Point FindFreePosition(System.Windows.Point start, System.Windows.Size size, double deviceScale)
        {
            var screen = ScreenService.GetCurrentScreen(DpiHelper.DiuToPixel(start, deviceScale));
            var area = screen.WorkingArea;
            const double step = 24;

            // 先向右再向下逐行尝试（area 为物理像素，候选位置为 DIU，按 deviceScale 换算比较）
            for (double y = start.Y; y * deviceScale + size.Height * deviceScale <= area.Bottom; y += step)
            {
                for (double x = area.X / deviceScale; x * deviceScale + size.Width * deviceScale <= area.Right; x += step)
                {
                    var candidate = new System.Windows.Point(x, y);
                    if (!WouldOverlap(null, new System.Windows.Rect(candidate, size)))
                        return candidate;
                }
            }
            return start;
        }

        public void Remove(FenceWindow window)
        {
            // 取消全部条目的停泊（文件本就在桌面，无需移动）；
            // 公共桌面条目无权限还原时先弹一次授权；选区删除后条目无处可留，
            // 仍卡住的按具体图标名提示（唯一保留提示的场景）
            var stuckPaths = window.ReleaseAllItems(interactive: true);
            if (stuckPaths.Count > 0)
            {
                var names = stuckPaths
                    .Select(p => Path.GetFileName(p))
                    .Where(n => !string.IsNullOrEmpty(n))
                    .Distinct()
                    .ToList();
                const int maxList = 10;
                var more = names.Count > maxList ? $"\n等共 {names.Count} 个" : string.Empty;
                System.Windows.MessageBox.Show(
                    "以下公共桌面图标因未授权管理员权限，仍处于隐藏状态（文件未受影响）：\n"
                    + string.Join("\n", names.Take(maxList)) + more
                    + "\n\n可在文件的属性中手动去掉\"隐藏/系统\"恢复显示。",
                    "SooBoo Fences", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            }

            _windows.Remove(window);
            window.Close();
            Save();
        }

        /// <summary>
        /// PRO 裁剪前整包备份被删选区（原子写，失败吞掉不挡裁剪）。
        /// 托盘气泡"联网校验成功后自动恢复"靠它兑现。
        /// </summary>
        public void BackupTrimmedFences(List<Models.FenceInfo> fences)
        {
            try
            {
                if (fences == null || fences.Count == 0) return;
                var json = JsonSerializer.Serialize(fences, new JsonSerializerOptions { WriteIndented = true });
                var tmp = _trimBackupPath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, _trimBackupPath, overwrite: true);
                Helpers.Trace.Dbg($"BackupTrimmedFences: {fences.Count} fences backed up");
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"BackupTrimmedFences failed: {ex.Message}");
            }
        }

        /// <summary>
        /// 恢复备份的被裁选区（仅 PRO 有效时由 AuthService 调用；保证 UI 线程；幂等）。
        /// 重建后走正常 Loaded→SyncWithDesktop：文件已被用户删的条目就地丢弃；
        /// 已被别的选区收编的条目跳过；同 Id 已存在的不重复建。
        /// </summary>
        public void RestoreTrimmedFences()
        {
            try
            {
                var app = System.Windows.Application.Current;
                if (app?.Dispatcher != null && !app.Dispatcher.CheckAccess())
                {
                    app.Dispatcher.Invoke(RestoreTrimmedFences);
                    return;
                }
                if (!File.Exists(_trimBackupPath)) return;
                List<Models.FenceInfo>? fences;
                try
                {
                    fences = JsonSerializer.Deserialize<List<Models.FenceInfo>>(
                        File.ReadAllText(_trimBackupPath));
                }
                catch (Exception ex)
                {
                    Helpers.Trace.Dbg($"RestoreTrimmedFences: bad backup ({ex.Message}), drop it");
                    try { File.Delete(_trimBackupPath); } catch { }
                    return;
                }
                if (fences == null || fences.Count == 0)
                {
                    try { File.Delete(_trimBackupPath); } catch { }
                    return;
                }

                var liveIds = new HashSet<Guid>(_windows.Select(w => w.FenceInfo.Id));
                var livePaths = new HashSet<string>(
                    _windows.SelectMany(w => w.FenceInfo.Items).Select(i => i.Path),
                    StringComparer.OrdinalIgnoreCase);
                int restored = 0;
                foreach (var f in fences)
                {
                    try
                    {
                        if (f == null || liveIds.Contains(f.Id)) continue;
                        if (f.Items != null && f.Items.Count > 0)
                            f.Items = new System.Collections.ObjectModel.ObservableCollection<Models.FenceItem>(
                                f.Items.Where(i => i != null && !livePaths.Contains(i.Path)));
                        CreateWindow(f);
                        foreach (var i in f.Items)
                            livePaths.Add(i.Path);
                        restored++;
                    }
                    catch (Exception ex)
                    {
                        Helpers.Trace.Dbg($"RestoreTrimmedFences: skip '{f?.Name}': {ex.Message}");
                    }
                }
                if (restored > 0) Save();
                try { File.Delete(_trimBackupPath); } catch { }
                Helpers.Trace.Dbg($"RestoreTrimmedFences: restored {restored}/{fences.Count}");
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"RestoreTrimmedFences failed: {ex.Message}");
            }
        }

        /// <summary>物理像素坐标处是否压在本程序的某个选区窗口上（只做命中测试，不向其他进程发消息）</summary>
        public bool IsPointOverFence(System.Windows.Point pixelPoint)
        {
            if (_windows.Count == 0)
                return false;

            var pt = new Helpers.Win32Api.POINT { X = (int)pixelPoint.X, Y = (int)pixelPoint.Y };
            var root = Helpers.Win32Api.WindowFromPoint(pt);
            while (root != IntPtr.Zero)
            {
                var parent = Helpers.Win32Api.GetParent(root);
                if (parent == IntPtr.Zero)
                    break;
                root = parent;
            }
            if (root == IntPtr.Zero)
                return false;

            foreach (var w in _windows)
            {
                var handle = new System.Windows.Interop.WindowInteropHelper(w).Handle;
                if (handle == root)
                    return true;
            }
            return false;
        }

        private FenceWindow CreateWindow(FenceInfo info, double deviceScale = 0)
        {
            var window = new FenceWindow(info);
            window.Closed += (s, e) =>
            {
                _windows.Remove(window);
                Save();
            };
            _windows.Add(window);
            // 冻结态下新建的选区同样应被冻结（Pro 确认前不允许拖动）
            window.ProLocked = ProLockActive;

            // 创建前快照期望位置（物理与 DIU 均快照）：
            // Show 过程中 Loaded→SyncWithDesktop→Save 与 LocationChanged 会把
            // WPF 误判 DPI 时的瞬态矩形/坐标回写进 FenceInfo，
            // 核对基准必须用本地快照，否则校正逻辑被污染值"自证 ok"而失效
            bool hasExpectedPhys =
                info.PhysX.HasValue && info.PhysY.HasValue && info.PhysW.HasValue && info.PhysH.HasValue;
            double snapPhysX = info.PhysX.GetValueOrDefault();
            double snapPhysY = info.PhysY.GetValueOrDefault();
            double snapPhysW = info.PhysW.GetValueOrDefault();
            double snapPhysH = info.PhysH.GetValueOrDefault();
            double snapDiuX = info.X, snapDiuY = info.Y, snapDiuW = info.Width, snapDiuH = info.Height;

            IsPlacingWindow = true;
            try
            {
                window.Show();

                // 多屏 DPI 精确还原：优先使用 Phys（物理像素），避免 DIU 跨屏换算误差
                var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
                if (hwnd != IntPtr.Zero && Helpers.Win32Api.GetWindowRect(hwnd, out var rect))
                {
                    // 若有 Phys，直接以物理像素强制落位（最精确，多屏/不同 DPI 下不偏移）
                    if (hasExpectedPhys)
                    {
                        double physX = snapPhysX, physY = snapPhysY, physW = snapPhysW, physH = snapPhysH;
                        double dx = Math.Abs(rect.Left - physX), dy = Math.Abs(rect.Top - physY);
                        double dw = Math.Abs((rect.Right - rect.Left) - physW), dh = Math.Abs((rect.Bottom - rect.Top) - physH);
                        // 缩放基准取"目标点所在显示器"的实时 DPI，不用窗口当前 DPI
                        // （后者在 WPF 误判监视器时同样是错的）
                        double scale = deviceScale > 0 ? deviceScale : 0;
                        if (scale <= 0)
                            scale = Helpers.Win32Api.GetScaleForPoint(new System.Windows.Point(physX + physW / 2, physY + physH / 2));
                        if (scale <= 1e-6 && info.DpiScale.HasValue && info.DpiScale.Value > 0)
                            scale = info.DpiScale.Value;
                        if (scale <= 0) scale = Helpers.Win32Api.GetWindowScale(hwnd);
                        if (scale <= 0) scale = 1.0;
                        if (dx > 2 || dy > 2 || dw > 2 || dh > 2)
                        {
                            Helpers.Trace.Dbg($"CreateWindow(phys): actual=({rect.Left},{rect.Top},{rect.Right - rect.Left}x{rect.Bottom - rect.Top}) expectPhys=({physX:F0},{physY:F0},{physW:F0}x{physH:F0}) scale={scale:F2} -> 强制校正");
                            window.ForcePhysicalPlacement(physX, physY, physW, physH);
                        }
                        else
                        {
                            Helpers.Trace.Dbg($"CreateWindow(phys): ok actual=({rect.Left},{rect.Top}) expectPhys=({physX:F0},{physY:F0}) scale={scale:F2}");
                        }
                        // 始终同步 DIU，确保后续 WouldOverlap / 拖动等 DIU 计算准确
                        window.SyncLogicalAfterPhysical(physX, physY, physW, physH, scale);
                        // 以权威快照覆盖 Phys*，抹掉 Show 过程中可能写入的任何污染值
                        info.PhysX = physX; info.PhysY = physY; info.PhysW = physW; info.PhysH = physH;
                        info.DpiScale = scale;
                        return window;
                    }

                    // 兼容旧数据（无 Phys）：走 DIU 换算路径，改用起点所在屏的 DPI 判定目标，不再用窗口当前屏的 winScale
                    double winScale = Helpers.Win32Api.GetWindowScale(hwnd);
                    if (winScale <= 0) winScale = Helpers.DpiHelper.DeviceScale(window);
                    if (winScale <= 0) winScale = 1.0;
                    double targetScale = deviceScale > 0 ? deviceScale : winScale;
                    if (deviceScale <= 0)
                    {
                        try
                        {
                            var diuCenter = new System.Windows.Point(snapDiuX + snapDiuW / 2, snapDiuY + snapDiuH / 2);
                            double ptScale = ScreenService.GetScaleForDiuPoint(diuCenter);
                            if (ptScale > 0) targetScale = ptScale;
                        }
                        catch { }
                    }
                    double expLeftPx = snapDiuX * targetScale;
                    double expTopPx = snapDiuY * targetScale;
                    double expWPx = snapDiuW * targetScale;
                    double expHPx = snapDiuH * targetScale;
                    double dx2 = Math.Abs(rect.Left - expLeftPx), dy2 = Math.Abs(rect.Top - expTopPx);
                    double dw2 = Math.Abs((rect.Right - rect.Left) - expWPx), dh2 = Math.Abs((rect.Bottom - rect.Top) - expHPx);
                    if (dx2 > 2 || dy2 > 2 || dw2 > 2 || dh2 > 2)
                    {
                        Helpers.Trace.Dbg(
                            $"CreateWindow: DPI 映射偏差 actual=({rect.Left},{rect.Top},{rect.Right - rect.Left}x{rect.Bottom - rect.Top}) expectPx=({expLeftPx:F0},{expTopPx:F0},{expWPx:F0}x{expHPx:F0}) DIU=({snapDiuX:F0},{snapDiuY:F0}) targetScale={targetScale:F2} winScale={winScale:F2} -> 强制校正");
                        window.ForcePhysicalPlacement(expLeftPx, expTopPx, expWPx, expHPx);
                        window.SyncLogicalAfterPhysical(expLeftPx, expTopPx, expWPx, expHPx, targetScale);
                    }
                    else
                    {
                        Helpers.Trace.Dbg($"CreateWindow: ok actual=({rect.Left},{rect.Top}) expectPx=({expLeftPx:F0},{expTopPx:F0}) targetScale={targetScale:F2} winScale={winScale:F2}");
                    }
                }
                return window;
            }
            finally
            {
                IsPlacingWindow = false;
            }
        }
    }
}
