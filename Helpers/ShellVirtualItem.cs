using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace SoobooFences.Helpers
{
    /// <summary>
    /// 桌面虚拟 Shell 条目（此电脑/回收站/网络/控制面板/OneDrive）辅助。
    ///
    /// 拖入数据：虚拟项拖拽不提供 CF_HDROP（文件路径），而是 CFSTR_SHELLIDLIST
    /// （"Shell IDList Array"，CIDA 结构）。这里解析出子项 PIDL 的解析名并提取 GUID，
    /// 仅放行"桌面系统图标"白名单——HideDesktopIcons 注册表机制只对这些图标生效，
    /// 放行任意命名空间项会产生无法隐藏的孤儿条目。
    ///
    /// Path 约定：存解析名 "::{GUID}"（explorer.exe 可直接按此打开，
    /// 去掉前两个字符即注册表值名）。
    /// </summary>
    internal static class ShellVirtualItem
    {
        public const string ShellIdListFormat = "Shell IDList Array";

        /// <summary>桌面系统图标白名单（GUID 均带花括号，与注册表值名一致）</summary>
        public static readonly string[] KnownGuids =
        {
            "{20D04FE0-3AEA-1069-A2D8-08002B30309D}", // 此电脑
            "{645FF040-5081-101B-9F08-00AA002F954E}", // 回收站
            "{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}", // 网络
            "{5399E694-6CE5-4D6C-8FCE-1D8870FDCBA0}", // 控制面板
            "{018D5C66-4533-4307-9B53-224DE2ED1FE6}", // OneDrive
        };

        private static readonly Regex GuidRegex = new(
            @"\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}",
            RegexOptions.Compiled);

        /// <summary>拖入条目：虚拟项（IsVirtual=true，Value 为带花括号 GUID）或文件（Value 为完整路径）。
        /// 列表顺序 = ShellIdList 子项顺序（与桌面选中顺序一致），供选区按拖拽顺序落位。</summary>
        public readonly record struct DropItem(bool IsVirtual, string Value);

        /// <summary>从拖拽数据解析白名单内的虚拟条目 GUID；非虚拟项/不在白名单返回 null。</summary>
        public static string? TryGetKnownGuid(System.Windows.IDataObject data, bool trace = false)
        {
            return TryGetKnownGuids(data, trace).FirstOrDefault();
        }

        /// <summary>从拖拽数据解析全部白名单内的虚拟条目 GUID（批量拖拽可能含多个）。</summary>
        public static List<string> TryGetKnownGuids(System.Windows.IDataObject data, bool trace = false)
        {
            return TryParseDropItems(data, trace).Where(i => i.IsVirtual).Select(i => i.Value).ToList();
        }

        /// <summary>从拖拽数据按 ShellIdList 顺序解析全部可入选项：白名单虚拟条目 + 真实文件路径。
        /// 关键：批量中含虚拟项时，Explorer 不提供 CF_HDROP（文件通道为空），
        /// 被拖拽的全部条目（文件 + 虚拟项）只存在于 ShellIdList 中，
        /// 文件路径必须从子项解析名提取，否则混合批量会丢掉所有文件。</summary>
        public static List<DropItem> TryParseDropItems(
            System.Windows.IDataObject data, bool trace = false)
        {
            try
            {
                if (!data.GetDataPresent(ShellIdListFormat)) return new();
                if (data.GetData(ShellIdListFormat) is not System.IO.MemoryStream ms) return new();
                return ParseCidaItems(ms.ToArray(), trace);
            }
            catch
            {
                return new();
            }
        }

        /// <summary>解析 CIDA 字节，取子项解析名中的 GUID 并校验白名单。
        /// trace 仅用于 Drop 时诊断（DragOver 每 ~60ms 调一次，常规日志需降噪）。</summary>
        public static string? TryGetKnownGuid(byte[] cida, bool trace = false)
        {
            return ParseCidaItems(cida, trace).Where(i => i.IsVirtual).Select(i => i.Value).FirstOrDefault();
        }

        /// <summary>解析 CIDA 全部子项，按原始顺序返回白名单虚拟条目 GUID。
        /// 每个子项都要解析——只看首个子项会漏掉其余条目（或误判整批为纯文件）。</summary>
        public static List<string> TryGetKnownGuids(byte[] cida, bool trace = false)
        {
            return ParseCidaItems(cida, trace).Where(i => i.IsVirtual).Select(i => i.Value).ToList();
        }

        /// <summary>解析 CIDA 全部子项，按 ShellIdList 原始顺序返回：
        /// 虚拟子项为 "::{GUID}"（白名单校验后保留，非白名单丢弃），
        /// 文件子项为真实路径。顺序即拖拽时的选中顺序，调用方须按序落位。</summary>
        private static List<DropItem> ParseCidaItems(byte[] cida, bool trace)
        {
            var items = new List<DropItem>();
            try
            {
                // CIDA: UINT cidl; UINT aoffset[cidl+1]; 之后是共享内存里的 PIDL 数据
                if (cida.Length < 8)
                {
                    if (trace) Helpers.Trace.Dbg($"ShellIdList parse: too short, len={cida.Length}");
                    return items;
                }
                int cidl = BitConverter.ToInt32(cida, 0);
                if (cidl < 1 || 4 + 4 * (cidl + 1) > cida.Length) return items;

                int parentOff = BitConverter.ToInt32(cida, 4);          // aoffset[0] 父文件夹绝对 PIDL
                var parent = ReadPidl(cida, parentOff, cida.Length);
                if (parent == IntPtr.Zero) return items;

                try
                {
                    for (int c = 1; c <= cidl; c++)
                    {
                        int childOff = BitConverter.ToInt32(cida, 4 + 4 * c);   // aoffset[c] 子项（相对父）
                        if (childOff <= 0 || childOff >= cida.Length) continue;

                        var child = ReadPidl(cida, childOff, cida.Length);
                        if (child == IntPtr.Zero) continue;

                        string? parseName = null;
                        IntPtr absolute = IntPtr.Zero;
                        try
                        {
                            absolute = NativeMethods.ILCombine(parent, child);
                            if (absolute != IntPtr.Zero)
                            {
                                parseName = NativeMethods.GetNameFromIDList(absolute);
                            }
                            if (string.IsNullOrEmpty(parseName))
                            {
                                // 父为桌面根时子项相对 PIDL 等价于绝对 PIDL（桌面拖入的常规路径）
                                parseName = NativeMethods.GetNameFromIDList(child);
                            }
                        }
                        finally
                        {
                            if (absolute != IntPtr.Zero) Marshal.FreeCoTaskMem(absolute);
                            Marshal.FreeCoTaskMem(child);
                        }

                        if (trace) Helpers.Trace.Dbg($"ShellIdList parse[{c}/{cidl}]: parseName='{parseName}'");
                        if (string.IsNullOrEmpty(parseName)) continue;

                        var m = GuidRegex.Match(parseName);
                        if (!m.Success)
                        {
                            // 真实路径子项：混合批量时 CF_HDROP 缺席，路径从这里提取
                            if (parseName.IndexOf('\\') >= 0 || parseName.IndexOf(':') >= 0)
                                items.Add(new DropItem(false, parseName));
                            continue;
                        }

                        var guid = m.Value.ToUpperInvariant();
                        foreach (var g in KnownGuids)
                            if (string.Equals(g, guid, StringComparison.OrdinalIgnoreCase))
                            {
                                items.Add(new DropItem(true, guid));
                                break;
                            }
                    }
                }
                finally
                {
                    Marshal.FreeCoTaskMem(parent);
                }
                return items;
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"ShellIdList parse EXCEPTION: {ex.Message}");
                return items;
            }
        }

        /// <summary>把共享内存里连续的 PIDL（到双 0 结尾）拷到 CoTaskMem 缓冲。</summary>
        private static IntPtr ReadPidl(byte[] data, int offset, int limit)
        {
            try
            {
                // PIDL = USHORT cb; BYTE abID[cb]; 以 cb==0（占 2 字节）结尾
                int len = 2;
                while (offset + len + 1 < limit)
                {
                    ushort cb = BitConverter.ToUInt16(data, offset + len - 2);
                    if (cb == 0) break;
                    len += cb;
                }
                // len==2（仅终结符）的空 PIDL 是合法的（桌面根），不能按无效返回 Zero
                var pidl = Marshal.AllocCoTaskMem(len);
                Marshal.Copy(data, offset, pidl, len);
                return pidl;
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        /// <summary>由 "::{GUID}" 解析名取 Shell 显示名（随系统语言），失败返回 null。</summary>
        public static string? GetDisplayName(string parseName)
        {
            return NativeMethods.GetDisplayNameViaItem(parseName);
        }

        /// <summary>解析名是否为虚拟条目形式（"::{…}"）。</summary>
        public static bool IsParseName(string path)
            => path != null && path.StartsWith("::", StringComparison.Ordinal);

        private static class NativeMethods
        {
            [DllImport("shell32.dll")]
            public static extern IntPtr ILCombine(IntPtr pidl1, IntPtr pidl2);

            private const uint SIGDN_DESKTOPABSOLUTEEDITING = 0x80028000;

            [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
            private static extern int SHGetNameFromIDList(IntPtr pidl, uint sigdnName, out IntPtr ppszName);

            /// <summary>PIDL → 解析名字符串（内部 CoTaskMemFree）</summary>
            public static string? GetNameFromIDList(IntPtr pidl)
            {
                try
                {
                    if (SHGetNameFromIDList(pidl, SIGDN_DESKTOPABSOLUTEEDITING, out var psz) != 0 || psz == IntPtr.Zero)
                        return null;
                    try { return Marshal.PtrToStringUni(psz); }
                    finally { Marshal.FreeCoTaskMem(psz); }
                }
                catch
                {
                    return null;
                }
            }

            [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
            private static extern int SHCreateItemFromParsingName(
                [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
                IntPtr pbc,
                [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
                [MarshalAs(UnmanagedType.Interface, IidParameterIndex = 2)] out object ppv);

            private static readonly Guid IID_IShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
            private const uint SIGDN_NORMALDISPLAY = 0;

            public static string? GetDisplayNameViaItem(string parseName)
            {
                try
                {
                    if (SHCreateItemFromParsingName(parseName, IntPtr.Zero, IID_IShellItem, out var obj) != 0
                        || obj == null)
                        return null;
                    var item = (IShellItemDisplay)obj;
                    try
                    {
                        if (item.GetDisplayName(SIGDN_NORMALDISPLAY, out var psz) != 0 || psz == IntPtr.Zero)
                            return null;
                        try { return Marshal.PtrToStringUni(psz); }
                        finally { Marshal.FreeCoTaskMem(psz); }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(obj);
                    }
                }
                catch
                {
                    return null;
                }
            }

            /// <summary>IShellItem vtable：前两个方法占位后才是 GetDisplayName</summary>
            [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"),
             InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IShellItemDisplay
            {
                void BindToHandler(IntPtr pbc, IntPtr bhid, IntPtr riid, out IntPtr ppv); // 占位
                void GetParent(out IntPtr ppsi);                                          // 占位
                [PreserveSig]
                int GetDisplayName(uint sigdnName, out IntPtr ppszName);
            }
        }
    }
}
