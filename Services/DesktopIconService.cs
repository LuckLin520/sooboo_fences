using System;
using System.IO;
using System.Runtime.InteropServices;

namespace SoobooFences.Services
{
    /// <summary>
    /// 桌面路径与文件名服务。文件不再被移动（开发目录安全）；
    /// 隐藏桌面图标由 <see cref="DesktopIconPark"/> 完成。
    /// </summary>
    public static class DesktopIconService
    {
        public static string DesktopPath => Environment.GetFolderPath(Environment.SpecialFolder.Desktop);

        /// <summary>公共桌面（C:\Users\Public\Desktop）："为所有用户安装"的软件快捷方式所在。
        /// 桌面视图 = 用户桌面 + 公共桌面合并显示。</summary>
        public static string CommonDesktopPath => Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);

        /// <summary>路径是否位于桌面命名空间（用户桌面或公共桌面）。</summary>
        public static bool IsOnDesktop(string path)
            => IsUnder(path, DesktopPath) || IsUnder(path, CommonDesktopPath);

        /// <summary>路径是否位于公共桌面。</summary>
        public static bool IsUnderCommonDesktop(string path) => IsUnder(path, CommonDesktopPath);

        /// <summary>
        /// 路径所在卷是否可达（外接盘插着/网络盘连着）。看门狗/启动同步/对账删除条目
        /// 前必须先过这道闸：卷没在时"文件不存在"不代表删了，不断言删除，等盘回来。
        /// </summary>
        public static bool IsVolumeAvailable(string path)
        {
            try
            {
                var root = Path.GetPathRoot(path);
                if (string.IsNullOrEmpty(root)) return false;
                if (root.StartsWith(@"\\", StringComparison.Ordinal))
                    return Directory.Exists(root); // UNC：根可达即算可达
                return new DriveInfo(root).IsReady;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>用结尾分隔符比较的前缀判定，避免 "C:\...\DesktopNotes" 这类前缀误判。</summary>
        public static bool IsUnder(string path, string dir)
        {
            if (string.IsNullOrEmpty(dir)) return false;
            return path.StartsWith(dir + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, dir, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Shell 显示名（桌面上看到的名字）：
        /// .lnk 永远隐藏后缀（NeverShowExt），其余按系统"隐藏已知扩展名"设置。
        /// 条目展示用它，物理文件操作仍用完整路径。
        /// </summary>
        public static string GetShellDisplayName(string path)
        {
            try
            {
                // 虚拟条目（"::{GUID}"）：SHGetFileInfo 不保证支持解析名，走 IShellItem
                if (Helpers.ShellVirtualItem.IsParseName(path))
                {
                    var virtualName = Helpers.ShellVirtualItem.GetDisplayName(path);
                    return string.IsNullOrEmpty(virtualName) ? path : virtualName;
                }

                var info = new Helpers.Win32Api.SHFILEINFO();
                Helpers.Win32Api.SHGetFileInfo(path, 0, ref info,
                    (uint)Marshal.SizeOf(info), Helpers.Win32Api.SHGFI_DISPLAYNAME);
                var name = info.szDisplayName;
                return string.IsNullOrEmpty(name) ? Path.GetFileName(path) : name;
            }
            catch
            {
                return Path.GetFileName(path);
            }
        }
    }
}
