using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SoobooFences.Models;

namespace SoobooFences.Services
{
    /// <summary>
    /// 停泊条目与桌面实况的对账工具（丢失图标的根治方案）。
    ///
    /// 事故模型：条目指向的文件消失 ≠ 可以直接删条目。外部改名（如 JetBrains Toolbox
    /// 升级把 "IDEA 2026.1.3.lnk" 重命名为 "IDEA 2026.1.5.lnk"）会让新文件**继承**
    /// 旧文件的停泊属性（Hidden|System）。此时若按"文件已消失"先删条目，
    /// 替身文件就永远停在隐藏态且无人跟踪——用户看到的就是"桌面图标丢了"。
    ///
    /// 铁律（所有删除路径必须遵守，见 AppBootstrapper 看门狗 / FenceWindow.SyncWithDesktop /
    /// FenceWindow.ReconcileAfterShellMenu）：
    ///   1. 先收养：恰好 1 缺失对 1 孤儿且扩展名相同 → 条目改指孤儿（改名场景闭环）；
    ///   2. 收养不了且条目曾停泊（OrigAttrs>=0）：删条目后把同扩展名的停泊孤儿
    ///      还原显示——宁可见勿丢（误显示一个用户手动隐藏的同名文件，远轻于永久丢失）。
    /// </summary>
    public static class FenceReconciler
    {
        /// <summary>全部选区当前跟踪的路径集合（跨窗口，孤儿判定用）。</summary>
        public static HashSet<string> GetTrackedPaths()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in FenceManager.Instance.Windows)
                foreach (var i in w.FenceInfo.Items)
                    if (!string.IsNullOrEmpty(i.Path))
                        set.Add(i.Path);
            return set;
        }

        /// <summary>
        /// 扫描用户桌面 + 公共桌面顶层：处于停泊态（Hidden|System）且未被 tracked
        /// 跟踪的孤儿文件。desktop.ini 本就是系统隐藏文件，排除。
        /// </summary>
        public static List<string> FindParkedOrphans(ISet<string> tracked)
        {
            var orphans = new List<string>();
            foreach (var dir in new[] { DesktopIconService.DesktopPath, DesktopIconService.CommonDesktopPath })
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
                string[] entries;
                try { entries = Directory.GetFileSystemEntries(dir); }
                catch { continue; }
                foreach (var p in entries)
                {
                    try
                    {
                        if (string.Equals(Path.GetFileName(p), "desktop.ini", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (tracked.Contains(p)) continue;
                        if (DesktopIconPark.IsParked(p)) orphans.Add(p);
                    }
                    catch { }
                }
            }
            return orphans;
        }

        /// <summary>
        /// 收养：恰好 1 缺失对 1 孤儿且扩展名相同（改名/重建的形状）→ 条目改指孤儿。
        /// 防错认：扩展名不同绝不收养（.txt 消失不能认领 .lnk）。
        /// 成功返回 true（条目已被改写，调用方不再删除它）。
        /// </summary>
        public static bool TryAdoptSingle(FenceItem missing, List<string> orphans)
        {
            if (missing == null || missing.IsVirtual || orphans.Count != 1) return false;
            var orphan = orphans[0];
            if (!string.Equals(Path.GetExtension(missing.Path),
                    Path.GetExtension(orphan), StringComparison.OrdinalIgnoreCase))
                return false;
            Helpers.Trace.Dbg($"Reconciler adopt: {missing.Path} -> {orphan}");
            missing.Path = orphan;
            missing.FileName = DesktopIconService.GetShellDisplayName(orphan);
            // OrigAttrs/DeskX/DeskY 沿用原条目：替身继承了停泊态，还原时写回原属性即可
            orphans.RemoveAt(0);
            return true;
        }

        /// <summary>
        /// 还原未跟踪的停泊孤儿（去 Hidden|System + Shell 刷新），返回成功还原数。
        /// 仅对与被删条目同扩展名的孤儿调用（exts 为空则全部还原）——控制误还原面。
        /// </summary>
        public static int RestoreOrphans(IEnumerable<string> orphans, ISet<string>? exts = null)
        {
            int restored = 0;
            foreach (var p in orphans)
            {
                try
                {
                    if (exts != null && exts.Count > 0 &&
                        !exts.Contains(Path.GetExtension(p)))
                        continue;
                    var a = File.GetAttributes(p);
                    var target = a & ~(FileAttributes.Hidden | FileAttributes.System);
                    if (a == target) continue;
                    if (DesktopIconPark.ForceSetAttributes(p, target)) restored++;
                }
                catch { }
            }
            return restored;
        }

        /// <summary>删除"曾停泊"条目后的孤儿善后：还原与被删条目同扩展名的停泊孤儿，返回还原数。</summary>
        public static int SalvageAfterRemove(IEnumerable<FenceItem> removedParked, ISet<string> tracked)
        {
            var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var i in removedParked)
            {
                try { exts.Add(Path.GetExtension(i.Path)); } catch { }
            }
            if (exts.Count == 0) return 0;
            var orphans = FindParkedOrphans(tracked);
            return RestoreOrphans(orphans, exts);
        }
    }
}
