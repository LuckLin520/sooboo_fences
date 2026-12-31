using System;
using System.IO;

namespace SoobooFences.Helpers
{
    /// <summary>临时诊断日志：定位框选问题用，输出到 %LOCALAPPDATA%\SooobooFences\trace.log。
    /// 每次启动截断（只保留本次会话）；会话内超过 1MB 自动轮转，保留上一代 trace.1.log，
    /// 因此占用恒封顶约 2MB，长时间不重启的会话也不会失控。
    /// 高频输入事件（每次点击、每次按空格）不做无条件记录，只记异常路径与真实动作。</summary>
    public static class Trace
    {
        private static readonly object _lock = new();
        private static readonly string _dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SooBooFences");
        private static readonly string _path = Path.Combine(_dir, "trace.log");
        private static readonly string _rotatedPath = Path.Combine(_dir, "trace.1.log");

        /// <summary>单文件上限；超出则轮转（保留上一代），占用封顶约 2MB</summary>
        private const long MaxBytes = 1024 * 1024;
        /// <summary>每写 N 次查一次文件长度（避免每次都 stat 磁盘）</summary>
        private const int SizeCheckEvery = 64;
        private static int _writes;

        /// <summary>启动时清空日志，避免无限增长</summary>
        public static void Reset()
        {
            try
            {
                lock (_lock)
                {
                    _writes = 0;
                    // 全新用户目录下日志目录可能还不存在（首次启动早于设置落盘）
                    Directory.CreateDirectory(_dir);
                    File.WriteAllText(_path, $"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} session start ===\r\n");
                }
            }
            catch
            {
                // 忽略
            }
        }

        public static void Dbg(string message)
        {
            try
            {
                lock (_lock)
                {
                    File.AppendAllText(_path, $"{DateTime.Now:HH:mm:ss.fff} [tid{Environment.CurrentManagedThreadId}] {message}\r\n");
                    if (++_writes >= SizeCheckEvery)
                    {
                        _writes = 0;
                        RotateIfTooLarge();
                    }
                }
            }
            catch
            {
                // 诊断日志失败不影响功能
            }
        }

        /// <summary>超上限则把当前日志改名为 trace.1.log（覆盖上一代）并另起一份。</summary>
        private static void RotateIfTooLarge()
        {
            try
            {
                var fi = new FileInfo(_path);
                if (!fi.Exists || fi.Length < MaxBytes) return;
                try { if (File.Exists(_rotatedPath)) File.Delete(_rotatedPath); } catch { }
                File.Move(_path, _rotatedPath);
                File.WriteAllText(_path, $"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss} rotated (prev -> trace.1.log) ===\r\n");
            }
            catch
            {
                // 轮转失败不影响功能
            }
        }
    }
}
