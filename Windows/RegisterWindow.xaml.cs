using System;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using SoobooFences.Services;

namespace SoobooFences.Windows
{
    public partial class RegisterWindow : Window
    {
        private DispatcherTimer? _countdown;
        private int _remaining = 60;

        public RegisterWindow()
        {
            InitializeComponent();
            Closed += (s, e) => _countdown?.Stop();
        }

        private static bool IsValidEmail(string email)
        {
            return Regex.IsMatch(email, @"^[^@\s]+@[^@\s]+\.[^@\s]+$");
        }

        private void ShowError(string msg)
        {
            ErrorText.Text = msg;
            ErrorText.Visibility = Visibility.Visible;
        }

        private async void SendCodeBtn_Click(object sender, RoutedEventArgs e)
        {
            var email = EmailBox.Text.Trim();
            if (!IsValidEmail(email)) { ShowError("请输入正确的邮箱"); return; }

            ErrorText.Visibility = Visibility.Collapsed;
            SendCodeBtn.IsEnabled = false;

            try
            {
                await AuthService.SendCodeAsync(email);
                StartCountdown();
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
                SendCodeBtn.IsEnabled = true;
            }
        }

        private void StartCountdown()
        {
            _remaining = 60;
            SendCodeBtn.Content = $"{_remaining}s";
            _countdown?.Stop();
            _countdown = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _countdown.Tick += (s, e) =>
            {
                _remaining--;
                if (_remaining <= 0)
                {
                    _countdown?.Stop();
                    SendCodeBtn.IsEnabled = true;
                    SendCodeBtn.Content = "发送验证码";
                }
                else
                {
                    SendCodeBtn.Content = $"{_remaining}s";
                }
            };
            _countdown.Start();
        }

        private async void RegistBtn_Click(object sender, RoutedEventArgs e)
        {
            var email = EmailBox.Text.Trim();
            var pwd = PwdBox.Password;
            var pwd2 = PwdConfirmBox.Password;
            var code = CodeBox.Text.Trim();

            if (!IsValidEmail(email)) { ShowError("请输入正确的邮箱"); return; }
            if (string.IsNullOrEmpty(pwd) || pwd.Length < 6) { ShowError("密码至少 6 位"); return; }
            if (pwd != pwd2) { ShowError("两次输入的密码不一致"); return; }
            if (string.IsNullOrEmpty(code) || code.Length != 6) { ShowError("请输入 6 位邮箱验证码"); return; }

            ErrorText.Visibility = Visibility.Collapsed;
            RegistBtn.IsEnabled = false;
            RegistBtn.Content = "注册中...";

            try
            {
                await AuthService.RegistAsync(email, pwd, code);
                MessageBox.Show("注册成功", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                DialogResult = true;
                Close();
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
            }
            finally
            {
                RegistBtn.IsEnabled = true;
                RegistBtn.Content = "注册";
            }
        }

        private void GoLogin_Click(object sender, RoutedEventArgs e)
        {
            var login = new LoginWindow();
            // 不设 Owner（选区作为 Owner 会把垫底的选区拉到顶层）；位置由 XAML CenterScreen 固定居中
            Hide();          // 先隐藏本窗口：ShowDialog 的嵌套泵会延迟 Close 生效，避免两窗并存
            login.ShowDialog();
            Close();
        }
    }
}
