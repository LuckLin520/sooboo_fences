using System;
using System.Runtime.InteropServices;

namespace SoobooFences.Helpers
{
    /// <summary>
    /// 回收站状态监听：选区内回收站图标的空/满状态需随系统实时变化。
    /// 通过 SHChangeNotifyRegister 只订阅回收站 PIDL（fRecursive），删除/还原/
    /// 清空等任何回收站变化都会以消息投递到内部消息窗口（UI 线程）。
    /// 事件带 400ms 防抖（批量删除时通知风暴）。必须在 UI 线程调用 Start。
    /// </summary>
    internal sealed class RecycleBinWatcher : IDisposable
    {
        public const string RecycleBinGuid = "{645FF040-5081-101B-9F08-00AA002F954E}";

        private const uint WM_SHCHANGENOTIFY = 0x0400 + 1; // WM_USER + 1
        private const int SHCNRF_Interrupt = 0x0001;
        private const int SHCNRF_ShellLevel = 0x0002;
        private const int SHCNRF_RecursiveInterrupt = 0x1000;
        private const uint SHCNE_ALLEVENTS = 0x7FFFFFFF;

        private System.Windows.Interop.HwndSource? _source;
        private uint _notifyId;
        private System.Windows.Threading.DispatcherTimer? _debounce;

        /// <summary>回收站内容变化（防抖合并后触发，UI 线程）。</summary>
        public event Action? RecycleBinChanged;

        public void Start()
        {
            if (_source != null) return;
            try
            {
                if (SHParseDisplayName("::" + RecycleBinGuid, IntPtr.Zero, out var pidl, 0, out _) != 0
                    || pidl == IntPtr.Zero)
                {
                    Trace.Dbg("RecycleBinWatcher: parse recycle bin pidl failed");
                    return;
                }
                try
                {
                    // 仅消息窗口（不可见），只为接收 Shell 变更通知
                    var params_ = new System.Windows.Interop.HwndSourceParameters("SoobooFencesRecycleWatcher", 0, 0)
                    {
                        ParentWindow = new IntPtr(-3) // HWND_MESSAGE
                    };
                    _source = new System.Windows.Interop.HwndSource(params_);
                    _source.AddHook(WndProc);

                    var entry = new SHChangeNotifyEntry { pidl = pidl, fRecursive = true };
                    _notifyId = (uint)SHChangeNotifyRegister(_source.Handle,
                        SHCNRF_Interrupt | SHCNRF_ShellLevel | SHCNRF_RecursiveInterrupt,
                        SHCNE_ALLEVENTS, WM_SHCHANGENOTIFY, 1, ref entry);
                    if (_notifyId == 0)
                        Trace.Dbg("RecycleBinWatcher: SHChangeNotifyRegister failed");
                }
                finally
                {
                    Marshal.FreeCoTaskMem(pidl);
                }
            }
            catch (Exception ex)
            {
                Trace.Dbg($"RecycleBinWatcher start failed: {ex.Message}");
            }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if ((uint)msg == WM_SHCHANGENOTIFY)
            {
                handled = true;
                OnChanged();
            }
            return IntPtr.Zero;
        }

        private void OnChanged()
        {
            if (_debounce == null)
            {
                _debounce = new System.Windows.Threading.DispatcherTimer(
                    System.Windows.Threading.DispatcherPriority.Background)
                { Interval = TimeSpan.FromMilliseconds(400) };
                _debounce.Tick += (s, e) =>
                {
                    _debounce!.Stop();
                    RecycleBinChanged?.Invoke();
                };
            }
            _debounce.Stop();
            _debounce.Start();
        }

        public void Dispose()
        {
            _debounce?.Stop();
            _debounce = null;
            if (_notifyId != 0)
            {
                try { SHChangeNotifyDeregister(_notifyId); } catch { }
                _notifyId = 0;
            }
            if (_source != null)
            {
                _source.RemoveHook(WndProc);
                _source.Dispose();
                _source = null;
            }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHParseDisplayName(
            string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);

        [DllImport("shell32.dll", SetLastError = true)]
        private static extern int SHChangeNotifyRegister(
            IntPtr hWnd, int fSources, uint fEvents, uint wMsg, int cEntries,
            ref SHChangeNotifyEntry pshcne);

        [DllImport("shell32.dll")]
        private static extern bool SHChangeNotifyDeregister(uint ulId);

        [StructLayout(LayoutKind.Sequential)]
        private struct SHChangeNotifyEntry
        {
            public IntPtr pidl;
            [MarshalAs(UnmanagedType.Bool)] public bool fRecursive;
        }
    }
}
