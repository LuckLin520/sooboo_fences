using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;

namespace SoobooFences.Windows
{
    /// <summary>欢迎页的一条功能介绍。</summary>
    public class WelcomeFeature
    {
        public string Index { get; set; } = "";
        public string Title { get; set; } = "";
        public string Desc { get; set; } = "";
    }

    /// <summary>
    /// 欢迎使用：首次安装后自动弹出一次，介绍常用功能；此后可从托盘菜单「使用帮助」手动打开。
    /// 不设 Owner（owned 窗口会被钉在垫底的选区之上）、位置由 XAML CenterScreen 固定居中，
    /// 与登录 / 注册 / 升级弹窗同一套约定。
    /// </summary>
    public partial class WelcomeWindow : Window
    {
        public WelcomeWindow()
        {
            InitializeComponent();

            // 高度随内容自适应（XAML SizeToContent="Height"），故增删文案不必再改数字；
            // 上限取当前屏工作区减去余量，避免小屏 / 高缩放设备上高过屏幕——
            // 真触到上限时由 ScrollViewer 接管滚动，不会截断内容
            MaxHeight = Math.Max(360, SystemParameters.WorkArea.Height - 80);

            FeatureList.ItemsSource = BuildFeatures();
        }

        private static List<WelcomeFeature> BuildFeatures() => new()
        {
            new() { Index = "1", Title = "框选收纳", Desc = "在桌面空白处按住左键拖出一个矩形，松开后框住的图标会收进新建的选区。" },
            new() { Index = "2", Title = "拖入与拖出", Desc = "把桌面图标拖进选区即完成收纳；把图标从选区拖到桌面即还原，不改动文件本身。" },
            new() { Index = "3", Title = "Win+Space 浮现", Desc = "按住Win+Space选区浮现置顶，方便在任何工作空间快速打开其他应用；松开自动沉回桌面底层。" },
            new() { Index = "4", Title = "摆位与锁定", Desc = "拖标题栏移动、拖边框改尺寸，多个选区之间自动避让不重叠；右键可「锁定选区」防止误拖。" },
            new() { Index = "5", Title = "主题配置", Desc = "右键「主题配置」可分别调整标题栏与背景的配色、透明度，支持只改当前选区或应用到全部。" },
            new() { Index = "6", Title = "托盘菜单", Desc = "右键托盘图标：显示/隐藏选区、自动排列、锁定、快捷方式小箭头、开机自启、检查更新。" },
        };

        private void Start_Click(object sender, RoutedEventArgs e) => Close();

        /// <summary>Esc 关闭。不用 IsCancel——非模态窗口上 IsCancel 会去设 DialogResult 而抛异常。</summary>
        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
                return;
            }
            base.OnPreviewKeyDown(e);
        }
    }
}
