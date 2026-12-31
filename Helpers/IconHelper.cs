using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SoobooFences.Helpers;

namespace SoobooFences.Helpers
{
    public static class IconHelper
    {
        // 图标提取涉及 SHGetFileInfo + GDI 位图转换，开销不小；
        // 同一路径的结果缓存（Freeze 后可安全跨线程共享）。
        // 上限防止极端情况下无限增长（桌面文件数量级远小于此）。
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ImageSource?> _cache = new();

        public static ImageSource? GetIcon(string path)
        {
            // 失败（null）不进缓存：更新中的文件锁定、目标短暂缺失等瞬时失败下次自动重试；
            // 否则一次失败会被永久缓存成空白图标（自动更新类应用的快捷方式曾因此长期显示异常，
            // 由看门狗对无图标条目重试刷新，见 AppBootstrapper）
            if (_cache.TryGetValue(path, out var cached))
                return cached;
            var icon = ExtractIcon(path);
            if (icon != null)
                _cache.TryAdd(path, icon);
            return icon;
        }

        /// <summary>仅查看缓存（不触发提取）：供看门狗判断条目是否处于"无图标"状态以便重试刷新。</summary>
        public static bool TryGetCached(string path, out ImageSource? icon)
            => _cache.TryGetValue(path, out icon);

        /// <summary>
        /// 后台预热图标缓存（开机首屏加速用）：专用 STA 线程逐个提取，与 UI 线程的
        /// ExtractIcon 路径完全一致（含 .lnk 解析与缩略图工厂调用习惯，见 ShortcutResolver
        /// 的 STA 要求，故不用线程池 MTA）。结果 Freeze 后进缓存，跨线程安全；
        /// 失败不缓存，看门狗重试逻辑不变。调用方在 UI 线程对就绪路径 RaiseIconRefresh 补刷。
        /// 后台线程，永不抛异常；进程退出时随 IsBackground 线程直接结束，无需等待。
        /// </summary>
        public static void PreloadAsync(System.Collections.Generic.IEnumerable<string> paths,
            Action<System.Collections.Generic.IReadOnlyCollection<string>> onComplete)
        {
            List<string> list;
            try
            {
                list = new List<string>(paths);
            }
            catch { return; }
            if (list.Count == 0) return;
            var started = Environment.TickCount64;
            var t = new System.Threading.Thread(() =>
            {
                var ready = new List<string>();
                try
                {
                    foreach (var p in list)
                    {
                        try
                        {
                            if (string.IsNullOrEmpty(p)) continue;
                            if (TryGetCached(p, out var c) && c != null) { ready.Add(p); continue; }
                            if (GetIcon(p) != null) ready.Add(p);
                        }
                        catch { }
                    }
                }
                catch { }
                try
                {
                    Trace.Dbg($"IconPreload done: {ready.Count}/{list.Count} in {Environment.TickCount64 - started}ms");
                }
                catch { }
                try { onComplete?.Invoke(ready); } catch { }
            });
            t.IsBackground = true;
            t.Name = "IconPreload";
            try
            {
                t.SetApartmentState(System.Threading.ApartmentState.STA);
                t.Start();
            }
            catch { }
        }

        private static ImageSource? ExtractIcon(string path)
        {
            // 虚拟 Shell 条目（"::{GUID}"）：无文件系统对象，直接走解析名取类图标
            if (ShellVirtualItem.IsParseName(path))
            {
                try
                {
                    return ShellThumbnailHelper.TryGetBitmapSource(
                        path, 96, ShellThumbnailHelper.SIIGBF.SIIGBF_ICONONLY);
                }
                catch { return null; }
            }

            // .lnk 快捷方式：先显式解析目标（与 Explorer 同语义），从目标按图标位置取图标；
            // 目标暂时不可用时返回 null 等重试，不让回落路径产出通用白纸图标并被缓存
            if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                if (ShortcutResolver.TryResolve(path, out var target, out var iconLoc, out var iconIdx))
                {
                    var fromTarget = ExtractLinkTargetIcon(target, iconLoc, iconIdx);
                    if (fromTarget != null)
                        return fromTarget;
                    // 目标存在但按位置取图标失败：继续走下面的 Shell 路径（对 .lnk 本身提取）
                }
                else
                {
                    return null;
                }
            }

            // 有缩略图的文件类型（图片/视频/文件夹预览等）返回内容预览；
            // 无缩略图的类型（如 .txt/.lnk）用 THUMBNAILONLY 会失败，接着走 ICONONLY
            // 取 96px 类图标：部分关联（如 UWP 新版记事本的 .txt）小尺寸帧是无细节
            // 白纸（SHGetFileInfo 只给 32px，看起来像"未知文件"），大帧才有真实细节；
            // 工厂彻底不可用时才回落 SHGetFileInfo，保证与桌面一致
            try
            {
                if (!File.Exists(path) && !Directory.Exists(path))
                    return null;

                var thumb = ShellThumbnailHelper.TryGetBitmapSource(path, 96, ShellThumbnailHelper.SIIGBF.SIIGBF_THUMBNAILONLY);
                if (thumb != null)
                    return thumb;

                var iconOnly = ShellThumbnailHelper.TryGetBitmapSource(path, 96, ShellThumbnailHelper.SIIGBF.SIIGBF_ICONONLY);
                if (iconOnly != null)
                    return iconOnly;
            }
            catch { /* 缩略图/图标失败则回落到图标 */ }

            try
            {
                var info = new Win32Api.SHFILEINFO();
                Win32Api.SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf(info),
                    Win32Api.SHGFI_ICON | Win32Api.SHGFI_LARGEICON);

                if (info.hIcon == IntPtr.Zero)
                    return null;

                var source = ImageSourceFromHIcon(info.hIcon);
                Win32Api.DestroyIcon(info.hIcon);
                return source;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>从快捷方式的目标按图标位置提取图标（图标源优先用快捷方式指定的位置，
        /// 否则用目标本身；序号经 ExtractIconEx 精确处理，含负数资源 ID）。</summary>
        private static ImageSource? ExtractLinkTargetIcon(string target, string iconLocation, int iconIndex)
        {
            var source = !string.IsNullOrEmpty(iconLocation)
                && (File.Exists(iconLocation) || Directory.Exists(iconLocation))
                ? iconLocation : target;
            try
            {
                // 先按序号精确提取（快捷方式可指定非零图标序号，工厂路径会忽略序号）
                Win32Api.ExtractIconEx(source, iconIndex, out var hLarge, out var hSmall, 1);
                try
                {
                    var exact = ImageSourceFromHIcon(hLarge != IntPtr.Zero ? hLarge : hSmall);
                    if (exact != null) return exact;
                }
                finally
                {
                    if (hLarge != IntPtr.Zero) Win32Api.DestroyIcon(hLarge);
                    if (hSmall != IntPtr.Zero) Win32Api.DestroyIcon(hSmall);
                }
            }
            catch { /* 回落工厂路径 */ }

            try
            {
                return ShellThumbnailHelper.TryGetBitmapSource(source, 96, ShellThumbnailHelper.SIIGBF.SIIGBF_ICONONLY);
            }
            catch { return null; }
        }

        private static ImageSource? ImageSourceFromHIcon(IntPtr hIcon)
        {
            if (hIcon == IntPtr.Zero) return null;
            try
            {
                ImageSource source;
                using (var icon = Icon.FromHandle(hIcon))
                using (var bitmap = icon.ToBitmap())
                {
                    var hBitmap = bitmap.GetHbitmap();
                    try
                    {
                        source = Imaging.CreateBitmapSourceFromHBitmap(
                            hBitmap, IntPtr.Zero, Int32Rect.Empty,
                            BitmapSizeOptions.FromEmptyOptions());
                    }
                    finally
                    {
                        NativeMethods.DeleteObject(hBitmap);
                    }
                }

                source.Freeze();
                return source;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>清除指定路径的缓存（重命名/替换文件后调用，避免显示旧缩略图）。</summary>
        public static void Invalidate(string path)
        {
            _cache.TryRemove(path, out _);
        }

        private static class NativeMethods
        {
            [DllImport("gdi32.dll")]
            public static extern bool DeleteObject(IntPtr hObject);
        }
    }
}
