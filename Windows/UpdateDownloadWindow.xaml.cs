using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SoobooFences.Services;

namespace SoobooFences.Windows
{
    /// <summary>
    /// 更新下载窗口：下载 GitHub Release 安装包（带进度），
    /// 完成后启动安装程序并退出应用（Inno Setup 安装包覆盖安装）。
    /// 退出走 AppBootstrapper.Exit（还原桌面停泊图标等完整清理）。
    /// </summary>
    public partial class UpdateDownloadWindow : Window
    {
        private readonly UpdateService.ReleaseInfo _release;
        private readonly CancellationTokenSource _cts = new();
        private bool _started;
        private bool _installing;

        public UpdateDownloadWindow(UpdateService.ReleaseInfo release)
        {
            _release = release;
            InitializeComponent();
            Loaded += async (_, _) => await RunAsync();
        }

        private async Task RunAsync()
        {
            if (_started) return;
            _started = true;

            var progress = new Progress<(long Received, long Total)>(p =>
            {
                if (p.Total > 0)
                {
                    DownloadProgress.IsIndeterminate = false;
                    DownloadProgress.Maximum = p.Total;
                    DownloadProgress.Value = Math.Min(p.Received, p.Total);
                    StatusText.Text = $"正在下载 v{_release.Version} … {p.Received / 1024 / 1024} / {p.Total / 1024 / 1024} MB";
                }
                else
                {
                    DownloadProgress.IsIndeterminate = true;
                    StatusText.Text = $"正在下载 v{_release.Version} … {p.Received / 1024 / 1024} MB";
                }
            });

            try
            {
                var path = await UpdateService.DownloadAsync(_release, progress, _cts.Token);
                _installing = true;
                StatusText.Text = "下载完成，正在启动安装程序…";
                Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
                Close();
                AppBootstrapper.Exit();
            }
            catch (OperationCanceledException)
            {
                Close();
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"Update download failed: {ex.Message}");
                MessageBox.Show($"下载失败：{ex.Message}", "更新", MessageBoxButton.OK, MessageBoxImage.Warning);
                Close();
            }
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            if (_installing) return;
            _cts.Cancel();
        }

        /// <summary>点右上角关闭等同取消下载（安装已启动后不干预）。</summary>
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (!_installing) _cts.Cancel();
            base.OnClosing(e);
        }
    }
}
