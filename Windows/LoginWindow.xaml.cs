using System;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using SoobooFences.Services;

namespace SoobooFences.Windows
{
    public partial class LoginWindow : Window
    {
        public LoginWindow()
        {
            InitializeComponent();

            // 回填上次登录的账号（登出后仍保留在 auth.dat 中），焦点直接给密码框
            var lastEmail = AuthService.Email;
            if (!string.IsNullOrWhiteSpace(lastEmail))
            {
                EmailBox.Text = lastEmail;
                PwdBox.Focus();
            }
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

        private async void LoginBtn_Click(object sender, RoutedEventArgs e)
        {
            var email = EmailBox.Text.Trim();
            var pwd = PwdBox.Password;

            if (!IsValidEmail(email)) { ShowError("请输入正确的邮箱"); return; }
            if (string.IsNullOrEmpty(pwd)) { ShowError("请输入密码"); return; }
            if (pwd.Length < 6) { ShowError("密码至少 6 位"); return; }

            ErrorText.Visibility = Visibility.Collapsed;
            LoginBtn.IsEnabled = false;
            LoginBtn.Content = "登录中...";

            try
            {
                await AuthService.LoginAsync(email, pwd);
                DialogResult = true;
                Close();
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
            }
            finally
            {
                LoginBtn.IsEnabled = true;
                LoginBtn.Content = "登录";
            }
        }

        private void GoRegister_Click(object sender, RoutedEventArgs e)
        {
            var reg = new RegisterWindow();
            // 不设 Owner（选区作为 Owner 会把垫底的选区拉到顶层）；位置由 XAML CenterScreen 固定居中
            Hide();          // 先隐藏本窗口：ShowDialog 的嵌套泵会延迟 Close 生效，避免两窗并存
            reg.ShowDialog();
            Close();
        }
    }
}
