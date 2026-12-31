using System;
using System.Linq;
using System.Windows.Forms;
using SoobooFences.Helpers;
using SoobooFences.Models;

namespace SoobooFences.Services
{
    public static class ScreenService
    {
        /// <summary>根据物理像素坐标找到对应的显示器</summary>
        public static Screen GetCurrentScreen(System.Windows.Point pixelPoint)
        {
            var drawingPoint = new System.Drawing.Point((int)pixelPoint.X, (int)pixelPoint.Y);
            return Screen.FromPoint(drawingPoint);
        }

        /// <summary>物理像素坐标所在屏幕的工作区（物理像素）</summary>
        public static System.Windows.Rect GetWorkingAreaPixel(System.Windows.Point pixelPoint)
        {
            var screen = GetCurrentScreen(pixelPoint);
            return new System.Windows.Rect(
                screen.WorkingArea.X, screen.WorkingArea.Y,
                screen.WorkingArea.Width, screen.WorkingArea.Height);
        }

        /// <summary>
        /// 将 WPF 坐标(DIU)约束在当前屏幕工作区内。
        /// </summary>
        public static System.Windows.Point ConstrainToWorkingArea(
            System.Windows.Point diuPoint, System.Windows.Size diuSize, double deviceScale)
        {
            var screen = GetCurrentScreen(DpiHelper.DiuToPixel(diuPoint, deviceScale));
            var area = screen.WorkingArea;

            var x = Math.Max(area.X, Math.Min(diuPoint.X * deviceScale, area.Right - diuSize.Width * deviceScale));
            var y = Math.Max(area.Y, Math.Min(diuPoint.Y * deviceScale, area.Bottom - diuSize.Height * deviceScale));

            return new System.Windows.Point(x / deviceScale, y / deviceScale);
        }

        /// <summary>
        /// 物理像素矩形是否与任一显示器有交集（至少有一部分落在可见屏幕上）。
        /// 用于跨屏拖动：与任一屏相交即放行，仅当完全脱离所有显示器时才钳回。
        /// </summary>
        public static bool IsRectVisibleOnAnyScreen(System.Windows.Rect physicalRect)
        {
            try
            {
                foreach (var screen in Screen.AllScreens)
                {
                    var b = screen.Bounds;
                    var monRect = new System.Windows.Rect(b.X, b.Y, b.Width, b.Height);
                    if (monRect.IntersectsWith(physicalRect))
                        return true;
                }
            }
            catch { /* 枚举失败按可见处理，避免误钳 */ return true; }
            return false;
        }

        /// <summary>取主显示器工作区（物理像素）</summary>
        public static System.Windows.Rect GetPrimaryWorkArea()
        {
            var s = Screen.PrimaryScreen ?? Screen.AllScreens.FirstOrDefault();
            if (s == null)
                return new System.Windows.Rect(0, 0, 1920, 1040);
            var wa = s.WorkingArea;
            return new System.Windows.Rect(wa.X, wa.Y, wa.Width, wa.Height);
        }

        /// <summary>为给定的 DIU 点找到其原本所在显示器的缩放（用于旧数据无 Phys 时的回退）</summary>
        public static double GetScaleForDiuPoint(System.Windows.Point diuPoint)
        {
            try
            {
                foreach (var screen in Screen.AllScreens)
                {
                    var wa = screen.WorkingArea; // 物理
                    // 该屏的缩放（取其工作区中心点的 DPI）
                    var scale = Win32Api.GetScaleForPoint(
                        new System.Windows.Point(wa.X + wa.Width / 2.0, wa.Y + wa.Height / 2.0));
                    if (scale <= 0) scale = 1.0;
                    var diuWa = new System.Windows.Rect(
                        wa.X / scale, wa.Y / scale,
                        wa.Width / scale, wa.Height / scale);
                    if (diuWa.Contains(diuPoint))
                        return scale;
                }
                // 未命中任何屏（如显示器已拔掉）：取主屏或最近屏的缩放
                var primary = Screen.PrimaryScreen;
                if (primary != null)
                {
                    var wa = primary.WorkingArea;
                    var scale = Win32Api.GetScaleForPoint(
                        new System.Windows.Point(wa.X + wa.Width / 2.0, wa.Y + wa.Height / 2.0));
                    if (scale > 0) return scale;
                }
            }
            catch { }
            return 1.0;
        }
    }
}
