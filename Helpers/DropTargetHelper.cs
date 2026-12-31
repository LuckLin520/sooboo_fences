using System;
using System.Runtime.InteropServices;
using System.Windows;

namespace SoobooFences.Helpers
{
    /// <summary>
    /// 让 Shell 原生拖影（跟随指针的半透明图标）在 WPF 窗口上继续渲染。
    /// WPF 的拖放目标默认不调用 IDropTargetHelper，因此从资源管理器/桌面
    /// 拖文件到选区上时，系统拖影一进入窗口就消失，指针下方变成空白。
    /// 在窗口的 DragEnter/DragOver/DragLeave/Drop 里转发给本类即可恢复。
    /// </summary>
    internal static class DropTargetHelper
    {
        [ComImport, Guid("4657278B-411B-11D2-839A-00C04FD918D0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDropTargetHelper
        {
            void DragEnter(IntPtr hwndTarget, System.Runtime.InteropServices.ComTypes.IDataObject pDataObject, ref POINT ppt, int dwEffect);
            void DragLeave();
            void DragOver(ref POINT ppt, int dwEffect);
            void Drop(System.Runtime.InteropServices.ComTypes.IDataObject pDataObject, ref POINT ppt, int dwEffect);
            void Show([MarshalAs(UnmanagedType.Bool)] bool fShow);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }

        private static IDropTargetHelper? _helper;

        private static IDropTargetHelper Helper
        {
            get
            {
                if (_helper == null)
                {
                    var t = Type.GetTypeFromCLSID(new Guid("4657278A-411B-11D2-839A-00C04FD918D0")); // CLSID_DragDropHelper
                    _helper = (IDropTargetHelper)Activator.CreateInstance(t!)!;
                }
                return _helper;
            }
        }

        // WPF 的 DataObject 同时实现 ComTypes.IDataObject，可直接透传给 Shell
        private static System.Runtime.InteropServices.ComTypes.IDataObject? ToComData(System.Windows.IDataObject? data)
            => data as System.Runtime.InteropServices.ComTypes.IDataObject;

        private static POINT ScreenPoint(Window window, DragEventArgs e)
        {
            var p = window.PointToScreen(e.GetPosition(window));
            return new POINT { X = (int)p.X, Y = (int)p.Y };
        }

        private static IntPtr Hwnd(Window window)
            => new System.Windows.Interop.WindowInteropHelper(window).Handle;

        public static void Enter(Window window, DragEventArgs e)
        {
            try
            {
                var com = ToComData(e.Data);
                if (com == null) return;
                var pt = ScreenPoint(window, e);
                Helper.DragEnter(Hwnd(window), com, ref pt, (int)e.Effects);
            }
            catch { /* 拖影属锦上添花，任何失败都静默 */ }
        }

        public static void Over(Window window, DragEventArgs e)
        {
            try
            {
                var pt = ScreenPoint(window, e);
                Helper.DragOver(ref pt, (int)e.Effects);
            }
            catch { }
        }

        public static void Leave()
        {
            try { Helper.DragLeave(); }
            catch { }
        }

        public static void Drop(Window window, DragEventArgs e)
        {
            try
            {
                var com = ToComData(e.Data);
                if (com == null) return;
                var pt = ScreenPoint(window, e);
                Helper.Drop(com, ref pt, (int)e.Effects);
            }
            catch { }
        }
    }
}
