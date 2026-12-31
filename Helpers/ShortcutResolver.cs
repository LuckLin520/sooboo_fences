using System;
using System.Runtime.InteropServices;
using System.Text;

namespace SoobooFences.Helpers
{
    /// <summary>
    /// .lnk 快捷方式显式解析：IShellLinkW + IPersistFile 取目标路径与图标位置。
    /// 图标提取对 .lnk 先走这里（与 Explorer 同语义），避免依赖缩略图工厂内部的链接解析；
    /// 目标缺失/不可用时返回 false，由调用方按"暂时无图标"处理并稍后重试，
    /// 而不是让回落路径产出一张通用白纸图标并被永久缓存。
    /// 调用方需在 STA 线程（UI 线程）调用。
    /// </summary>
    internal static class ShortcutResolver
    {
        [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLink { }

        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW
        {
            // 注意：pfd 必须是 IntPtr 并传 Zero（告诉 Shell 不需要 WIN32_FIND_DATA）。
            // 若声明为 out IntPtr，Shell 解析目标时会把约 600 字节的结构体写进 8 字节槽位，
            // 直接破坏内存导致 AccessViolation 崩进程（.NET 默认捕获不住）。目标是否存在
            // 由 TryResolve 自行用 File/Directory.Exists 校验。
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
            void GetIDList(out IntPtr ppidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
            void GetHotkey(out short pwHotkey);
            void SetHotkey(short wHotkey);
            void GetShowCmd(out int piShowCmd);
            void SetShowCmd(int iShowCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
            void Resolve(IntPtr hwnd, uint fFlags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }

        [ComImport, Guid("0000010b-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPersistFile
        {
            void GetClassID(out Guid pClassID);
            void IsDirty();
            void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
            void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, bool fRemember);
            void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
            void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
        }

        private const uint SLGP_UNCPRIORITY = 0x0002;

        /// <summary>解析快捷方式。目标真实可用才返回 true（路径均为展开后的完整路径）。</summary>
        public static bool TryResolve(string lnkPath, out string targetPath, out string iconLocation, out int iconIndex)
        {
            targetPath = string.Empty;
            iconLocation = string.Empty;
            iconIndex = 0;
            try
            {
                var link = (IShellLinkW)new ShellLink();
                try
                {
                    ((IPersistFile)link).Load(lnkPath, 0);
                    var sb = new StringBuilder(1024);
                    link.GetPath(sb, sb.Capacity, IntPtr.Zero, SLGP_UNCPRIORITY);
                    targetPath = sb.ToString();
                    var ib = new StringBuilder(1024);
                    link.GetIconLocation(ib, ib.Capacity, out iconIndex);
                    iconLocation = ib.ToString();
                    if (string.IsNullOrEmpty(targetPath)) return false;
                    // 目标必须真实可用，否则视为"暂时无图标"由调用方重试（见 IconHelper）
                    if (!System.IO.File.Exists(targetPath) && !System.IO.Directory.Exists(targetPath))
                        return false;
                    return true;
                }
                finally
                {
                    Marshal.ReleaseComObject(link);
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
