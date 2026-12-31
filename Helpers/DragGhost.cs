using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using SoobooFences.Helpers;
using SoobooFences.Models;

namespace SoobooFences.Helpers
{
    /// <summary>
    /// 选区内拖拽（含拖出选区）时跟随指针的半透明拖影窗口。
    /// 内容与选区内一模一样：每个条目（图标+名称）按其在选区中的相对
    /// 位置摆放——单选是图标+名称，多选是整组保持原排列同时跟随指针，
    /// 与原生桌面多选拖动一致。
    /// 位置更新直接调 SetWindowPos（立即生效，不排 WPF 渲染队列），
    /// 快速拖动不落后于指针。
    /// </summary>
    internal sealed class DragGhost : Window
    {
        private static DragGhost? _instance;
        public static DragGhost Instance => _instance ??= new DragGhost();

        /// <summary>安全隐藏（从未创建过则不做任何事）。</summary>
        public static void TryHide()
        {
            if (_instance != null && _instance.IsVisible)
                _instance.Hide();
        }

        private const double SlotW = 71;    // 条目槽位宽（与选区条目一致）
        private const double SlotH = 64;    // 条目槽位高
        private const double IconSize = 36;
        private const double NameMaxW = 63;

        private readonly Canvas _itemsCanvas = new();

        private readonly TextBlock _countText = new()
        {
            Foreground = Brushes.White,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
        };

        private readonly Border _countBadge;

        private bool _clickThroughApplied;
        private IntPtr _hwnd;

        private DragGhost()
        {
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Focusable = false;
            IsHitTestVisible = false;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            Width = SlotW;
            Height = SlotH;
            Opacity = 0.6;

            _countBadge = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x3C, 0x7E, 0xBB)),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(5, 1, 5, 2),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Child = _countText,
            };

            var root = new Grid();
            root.Children.Add(_itemsCanvas);
            root.Children.Add(_countBadge);
            Content = root;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            _hwnd = new WindowInteropHelper(this).Handle;
            ApplyClickThrough();
        }

        private void ApplyClickThrough()
        {
            if (_clickThroughApplied) return;
            _clickThroughApplied = true;
            Win32Api.MakeClickThrough(this);
            Win32Api.HideFromAltTab(this);
        }

        /// <summary>构造单个条目（图标+名称，与选区条目模板同布局）。</summary>
        private Border BuildItem(FenceItem item)
        {
            var icon = new Image
            {
                Width = IconSize,
                Height = IconSize,
                Stretch = Stretch.Uniform,
                Source = IconHelper.GetIcon(item.Path),
            };
            var name = new TextBlock
            {
                Text = item.FileName,
                Foreground = Brushes.White,
                FontSize = 11,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Width = NameMaxW,
                Margin = new Thickness(0, 3, 0, 0),
            };
            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(icon);
            stack.Children.Add(name);
            return new Border
            {
                Width = SlotW,
                Height = SlotH,
                Padding = new Thickness(4),
                CornerRadius = new CornerRadius(4),
                Child = stack,
            };
        }

        /// <summary>开始跟随：按条目在选区内的相对坐标原样摆放整组。
        /// topLeftPx 为包围盒左上角应处的物理像素坐标（视觉无缝接管本体）。</summary>
        public void Begin(IReadOnlyList<FenceItem> items, double topLeftPxX, double topLeftPxY)
        {
            _itemsCanvas.Children.Clear();

            // 包围盒（条目坐标为选区内 DIU）
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (var it in items)
            {
                minX = Math.Min(minX, it.X); minY = Math.Min(minY, it.Y);
                maxX = Math.Max(maxX, it.X); maxY = Math.Max(maxY, it.Y);
            }

            foreach (var it in items)
            {
                var b = BuildItem(it);
                Canvas.SetLeft(b, it.X - minX);
                Canvas.SetTop(b, it.Y - minY);
                _itemsCanvas.Children.Add(b);
            }

            double w = (maxX - minX) + SlotW;
            double h = (maxY - minY) + SlotH;
            _itemsCanvas.Width = w;
            _itemsCanvas.Height = h;
            Width = w;
            Height = h;

            int count = items.Count;
            _countBadge.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (count > 1) _countText.Text = count.ToString();

            if (!IsVisible)
            {
                Show();
                ApplyClickThrough(); // Show 之后才有窗口句柄，未初始化时会被跳过
            }
            MoveTo(topLeftPxX, topLeftPxY);
        }

        /// <summary>移动拖影（包围盒左上角物理像素坐标）。
        /// 直接 SetWindowPos 立即生效——走 WPF Left/Top 会有渲染队列延迟，
        /// 快速拖动时拖影会落后指针。</summary>
        public void MoveTo(double topLeftPxX, double topLeftPxY)
        {
            if (_hwnd == IntPtr.Zero && IsLoaded)
                _hwnd = new WindowInteropHelper(this).Handle;

            var x = (int)Math.Round(topLeftPxX);
            var y = (int)Math.Round(topLeftPxY);
            if (_hwnd != IntPtr.Zero)
            {
                Win32Api.SetWindowPos(_hwnd, IntPtr.Zero, x, y, 0, 0,
                    Win32Api.SWP_NOSIZE | Win32Api.SWP_NOZORDER | Win32Api.SWP_NOACTIVATE);
            }

            // WPF 侧坐标同步（同值幂等，防止布局系统后续把窗口挪回旧位置）。
            // 必须除以窗口"当前实时" DPI：跨屏后系统会更新拖影的 DPI，
            // 若仍除以 Begin 时的源屏 scale，Left/Top setter 会按新 DPI 反向
            // SetWindowPos，把拖影踢到 scale 倍远处（跨屏拖图标漂移的根因）
            double s = _hwnd != IntPtr.Zero ? Win32Api.GetWindowScale(_hwnd) : 1.0;
            if (s <= 0) s = 1.0;
            Left = x / s;
            Top = y / s;
        }
    }
}
