using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;

namespace SoobooFences.Helpers
{
    /// <summary>
    /// 通过 Shell IContextMenu 显示文件的原生右键菜单（与桌面经典菜单同源）。
    /// 必须在 UI 线程调用（TrackPopupMenuEx 内部有自己的消息循环）。
    ///
    /// 与桌面一致的要点：
    /// Query 用 Explorer 同款 flags（CMF_CANRENAME|CMF_ITEMMENU）；
    /// 原生"打开"保持第一、自定义"从选区移出"紧跟第二；
    /// 原生"重命名"删掉、用自有的顶回同一槽位（原生重命名要在 Explorer
    /// 视图里进编辑模式，无视图调不动；且自有 BeginRename 有后缀/扩展名/
    /// 同名三套逻辑，原生动词替代不了）；
    /// IContextMenu2/3 消息转发保证"打开方式"等 owner-draw 级联子菜单正常。
    /// </summary>
    public static class ShellContextMenu
    {
        public const uint IdRename = 0x7001;   // 自定义命令：重命名（原地编辑）
        public const uint IdMoveOut = 0x7002;  // 自定义命令：从选区移出

        private const uint IdCmdFirst = 1;
        private const uint IdCmdLast = 0x6FFF;
        private const uint TPM_RIGHTBUTTON = 0x0002;
        private const uint TPM_RETURNCMD = 0x0100;
        // Explorer 桌面文件语境的 Query flags：CANRENAME 让 rename 动词出现
        //（以便后删后插、自有逻辑顶上），ITEMMENU 补单文件 item 语境
        //（缺它部分扩展的"打开方式/共享"子项不出）。
        private const uint CMF_CANRENAME = 0x10;
        private const uint CMF_ITEMMENU = 0x80;
        private const uint GCS_VERBW = 4;
        private const uint CMIC_MASK_UNICODE = 0x4000;
        private const uint MF_BYPOSITION = 0x400;
        // IContextMenu2/3 转发用（子菜单绘制与键盘助记）
        private const int WM_INITMENUPOPUP = 0x0117;
        private const int WM_MENUSELECT = 0x011F;
        private const int WM_DRAWITEM = 0x002B;
        private const int WM_MEASUREITEM = 0x002C;
        private const int WM_MENUCHAR = 0x0120;
        private const uint MIIM_ID = 0x0002;
        private const uint MIIM_STRING = 0x0040;
        private const uint MIIM_FTYPE = 0x0100;
        private const uint MFT_SEPARATOR = 0x0800;

        /// <summary>
        /// 显示原生菜单并处理选择。返回所选命令 id：
        /// 0=取消；IdRename/IdMoveOut=自定义项（由调用方处理）；其余=Shell 命令（已在此代为执行）。
        /// </summary>
        public static uint Show(Window owner, string path)
        {
            var hwnd = new WindowInteropHelper(owner).Handle;
            IContextMenu2? cm2 = null;
            IContextMenu3? cm3 = null;
            HwndSource? source = null;
            HwndSourceHook? hook = null;
            try
            {
                SHParseDisplayName(path, IntPtr.Zero, out var pidlFull, 0, IntPtr.Zero);
                try
                {
                    var iidFolder = new Guid("000214E6-0000-0000-C000-000000000046");
                    SHBindToParent(pidlFull, ref iidFolder, out var folder, out var pidlLast);
                    try
                    {
                        var iidCm = new Guid("000214E4-0000-0000-C000-000000000046");
                        folder.GetUIObjectOf(hwnd, 1, new[] { pidlLast }, ref iidCm, IntPtr.Zero, out var cmObj);
                        var cm = (IContextMenu)cmObj;
                        try
                        {
                            var hMenu = CreatePopupMenu();
                            try
                            {
                                if (cm.QueryContextMenu(hMenu, 0, IdCmdFirst, IdCmdLast,
                                        CMF_CANRENAME | CMF_ITEMMENU) < 0)
                                    return 0;

                                // 终态顺序：打开(原生第一，不动) / 从选区移出 /
                                // …其余原生零位移… / 重命名(占回原生槽位) / …属性。
                                var (posOpen, posRename) = FindVerbPositions(cm, hMenu);
                                if (posRename >= 0)
                                {
                                    DeleteMenu(hMenu, (uint)posRename, MF_BYPOSITION);
                                    if (posOpen > posRename) posOpen--;
                                }
                                int moveOutAt = posOpen >= 0
                                    ? posOpen + 1
                                    : Math.Min(1, GetMenuItemCount(hMenu));
                                InsertString(hMenu, (uint)moveOutAt, IdMoveOut, "从选区移出（还原到桌面）");
                                int renameAt = posRename >= 0
                                    ? (posRename >= moveOutAt ? posRename + 1 : posRename)
                                    : FindPropertiesPosition(cm, hMenu);
                                if (renameAt < 0) renameAt = GetMenuItemCount(hMenu);
                                InsertString(hMenu, (uint)renameAt, IdRename, "重命名");

                                // 子菜单接口按需 QI，失败即降级为无转发行为
                                try { cm2 = cm as IContextMenu2; } catch { cm2 = null; }
                                try { cm3 = cm as IContextMenu3; } catch { cm3 = null; }
                                if (cm2 != null || cm3 != null)
                                {
                                    var c2 = cm2;
                                    var c3 = cm3;
                                    hook = (IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
                                    {
                                        IntPtr res;
                                        switch (msg)
                                        {
                                            case WM_INITMENUPOPUP:
                                            case WM_MENUSELECT:
                                            case WM_DRAWITEM:
                                            case WM_MEASUREITEM:
                                                if (c3 != null && c3.HandleMenuMsg2((uint)msg, w, l, out res) == 0)
                                                { handled = true; return res; }
                                                if (c2 != null && c2.HandleMenuMsg((uint)msg, w, l) == 0)
                                                    handled = true;
                                                break;
                                            case WM_MENUCHAR:
                                                if (c3 != null && c3.HandleMenuMsg2((uint)msg, w, l, out res) == 0)
                                                { handled = true; return res; }
                                                break;
                                        }
                                        return IntPtr.Zero;
                                    };
                                    source = HwndSource.FromHwnd(hwnd);
                                    source?.AddHook(hook);
                                }

                                Win32Api.ForceForeground(hwnd);
                                GetCursorPos(out var pt);
                                int cmd = TrackPopupMenuEx(hMenu, TPM_RETURNCMD | TPM_RIGHTBUTTON,
                                    pt.X, pt.Y, hwnd, IntPtr.Zero);

                                if (cmd <= 0)
                                    return 0;
                                uint id = (uint)cmd;
                                if (id == IdRename || id == IdMoveOut)
                                    return id;

                                InvokeShellCommand(cm, hwnd, path, id);
                                return id;
                            }
                            finally
                            {
                                if (hook != null && source != null)
                                { try { source.RemoveHook(hook); } catch { } }
                                DestroyMenu(hMenu);
                            }
                        }
                        finally
                        {
                            if (cm3 != null) { try { Marshal.ReleaseComObject(cm3); } catch { } }
                            if (cm2 != null) { try { Marshal.ReleaseComObject(cm2); } catch { } }
                            Marshal.ReleaseComObject(cm);
                        }
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(folder);
                    }
                }
                finally
                {
                    Marshal.FreeCoTaskMem(pidlFull);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"ShellContextMenu failed: {ex}");
                try { Trace.Dbg($"ShellContextMenu exception: {ex.GetType().Name}: {ex.Message}"); } catch { }
                return 0;
            }
        }

        /// <summary>
        /// 显示桌面空白处风格的系统菜单（文件夹背景菜单：查看/排序/刷新/粘贴/新建…），
        /// 支持在选区内新建文件夹/文件。新建与粘贴的落点均为用户桌面，
        /// 调用方需在返回后对账收养新增文件。
        /// 必须在 UI 线程调用。返回所选命令 id（0=取消/失败，命令已在此代为执行）。
        /// </summary>
        public static uint ShowDesktopBackground(Window owner)
        {
            var hwnd = new WindowInteropHelper(owner).Handle;
            IContextMenu? cm = null;
            IContextMenu2? cm2 = null;
            IContextMenu3? cm3 = null;
            HwndSource? source = null;
            HwndSourceHook? hook = null;
            IntPtr childPidl = IntPtr.Zero;
            object? rootObj = null;
            IShellFolder? root = null;
            IShellFolder? folder = null;
            IntPtr hMenu = IntPtr.Zero;
            try
            {
                // 拿文件夹对象只走 SHGetDesktopFolder → ParseDisplayName → BindToObject。
                // 禁区（本机独立探针实测）：① SHBindToObject 对任何 pidl（含 C:\Windows）
                // 都直接 AV，终结进程且不可捕获；② 虚拟桌面（"::{00021400-…}"）两种解析口径
                // 都返回 E_INVALIDARG。所以直接用用户桌面文件夹（新建/粘贴落点本就是它）。
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                if (string.IsNullOrEmpty(desktop)) return 0;
                SHGetDesktopFolder(out rootObj);
                root = (IShellFolder)rootObj;
                rootObj = null;

                var iidFolder = new Guid("000214E6-0000-0000-C000-000000000046");
                int phr = root.ParseDisplayName(hwnd, IntPtr.Zero, desktop, IntPtr.Zero, out childPidl, IntPtr.Zero);
                if (phr < 0 || childPidl == IntPtr.Zero) return 0;
                root.BindToObject(childPidl, IntPtr.Zero, ref iidFolder, out var folderObj);
                folder = (IShellFolder)folderObj;

                try
                {
                    var iidCm = new Guid("000214E4-0000-0000-C000-000000000046");
                    // 直接封送为 RCW（运行时接管返回的引用计数），不手动碰裸指针引用计数
                    folder.CreateViewObject(hwnd, ref iidCm, out var cmObj);
                    cm = (IContextMenu)cmObj;

                    hMenu = CreatePopupMenu();
                    if (hMenu == IntPtr.Zero) return 0;
                    // 背景菜单按 CMF_NORMAL（0）查询，与资源管理器桌面空白菜单同口径
                    if (cm.QueryContextMenu(hMenu, 0, IdCmdFirst, IdCmdLast, 0) < 0)
                        return 0;

                    // 子菜单接口按需 QI，失败即降级为无转发行为（与 Show 一致）
                    try { cm2 = cm as IContextMenu2; } catch { cm2 = null; }
                    try { cm3 = cm as IContextMenu3; } catch { cm3 = null; }

                    // 只留「新建」与「属性」：其余动词一律不需要单独处理，
                    // 用户直接去桌面空白处点。本菜单的核心诉求只是在选区内建文件/文件夹。
                    FilterBackgroundMenu(cm, cm2, hMenu);
                    if (cm2 != null || cm3 != null)
                    {
                        var c2 = cm2;
                        var c3 = cm3;
                        hook = (IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
                        {
                            IntPtr res;
                            switch (msg)
                            {
                                case WM_INITMENUPOPUP:
                                case WM_MENUSELECT:
                                case WM_DRAWITEM:
                                case WM_MEASUREITEM:
                                    if (c3 != null && c3.HandleMenuMsg2((uint)msg, w, l, out res) == 0)
                                    { handled = true; return res; }
                                    if (c2 != null && c2.HandleMenuMsg((uint)msg, w, l) == 0)
                                        handled = true;
                                    break;
                                case WM_MENUCHAR:
                                    if (c3 != null && c3.HandleMenuMsg2((uint)msg, w, l, out res) == 0)
                                    { handled = true; return res; }
                                    break;
                            }
                            return IntPtr.Zero;
                        };
                        source = HwndSource.FromHwnd(hwnd);
                        source?.AddHook(hook);
                    }

                    Win32Api.ForceForeground(hwnd);
                    GetCursorPos(out var pt);
                    int cmd = TrackPopupMenuEx(hMenu, TPM_RETURNCMD | TPM_RIGHTBUTTON,
                        pt.X, pt.Y, hwnd, IntPtr.Zero);

                    if (cmd <= 0)
                        return 0;
                    uint id = (uint)cmd;
                    InvokeBackgroundCommand(cm, hwnd, id);
                    return id;
                }
                finally
                {
                    if (folder != null) { try { Marshal.ReleaseComObject(folder); } catch { } }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"ShellContextMenu.ShowDesktopBackground failed: {ex}");
                try { Trace.Dbg($"ShowDesktopBackground exception: {ex.GetType().Name}: {ex.Message}"); } catch { }
                return 0;
            }
            finally
            {
                if (hook != null && source != null)
                { try { source.RemoveHook(hook); } catch { } }
                if (cm3 != null) { try { Marshal.ReleaseComObject(cm3); } catch { } }
                if (cm2 != null) { try { Marshal.ReleaseComObject(cm2); } catch { } }
                if (cm != null) { try { Marshal.ReleaseComObject(cm); } catch { } }
                if (hMenu != IntPtr.Zero) DestroyMenu(hMenu);
                if (root != null) { try { Marshal.ReleaseComObject(root); } catch { } }
                if (rootObj != null) { try { Marshal.ReleaseComObject(rootObj); } catch { } }
                if (childPidl != IntPtr.Zero) Marshal.FreeCoTaskMem(childPidl);
            }
        }

        /// <summary>
        /// 背景菜单过滤：只保留「新建」popup 与「属性」项，其余全部删掉。
        /// 新建识别（语言无关）：逐个顶层 popup 发 WM_INITMENUPOPUP 强制展开，
        /// 首个子项动词 == "NewFolder" 的即是（本机探针验证）；文本匹配（新建/New）仅作兜底。
        /// 属性按动词 "properties" 识别。新建找不到则不过滤（原样显示，绝不能把菜单搞丢）。
        /// </summary>
        private static void FilterBackgroundMenu(IContextMenu cm, IContextMenu2? cm2, IntPtr hMenu)
        {
            try
            {
                int count = GetMenuItemCount(hMenu);
                if (count <= 0) return;
                int newPos = -1, propPos = -1;

                for (int i = 0; i < count; i++)
                {
                    var sub = GetSubMenu(hMenu, i);
                    if (sub == IntPtr.Zero || newPos >= 0) continue;
                    bool isNew = false;
                    // 主判据：展开后首子项动词
                    if (cm2 != null)
                    {
                        try
                        {
                            if (cm2.HandleMenuMsg((uint)WM_INITMENUPOPUP, sub, new IntPtr(i)) == 0
                                && GetMenuItemCount(sub) > 0)
                            {
                                uint sid = GetMenuItemID(sub, 0);
                                if (sid >= IdCmdFirst && sid <= IdCmdLast
                                    && string.Equals(GetVerbW(cm, sid), "NewFolder", StringComparison.OrdinalIgnoreCase))
                                    isNew = true;
                            }
                        }
                        catch { }
                    }
                    if (!isNew)
                    {
                        // 兜底：文本前缀（中文/英文系统）
                        var sb = new StringBuilder(64);
                        GetMenuString(hMenu, (uint)i, sb, sb.Capacity, MF_BYPOSITION);
                        var t = sb.ToString();
                        if (t.StartsWith("新建", StringComparison.Ordinal)
                            || t.StartsWith("New", StringComparison.OrdinalIgnoreCase))
                            isNew = true;
                    }
                    if (isNew) newPos = i;
                }

                for (int i = 0; i < count; i++)
                {
                    uint mid = GetMenuItemID(hMenu, i);
                    if (mid < IdCmdFirst || mid > IdCmdLast) continue;
                    if (string.Equals(GetVerbW(cm, mid), "properties", StringComparison.OrdinalIgnoreCase))
                    { propPos = i; break; }
                }

                if (newPos < 0) return; // 新建找不到：不过滤，原样显示
                int first = newPos, second = propPos;
                if (second < 0) second = first; // 只有新建：单项菜单
                if (second < first) { var tmp = first; first = second; second = tmp; }
                // 分三段从后往前删，保留的两项最终相邻（位置 0 与 1）
                for (int i = count - 1; i > second; i--) DeleteMenu(hMenu, (uint)i, MF_BYPOSITION);
                for (int i = second - 1; i > first; i--) DeleteMenu(hMenu, (uint)i, MF_BYPOSITION);
                for (int i = first - 1; i >= 0; i--) DeleteMenu(hMenu, (uint)i, MF_BYPOSITION);
                if (second != first)
                    InsertSeparator(hMenu, 1); // 两项之间补分隔符，还原原生观感
            }
            catch
            {
                // 过滤失败则原样显示，绝不能把菜单搞丢
            }
        }

        /// <summary>执行文件夹背景菜单命令：先 offset 动词，失败则取字符串动词二次调用。
        /// 工作目录固定为用户桌面（新建/粘贴的落点），与调用方的收养扫描口径一致。</summary>
        private static void InvokeBackgroundCommand(IContextMenu cm, IntPtr hwnd, uint id)
        {
            string? dir = null;
            try { dir = Environment.GetFolderPath(Environment.SpecialFolder.Desktop); } catch { }
            IntPtr dirMem = IntPtr.Zero;
            try
            {
                if (!string.IsNullOrEmpty(dir))
                    dirMem = Marshal.StringToCoTaskMemUni(dir);
                var info = new CMINVOKECOMMANDINFOEX
                {
                    cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
                    fMask = CMIC_MASK_UNICODE,
                    hwnd = hwnd,
                    lpVerb = new IntPtr(id - IdCmdFirst),
                    lpDirectoryW = dirMem,
                    nShow = 1 // SW_SHOWNORMAL
                };
                if (cm.InvokeCommand(ref info) >= 0)
                    return;

                var verb = GetVerbW(cm, id);
                if (string.IsNullOrEmpty(verb))
                    return;
                var info2 = new CMINVOKECOMMANDINFOEX
                {
                    cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
                    fMask = CMIC_MASK_UNICODE,
                    hwnd = hwnd,
                    lpVerb = IntPtr.Zero,
                    lpVerbW = verb,
                    lpDirectoryW = dirMem,
                    nShow = 1
                };
                cm.InvokeCommand(ref info2);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"InvokeBackgroundCommand failed: {ex.Message}");
            }
            finally
            {
                if (dirMem != IntPtr.Zero) Marshal.FreeCoTaskMem(dirMem);
            }
        }

        /// <summary>执行 Shell 原生命令：先 offset 动词，失败则取字符串动词二次调用。
        /// 补工作目录与 Unicode 标记；最终失败不抛，由调用方对账（行为与之前一致）。</summary>
        private static void InvokeShellCommand(IContextMenu cm, IntPtr hwnd, string path, uint id)
        {
            string? dir = null;
            try { dir = System.IO.Path.GetDirectoryName(path); } catch { }
            IntPtr dirMem = IntPtr.Zero;
            try
            {
                if (!string.IsNullOrEmpty(dir))
                    dirMem = Marshal.StringToCoTaskMemUni(dir);
                var info = new CMINVOKECOMMANDINFOEX
                {
                    cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
                    fMask = CMIC_MASK_UNICODE,
                    hwnd = hwnd,
                    lpVerb = new IntPtr(id - IdCmdFirst),
                    lpDirectoryW = dirMem,
                    nShow = 1 // SW_SHOWNORMAL
                };
                if (cm.InvokeCommand(ref info) >= 0)
                    return;

                var verb = GetVerbW(cm, id);
                if (string.IsNullOrEmpty(verb))
                    return;
                var info2 = new CMINVOKECOMMANDINFOEX
                {
                    cbSize = Marshal.SizeOf<CMINVOKECOMMANDINFOEX>(),
                    fMask = CMIC_MASK_UNICODE,
                    hwnd = hwnd,
                    lpVerb = IntPtr.Zero,
                    lpVerbW = verb,
                    lpDirectoryW = dirMem,
                    nShow = 1
                };
                cm.InvokeCommand(ref info2);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"InvokeShellCommand failed: {ex.Message}");
            }
            finally
            {
                if (dirMem != IntPtr.Zero) Marshal.FreeCoTaskMem(dirMem);
            }
        }

        /// <summary>取指定命令 id 的 Unicode 动词（GCS_VERBW），失败返回 null。</summary>
        private static string? GetVerbW(IContextMenu cm, uint id)
        {
            if (id < IdCmdFirst || id > IdCmdLast) return null;
            IntPtr buf = Marshal.AllocCoTaskMem(512);
            try
            {
                if (cm.GetCommandString(new IntPtr(id - IdCmdFirst), GCS_VERBW, IntPtr.Zero, buf, 256) == 0)
                    return Marshal.PtrToStringUni(buf);
                return null;
            }
            catch { return null; }
            finally { Marshal.FreeCoTaskMem(buf); }
        }

        /// <summary>扫描菜单定位原生 open/rename 的位置（找不到返回 -1）。
        /// 扫描段内部消化异常：定位失败只影响自定义项落点，绝不能把菜单搞丢。</summary>
        private static (int posOpen, int posRename) FindVerbPositions(IContextMenu cm, IntPtr hMenu)
        {
            int posOpen = -1, posRename = -1;
            try
            {
                int count = GetMenuItemCount(hMenu);
                for (int i = 0; i < count; i++)
                {
                    uint mid = GetMenuItemID(hMenu, i);
                    if (mid < IdCmdFirst || mid > IdCmdLast) continue; // 分隔符/子菜单跳过
                    var verb = GetVerbW(cm, mid);
                    if (string.Equals(verb, "open", StringComparison.OrdinalIgnoreCase))
                    { if (posOpen < 0) posOpen = i; }
                    else if (string.Equals(verb, "rename", StringComparison.OrdinalIgnoreCase))
                    { if (posRename < 0) posRename = i; }
                    if (posOpen >= 0 && posRename >= 0) break;
                }
            }
            catch { }
            return (posOpen, posRename);
        }

        /// <summary>定位原生 properties 的位置（重命名缺席时的降级落点），找不到返回 -1。</summary>
        private static int FindPropertiesPosition(IContextMenu cm, IntPtr hMenu)
        {
            try
            {
                int count = GetMenuItemCount(hMenu);
                for (int i = 0; i < count; i++)
                {
                    uint mid = GetMenuItemID(hMenu, i);
                    if (mid < IdCmdFirst || mid > IdCmdLast) continue;
                    if (string.Equals(GetVerbW(cm, mid), "properties", StringComparison.OrdinalIgnoreCase))
                        return i;
                }
            }
            catch { }
            return -1;
        }

        private static void InsertSeparator(IntPtr hMenu, uint index)
        {
            var mii = new MENUITEMINFO
            {
                cbSize = Marshal.SizeOf<MENUITEMINFO>(),
                fMask = MIIM_FTYPE,
                fType = MFT_SEPARATOR
            };
            InsertMenuItem(hMenu, index, true, ref mii);
        }

        private static void InsertString(IntPtr hMenu, uint index, uint id, string text)
        {
            var mii = new MENUITEMINFO
            {
                cbSize = Marshal.SizeOf<MENUITEMINFO>(),
                fMask = MIIM_ID | MIIM_STRING,
                wID = id,
                dwTypeData = text,
                cch = (uint)text.Length
            };
            InsertMenuItem(hMenu, index, true, ref mii);
        }

        // ---- Win32 ----

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll")]
        private static extern bool DestroyMenu(IntPtr hMenu);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool InsertMenuItem(IntPtr hMenu, uint uItem, bool fByPosition, ref MENUITEMINFO lpmii);

        [DllImport("user32.dll")]
        private static extern int TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

        [DllImport("user32.dll")]
        private static extern int GetMenuItemCount(IntPtr hMenu);

        [DllImport("user32.dll")]
        private static extern uint GetMenuItemID(IntPtr hMenu, int nPos);

        [DllImport("user32.dll")]
        private static extern IntPtr GetSubMenu(IntPtr hMenu, int nPos);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetMenuString(IntPtr hMenu, uint uIDItem, StringBuilder lpString, int cchMax, uint flags);

        [DllImport("user32.dll")]
        private static extern bool DeleteMenu(IntPtr hMenu, uint uPosition, uint uFlags);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MENUITEMINFO
        {
            public int cbSize;
            public uint fMask;
            public uint fType;
            public uint fState;
            public uint wID;
            public IntPtr hSubMenu;
            public IntPtr hbmpChecked;
            public IntPtr hbmpUnchecked;
            public IntPtr dwItemData;
            public string dwTypeData;
            public uint cch;
            public IntPtr hbmpItem;
        }

        // ---- Shell COM ----

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct CMINVOKECOMMANDINFOEX
        {
            public int cbSize;
            public uint fMask;
            public IntPtr hwnd;
            public IntPtr lpVerb;
            public IntPtr lpParameters;
            public IntPtr lpDirectory;
            public int nShow;
            public uint dwHotKey;
            public IntPtr hIcon;
            // 注意：SDK 顺序此处是 lpTitle（ANSI，不用，置 NULL），缺了它后面
            // 三个 W 指针全错位一位——lpDirectoryW 会读到栈上越界垃圾，ShellExecute
            // 拿垃圾当工作目录失败（如 Git Bash Here 点了没反应/行为异常），且
            // cbSize=80 对不上原生 96。曾因此出现"点了 Git Bash Here 却弹属性"。
            public IntPtr lpTitle;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpVerbW;
            public IntPtr lpParametersW;
            public IntPtr lpDirectoryW;
            public POINT ptInvoke;
        }

        [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IContextMenu
        {
            [PreserveSig] int QueryContextMenu(IntPtr hMenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
            [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
            [PreserveSig] int GetCommandString(IntPtr idCmd, uint uType, IntPtr pwReserved, IntPtr pszName, uint cchMax);
        }

        // vtable 必须按 SDK 顺序完整展开（基类方法在前），否则 QI 成功但调用错位崩溃
        [ComImport, Guid("000214F4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IContextMenu2
        {
            [PreserveSig] int QueryContextMenu(IntPtr hMenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
            [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
            [PreserveSig] int GetCommandString(IntPtr idCmd, uint uType, IntPtr pwReserved, IntPtr pszName, uint cchMax);
            [PreserveSig] int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);
        }

        [ComImport, Guid("00021465-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IContextMenu3
        {
            [PreserveSig] int QueryContextMenu(IntPtr hMenu, uint indexMenu, uint idCmdFirst, uint idCmdLast, uint uFlags);
            [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFOEX pici);
            [PreserveSig] int GetCommandString(IntPtr idCmd, uint uType, IntPtr pwReserved, IntPtr pszName, uint cchMax);
            [PreserveSig] int HandleMenuMsg(uint uMsg, IntPtr wParam, IntPtr lParam);
            [PreserveSig] int HandleMenuMsg2(uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr plResult);
        }

        [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellFolder
        {
            [PreserveSig] int ParseDisplayName(IntPtr hwnd, IntPtr pbc, [MarshalAs(UnmanagedType.LPWStr)] string pszDisplayName, IntPtr pchEaten, out IntPtr ppidl, IntPtr pdwAttributes);
            [PreserveSig] int EnumObjects(IntPtr hwnd, int grfFlags, out IntPtr ppenumIDList);
            void BindToObject(IntPtr pidl, IntPtr pbc, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
            void BindToStorage(IntPtr pidl, IntPtr pbc, ref Guid riid, out IntPtr ppv);
            [PreserveSig] int CompareIDs(IntPtr lparam, IntPtr pidl1, IntPtr pidl2);
            void CreateViewObject(IntPtr hwndOwner, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
            void GetAttributesOf(uint cidl, IntPtr[] apidl, ref uint rgfInOut);
            void GetUIObjectOf(IntPtr hwndOwner, uint cidl, [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl, ref Guid riid, IntPtr reserved, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
            void GetDisplayNameOf(IntPtr pidl, uint uFlags, IntPtr pName);
            void SetNameOf(IntPtr hwnd, IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string pszName, uint uFlags, out IntPtr ppidlOut);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern void SHParseDisplayName(string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, IntPtr psfgaoOut);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        private static extern void SHBindToParent(IntPtr pidl, ref Guid riid, out IShellFolder ppv, out IntPtr ppidlLast);

        [DllImport("shell32.dll", PreserveSig = false)]
        private static extern void SHGetDesktopFolder([MarshalAs(UnmanagedType.IUnknown)] out object ppshf);
    }
}
