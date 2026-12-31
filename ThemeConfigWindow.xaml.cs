using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using SoobooFences.Models;
using SoobooFences.Services;
using WinForms = System.Windows.Forms;

namespace SoobooFences
{
    public partial class ThemeConfigWindow : Window
    {
        private readonly FenceWindow _ownerFence;
        private readonly FenceTheme _editing;
        private readonly FenceTheme _originalGlobal;
        private readonly Dictionary<Guid, FenceTheme?> _originalPerFence;
        private bool _isPreviewApplied;
        private bool _isInitializing = true;
        private bool _isClosingBySave;
        private string _lastPreview = ""; // "all" / "one" / "" 

        public ThemeConfigWindow(FenceWindow ownerFence)
        {
            _ownerFence = ownerFence;
            _originalGlobal = FenceManager.Instance.GlobalTheme.Clone();
            _originalPerFence = FenceManager.Instance.Windows.ToDictionary(w => w.FenceInfo.Id, w => w.FenceInfo.Theme?.Clone());
            _editing = FenceManager.Instance.ResolveTheme(ownerFence.FenceInfo).Clone();

            InitializeComponent();

            // 落位完成前不显示：多屏混合 DPI 下窗口会被系统按真实 DPI 重算尺寸，
            // 落位之前的中间位置/尺寸一旦被看到就是"闪一下"
            Opacity = 0;
            SeedOnOwnerMonitor();
            Loaded += (_, _) => Dispatcher.BeginInvoke((Action)(() =>
            {
                try { PlaceOverOwnerFence("loaded"); }
                finally { Opacity = 1; }
            }), System.Windows.Threading.DispatcherPriority.Loaded);
            // 兜底显形：Loaded 万一没跑到，弹窗不能一直不可见（模态窗口会让界面像卡死）
            var reveal = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            reveal.Tick += (_, _) => { reveal.Stop(); if (Opacity < 1) Opacity = 1; };
            reveal.Start();
            LoadToUi();
            _isInitializing = false;
            UpdatePreview();

            Closing += OnClosing;
        }

        /// <summary>窗口创建前按 WPF 自身的缩放换算 DIP 位置，使 WPF 首次创建就把窗口放在选区所在显示器上。
        /// 用 DeviceScale 而非实时缩放：WPF 的 DIP→物理换算就用这个值。</summary>
        private void SeedOnOwnerMonitor()
        {
            try
            {
                var fenceHwnd = new System.Windows.Interop.WindowInteropHelper(_ownerFence).Handle;
                if (fenceHwnd == IntPtr.Zero) return;
                if (!Helpers.Win32Api.GetWindowRect(fenceHwnd, out var fr)) return;

                var anchor = new Point(
                    fr.Left + (fr.Right - fr.Left) / 2.0,
                    fr.Top + (fr.Bottom - fr.Top) / 2.0);
                double scale = Helpers.DpiHelper.DeviceScale(_ownerFence);
                if (scale <= 0) scale = 1.0;

                Left = anchor.X / scale;
                Top = anchor.Y / scale;
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"ThemeConfigWindow seed failed: {ex.Message}");
            }
        }

        /// <summary>把弹窗摆到选区所在显示器内的选区中心（全程物理像素，不经 WPF 的 DIU 映射：
        /// 多屏混合 DPI 下按 DIU 反推屏幕会把弹窗判到相邻屏）。</summary>
        private void PlaceOverOwnerFence(string tag)
        {
            try
            {
                var fenceHwnd = new System.Windows.Interop.WindowInteropHelper(_ownerFence).Handle;
                var selfHwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (fenceHwnd == IntPtr.Zero || selfHwnd == IntPtr.Zero) return;
                if (!Helpers.Win32Api.GetWindowRect(fenceHwnd, out var fr)) return;
                if (!Helpers.Win32Api.GetWindowRect(selfHwnd, out var sr)) return;

                var anchor = new Point(
                    fr.Left + (fr.Right - fr.Left) / 2.0,
                    fr.Top + (fr.Bottom - fr.Top) / 2.0);
                // 尺寸用 DIP × 该屏实时缩放：窗口刚创建时 WPF 可能按过期的监视器缩放建出偏大的窗口，
                // 系统随后会按真实 DPI 纠正，所以实测尺寸不能用来算中心
                double scale = Helpers.Win32Api.GetScaleForPoint(anchor);
                if (scale <= 0) scale = 1.0;
                double wPx = Width * scale, hPx = Height * scale;
                double measuredW = sr.Right - sr.Left, measuredH = sr.Bottom - sr.Top;

                var work = Helpers.Win32Api.GetWorkingAreaForPoint(anchor);
                double x = Math.Max(work.Left, Math.Min(anchor.X - wPx / 2.0, work.Right - wPx));
                double y = Math.Max(work.Top, Math.Min(anchor.Y - hPx / 2.0, work.Bottom - hPx));

                Helpers.Win32Api.SetWindowPos(selfHwnd, IntPtr.Zero,
                    (int)Math.Round(x), (int)Math.Round(y), 0, 0,
                    Helpers.Win32Api.SWP_NOSIZE | Helpers.Win32Api.SWP_NOZORDER | Helpers.Win32Api.SWP_NOACTIVATE);

                Helpers.Win32Api.GetWindowRect(selfHwnd, out var after);
                Helpers.Trace.Dbg($"theme-place[{tag}]: fence=({fr.Left},{fr.Top} {fr.Right - fr.Left}x{fr.Bottom - fr.Top}) work=({work.Left},{work.Top} {work.Right - work.Left}x{work.Bottom - work.Top}) scale={scale:F2} 按{wPx:F0}x{hPx:F0}算(实测{measuredW:F0}x{measuredH:F0}) -> 目标({x:F0},{y:F0}) 实际({after.Left},{after.Top} {after.Right - after.Left}x{after.Bottom - after.Top})");
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"theme-place failed: {ex.Message}");
            }
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            // 首帧前落位：WPF 的 Show 时机在 SourceInitialized 之后，且其后的摆放都带 SWP_NOMOVE（实测），
            // 所以这里设的物理位置会保住，弹窗不会先在别的屏闪一帧
            PlaceOverOwnerFence("pre-show");
        }

        private void LoadToUi()
        {
            TitleFgHex.Text = _editing.TitleForeground;
            TitleFgPreview.Background = SolidFromHex(_editing.TitleForeground, 1.0);
            TitleBgHex.Text = _editing.TitleBackground;
            TitleBgPreview.Background = SolidFromHex(_editing.TitleBackground, _editing.TitleBackgroundOpacity);
            TitleBgOpacitySlider.Value = _editing.TitleBackgroundOpacity * 100;
            TitleBgOpacityText.Text = $"{(int)TitleBgOpacitySlider.Value}%";

            BorderThicknessSlider.Value = _editing.BorderThickness;
            BorderThicknessText.Text = $"{_editing.BorderThickness}px";
            BorderColorHex.Text = _editing.BorderColor;
            BorderColorPreview.Background = SolidFromHex(_editing.BorderColor, _editing.BorderOpacity);
            BorderOpacitySlider.Value = _editing.BorderOpacity * 100;
            BorderOpacityText.Text = $"{(int)BorderOpacitySlider.Value}%";

            FenceBgHex.Text = _editing.FenceBackground;
            FenceBgPreview.Background = SolidFromHex(_editing.FenceBackground, _editing.FenceBackgroundOpacity);
            FenceBgOpacitySlider.Value = _editing.FenceBackgroundOpacity * 100;
            FenceBgOpacityText.Text = $"{(int)FenceBgOpacitySlider.Value}%";
            BorderCornerRadiusSlider.Value = _editing.BorderCornerRadius;
            BorderCornerRadiusText.Text = $"{_editing.BorderCornerRadius}px";
        }

        private void SyncFromUiToEditing()
        {
            _editing.TitleBackgroundOpacity = TitleBgOpacitySlider.Value / 100.0;
            _editing.BorderThickness = (int)BorderThicknessSlider.Value;
            _editing.BorderOpacity = BorderOpacitySlider.Value / 100.0;
            _editing.FenceBackgroundOpacity = FenceBgOpacitySlider.Value / 100.0;
            _editing.BorderCornerRadius = (int)BorderCornerRadiusSlider.Value;
        }

        private static Brush SolidFromHex(string hex, double opacity)
        {
            try
            {
                var c = (Color)ColorConverter.ConvertFromString(hex);
                c.A = (byte)Math.Clamp((int)Math.Round(opacity * 255), 0, 255);
                var b = new SolidColorBrush(c);
                b.Freeze();
                return b;
            }
            catch { return Brushes.Transparent; }
        }

        private void UpdatePreview()
        {
            PreviewOuter.Background = FenceTheme.MakeBrush(_editing.FenceBackground, _editing.FenceBackgroundOpacity);
            PreviewOuter.BorderBrush = FenceTheme.MakeBrush(_editing.BorderColor, _editing.BorderOpacity);
            PreviewOuter.BorderThickness = new Thickness(_editing.BorderThickness);
            PreviewTitleBar.Background = FenceTheme.MakeBrush(_editing.TitleBackground, _editing.TitleBackgroundOpacity);
            PreviewTitleText.Foreground = FenceTheme.MakeBrush(_editing.TitleForeground, 1.0);
            PreviewOuter.CornerRadius = new CornerRadius(_editing.BorderCornerRadius);

            // 同步预览方块
            TitleFgPreview.Background = SolidFromHex(_editing.TitleForeground, 1.0);
            TitleBgPreview.Background = SolidFromHex(_editing.TitleBackground, _editing.TitleBackgroundOpacity);
            BorderColorPreview.Background = SolidFromHex(_editing.BorderColor, _editing.BorderOpacity);
            FenceBgPreview.Background = SolidFromHex(_editing.FenceBackground, _editing.FenceBackgroundOpacity);
        }

        private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isInitializing) return;
            SyncFromUiToEditing();
            TitleBgOpacityText.Text = $"{(int)TitleBgOpacitySlider.Value}%";
            BorderThicknessText.Text = $"{(int)BorderThicknessSlider.Value}px";
            BorderOpacityText.Text = $"{(int)BorderOpacitySlider.Value}%";
            FenceBgOpacityText.Text = $"{(int)FenceBgOpacitySlider.Value}%";
            BorderCornerRadiusText.Text = $"{(int)BorderCornerRadiusSlider.Value}px";
            UpdatePreview();
        }

        private bool PickColor(string currentHex, out string newHex)
        {
            newHex = currentHex;
            try
            {
                var cur = FenceTheme.ParseColor(currentHex, Colors.Black);
                using var dlg = new WinForms.ColorDialog
                {
                    Color = System.Drawing.Color.FromArgb(cur.R, cur.G, cur.B),
                    FullOpen = true
                };
                if (dlg.ShowDialog() == WinForms.DialogResult.OK)
                {
                    newHex = $"#{dlg.Color.R:X2}{dlg.Color.G:X2}{dlg.Color.B:X2}";
                    return true;
                }
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"PickColor failed: {ex.Message}");
            }
            return false;
        }

        private void PickTitleFg_Click(object sender, RoutedEventArgs e)
        {
            if (PickColor(_editing.TitleForeground, out var hex))
            {
                _editing.TitleForeground = hex;
                TitleFgHex.Text = hex;
                UpdatePreview();
            }
        }

        private void PickTitleBg_Click(object sender, RoutedEventArgs e)
        {
            if (PickColor(_editing.TitleBackground, out var hex))
            {
                _editing.TitleBackground = hex;
                TitleBgHex.Text = hex;
                UpdatePreview();
            }
        }

        private void PickBorderColor_Click(object sender, RoutedEventArgs e)
        {
            if (PickColor(_editing.BorderColor, out var hex))
            {
                _editing.BorderColor = hex;
                BorderColorHex.Text = hex;
                UpdatePreview();
            }
        }

        private void PickFenceBg_Click(object sender, RoutedEventArgs e)
        {
            if (PickColor(_editing.FenceBackground, out var hex))
            {
                _editing.FenceBackground = hex;
                FenceBgHex.Text = hex;
                UpdatePreview();
            }
        }

        private void ResetDefault_Click(object sender, RoutedEventArgs e)
        {
            var def = new FenceTheme();
            _editing.TitleForeground = def.TitleForeground;
            _editing.TitleBackground = def.TitleBackground;
            _editing.TitleBackgroundOpacity = def.TitleBackgroundOpacity;
            _editing.BorderThickness = def.BorderThickness;
            _editing.BorderColor = def.BorderColor;
            _editing.BorderOpacity = def.BorderOpacity;
            _editing.FenceBackground = def.FenceBackground;
            _editing.BorderCornerRadius = def.BorderCornerRadius;
            _editing.FenceBackgroundOpacity = def.FenceBackgroundOpacity;
            LoadToUi();
            UpdatePreview();
        }

        private void ApplyToAll_Click(object sender, RoutedEventArgs e)
        {
            SyncFromUiToEditing();
            FenceManager.Instance.PreviewApplyToAll(_editing);
            _isPreviewApplied = true;
            _lastPreview = "all";
        }

        private void ApplyToCurrent_Click(object sender, RoutedEventArgs e)
        {
            SyncFromUiToEditing();
            FenceManager.Instance.PreviewApplyToOne(_ownerFence, _editing);
            _isPreviewApplied = true;
            _lastPreview = "one";
        }

        private bool _isSaving;

        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (_isSaving) return;
            _isSaving = true;
            try
            {
                // PRO 复核期间显示等待光标（在线复核最长 5s，断网走离线宽限）
                System.Windows.Input.Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
                bool allowed = await AuthService.RequireProOrShowWallAsync(false);
                System.Windows.Input.Mouse.OverrideCursor = null;
                if (!allowed) return;
                // 等待在线复核期间用户可能已关闭窗口，此时不能再落盘/设置 DialogResult
                if (!IsLoaded) return;
                SyncFromUiToEditing();
                if (_lastPreview == "one")
                    FenceManager.Instance.CommitToOne(_ownerFence, _editing);
                else
                    FenceManager.Instance.CommitGlobal(_editing);
                _isClosingBySave = true;
                DialogResult = true;
                Close();
            }
            finally
            {
                System.Windows.Input.Mouse.OverrideCursor = null;
                _isSaving = false;
            }
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            TryCancel();
        }

        private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_isClosingBySave) return;

            bool needConfirm = _isPreviewApplied || HasEditingChanged();

            if (needConfirm)
            {
                var result = MessageBox.Show(this, "有未保存的修改，是否放弃修改？", "主题配置", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (result == MessageBoxResult.No)
                {
                    e.Cancel = true;
                    return;
                }
            }

            // 回滚预览
            if (_isPreviewApplied)
                FenceManager.Instance.RestoreAll(_originalPerFence, _originalGlobal);
        }

        private bool HasEditingChanged()
        {
            // 与快照对比：编辑态与原始全局或原始单选区不同即视为已改
            if (!_editing.EqualsTheme(_originalGlobal)) return true;
            var origForCurrent = _originalPerFence.TryGetValue(_ownerFence.FenceInfo.Id, out var v) ? v : null;
            if (origForCurrent != null && !_editing.EqualsTheme(origForCurrent)) return true;
            if (origForCurrent == null) return false;
            return false;
        }

        private void TryCancel()
        {
            // 触发 Closing 逻辑
            Close();
        }
    }
}
