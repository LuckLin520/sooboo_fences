using System.Windows;
using System.Windows.Controls;

namespace SoobooFences
{
    /// <summary>简单的单行文本输入对话框</summary>
    public partial class InputDialog : Window
    {
        public string ResultText { get; private set; } = string.Empty;

        public InputDialog(string title, string initialValue = "")
        {
            Title = title;
            WindowStyle = WindowStyle.ToolWindow;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Width = 300;
            Height = 130;

            var panel = new StackPanel { Margin = new Thickness(12) };

            var box = new TextBox
            {
                Text = initialValue,
                Margin = new Thickness(0, 8, 0, 12),
                Padding = new Thickness(4)
            };
            box.Focus();
            box.SelectAll();

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };

            var ok = new Button { Content = "确定", Width = 70, Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
            var cancel = new Button { Content = "取消", Width = 70, IsCancel = true };

            ok.Click += (s, e) =>
            {
                ResultText = box.Text.Trim();
                DialogResult = true;
            };

            row.Children.Add(ok);
            row.Children.Add(cancel);
            panel.Children.Add(new TextBlock { Text = "选区标题:" });
            panel.Children.Add(box);
            panel.Children.Add(row);

            Content = panel;
        }
    }
}