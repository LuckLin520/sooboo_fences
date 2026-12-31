using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using SoobooFences.Helpers;

namespace SoobooFences.Services
{
    public class HotKeyService
    {
        private Window? _hostWindow;
        private HwndSource? _source;
        private bool _registered;
        private readonly int _id = 42;

        public event Action? HotKeyPressed;

        /// <summary>是否成功注册 Win+Space（否则已降级为 Win+F 或 Ctrl+Alt+F）</summary>
        public bool RegisteredWinSpace { get; private set; }

        /// <summary>是否成功注册任一热键</summary>
        public bool Registered => _registered;

        public void Register(Window hostWindow)
        {
            _hostWindow = hostWindow;
            var helper = new WindowInteropHelper(hostWindow);
            helper.EnsureHandle();
            _source = HwndSource.FromHwnd(helper.Handle);
            _source?.AddHook(WndProc);

            RegisteredWinSpace = Win32Api.RegisterHotKey(helper.Handle, _id, Win32Api.MOD_WIN, Win32Api.VK_SPACE);
            if (RegisteredWinSpace)
            {
                _registered = true;
                return;
            }

            // 降级：尝试 Win+F，再退化到 Ctrl+Alt+F
            _registered = Win32Api.RegisterHotKey(helper.Handle, _id, Win32Api.MOD_WIN, Win32Api.VK_F)
                          || Win32Api.RegisterHotKey(helper.Handle, _id, Win32Api.MOD_CONTROL | Win32Api.MOD_ALT, Win32Api.VK_F);
        }

        public void Unregister()
        {
            if (_hostWindow != null)
            {
                var helper = new WindowInteropHelper(_hostWindow);
                Win32Api.UnregisterHotKey(helper.Handle, _id);
            }
            _source?.RemoveHook(WndProc);
            _source?.Dispose();
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == Win32Api.WM_HOTKEY && wParam.ToInt32() == _id)
            {
                HotKeyPressed?.Invoke();
                handled = true;
            }
            return IntPtr.Zero;
        }
    }
}