using System;
using System.Collections.Generic;
using System.Windows.Automation;

namespace SoobooFences.Helpers
{
    /// <summary>
    /// 基于 UI Automation 的桌面命中测试。
    /// 只允许在 UI 线程异步调用（读屏软件的标准做法），严禁在钩子回调里同步跨进程调用。
    /// </summary>
    public static class DesktopHitTest
    {
        /// <summary>物理像素坐标处是否是桌面图标（资源管理器列表项）</summary>
        public static bool IsIconAtPoint(double x, double y)
        {
            try
            {
                var element = AutomationElement.FromPoint(new System.Windows.Point(x, y));
                return element != null
                    && element.Current.ControlType == ControlType.ListItem;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 物理像素矩形是否与任一桌面图标相交（含边缘擦过）。
        /// 仅扫描桌面图标层（Progman/WorkerW 下的列表），避免误判本应用选区
        /// 或资源管理器窗口里的列表项。
        /// 用于框选松手判定：框到图标 = 原生多选语义，不再弹创建选区菜单。
        /// </summary>
        public static bool HasIconInRect(System.Windows.Rect pxRect)
        {
            try
            {
                var root = AutomationElement.RootElement;
                var listCond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem);

                // 桌面宿主：Progman（壁纸动画后可能挂在 WorkerW 下）
                var hosts = new List<AutomationElement>();
                var progman = root.FindFirst(TreeScope.Children,
                    new PropertyCondition(AutomationElement.ClassNameProperty, "Progman"));
                if (progman != null)
                    hosts.Add(progman);
                var workerWs = root.FindAll(TreeScope.Children,
                    new PropertyCondition(AutomationElement.ClassNameProperty, "WorkerW"));
                foreach (AutomationElement w in workerWs)
                    hosts.Add(w);

                foreach (var host in hosts)
                {
                    var items = host.FindAll(TreeScope.Descendants, listCond);
                    foreach (AutomationElement item in items)
                    {
                        try
                        {
                            var r = item.Current.BoundingRectangle; // 物理像素
                            if (!r.IsEmpty && pxRect.IntersectsWith(r))
                                return true;
                        }
                        catch { /* 元素在枚举中消失，忽略 */ }
                    }
                }
                return false;
            }
            catch
            {
                return false;
            }
        }
    }
}
