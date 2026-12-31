using System;
using System.IO;

namespace SoobooFences.Services
{
    public static class AppConfig
    {
        /// <summary>应用版本号，托盘与安装包共享的单一真相源</summary>
        public const string AppVersion = "1.1.6";

        /// <summary>GitHub 仓库（owner/name）：检查更新与安装包下载走 GitHub Releases
        /// （tag/资产命名与 scripts/release.mjs 发布脚本一致）</summary>
        public const string GitHubRepo = "LuckLin520/sooboo_fences";

#if DEBUG
        public static string ApiBaseUrl { get; set; } = "http://127.0.0.1:888";
#else
        // 仅主机地址，API 路径前缀 /sooboo 统一由 ApiClient 拼接
        public static string ApiBaseUrl { get; set; } = "https://api.sooboo.top";
#endif
        public static string ServerPublicKeyBase64 { get; set; } = "MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEA4FlzgANvw1y4kwsevR6YUWY61/C1wzVNv4LWDjmYPfDzMfFAH8a9jsKCHUmmQ2GXohM2akjFcM/tMoqHkyD/0YdlOicxFP9MTnzpP9xL06ukafOY1sep5PC6VIDXuK930vbAQZkRschq3f4IIeOCIrq6ZlbIqiikV/4t6Xo3jaiIlTrFROyoVfRGY2xaGjgGODB2ktJzl5IKZL/O4wBjyx05YJQC1Xfg3xjAHxKpYbSIU0JGEHb8xqWjE+FrtHsZ9fWJ51aFQOQztDCqxt/rIA8oAzYNyG9FNpFEp/GBUaliYkZMl+y0bhreoFITu6i6TqmeO40njjxka0hAVE37NwIDAQAB";

        /// <summary>
        /// PRO 付费墙 URL，支持两种形式：
        /// - 在线 URL：https://example.com/paywall  (发布版)
        /// - 本地文件：file:///C:/.../official_web/paywall.html 或相对路径 official_web/paywall.html (开发调试)
        /// 构建发布时只需切换此一处即可在本地文件与在线 URL 间切换，无需改动其他代码。
        /// </summary>
#if DEBUG
        public static string ProWallUrl { get; set; } = ResolveLocalPaywallUrl();
#else
        public static string ProWallUrl { get; set; } = "https://fences.sooboo.top/paywall.html";
#endif

        public static int FreeFenceLimit { get; set; } = 2;
        public static bool IsEncryEnabled { get; set; } = true;

        /// <summary>
        /// PRO 状态静默刷新周期（分钟）。主进程内定时器实现，与应用同生命周期，
        /// 用户无法在不动主程序的情况下单独终止；仅已登录时发起，失败静默等下一轮。
        /// PRO 状态不持久化（内存态），此定时器是 PRO 状态的周期性恢复来源。
        /// </summary>
        public static int ProRefreshIntervalMinutes { get; set; } = 60;

        /// <summary>将相对路径或本地 paywall.html 解析为 file:// URL</summary>
        private static string ResolveLocalPaywallUrl()
        {
            // paywall.html 源文件位于 official_web 子仓库，构建时按目录结构复制进输出目录
            var candidates = new[]
            {
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "official_web", "paywall.html"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "paywall.html"),   // 旧结构兜底
                Path.Combine(Environment.CurrentDirectory, "official_web", "paywall.html"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "paywall.html"),
            };
            foreach (var p in candidates)
            {
                if (File.Exists(p))
                    return new Uri(p).AbsoluteUri;
            }
            // 开发期文件尚未生成时，回落到相对路径（WebView2 仍可解析）
            var fallback = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "official_web", "paywall.html");
            return new Uri(fallback).AbsoluteUri;
        }

        /// <summary>
        /// 将 ProWallUrl 解析为可供 WebView2 使用的绝对 Uri 字符串。
        /// 支持 http(s)://、file://、绝对路径、相对路径四种输入。
        /// </summary>
        public static string GetResolvedProWallUrl()
        {
            var url = ProWallUrl?.Trim() ?? "";
            if (string.IsNullOrEmpty(url))
                return ResolveLocalPaywallUrl();

            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                return url;

            // 视为本地文件路径（相对或绝对）
            try
            {
                var fullPath = Path.IsPathRooted(url)
                    ? url
                    : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, url);
                if (File.Exists(fullPath))
                    return new Uri(fullPath).AbsoluteUri;
                // 即使文件暂不存在，也返回 file:// 形式的绝对路径，方便调试
                return new Uri(Path.GetFullPath(fullPath)).AbsoluteUri;
            }
            catch
            {
                return url;
            }
        }
    }
}
