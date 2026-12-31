using System;
using System.Diagnostics;
using System.Windows;
using SoobooFences.Services;

namespace SoobooFences.Windows
{
    public partial class ProWallWindow : Window
    {
        public ProWallWindow()
        {
            InitializeComponent();
            Loaded += OnLoaded;
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            Loaded -= OnLoaded;
            var url = AppConfig.GetResolvedProWallUrl();
            FallbackUrlText.Text = url;
            try
            {
                LoadingBar.Visibility = Visibility.Visible;
                await WebView.EnsureCoreWebView2Async();
                WebView.CoreWebView2.NavigationCompleted += (s, args) =>
                {
                    LoadingBar.Visibility = Visibility.Collapsed;
                };
                WebView.Source = new Uri(url);
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"ProWall WebView2 init failed: {ex.Message} url={url}");
                LoadingBar.Visibility = Visibility.Collapsed;
                WebView.Visibility = Visibility.Collapsed;
                FallbackPanel.Visibility = Visibility.Visible;
            }
        }

        private void FallbackLink_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var url = AppConfig.GetResolvedProWallUrl();
                if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                {
                    var localPath = new Uri(url).LocalPath;
                    Process.Start(new ProcessStartInfo(localPath) { UseShellExecute = true });
                }
                else
                {
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                }
            }
            catch (Exception ex) { Helpers.Trace.Dbg($"Fallback open failed: {ex.Message}"); }
        }
    }
}
