using System;
using System.Threading.Tasks;
using System.Windows;
using SoobooFences.Models;

namespace SoobooFences.Services
{
    public static class AuthService
    {
        public static event Action? AuthChanged;

        /// <summary>非 PRO 时超额选区被自动还原到桌面后触发（参数=还原数量），用于托盘气泡提示。</summary>
        public static event Action<int>? ProFencesTrimmed;

        public static string? Token => FenceManager.Instance.AuthToken;
        public static string? Email => FenceManager.Instance.AuthEmail;
        public static string? ProExpireTime => FenceManager.Instance.ProExpireTime;

        public static bool IsLoggedIn => !string.IsNullOrEmpty(Token);

        /// <summary>本次会话是否已从服务端成功获取过 PRO 数据。
        /// false（断网/启动刷新未完成）时一切按非 PRO 处理，托盘状态与到期时间显示"获取失败"。</summary>
        public static bool HasProInfo => FenceManager.Instance.HasProInfo;

        public static ProStatus CurrentProStatus
            // 过期判断基准：服务端下发的 serverTime（未下发时退回本机时间，兼容旧后端）
            => HasProInfo ? ProStatusHelper.Resolve(ProExpireTime, FenceManager.Instance.ServerTime ?? DateTime.Now) : ProStatus.Unknown;

        /// <summary>托盘展示用 PRO 状态文本：未获取到服务端数据时显示"获取失败"，
        /// 其余按 proExpireTime 推导。</summary>
        public static string CurrentProStatusDisplay
            => ProStatusHelper.DisplayStatus(CurrentProStatus);

        /// <summary>托盘展示用到期时间文本：未获取到服务端数据时显示"获取失败"，
        /// 其余按 proExpireTime 显示。</summary>
        public static string ProExpireDisplayText
            => HasProInfo ? ProStatusHelper.DisplayExpireTime(ProExpireTime) : "获取失败";

        public static bool IsPro => HasProInfo && CurrentProStatus == ProStatus.Active;

        /// <summary>Pro 状态未知：已登录但本次会话尚未取到过服务端数据（断网/刷新未完成）。
        /// 与 EnforceProFenceLimit 里"跳过不可逆裁剪"同一判据——断网不做惩罚性删除，
        /// 改为可逆的冻结：全部选区自动锁定，解锁入口（选区菜单/托盘/自动排列）弹升级窗。
        /// 注意未登录时为 false——登出的免费用户在离线时照常可拖动自己的选区。</summary>
        public static bool IsProStatusUnknown => IsLoggedIn && !HasProInfo;

        public static bool IsProExpired => HasProInfo && CurrentProStatus == ProStatus.Expired;

        public static bool IsPermanent => ProStatusHelper.IsPermanent(ProExpireTime);

        public static bool NeedProWallForCreate()
        {
            if (IsPro) return false;
            return FenceManager.Instance.Windows.Count >= AppConfig.FreeFenceLimit;
        }

        public static bool NeedProWallForThemeSave()
        {
            if (IsPro) return false;
            return true; // non-pro saving theme requires wall per spec
        }

        /// <summary>PRO 放行前在线复核超时（毫秒）：超时按网络不可用处理，走离线宽限逻辑。</summary>
        private const int ProRevalidateTimeoutMs = 5000;

        /// <summary>上次在线复核尝试时间（防抖：断网时避免每次门禁动作都白等超时）</summary>
        private static DateTime _lastRevalidateAttemptUtc = DateTime.MinValue;

        /// <summary>检查是否需要弹墙（带在线复核）；需要则弹墙并返回 false（调用方应 return），否则返回 true（放行）。
        /// 两种情形先调服务端复核再判定：
        /// 1) 放行依据是本会话内 PRO 状态时——每次放行都以服务端最新数据为准；
        /// 2) 本次会话尚无服务端数据（Unknown，断网/启动刷新未完成）——先查一次避免误弹墙。
        /// 复核超时/断网时按非 PRO 处理（PRO 不持久化，本地无可信任的权益数据）。</summary>
        public static async Task<bool> RequireProOrShowWallAsync(bool forCreate)
        {
            bool need = forCreate ? NeedProWallForCreate() : NeedProWallForThemeSave();
            if (!need) return true;   // 免费额度内，无需复核直接放行

            if (IsLoggedIn && (IsPro || !HasProInfo) &&
                DateTime.UtcNow - _lastRevalidateAttemptUtc > TimeSpan.FromSeconds(30))
            {
                _lastRevalidateAttemptUtc = DateTime.UtcNow;
                await RevalidateProOnlineAsync();
                need = forCreate ? NeedProWallForCreate() : NeedProWallForThemeSave();
            }

            if (!need) return true;
            ShowProWall();
            // 被拦说明当前非 PRO：顺手执行限额约束（超额选区还原到桌面），保证语义及时闭环
            EnforceProFenceLimit();
            return false;
        }

        /// <summary>在线复核 PRO 状态：成功则 proExpireTime 已更新（服务端说了算）；
        /// token 失效则内部已登出降级；超时/网络失败则维持当前状态（断网按非 PRO）。</summary>
        private static async Task RevalidateProOnlineAsync()
        {
            try
            {
                var refresh = RefreshUserInfoAsync();
                var done = await Task.WhenAny(refresh, Task.Delay(ProRevalidateTimeoutMs));
                if (done != refresh)
                {
                    Helpers.Trace.Dbg($"RevalidateProOnline: timeout({ProRevalidateTimeoutMs}ms), keep non-pro status");
                    // 后台继续跑完，结果由下一轮周期刷新/限额约束消化；吞掉异常避免 UnobservedTaskException
                    _ = refresh.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    return;
                }
                await refresh;
                Helpers.Trace.Dbg("RevalidateProOnline: ok");
            }
            catch (ApiException ex)
            {
                // token 失效（2001/2002/401）时 RefreshUserInfoAsync 内部已 LogoutLocal，状态已降级
                Helpers.Trace.Dbg($"RevalidateProOnline api error: {ex.Code} {ex.Message}");
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"RevalidateProOnline failed (offline grace): {ex.Message}");
            }
        }

        /// <summary>
        /// 执行 PRO 后果：① 同步 Pro 冻结位（状态未知则冻结全部选区）；
        /// ② 非 PRO（未登录 / 已过期）时按选区标题名称排序保留前 FreeFenceLimit 个，其余自动删除——
        /// 条目取消停泊、文件图标还原到桌面（FenceManager.Remove 内已实现），前 N 个不动。
        /// 内部保证在 UI 线程执行；删除数量通过 ProFencesTrimmed 事件广播。
        /// </summary>
        public static void EnforceProFenceLimit()
        {
            try
            {
                var app = Application.Current;
                if (app == null) return;
                if (!app.Dispatcher.CheckAccess())
                {
                    app.Dispatcher.Invoke(EnforceProFenceLimit);
                    return;
                }

                // Pro 冻结位与"Pro 认知"对齐。放在本函数是因为它是全部 Pro 状态变化的汇聚点：
                // 启动、刷新成功（NotifyChanged）、刷新失败后周期评估、登录、登出都会到达这里。
                FenceManager.Instance.SetProLock(IsProStatusUnknown);

                if (IsPro) return;   // PRO 有效（含宽限期内）不做任何裁剪

                // PRO 状态未知（启动刷新未完成/断网）：跳过不可逆的删除，只做可逆的冻结。
                // 门禁弹墙限制新建（见 RequireProOrShowWallAsync），冻结限制拖动/解锁（SetProLock）。
                // 确认非 PRO（HasProInfo=true 且非 Active）后才会真正裁剪，避免冷启动/断网闪断误删选区。
                if (IsProStatusUnknown)
                {
                    Helpers.Trace.Dbg("EnforceProFenceLimit: pro status unknown, skip (no irreversible trim)");
                    return;
                }

                var limit = Math.Max(0, Services.AppConfig.FreeFenceLimit);
                var windows = FenceManager.Instance.Windows;
                if (windows.Count <= limit) return;

                var toRemove = windows
                    .OrderBy(w => w.FenceInfo.Name, StringComparer.OrdinalIgnoreCase)
                    .Skip(limit)
                    .ToList();
                if (toRemove.Count == 0) return;

                // 先整包备份再删：恢复 PRO（续费/重登/联网恢复）时自动还原，托盘气泡的承诺
                FenceManager.Instance.BackupTrimmedFences(toRemove.Select(w => w.FenceInfo).ToList());
                foreach (var w in toRemove)
                    FenceManager.Instance.Remove(w);   // 还原文件图标到桌面 + 关闭窗口 + 落盘

                Helpers.Trace.Dbg($"EnforceProFenceLimit: non-pro -> removed {toRemove.Count} fences beyond limit {limit}");
                try { ProFencesTrimmed?.Invoke(toRemove.Count); } catch { }
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"EnforceProFenceLimit failed: {ex}");
            }
        }

        public static void ShowProWall()
        {
            try
            {
                Application.Current.Dispatcher.Invoke(() =>
                {
                    var w = new Windows.ProWallWindow();
                    w.Show();
                });
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"ShowProWall failed: {ex.Message}");
            }
        }

        public static async Task SendCodeAsync(string email)
        {
            await ApiClient.SendCodeAsync(email);
        }

        public static async Task LoginAsync(string email, string password)
        {
            var token = await ApiClient.LoginAsync(email, password);
            if (string.IsNullOrEmpty(token))
                throw new Exception("登录成功但未返回 token");
            FenceManager.Instance.SetAuth(token, email);
            // fetch user info to populate proExpireTime
            try { await RefreshUserInfoAsync(); }
            catch (Exception ex) { Helpers.Trace.Dbg($"Login refresh userInfo failed: {ex.Message}"); }
            NotifyChanged();
        }

        public static async Task RegistAsync(string email, string password, string emailCode)
        {
            var token = await ApiClient.RegistAsync(email, password, emailCode);
            if (!string.IsNullOrEmpty(token))
            {
                FenceManager.Instance.SetAuth(token, email);
                try { await RefreshUserInfoAsync(); }
                catch (Exception ex) { Helpers.Trace.Dbg($"Regist refresh userInfo failed: {ex.Message}"); }
            }
            else
            {
                // regist may not return token in some backends; try login
                await LoginAsync(email, password);
                return;
            }
            NotifyChanged();
        }

        public static async Task RefreshUserInfoAsync()
        {
            var token = Token;
            if (string.IsNullOrEmpty(token)) return;
            try
            {
                var info = await ApiClient.GetUserInfoAsync(token);
                if (info != null)
                {
                    // 记录服务端下发的 serverTime，PRO 过期判断以它为"当前时间"
                    FenceManager.Instance.SetProExpireTime(info.ProExpireTime, info.ServerTime);
                    if (!string.IsNullOrEmpty(info.Email))
                        FenceManager.Instance.SetAuth(token, info.Email);
                    NotifyChanged();
                }
            }
            catch (ApiException ex) when (ex.Code == 2001 || ex.Code == 2002 || ex.Code == 401)
            {
                Helpers.Trace.Dbg($"RefreshUserInfo token expired: {ex.Code} {ex.Message}");
                LogoutLocal();
                throw;
            }
        }

        public static async Task LogoutAsync()
        {
            var token = Token;
            if (!string.IsNullOrEmpty(token))
            {
                try { await ApiClient.LogoutAsync(token); }
                catch (Exception ex) { Helpers.Trace.Dbg($"Logout API failed (ignored): {ex.Message}"); }
            }
            LogoutLocal();
        }

        public static void LogoutLocal()
        {
            FenceManager.Instance.ClearAuth();
            NotifyChanged();
        }

        private static void NotifyChanged()
        {
            try
            {
                // 登录态/PRO 状态变化后先执行限额约束（非 PRO 时超额选区还原到桌面），
                // PRO 有效时再把之前备份的被裁选区恢复回来，最后触发托盘等 UI 刷新
                EnforceProFenceLimit();
                if (IsPro)
                {
                    try { FenceManager.Instance.RestoreTrimmedFences(); }
                    catch (Exception ex) { Helpers.Trace.Dbg($"Restore trimmed failed: {ex.Message}"); }
                }

                // ensure tray rebuild on UI thread
                if (Application.Current?.Dispatcher != null && !Application.Current.Dispatcher.CheckAccess())
                    Application.Current.Dispatcher.Invoke(() => AuthChanged?.Invoke());
                else
                    AuthChanged?.Invoke();
            }
            catch { AuthChanged?.Invoke(); }
        }

        public static void NotifyChangedExternal() => NotifyChanged();
    }
}
