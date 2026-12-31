using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoobooFences.Services
{
    /// <summary>
    /// 检查更新与安装包下载（GitHub Releases，仓库/资产命名与 scripts/release.mjs 保持一致：
    /// tag=vX.Y.Z，资产 SooBooFences-Setup-X.Y.Z.exe）。
    /// 当前版本取 AppConfig.AppVersion（与发布脚本同步更新的单一真相源）。
    /// 网络：默认直连；用户开启系统代理（如 v2rayN"自动配置系统代理"）时自动走代理。
    /// 每次请求新建 HttpClient 以实时读取系统代理（静态 handler 会在首次请求时缓存代理快照，
    /// 导致应用启动后才开启的代理不生效）。
    /// </summary>
    public static class UpdateService
    {
        /// <summary>一次更新会话的信息（tag 已归一化为纯 x.y.z）</summary>
        public sealed class ReleaseInfo
        {
            public string Version { get; init; } = "";
            public string AssetName { get; init; } = "";
            public string DownloadUrl { get; init; } = "";
        }

        /// <summary>拿到响应头前的最长等待（连接挂死时明确报错，避免永久停留"正在连接下载服务器…"）</summary>
        private static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(30);

        private static HttpClient CreateClient(Uri requestUri)
        {
            var handler = new SocketsHttpHandler
            {
                // 实时读取当前用户的 WinINET 系统代理：
                // - 未开启系统代理 → GetProxy 返回目标 URI 本身 = 直连（默认）
                // - 开启系统代理（v2ray 自动配置，固定端口/PAC 均可）→ 走该代理
                Proxy = WebRequest.GetSystemWebProxy(),
                UseProxy = true,
                ConnectTimeout = TimeSpan.FromSeconds(15),
            };
            var proxyDesc = handler.Proxy?.GetProxy(requestUri);
            Helpers.Trace.Dbg($"UpdateService {(requestUri.Host)} proxy={(Equals(proxyDesc, requestUri) ? "直连" : proxyDesc?.ToString() ?? "直连")}");

            var c = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("SoobooFences-Updater");
            return c;
        }

        /// <summary>查询 GitHub 最新 Release。无版本号/无安装包资产返回 null。</summary>
        public static async Task<ReleaseInfo?> CheckLatestAsync(CancellationToken ct = default)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));

            var url = $"https://api.github.com/repos/{AppConfig.GitHubRepo}/releases/latest";
            Helpers.Trace.Dbg($"UpdateService check {url}");
            try
            {
                using var http = CreateClient(new Uri(url));
                using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                if (!resp.IsSuccessStatusCode)
                    throw new HttpRequestException($"GitHub API 返回 {(int)resp.StatusCode}");
                var json = await resp.Content.ReadAsStringAsync(cts.Token);

                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(tag)) return null;

                var version = tag.Trim().TrimStart('v', 'V');
                if (!Version.TryParse(version, out _)) return null;

                if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                    return null;
                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.TryGetProperty("name", out var n) ? n.GetString() : null;
                    if (name == null ||
                        !name.StartsWith("SooBooFences-Setup-", StringComparison.OrdinalIgnoreCase) ||
                        !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var dl = a.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                    if (string.IsNullOrWhiteSpace(dl)) continue;
                    return new ReleaseInfo { Version = version, AssetName = name, DownloadUrl = dl };
                }
                return null;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new HttpRequestException("检查更新超时（15 秒），GitHub API 无响应");
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"UpdateService check failed: {ex.Message}");
                throw;
            }
        }

        /// <summary>latest 是否比 current 新（任一解析失败按"不新"处理）。</summary>
        public static bool IsNewer(string current, string latest)
        {
            if (!Version.TryParse(current.Trim().TrimStart('v', 'V'), out var cur)) return false;
            if (!Version.TryParse(latest.Trim().TrimStart('v', 'V'), out var lat)) return false;
            return lat > cur;
        }

        /// <summary>下载安装包到临时目录，返回本地文件路径。progress 报告 (已收字节, 总字节)。</summary>
        public static async Task<string> DownloadAsync(ReleaseInfo info,
            IProgress<(long Received, long Total)>? progress, CancellationToken ct)
        {
            var dir = Path.Combine(Path.GetTempPath(), "SooBooFences");
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, info.AssetName);

            // 拿到响应头前的等待限时：超时/失败明确抛错（由下载窗口弹窗），
            // 拿到响应头后 body 流式读取不限时（进度可持续回报，用户可随时取消）
            using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headerCts.CancelAfter(HeaderTimeout);
            try
            {
                using var http = CreateClient(new Uri(info.DownloadUrl));
                using var resp = await http.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? -1;
                Helpers.Trace.Dbg($"UpdateService download {info.AssetName} total={total}");

                await using var src = await resp.Content.ReadAsStreamAsync(ct);
                await using var dst = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None,
                    1 << 16, useAsync: true);
                var buf = new byte[1 << 16];
                long received = 0;
                long lastReport = 0;
                int read;
                while ((read = await src.ReadAsync(buf, ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, read), ct);
                    received += read;
                    var now = Environment.TickCount64;
                    if (now - lastReport >= 100)
                    {
                        lastReport = now;
                        progress?.Report((received, total));
                    }
                }
                progress?.Report((received, total));
                return target;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Helpers.Trace.Dbg($"UpdateService download header timeout: {info.DownloadUrl}");
                throw new Exception($"连接下载服务器超时（{(int)HeaderTimeout.TotalSeconds} 秒）。" +
                    "若网络需要代理，请开启系统代理后重试。");
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"UpdateService download failed: {ex.Message} url={info.DownloadUrl}");
                throw;
            }
        }
    }
}
