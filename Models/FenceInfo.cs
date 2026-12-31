using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace SoobooFences.Models
{
    public class FenceInfo : INotifyPropertyChanged
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        private string _name = "New Fence";
        public string Name
        {
            get => _name;
            set => SetField(ref _name, value);
        }
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; } = 320;
        public double Height { get; set; } = 240;

        /// <summary>多屏 DPI 精确还原：创建/最后一次静止态时的物理像素矩形（Win32 虚拟屏坐标）。有值时优先用于还原，避免 DIU 在不同 DPI 屏间换算误差。</summary>
        public double? PhysX { get; set; }
        public double? PhysY { get; set; }
        public double? PhysW { get; set; }
        public double? PhysH { get; set; }
        /// <summary>创建时的 DPI 缩放（Phys = DIU * DpiScale），用于校验与回退</summary>
        public double? DpiScale { get; set; }

        /// <summary>锁定：不可拖动位置、不可改变尺寸（重命名不受限）。随配置持久化。</summary>
        public bool Locked { get; set; }

        /// <summary>可选的单选区视觉主题，为空时继承全局主题</summary>
        public FenceTheme? Theme { get; set; }

        /// <summary>ObservableCollection：增删图标时界面自动刷新</summary>
        public ObservableCollection<FenceItem> Items { get; set; } = new();

        public event PropertyChangedEventHandler? PropertyChanged;
        private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    /// <summary>
    /// 选区内的图标项。文件始终留在桌面原路径（不移动）；隐藏通过把桌面图标
    /// "停泊"到屏幕外实现。X/Y 为选区内摆放坐标，DeskX/DeskY 为停泊前的桌面坐标。
    /// </summary>
    public class FenceItem : INotifyPropertyChanged
    {
        private string _path = string.Empty;
        /// <summary>桌面上的真实路径（文件不被移动）</summary>
        public string Path
        {
            get => _path;
            set => SetField(ref _path, value);
        }

        private string _fileName = string.Empty;
        public string FileName
        {
            get => _fileName;
            set => SetField(ref _fileName, value);
        }

        private double _x;
        public double X { get => _x; set => SetField(ref _x, value); }

        private double _y;
        public double Y { get => _y; set => SetField(ref _y, value); }

        /// <summary>停泊前的桌面图标坐标（移出选区/退出时还原用）</summary>
        public double DeskX { get; set; }
        public double DeskY { get; set; }

        /// <summary>停泊前的文件属性（精确还原用；-1 表示未记录/未停泊）。
        /// 虚拟条目（IsVirtual）不适用，恒为 -1。</summary>
        public int OrigAttrs { get; set; } = -1;

        /// <summary>虚拟 Shell 条目（此电脑/回收站等命名空间项）：
        /// Path 存解析名（如 "::{20D04FE0-…}"），无文件系统对象，
        /// 隐藏走注册表 HideDesktopIcons（见 DesktopIconPark.ParkVirtual）。</summary>
        public bool IsVirtual { get; set; }

        /// <summary>虚拟条目停泊前 HideDesktopIcons 键的注册表原值：
        /// -2=值不存在，-1=未停泊/未记录，>=0=原 DWORD 值（还原时精确写回/删除）。</summary>
        public int OrigVirtualValue { get; set; } = -1;

        /// <summary>停泊点标记（旧坐标方案遗留，已废弃）</summary>
        [JsonIgnore]
        public int ParkTag { get; set; }

        [JsonIgnore]
        public bool IsSelected { get => _isSelected; set => SetField(ref _isSelected, value); }
        [JsonIgnore]
        public bool IsEditing { get => _isEditing; set => SetField(ref _isEditing, value); }

        /// <summary>触发 Path 绑定重新求值（值不变），用于图标缓存被外部
        /// Invalidate 后刷新显示（如回收站空/满状态变化）。UI 线程调用。</summary>
        public void RaiseIconRefresh()
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Path)));

        private bool _isSelected;
        private bool _isEditing;

        // ---- 旧版本数据字段：仅用于读取迁移（文件曾在存储目录里，迁移后搬回桌面并置空） ----
        public string? StoredPath { get; set; }
        public string? OriginalPath { get; set; }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    public class AppSettings
    {
        public List<FenceInfo> Fences { get; set; } = new();
        public FenceTheme GlobalTheme { get; set; } = new();
        /// <summary>是否已展示过欢迎页。用 nullable 区分两种"没有该字段"：
        /// null = 老档升级（视为已看过，不打扰），false = 已判定的首次安装。</summary>
        public bool? HasSeenWelcome { get; set; }
        // Auth 认证信息独立存储于 auth.dat（DPAPI 加密，见 Services/AuthStore）；
        // PRO 状态不持久化：仅存于进程内存（每次启动由服务端重新下发，断网按非 PRO 处理），
        // 本地无任何可篡改的权益数据
    }
}
