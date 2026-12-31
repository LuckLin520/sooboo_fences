using System;
using System.Windows;

namespace SoobooFences
{
    public partial class App : System.Windows.Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // 提权辅助模式：--set-attrs <属性int值> <路径...>
            // 由主程序以管理员拉起（弹一次 UAC），批量设置文件属性（停泊/还原公共桌面
            // 快捷方式——主进程无写权限）后立即退出。不进主流程：不建互斥体/托盘/钩子。
            var args = e.Args;
            if (args.Length >= 2 && string.Equals(args[0], "--grant-public-desktop", StringComparison.OrdinalIgnoreCase))
            {
                // 一次性 ACL 授权：授予用户公共桌面"写入属性"权限，此后主程序免提示收纳
                var ok = Services.DesktopIconPark.GrantWriteAttributes(args[1], args.Length > 2 ? args[2] : null);
                Environment.Exit(ok ? 0 : 2);
                return;
            }
            if (args.Length >= 3 && string.Equals(args[0], "--set-attrs", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(args[1], out var attrs))
                {
                    Services.DesktopIconPark.BeginBatch();
                    try
                    {
                        for (int i = 2; i < args.Length; i++)
                            Services.DesktopIconPark.ForceSetAttributes(args[i], (System.IO.FileAttributes)attrs);
                    }
                    finally { Services.DesktopIconPark.EndBatch(); }
                }
                Shutdown();
                return;
            }

            var bootstrapper = new AppBootstrapper();
            bootstrapper.Run();

            // 系统关机/注销/重启时 WPF 会逐个关闭 FenceWindow，每个 Closed 处理器都会
            // 触发 _windows.Remove + Save()。若不拦截，最后一个窗口关闭时的 Save 会把
            // 空列表写盘（重启后选区全丢），且文件保持 Hidden|System（图标也看不见）。
            // 此处先标记 IsShuttingDown（抑制后续 Save）并立即落盘一次完整数据。
            // 注意：关机时不做 ReleaseAllItems（不还原图标），停泊态靠文件属性持久化，
            // 下次启动 Load + SyncWithDesktop 会重新停泊，选区原样恢复。
            SessionEnding += (_, _) =>
            {
                try
                {
                    // 先落盘完整数据（此时各选区窗口尚未关闭），再抑制后续逐个 Close 触发的 Save
                    Services.FenceManager.Instance.Save();
                    Services.FenceManager.Instance.IsShuttingDown = true;
                    Helpers.Trace.Dbg("SessionEnding: state saved, shutdown saves suppressed");
                }
                catch { }
            };
        }

        protected override void OnExit(ExitEventArgs e)
        {
            // 兜底：任何显式退出路径先抑制 Save，防止窗口逐个关闭把空列表写盘
            try { Services.FenceManager.Instance.IsShuttingDown = true; } catch { }
            base.OnExit(e);
            AppBootstrapper.Shutdown();
        }
    }
}
