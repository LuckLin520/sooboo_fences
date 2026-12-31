using System;
using System.IO;
using System.Runtime.InteropServices;
using SoobooFences.Helpers;

namespace SoobooFences.Services
{
    /// <summary>
    /// 桌面图标"停泊"：隐藏移入选区的文件在桌面上的原图标，文件本体不动。
    ///
    /// 实现方式（2026-08 在本机经独立探针验证）：
    /// 给文件加 Hidden|System 属性（"受保护的操作系统文件"类），
    /// 再向 Shell 发三连变更通知，桌面会立即重新过滤并隐藏该图标。
    /// 移出选区/退出程序时还原原属性，图标自动回到桌面原位置。
    ///
    /// 为什么不用其它方案：
    ///  - 屏幕外坐标：IFolderView::SelectAndPositionItems 会把越界坐标钳回
    ///    屏幕内（实测 20000 → 钳到 2488），图标移不出屏幕；
    ///  - 仅 Hidden 属性：本机开了"显示隐藏的文件"（Advanced\Hidden=1），
    ///    单 Hidden 挡不住；System+Hidden 走"受保护的操作系统文件"过滤，
    ///    只要 ShowSuperHidden=0（默认）即可隐藏；
    ///  - LVM 消息：桌面列表是 owner-data 虚拟列表，会崩 Explorer（历史教训）。
    ///
    /// 能力检查：若用户开启"显示受保护的操作系统文件"（ShowSuperHidden!=0），
    /// 停泊自动失效（仅记录日志），图标保持可见，其余功能不受影响。
    /// </summary>
    public static class DesktopIconPark
    {
        private const string AdvancedKey =
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";

        /// <summary>会话级缓存：本机设置是否支持本方案（惰性读取）。</summary>
        private static bool? _capable;

        public static bool Enabled => Capable;

        private static bool Capable
        {
            get
            {
                if (_capable.HasValue) return _capable.Value;
                try
                {
                    using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(AdvancedKey);
                    var v = key?.GetValue("ShowSuperHidden");
                    _capable = v is int i && i == 0;
                }
                catch
                {
                    _capable = false;
                }
                if (_capable == false)
                    Trace.Dbg("DesktopIconPark disabled: ShowSuperHidden!=0 (受保护系统文件被设为可见)");
                return _capable.Value;
            }
        }

        private const int SHCNE_ATTRIBUTES = 0x00000800;
        private const int SHCNE_UPDATEDIR = 0x00001000;
        private const int SHCNE_UPDATEITEM = 0x00002000;
        private const uint SHCNF_PATHW = 0x0005;

        [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern void SHChangeNotify(int wEventId, uint uFlags, string dwItem1, string dwItem2);

        private static void NotifyDesktop(string path)
        {
            SHChangeNotify(SHCNE_ATTRIBUTES, SHCNF_PATHW, path, null);
            SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW, path, null);
            // 关键一步：让整个桌面目录重新枚举，隐藏过滤才会生效
            SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW, Path.GetDirectoryName(path), null);
        }

        // ---- 批量模式：启动停泊/退出还原等连续多文件操作时，
        // 把 N 次全目录刷新合并为退出批量后的一次，消除桌面闪烁 ----
        private static int _batchDepth;

        /// <summary>开始批量操作（成对调用）：期间挂起目录级刷新通知。</summary>
        public static void BeginBatch() => _batchDepth++;

        /// <summary>结束批量操作：补发一次全目录刷新。</summary>
        public static void EndBatch()
        {
            if (_batchDepth == 0) return;
            _batchDepth--;
            if (_batchDepth == 0)
            {
                var desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW, desktop, null);
            }
        }

        private static void NotifyDesktopBatched(string path)
        {
            if (_batchDepth > 0)
            {
                // 批量中：只发条目级通知，目录刷新统一延迟到 EndBatch
                SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW, path, null);
                return;
            }
            NotifyDesktop(path);
        }

        /// <summary>当前文件是否处于停泊（隐藏）状态。</summary>
        public static bool IsParked(string fullPath)
        {
            try
            {
                var a = File.GetAttributes(fullPath);
                return a.HasFlag(FileAttributes.Hidden) && a.HasFlag(FileAttributes.System);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>停泊：加 Hidden|System 并通知桌面。
        /// 返回 true 时 attrs 为停泊前的原属性（用于精确还原）；
        /// 文件本就处于停泊态且无记录可考时 attrs=-1（还原时仅剥掉 H|S，
        /// 绝不能把 H|S 当成"原属性"记录，否则移出后图标永远隐藏）。</summary>
        public static bool Park(string fullPath, out int attrs)
        {
            attrs = -1;
            if (!Enabled) return false;
            try
            {
                var a = File.GetAttributes(fullPath);
                if (a.HasFlag(FileAttributes.Hidden) && a.HasFlag(FileAttributes.System))
                    return true; // 已停泊，无需改动，原属性交由调用方已有记录

                attrs = (int)a;
                File.SetAttributes(fullPath, a | FileAttributes.Hidden | FileAttributes.System);
                NotifyDesktopBatched(fullPath);
                return true;
            }
            catch (Exception ex)
            {
                Trace.Dbg($"DesktopIconPark Park failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>取消停泊：还原为停泊前的属性并通知桌面，图标回到原位。
        /// origAttrs&lt;0（旧数据未记录）时仅清除 Hidden|System，保留其余属性。</summary>
        public static void Unpark(string fullPath, int origAttrs)
        {
            if (!Enabled) return;
            try
            {
                var a = File.GetAttributes(fullPath);
                var target = origAttrs >= 0 ? (FileAttributes)origAttrs : a & ~(FileAttributes.Hidden | FileAttributes.System);
                if (a != target)
                {
                    File.SetAttributes(fullPath, target);
                    NotifyDesktopBatched(fullPath);
                }
            }
            catch (Exception ex)
            {
                Trace.Dbg($"DesktopIconPark Unpark failed: {ex.Message}");
            }
        }

        /// <summary>看门狗：属性被外部还原（用户手动改属性等）则重新停泊。</summary>
        public static bool EnsureParked(string fullPath)
        {
            if (!Enabled) return false;
            if (IsParked(fullPath)) return true;
            return Park(fullPath, out _);
        }

        /// <summary>当前进程是否可修改该文件的属性（同值回写探测，无副作用）。
        /// 文件不存在/无权限返回 false。</summary>
        public static bool CanModify(string fullPath)
        {
            try
            {
                var a = File.GetAttributes(fullPath);
                File.SetAttributes(fullPath, a);
                return true;
            }
            catch { return false; }
        }

        /// <summary>直接把文件属性设为指定值并通知桌面。供提权辅助进程
        /// （--set-attrs，管理员权限）停泊/还原公共桌面文件使用，
        /// 不做 Enabled 检查与原属性记录——决策由主程序完成。</summary>
        public static bool ForceSetAttributes(string fullPath, FileAttributes target)
        {
            try
            {
                File.SetAttributes(fullPath, target);
                NotifyDesktop(fullPath);
                return true;
            }
            catch (Exception ex)
            {
                Trace.Dbg($"ForceSetAttributes failed: {fullPath} - {ex.Message}");
                return false;
            }
        }

        /// <summary>授予用户对公共桌面目录的"写入属性"权限（目录 + 现有全部子项 +
        /// 未来新建文件的继承）。由提权辅助进程（--grant-public-desktop，管理员权限）调用。
        /// 成功后主程序普通权限即可直接停泊/还原公共桌面文件，永久免提权提示。
        /// sid 为空时用当前进程用户。</summary>
        public static bool GrantWriteAttributes(string dir, string? sid)
        {
            try
            {
                sid ??= System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
                if (string.IsNullOrEmpty(sid) || string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                    return false;
                // 注意 icacls 的"特定权限"必须各自带括号：裸写 WA 会以"参数无效"(exit 87)
                // 直接失败——曾因此一次性 ACL 授权从未成功过（每次都静默落回按次提权弹 UAC）
                // 目录本身 + 继承规则（覆盖未来新建的子项）
                if (!RunIcacls($"\"{dir}\" /grant \"*{sid}:(OI)(CI)(WA)\"")) return false;
                // 现有全部子项（/T 子树传播）
                if (!RunIcacls($"\"{dir}\" /grant \"*{sid}:(WA)\" /T")) return false;
                Trace.Dbg($"GrantWriteAttributes ok: '{dir}' -> *{sid}:(OI)(CI)(WA) + /T");
                return true;
            }
            catch (Exception ex)
            {
                Trace.Dbg($"GrantWriteAttributes failed: {ex.Message}");
                return false;
            }
        }

        private static bool RunIcacls(string arguments)
        {
            var psi = new System.Diagnostics.ProcessStartInfo("icacls.exe", arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p == null) return false;
            p.WaitForExit(30000);
            if (p.ExitCode != 0)
                Trace.Dbg($"icacls failed ({p.ExitCode}): {arguments}");
            return p.ExitCode == 0;
        }

        // ---------- 虚拟 Shell 条目（此电脑/回收站等）的注册表停泊 ----------
        // 虚拟项没有文件属性可改，桌面图标可见性由 HideDesktopIcons 键控制
        // （值名 = 带花括号的 GUID，1=隐藏）。生效通知经探针验证（2026-09 Win11）：
        // 仅 SHCNE_ASSOCCHANGED 能立即生效，UPDATEDIR / WM_SETTINGCHANGE 均无效。
        private const string HideIconsKey =
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel";
        private const int SHCNE_ASSOCCHANGED = 0x08000000;
        private const uint SHCNF_FLUSHNOWAIT = 0x3000; // SHCNF_IDLIST(0) | FLUSHNOWAIT

        /// <summary>虚拟条目是否可停泊（键可写即可；不做会话缓存，注册表读取代价极低）。</summary>
        public static bool CanParkVirtual()
        {
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(HideIconsKey, true);
                return k != null || Microsoft.Win32.Registry.CurrentUser.CreateSubKey(HideIconsKey) != null;
            }
            catch
            {
                return false;
            }
        }

        private static void NotifyAssocChanged()
        {
            SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_FLUSHNOWAIT, null, null);
        }

        /// <summary>当前虚拟条目是否处于停泊（隐藏）状态。guid 为带花括号的 GUID。</summary>
        public static bool IsParkedVirtual(string guid)
        {
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(HideIconsKey);
                return k?.GetValue(guid) is int i && i == 1;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>停泊虚拟条目：写 HideDesktopIcons=1 并发 ASSOCCHANGED 刷新桌面。
        /// 返回 true 时 orig 为停泊前的注册表状态：-2=值不存在，-1=本就为 1（无记录），&gt;=0=原 DWORD 值。</summary>
        public static bool ParkVirtual(string guid, out int orig)
        {
            orig = -1;
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(HideIconsKey);
                var cur = k.GetValue(guid);
                if (cur is int i && i == 1)
                    return true; // 已停泊
                orig = cur is int j ? j : -2;
                k.SetValue(guid, 1, Microsoft.Win32.RegistryValueKind.DWord);
                NotifyAssocChanged();
                return true;
            }
            catch (Exception ex)
            {
                Trace.Dbg($"DesktopIconPark ParkVirtual failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>取消停泊：还原停泊前的注册表状态（-2=删除值，&gt;=0=写回原值）并刷新桌面。
        /// orig=-1（旧数据无记录）按"仅当当前为 1 时删除"处理，避免把用户自设的值抹掉。</summary>
        public static void UnparkVirtual(string guid, int orig)
        {
            try
            {
                using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(HideIconsKey, true);
                if (k == null) return;
                var cur = k.GetValue(guid);
                if (orig == -1)
                {
                    if (cur is int ci && ci == 1) { k.DeleteValue(guid, false); NotifyAssocChanged(); }
                    return;
                }
                if (orig == -2)
                {
                    if (cur != null) { k.DeleteValue(guid, false); NotifyAssocChanged(); }
                    return;
                }
                if (!(cur is int c2) || c2 != orig)
                {
                    k.SetValue(guid, orig, Microsoft.Win32.RegistryValueKind.DWord);
                    NotifyAssocChanged();
                }
            }
            catch (Exception ex)
            {
                Trace.Dbg($"DesktopIconPark UnparkVirtual failed: {ex.Message}");
            }
        }

        /// <summary>看门狗（虚拟条目）：注册表值被外部还原则重新停泊。</summary>
        public static bool EnsureParkedVirtual(string guid)
        {
            if (IsParkedVirtual(guid)) return true;
            return ParkVirtual(guid, out _);
        }

        // ---------- 图标定位（拖出选区时把图标放到松手位置） ----------
        // 经独立探针验证的安全链路：Shell.Application → FindWindowSW(SWC_DESKTOP,
        // Type.Missing!) → SID_STopLevelBrowser → QueryActiveShellView → IFolderView，
        // 枚举用 ItemCount(0)/Item(i)（SVGIO_ALLVIEW 在 Win11 26200 不返回全部条目）。
        // 必须在 STA 线程（UI 线程）调用，绝不能在钩子回调/OLE 拖放栈内调用。
        // 坐标为物理像素；Explorer 会自动吸附网格并把越界坐标钳回屏幕内。

        /// <summary>把指定条目的桌面图标移动到指定物理像素坐标（自动吸附网格）。
        /// fileName 为文件名，或虚拟条目的解析名（"::{GUID}"，按 PIDL 解析名匹配）。
        /// 注意：处于停泊态（隐藏）的图标不在视图枚举中，调用前必须先取消停泊。
        /// 返回是否找到并移动了图标。</summary>
        public static bool PlaceIconAt(string fileName, double screenX, double screenY)
        {
            try
            {
                var view = TryGetFolderView();
                if (view == null) return false;

                // 诊断：尝试获取 ListView 句柄以验证坐标系（screen vs client）
                IntPtr lvHwnd = TryGetDesktopListViewHwnd();
                int lvLeft = 0, lvTop = 0;
                if (lvHwnd != IntPtr.Zero && Helpers.Win32Api.GetWindowRect(lvHwnd, out var lvRect))
                {
                    lvLeft = lvRect.Left; lvTop = lvRect.Top;
                    Trace.Dbg($"PlaceIconAt '{fileName}' screen=({screenX:F0},{screenY:F0}) lvHwnd=0x{lvHwnd.ToInt64():X} lvRect=({lvRect.Left},{lvRect.Top},{lvRect.Right},{lvRect.Bottom}) client=({screenX - lvLeft:F0},{screenY - lvTop:F0})");
                }
                else
                {
                    Trace.Dbg($"PlaceIconAt '{fileName}' screen=({screenX:F0},{screenY:F0}) lvHwnd not found");
                }

                // IFolderView::SelectAndPositionItems 的坐标在不同系统上可能是 screen 或 client；
                // 实测：传入 screen 时图标会上移约 2 行（148px），说明需要转为 client（screen - lvRect.Top）
                // 同时记录 GetItemPosition 的返回值以验证
                // 虚拟条目（::{GUID}）无文件路径，SHGetPathFromIDList 拿不到匹配依据，
                // 改按 PIDL 解析名（SIGDN_DESKTOPABSOLUTEEDITING，与 FenceItem.Path 同格式）匹配
                bool virtualItem = fileName.StartsWith("::", StringComparison.Ordinal);
                int count = view.ItemCount(0);
                for (int i = 0; i < count; i++)
                {
                    var pidl = view.Item(i);
                    if (pidl == IntPtr.Zero) continue;
                    if (virtualItem)
                    {
                        if (!string.Equals(GetNameFromIDList(pidl), fileName,
                                StringComparison.OrdinalIgnoreCase)) continue;
                    }
                    else
                    {
                        var sb = new System.Text.StringBuilder(1024);
                        SHGetPathFromIDList(pidl, sb);
                        if (!string.Equals(Path.GetFileName(sb.ToString()), fileName,
                                StringComparison.OrdinalIgnoreCase)) continue;
                    }

                    // 优先用 client 坐标（screen - ListView 左上角），若 ListView 未找到则回退 screen
                    int tx = lvHwnd != IntPtr.Zero ? (int)Math.Round(screenX - lvLeft) : (int)screenX;
                    int ty = lvHwnd != IntPtr.Zero ? (int)Math.Round(screenY - lvTop) : (int)screenY;

                    // 先用 client 尝试
                    var apt = new NPoint[1] { new NPoint { x = tx, y = ty } };
                    view.SelectAndPositionItems(1, new IntPtr[1] { pidl }, apt, 0x80 /*SVSI_POSITIONITEM*/);

                    // 验证：读取最终实际位置
                    try
                    {
                        view.GetItemPosition(pidl, out var actual);
                        Trace.Dbg($"PlaceIconAt '{fileName}' requested client=({tx},{ty}) screen=({screenX:F0},{screenY:F0}) -> actual GetItemPosition=({actual.x},{actual.y}) delta=({actual.x - tx},{actual.y - ty})");
                    }
                    catch { }

                    return true;
                }
                Trace.Dbg($"PlaceIconAt '{fileName}' not found in {count} items");
                return false;
            }
            catch (Exception ex)
            {
                Trace.Dbg($"PlaceIconAt failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>枚举桌面全部可见图标的当前位置。
        /// 键 = 文件名（真实路径条目）或解析名 "::{GUID}"（虚拟条目），值 = 视图坐标。
        /// 用于拖入选区时按桌面视觉顺序（而非列表视图内部顺序）排列新条目。
        /// 必须在 UI/STA 线程且非 OLE 拖放调用栈内调用。</summary>
        public static System.Collections.Generic.Dictionary<string, (int X, int Y)> GetIconPositions()
        {
            var result = new System.Collections.Generic.Dictionary<string, (int, int)>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var view = TryGetFolderView();
                if (view == null) return result;
                int count = view.ItemCount(0);
                for (int i = 0; i < count; i++)
                {
                    var pidl = view.Item(i);
                    if (pidl == IntPtr.Zero) continue;

                    string? key;
                    var sb = new System.Text.StringBuilder(1024);
                    if (SHGetPathFromIDList(pidl, sb) && sb.Length > 0)
                        key = Path.GetFileName(sb.ToString());
                    else
                        key = GetNameFromIDList(pidl); // 虚拟条目 "::{GUID}"
                    if (string.IsNullOrEmpty(key)) continue;

                    try
                    {
                        view.GetItemPosition(pidl, out var pt);
                        result[key] = (pt.x, pt.y);
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                Trace.Dbg($"GetIconPositions failed: {ex.Message}");
            }
            return result;
        }

        private static IntPtr TryGetDesktopListViewHwnd()
        {
            try
            {
                // Progman -> SHELLDLL_DefView -> SysListView32  (主路径)
                var progman = Helpers.Win32Api.FindWindow("Progman", null);
                if (progman != IntPtr.Zero)
                {
                    var defView = Helpers.Win32Api.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
                    if (defView != IntPtr.Zero)
                    {
                        var lv = Helpers.Win32Api.FindWindowEx(defView, IntPtr.Zero, "SysListView32", "FolderView");
                        if (lv != IntPtr.Zero) return lv;
                    }
                }
                // WorkerW 分支（多显示器/某些 Win11 构建）
                IntPtr workerW = IntPtr.Zero;
                while ((workerW = Helpers.Win32Api.FindWindowEx(IntPtr.Zero, workerW, "WorkerW", null)) != IntPtr.Zero)
                {
                    var defView = Helpers.Win32Api.FindWindowEx(workerW, IntPtr.Zero, "SHELLDLL_DefView", null);
                    if (defView != IntPtr.Zero)
                    {
                        var lv = Helpers.Win32Api.FindWindowEx(defView, IntPtr.Zero, "SysListView32", "FolderView");
                        if (lv != IntPtr.Zero) return lv;
                    }
                }
            }
            catch { }
            return IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NPoint { public int x, y; }

        [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IServiceProvider
        {
            [return: MarshalAs(UnmanagedType.IUnknown)]
            object QueryService([MarshalAs(UnmanagedType.LPStruct)] Guid service, [MarshalAs(UnmanagedType.LPStruct)] Guid riid);
        }

        [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellBrowser
        {
            void _VtblGap1_12();
            [return: MarshalAs(UnmanagedType.IUnknown)]
            object QueryActiveShellView();
        }

        // 方法顺序 = SDK ShObjIdl_core.idl 中 IFolderView 的声明顺序（本机探针核对）
        [ComImport, Guid("cde725b0-ccc9-4519-917e-325d72fab4ce"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFolderView
        {
            void _VtblGap1_3();   // GetCurrentViewMode/SetCurrentViewMode/GetFolder
            IntPtr Item(int iItemIndex);
            int ItemCount(uint uFlags);
            void _VtblGap2_3();   // Items/GetSelectionMarkedItem/GetFocusedItem
            void GetItemPosition(IntPtr pidl, out NPoint ppt);
            void _VtblGap2_2();   // GetSpacing/GetDefaultSpacing（返回值与实际网格
                                  // 不总一致，分列请用坐标轴聚类，勿依赖这两个方法）
            [PreserveSig] int GetAutoArrange();
            void SelectItem(int iItem, uint dwFlags);
            void SelectAndPositionItems(int cidl,
                [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] apidl,
                [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] NPoint[] apt, uint dwFlags);
        }

        private static IFolderView? TryGetFolderView()
        {
            dynamic app = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!);
            var windows = app.Windows;
            int hwnd = 0;
            var disp = windows.FindWindowSW(
                Type.Missing, Type.Missing, 8 /*SWC_DESKTOP*/, ref hwnd, 1 /*SWFO_NEEDDISPATCH*/);
            if (disp == null) return null;

            var sp = (IServiceProvider)disp;
            var browser = (IShellBrowser)sp.QueryService(
                new Guid("4c96be40-915c-11cf-99d3-00aa004ae837") /*SID_STopLevelBrowser*/,
                typeof(IShellBrowser).GUID);
            return (IFolderView)browser.QueryActiveShellView();
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern bool SHGetPathFromIDList(IntPtr pidl, System.Text.StringBuilder pszPath);

        private const uint SIGDN_DESKTOPABSOLUTEEDITING = 0x80028000;

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHGetNameFromIDList(IntPtr pidl, uint sigdnName, out IntPtr ppszName);

        /// <summary>PIDL → 解析名字符串（"::{GUID}" 或路径），失败返回 null。</summary>
        private static string? GetNameFromIDList(IntPtr pidl)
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
    }
}
