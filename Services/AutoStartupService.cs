using System;
using Microsoft.Win32;

namespace SoobooFences.Services
{
    /// <summary>
    /// 开机自启：HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run 的 "SoobooFences" 值。
    /// 值名与 installer/SoobooFences.iss 保持一致（改名会在升级场景残留两个自启项）。
    /// 按用户安装写 HKCU，无需提权。
    /// </summary>
    public static class AutoStartupService
    {
        private const string KeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        private const string ValueName = "SoobooFences";

        /// <summary>当前是否已开启开机自启（值存在且非空即视为开启）。</summary>
        public static bool IsEnabled()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
                var value = key?.GetValue(ValueName) as string;
                return !string.IsNullOrWhiteSpace(value);
            }
            catch { return false; }
        }

        /// <summary>开启/关闭开机自启。开启时写入当前程序路径（带引号），关闭时删除值。</summary>
        public static void SetEnabled(bool enabled)
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(KeyPath)
                ?? throw new InvalidOperationException("无法打开注册表自启项");
            if (enabled)
            {
                var exePath = Environment.ProcessPath
                    ?? System.Reflection.Assembly.GetExecutingAssembly().Location;
                if (string.IsNullOrWhiteSpace(exePath))
                    throw new InvalidOperationException("无法获取程序路径");
                key.SetValue(ValueName, $"\"{exePath}\"", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
    }
}
