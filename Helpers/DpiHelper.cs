using System;
using System.Windows;
using System.Windows.Media;

namespace SoobooFences.Helpers
{
    /// <summary>DPI 相关的坐标换算：WPF 使用设备无关单位(DIU)，Win32/Screen 使用物理像素。</summary>
    public static class DpiHelper
    {
        /// <summary>
        /// 获取窗口所在显示器的缩放系数（每 DIU 对应多少物理像素）。
        /// 200% 缩放时返回 2.0，100% 时返回 1.0。
        /// 需在窗口 Show 之后调用。
        /// </summary>
        public static double DeviceScale(Window window)
        {
            var cc = PresentationSource.FromVisual(window)?.CompositionTarget;
            if (cc == null) return 1.0;
            var m = cc.TransformToDevice;
            return Math.Abs(m.M11) != 0 ? Math.Abs(m.M11) : 1.0;
        }

        /// <summary>物理像素 -> DIU</summary>
        public static Point PixelToDiu(Point pixel, double deviceScale)
            => new(pixel.X / deviceScale, pixel.Y / deviceScale);

        /// <summary>DIU -> 物理像素</summary>
        public static Point DiuToPixel(Point diu, double deviceScale)
            => new(diu.X * deviceScale, diu.Y * deviceScale);
    }
}