using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace SoobooFences.Helpers
{
    /// <summary>
    /// 基于 IShellItemImageFactory 的 Shell 缩略图提取。
    /// 逻辑提炼自 psyCodeDeveloper 的 "Extracting shell images for files and directories"：
    /// SHCreateItemFromParsingName → IShellItemImageFactory.GetImage → HBITMAP → BitmapSource。
    /// 若系统没有缩略图（或文件类型不支持），GetImage 会按类返回图标，无需单独 fallback 分支；
    /// 仅当 HRESULT 非 S_OK 时才回落到 SHGetFileInfo 图标路径。
    /// </summary>
    internal static class ShellThumbnailHelper
    {
        [Flags]
        internal enum SIIGBF : uint
        {
            SIIGBF_RESIZETOFIT = 0x00,
            SIIGBF_BIGGERSIZEOK = 0x01,
            SIIGBF_MEMORYONLY = 0x02,
            SIIGBF_ICONONLY = 0x04,
            SIIGBF_THUMBNAILONLY = 0x08,
            SIIGBF_INCACHEONLY = 0x10,
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct SIZE
        {
            public int cx;
            public int cy;
            public SIZE(int cx, int cy) { this.cx = cx; this.cy = cy; }
        }

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IShellItem
        {
            void BindToHandler(IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid bhid, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem ppsi);
            void GetDisplayName(uint sigdnName, out IntPtr ppszName);
            void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            void Compare(IShellItem psi, uint hint, out int piOrder);
        }

        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IShellItemImageFactory
        {
            [PreserveSig]
            int GetImage([In, MarshalAs(UnmanagedType.Struct)] SIZE size, [In] SIIGBF flags, [Out] out IntPtr phbm);
        }

        private static class NativeMethods
        {
            [DllImport("gdi32.dll")]
            public static extern bool DeleteObject(IntPtr hObject);

            [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
            public static extern int SHCreateItemFromParsingName(
                [In][MarshalAs(UnmanagedType.LPWStr)] string pszPath,
                [In] IntPtr pbc,
                [In][MarshalAs(UnmanagedType.LPStruct)] Guid riid,
                [Out][MarshalAs(UnmanagedType.Interface, IidParameterIndex = 2)] out IShellItem ppv);
        }

        private static readonly Guid IID_IShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
        private const int S_OK = 0;

        /// <summary>
        /// 尝试获取 Shell 缩略图/图标。成功时返回 HBITMAP（调用方负责 DeleteObject）。
        /// size 取 96～256，96 在 36 DIP 显示下已满足 200% DPI 的清晰度，256 更精细但更耗内存。
        /// 默认 flags 为 BIGGERSIZEOK：有缩略图返回缩略图，无则返回按类图标。
        /// </summary>
        public static bool TryGetHBitmap(string path, int size, out IntPtr hBitmap, SIIGBF flags = SIIGBF.SIIGBF_BIGGERSIZEOK)
        {
            hBitmap = IntPtr.Zero;
            try
            {
                int hr = NativeMethods.SHCreateItemFromParsingName(path, IntPtr.Zero, IID_IShellItem, out var item);
                if (hr != S_OK || item == null)
                    return false;

                try
                {
                    var factory = (IShellItemImageFactory)item;
                    int hr2 = factory.GetImage(new SIZE(size, size), flags, out hBitmap);
                    return hr2 == S_OK && hBitmap != IntPtr.Zero;
                }
                finally
                {
                    Marshal.ReleaseComObject(item);
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 获取可直接用于 WPF Image.Source 的 BitmapSource（已 Freeze），失败返回 null。
        /// </summary>
        public static BitmapSource? TryGetBitmapSource(string path, int size = 96, SIIGBF flags = SIIGBF.SIIGBF_BIGGERSIZEOK)
        {
            if (!TryGetHBitmap(path, size, out var hBitmap, flags))
                return null;

            try
            {
                var bs = Imaging.CreateBitmapSourceFromHBitmap(
                    hBitmap, IntPtr.Zero, Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                bs.Freeze();
                return bs;
            }
            catch
            {
                return null;
            }
            finally
            {
                NativeMethods.DeleteObject(hBitmap);
            }
        }
    }
}
