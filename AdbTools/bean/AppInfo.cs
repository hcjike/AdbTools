using System.ComponentModel;
using System.Windows.Media;

using AdbTools.FileBrowser;

namespace AdbTools.bean
{
    /// <summary>
    /// 应用列表中的一行。应用名需要解析 APK 才能得到，未解析出来时用包名兜底。
    /// </summary>
    public class AppInfo : INotifyPropertyChanged
    {
        private static readonly Brush DisabledBackground = CreateBrush(0xFE, 0xF3, 0xE2);
        private static readonly Brush DisabledForeground = CreateBrush(0xD9, 0x77, 0x06);
        private static readonly Brush EnabledBackground = CreateBrush(0xEC, 0xFD, 0xF5);
        private static readonly Brush EnabledForeground = CreateBrush(0x05, 0x96, 0x69);
        private static readonly Brush UninstalledBackground = CreateBrush(0xF3, 0xF4, 0xF6);
        private static readonly Brush UninstalledForeground = CreateBrush(0x6B, 0x72, 0x80);

        private static readonly Brush[] AvatarBrushes = CreateAvatarBrushes();

        private string _displayName;
        private string _versionName;
        private bool _isDisabled;
        private bool _isBusy;
        private bool _isService;
        private bool _nameResolved;
        private bool _fromCache;
        private bool _isUninstalled;
        private bool _isDebug;
        private bool _isSelected;
        private ImageSource _icon;
        private long _sizeBytes = -1;

        public string PackageName { get; set; }

        public string ApkPath { get; set; }

        public bool IsSystem { get; set; }

        /// <summary>
        /// 本次从 dumpsys package 的 DEBUGGABLE 标志读出的 debug 应用标记（不缓存，每次刷新重读）。
        /// 只表示 manifest 里声明了 debuggable，不等同于 run-as 一定能进入私有目录。
        /// 列表先显示、标记后回填，所以需要通知界面刷新标签显隐。
        /// </summary>
        public bool IsDebug
        {
            get { return _isDebug; }
            set
            {
                if (_isDebug == value) return;
                _isDebug = value;
                Raise("IsDebug");
            }
        }

        /// <summary>图标未读取到或读取失败时使用的默认 Android 图标。</summary>
        public ImageSource FallbackIcon
        {
            get { return FileIcons.GetPackageIcon(true); }
        }

        /// <summary>该应用的图标状态是否已有结论：已缓存图标，或已确定无法获取。</summary>
        public bool IconSettled { get; set; }

        /// <summary>已解析并缓存的图标；为空时界面显示默认 Android 图标。</summary>
        public ImageSource Icon
        {
            get { return _icon; }
            set
            {
                if (ReferenceEquals(_icon, value)) return;
                _icon = value;
                Raise("Icon");
                Raise("HasIcon");
                Raise("NoIcon");
                Raise("IconBackground");
            }
        }

        /// <summary>图标占位背景：没有图标时用固定色块，图标加载成功后改为透明，让真实图标自然呈现。</summary>
        public Brush IconBackground
        {
            get { return _icon == null ? AvatarBrush : null; }
        }

        public bool HasIcon
        {
            get { return _icon != null; }
        }

        public bool NoIcon
        {
            get { return _icon == null; }
        }

        /// <summary>占位字符：优先取应用名第一个字，名称还没解析出来时退回包名首字母。</summary>
        public string Initial
        {
            get
            {
                string source = !string.IsNullOrWhiteSpace(_displayName) ? _displayName.Trim() : PackageName;
                if (string.IsNullOrWhiteSpace(source)) return "?";

                // 处理 emoji 等代理对字符，避免截断半个字符
                int length = char.IsHighSurrogate(source[0]) && source.Length > 1 && char.IsLowSurrogate(source[1])
                    ? 2
                    : 1;
                return source.Substring(0, length).ToUpperInvariant();
            }
        }

        /// <summary>占位色块：按包名取固定颜色，同一应用每次打开都一致。</summary>
        public Brush AvatarBrush
        {
            get
            {
                if (string.IsNullOrEmpty(PackageName)) return AvatarBrushes[0];

                int hash = 0;
                foreach (char c in PackageName)
                {
                    hash = (hash * 31 + c) & 0x7FFFFFFF;
                }
                return AvatarBrushes[hash % AvatarBrushes.Length];
            }
        }

        /// <summary>解析出的应用名，可能为空（系统包无 label 或解析失败）。</summary>
        public string DisplayName
        {
            get { return _displayName; }
            set
            {
                if (_displayName == value) return;
                _displayName = value;
                Raise("DisplayName");
                Raise("Title");
                Raise("Initial");
            }
        }

        /// <summary>版本号（versionName），由 APK 的 manifest/arsc 解析后回填，可来自缓存。</summary>
        public string VersionName
        {
            get { return _versionName; }
            set
            {
                if (_versionName == value) return;
                _versionName = value;
                Raise("VersionName");
                Raise("VersionText");
                Raise("HasVersion");
            }
        }

        /// <summary>版本徽标文本：没有版本时显示空，由界面隐藏徽标。</summary>
        public string VersionText
        {
            get { return string.IsNullOrWhiteSpace(_versionName) ? null : _versionName.Trim(); }
        }

        /// <summary>是否读到版本号，控制版本徽标显隐。</summary>
        public bool HasVersion
        {
            get { return !string.IsNullOrWhiteSpace(_versionName); }
        }

        /// <summary>
        /// 安装包大小，单位字节；-1 表示尚未读取或设备读取失败。
        /// 只统计列表里记录的 APK 路径（通常为 base.apk），不含数据、缓存与 split 包。
        /// </summary>
        public long SizeBytes
        {
            get { return _sizeBytes; }
            set
            {
                if (_sizeBytes == value) return;
                _sizeBytes = value;
                Raise("SizeBytes");
                Raise("SizeText");
                Raise("HasSize");
            }
        }

        /// <summary>是否读到了体积，控制体积徽标显隐。</summary>
        public bool HasSize
        {
            get { return _sizeBytes >= 0; }
        }

        /// <summary>
        /// 累加一项占用：安装目录、外部数据与内部数据分几次读到，这里只保留总和。
        /// 第一项到达前保持 -1，确保没读到任何数据的应用不显示 0 B。
        /// </summary>
        public void AddSize(long bytes)
        {
            if (bytes <= 0) return;
            SizeBytes = (_sizeBytes < 0 ? 0 : _sizeBytes) + bytes;
        }

        /// <summary>体积展示文本：按 B / KB / MB / GB 自动换算，保留一位小数。</summary>
        public string SizeText
        {
            get { return _sizeBytes < 0 ? null : FormatSize(_sizeBytes); }
        }

        private static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";

            double kb = bytes / 1024.0;
            if (kb < 1024) return kb.ToString("0.#") + " KB";

            double mb = kb / 1024.0;
            if (mb < 1024) return mb.ToString("0.#") + " MB";

            return (mb / 1024.0).ToString("0.##") + " GB";
        }

        /// <summary>列表主标题：优先应用名，没有则显示包名。</summary>
        public string Title
        {
            get { return string.IsNullOrWhiteSpace(_displayName) ? PackageName : _displayName; }
        }

        public string TypeText
        {
            get { return IsSystem ? L.Get("S0956") : L.Get("S0957"); }
        }

        /// <summary>系统服务：系统应用里无桌面入口、常驻（persistent）或位于 priv-app 的包，由解析结果异步回填。</summary>
        public bool IsService
        {
            get { return _isService; }
            set
            {
                if (_isService == value) return;
                _isService = value;
                Raise("IsService");
            }
        }

        /// <summary>名称是否已解析（含"确定无名称"）。为 true 时不再列入待解析队列，避免反复拉 arsc。</summary>
        public bool NameResolved
        {
            get { return _nameResolved; }
            set
            {
                if (_nameResolved == value) return;
                _nameResolved = value;
                Raise("NameResolved");
            }
        }

        /// <summary>该行信息是否来自本地缓存（而非本次实时解析），用于界面展示来源。</summary>
        public bool FromCache
        {
            get { return _fromCache; }
            set
            {
                if (_fromCache == value) return;
                _fromCache = value;
                Raise("FromCache");
            }
        }

        public bool IsDisabled
        {
            get { return _isDisabled; }
            set
            {
                if (_isDisabled == value) return;
                _isDisabled = value;
                Raise("IsDisabled");
                Raise("StatusText");
                Raise("ActionText");
                Raise("StatusBackground");
                Raise("StatusForeground");
            }
        }

        /// <summary>该应用已从手机上移除，但安装文件仍在，可以恢复。</summary>
        public bool IsUninstalled
        {
            get { return _isUninstalled; }
            set
            {
                if (_isUninstalled == value) return;
                _isUninstalled = value;
                Raise("IsUninstalled");
                Raise("IsInstalled");
                Raise("StatusText");
                Raise("ActionText");
                Raise("StatusBackground");
                Raise("StatusForeground");
            }
        }

        /// <summary>是否处于已安装状态（未卸载），用于控制"卸载"按钮的显示。</summary>
        public bool IsInstalled
        {
            get { return !_isUninstalled; }
        }

        public string StatusText
        {
            get
            {
                if (_isUninstalled) return L.Get("S0958");
                return _isDisabled ? L.Get("S0959") : L.Get("S0960");
            }
        }

        public string ActionText
        {
            get
            {
                if (_isUninstalled) return L.Get("S0961");
                return _isDisabled ? L.Get("S0274") : L.Get("S0272");
            }
        }

        public Brush StatusBackground
        {
            get
            {
                if (_isUninstalled) return UninstalledBackground;
                return _isDisabled ? DisabledBackground : EnabledBackground;
            }
        }

        public Brush StatusForeground
        {
            get
            {
                if (_isUninstalled) return UninstalledForeground;
                return _isDisabled ? DisabledForeground : EnabledForeground;
            }
        }

        /// <summary>该行正在执行命令，按钮暂时禁用。</summary>
        public bool IsBusy
        {
            get { return _isBusy; }
            set
            {
                if (_isBusy == value) return;
                _isBusy = value;
                Raise("IsBusy");
                Raise("IsNotBusy");
            }
        }

        public bool IsNotBusy
        {
            get { return !_isBusy; }
        }

        /// <summary>批量操作选择状态；放在模型里，不受列表虚拟化容器回收影响。</summary>
        public bool IsSelected
        {
            get { return _isSelected; }
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                Raise("IsSelected");
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private void Raise(string propertyName)
        {
            PropertyChangedEventHandler handler = PropertyChanged;
            if (handler != null)
            {
                handler(this, new PropertyChangedEventArgs(propertyName));
            }
        }

        private static Brush CreateBrush(byte r, byte g, byte b)
        {
            SolidColorBrush brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private static Brush[] CreateAvatarBrushes()
        {
            return new[]
            {
                CreateBrush(0x60, 0xA5, 0xFA),
                CreateBrush(0x34, 0xD3, 0x99),
                CreateBrush(0xFB, 0x92, 0x3C),
                CreateBrush(0xA7, 0x8B, 0xFA),
                CreateBrush(0xF4, 0x72, 0xB6),
                CreateBrush(0x38, 0xBD, 0xF8),
                CreateBrush(0xFB, 0x71, 0x85),
                CreateBrush(0x2D, 0xD4, 0xBF)
            };
        }
    }
}
