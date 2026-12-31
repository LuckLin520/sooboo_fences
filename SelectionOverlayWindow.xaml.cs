using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using SoobooFences.Helpers;

namespace SoobooFences
{
    /// <summary>
    /// 全屏透明覆盖窗口，用于显示桌面框选选区。
    /// 矩形绘制由全局鼠标钩子驱动，本窗口只做显示。
    /// </summary>
    public partial class SelectionOverlayWindow : Window
    {
        private Point _workAreaOrigin;
        private readonly System.Windows.Shapes.Rectangle _selectionRect;
        private Rect _lastRect;

        public event Action<Rect>? SelectionConfirmed;

        public SelectionOverlayWindow()
        {
            InitializeComponent();
            WindowStartupLocation = WindowStartupLocation.Manual;

            _selectionRect = new System.Windows.Shapes.Rectangle
            {
                Stroke = System.Windows.Media.Brushes.DeepSkyBlue,
                StrokeThickness = 1.5,
                Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(36, 30, 144, 255))
            };
            _selectionRect.Visibility = Visibility.Collapsed;
            OverlayCanvas.Children.Add(_selectionRect);
        }

        /// <summary>定位到指定工作区（DIU 坐标），并记录原点用于坐标换算</summary>
        public void SetWorkingArea(Rect diuWorkingArea)
        {
            _workAreaOrigin = new Point(diuWorkingArea.X, diuWorkingArea.Y);
            Left = diuWorkingArea.X;
            Top = diuWorkingArea.Y;
            Width = diuWorkingArea.Width;
            Height = diuWorkingArea.Height;
        }

        /// <summary>更新选区矩形（屏幕坐标），rect 为 null 时隐藏</summary>
        public void UpdateSelection(Rect? screenRect)
        {
            if (screenRect == null)
            {
                _selectionRect.Visibility = Visibility.Collapsed;
                return;
            }

            var x = screenRect.Value.X - _workAreaOrigin.X;
            var y = screenRect.Value.Y - _workAreaOrigin.Y;
            _selectionRect.Width = screenRect.Value.Width;
            _selectionRect.Height = screenRect.Value.Height;
            Canvas.SetLeft(_selectionRect, x);
            Canvas.SetTop(_selectionRect, y);
            _selectionRect.Visibility = Visibility.Visible;
        }

        /// <summary>在结束位置弹出"在此处创建选区"菜单</summary>
        public void ShowCreateMenu(Rect screenRect)
        {
            _lastRect = screenRect;
            UpdateSelection(screenRect);

            // 菜单需要接收点击：撤掉穿透属性并强制取得前台（否则菜单不响应点击也关不掉）
            Win32Api.MakeInteractive(this);
            Win32Api.ForceForeground(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            Activate();

            var menu = (ContextMenu)FindResource("SelectionMenu");
            menu.PlacementTarget = this;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            menu.Closed += (s, _) =>
            {
                Helpers.Trace.Dbg($"Menu closed, confirmed={_menuConfirmed}");
                // 未点"创建"就关闭菜单 -> 视为取消
                if (!_menuConfirmed)
                    Close();
            };
            menu.IsOpen = true;
            Helpers.Trace.Dbg("ShowCreateMenu: menu opened");
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            // 覆盖层仅负责显示：穿透鼠标命中测试，不抢焦点，避免干扰图标拖放与桌面点击
            Win32Api.MakeClickThrough(this);
        }

        protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.Key == Key.Escape)
            {
                // 取消：不创建选区
                _menuConfirmed = true;
                Close();
            }
        }

        private bool _menuConfirmed;

        private void CreateMenu_Click(object sender, RoutedEventArgs e)
        {
            _menuConfirmed = true;
            SelectionConfirmed?.Invoke(_lastRect);
            Close();
        }

        private void CancelMenu_Click(object sender, RoutedEventArgs e)
        {
            _menuConfirmed = true;
            Close();
        }
    }
}