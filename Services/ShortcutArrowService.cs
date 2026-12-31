using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace SoobooFences.Services
{
    /// <summary>
    /// 快捷方式小箭头显隐：注册表 HKLM\...\Explorer\Shell Icons 的 "29" 值
    /// 指向空白图标（shell32.dll,-50）时隐藏小箭头，删除该值恢复系统默认箭头。
    /// 写 HKLM 需要管理员权限：通过提权 cmd 一次执行
    /// "写/删注册表 + 重启资源管理器"，等价于手工 reg add/taskkill 命令组。
    /// </summary>
    public static class ShortcutArrowService
    {
        private const string KeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Shell Icons";

        /// <summary>当前小箭头是否已隐藏（"29" 值存在即隐藏）。读取 HKLM 无需提权。</summary>
        public static bool IsHidden()
        {
            try
            {
                // 显式 64 位视图：无论进程位数都读物理机真实键值（不落 WOW6432Node）
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey(KeyPath);
                return key?.GetValue("29") != null;
            }
            catch { return false; }
        }

        /// <summary>
        /// 执行切换并重启资源管理器。hide=true 隐藏小箭头，false 恢复默认箭头。
        /// 需 UAC 提权；用户取消提权时抛异常（消息由调用方展示）。
        /// </summary>
        public static void Apply(bool hide)
        {
            var blankIcon = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "shell32.dll") + ",-50";
            var command = hide
                ? $"reg add \"HKLM\\{KeyPath}\" /v 29 /d \"{blankIcon}\" /t REG_SZ /f"
                : $"reg delete \"HKLM\\{KeyPath}\" /v 29 /f";
            command += " && taskkill /f /im explorer.exe && start explorer.exe";

            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c " + command,
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动提权命令");
            // 等资源管理器重启完成（上限 30s，超时也视为已执行——注册表写入是第一步且同步）
            proc.WaitForExit(30000);
        }
    }
}
