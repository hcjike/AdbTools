using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows.Media;

namespace AdbTools.bean
{
    /// <summary>APK 安装列表中每一行的状态。</summary>
    public enum ApkInstallState
    {
        Pending,
        Unselected,
        Installing,
        Success,
        Failed,
        PartiallyFailed,
        Skipped
    }

    /// <summary>某个设备对一个应用的安装结果，用于状态标签悬停卡片逐设备展示。</summary>
    public sealed class ApkInstallDeviceResult
    {
        public string DeviceName { get; set; }
        public string StatusText { get; set; }
        public string Message { get; set; }

        /// <summary>与语言无关的状态键，供 XAML DataTrigger 匹配（不绑定本地化文本）。</summary>
        public string StatusKey
        {
            get
            {
                if (StatusText == L.Get("S0202")) return "Success";
                if (StatusText == L.Get("S0203")) return "Failed";
                if (StatusText == L.Get("S0204")) return "PartiallyFailed";
                if (StatusText == L.Get("S0205")) return "Installing";
                if (StatusText == L.Get("S0016")) return "Skip";
                return "Unknown";
            }
        }

        public string DisplayLine
        {
            get
            {
                string suffix = string.IsNullOrWhiteSpace(Message) ? string.Empty : "：" + Message;
                return DeviceName + "：" + StatusText + suffix;
            }
        }
    }

    /// <summary>安装列表中的单个 APK：解析信息、勾选状态与安装结果。</summary>
    public sealed class ApkInstallItem : INotifyPropertyChanged
    {
        private static readonly Brush[] AvatarBrushes =
        {
            CreateBrush(0x60, 0xA5, 0xFA),
            CreateBrush(0x34, 0xD3, 0x99),
            CreateBrush(0xF5, 0x9E, 0x0B),
            CreateBrush(0xA7, 0x8B, 0xFA),
            CreateBrush(0xF4, 0x72, 0xB0),
            CreateBrush(0x0E, 0xA5, 0xE9)
        };

        // 版本类型徽标：正式版绿、Debug 紫、测试包橙
        private static readonly Brush ReleaseBadgeBackground = CreateBrush(0xDC, 0xFC, 0xE7);
        private static readonly Brush ReleaseBadgeForeground = CreateBrush(0x16, 0x65, 0x34);
        private static readonly Brush DebugBadgeBackground = CreateBrush(0xED, 0xE9, 0xFE);
        private static readonly Brush DebugBadgeForeground = CreateBrush(0x6D, 0x28, 0xD9);
        private static readonly Brush TestBadgeBackground = CreateBrush(0xFF, 0xED, 0xD5);
        private static readonly Brush TestBadgeForeground = CreateBrush(0xC2, 0x41, 0x0C);

        private string _label;
        private string _packageName;
        private string _versionName;
        private int _minSdkVersion;
        private string _sizeText;
        private bool _isSelected = true;
        private bool _selectionEnabled = true;
        private string _parseState = L.Get("S0946");
        private bool _isDebug;
        private bool _isTestOnly;
        private ApkInstallState _installState = ApkInstallState.Pending;
        private string _errorText;
        private string _resultDetails;
        private readonly ObservableCollection<ApkInstallDeviceResult> _deviceResults =
            new ObservableCollection<ApkInstallDeviceResult>();
        private bool _sdkIncompatible;
        private string _sdkErrorText;
        private ImageSource _icon;

        public ApkInstallItem(string filePath, string sizeText)
        {
            FilePath = filePath;
            _sizeText = sizeText;
            _label = Path.GetFileName(filePath);
        }

        public string FilePath { get; }

        /// <summary>
        /// split 安装包（.apks / .xapk）解出的 APK 列表；null 表示普通单 APK。
        /// 由解析阶段填充，安装时改走 install-multiple。
        /// </summary>
        public string[] SplitApkPaths { get; set; }

        /// <summary>split 包的解包目录，窗口关闭时整体删除。</summary>
        public string SplitDirectory { get; set; }

        public string Label
        {
            get { return _label; }
            set { Set(ref _label, value, nameof(Label)); }
        }

        public string PackageName
        {
            get { return _packageName; }
            set { Set(ref _packageName, value, nameof(PackageName)); }
        }

        /// <summary>从安装包读取的最低 SDK 版本；0 表示未读到。</summary>
        public int MinSdkVersion
        {
            get { return _minSdkVersion; }
            set { Set(ref _minSdkVersion, value, nameof(MinSdkVersion)); }
        }

        /// <summary>从安装包读取的版本名（versionName）；null 表示未读到。</summary>
        public string VersionName
        {
            get { return _versionName; }
            set { Set(ref _versionName, value, nameof(VersionName)); }
        }

        /// <summary>徽标显示用版本文本，读不到时显示占位符。</summary>
        public string VersionText
        {
            get { return string.IsNullOrWhiteSpace(_versionName) ? L.Get("S0944") : _versionName.Trim(); }
        }

        public string MinSdkText
        {
            get { return _minSdkVersion > 0 ? _minSdkVersion.ToString(System.Globalization.CultureInfo.InvariantCulture) : L.Get("S0944"); }
        }

        /// <summary>最低 SDK 高于当前设备，不兼容不可安装。</summary>
        public bool SdkIncompatible
        {
            get { return _sdkIncompatible; }
            set { Set(ref _sdkIncompatible, value, nameof(SdkIncompatible)); }
        }

        /// <summary>状态 chip 显示文本：SDK 不兼容时优先显示「不兼容」。</summary>
        public string SdkIncompatibleText => _sdkIncompatible ? L.Get("S0209") : InstallStateText;

        /// <summary>SDK 不兼容的具体原因，用于列表和提示。</summary>
        public string SdkErrorText
        {
            get { return _sdkErrorText; }
            set { Set(ref _sdkErrorText, value, nameof(SdkErrorText)); }
        }

        /// <summary>状态 chip 是否有可展示的错误（安装失败或 SDK 不兼容）。</summary>
        public bool HasDisplayError
        {
            get { return HasError || _sdkIncompatible; }
        }

        /// <summary>直接从 APK 读取到内存的图标；不缓存、不落盘。</summary>
        public ImageSource Icon
        {
            get { return _icon; }
            set
            {
                if (ReferenceEquals(_icon, value)) return;
                _icon = value;
                Raise(nameof(Icon));
                Raise(nameof(HasIcon));
                Raise(nameof(NoIcon));
                Raise(nameof(IconBackground));
            }
        }

        public Brush IconBackground
        {
            get { return _icon == null ? AvatarBrush : null; }
        }

        public bool HasIcon { get { return _icon != null; } }

        public bool NoIcon { get { return _icon == null; } }

        /// <summary>占位字符：优先应用名首字，未解析出名称时取包名首字母。</summary>
        public string Initial
        {
            get
            {
                string source = !string.IsNullOrWhiteSpace(_label) ? _label.Trim() : _packageName;
                if (string.IsNullOrWhiteSpace(source)) source = Path.GetFileNameWithoutExtension(FilePath);
                return string.IsNullOrEmpty(source) ? "?" : source.Substring(0, 1).ToUpperInvariant();
            }
        }

        /// <summary>按包名生成固定占位色，避免不同应用颜色乱跳。</summary>
        public Brush AvatarBrush
        {
            get
            {
                string source = string.IsNullOrEmpty(_packageName) ? FilePath : _packageName;
                int hash = 0;
                foreach (char c in source)
                {
                    hash = (hash * 31 + c) & 0x7FFFFFFF;
                }
                return AvatarBrushes[hash % AvatarBrushes.Length];
            }
        }

        public string SizeText
        {
            get { return _sizeText; }
            set { Set(ref _sizeText, value, nameof(SizeText)); }
        }

        public bool IsSelected
        {
            get { return _isSelected; }
            set { Set(ref _isSelected, value, nameof(IsSelected)); }
        }

        /// <summary>开始安装后禁止再修改勾选状态。</summary>
        public bool SelectionEnabled
        {
            get { return _selectionEnabled; }
            set { Set(ref _selectionEnabled, value, nameof(SelectionEnabled)); }
        }

        public string ParseState
        {
            get { return _parseState; }
            set { Set(ref _parseState, value, nameof(ParseState)); }
        }

        /// <summary>manifest 声明了 debuggable，安装后可以用 run-as 访问私有目录。</summary>
        public bool IsDebug
        {
            get { return _isDebug; }
            set { Set(ref _isDebug, value, nameof(IsDebug)); }
        }

        /// <summary>manifest 声明了 testOnly，安装时通常需要加 -t。</summary>
        public bool IsTestOnly
        {
            get { return _isTestOnly; }
            set { Set(ref _isTestOnly, value, nameof(IsTestOnly)); }
        }

        /// <summary>版本类型徽标文案：测试包优先于 Debug，都没有就是正式版。</summary>
        public string BuildTypeText
        {
            get
            {
                if (_isTestOnly) return L.Get("S0947");
                return _isDebug ? "Debug" : L.Get("S0948");
            }
        }

        public Brush BuildTypeBackground
        {
            get
            {
                if (_isTestOnly) return TestBadgeBackground;
                return _isDebug ? DebugBadgeBackground : ReleaseBadgeBackground;
            }
        }

        public Brush BuildTypeForeground
        {
            get
            {
                if (_isTestOnly) return TestBadgeForeground;
                return _isDebug ? DebugBadgeForeground : ReleaseBadgeForeground;
            }
        }

        public string BuildTypeToolTip
        {
            get
            {
                if (_isTestOnly)
                {
                    return L.Get("S0949")
                        + L.Get("S0950");
                }

                if (_isDebug)
                {
                    return L.Get("S0951")
                        + L.Get("S0952");
                }

                return L.Get("S0953")
                    + L.Get("S0954");
            }
        }

        public ApkInstallState InstallState
        {
            get { return _installState; }
            set
            {
                if (_installState == value) return;
                _installState = value;
                Raise(nameof(InstallState));
                Raise(nameof(InstallStateText));
                Raise(nameof(SdkIncompatibleText));
            }
        }

        public string InstallStateText
        {
            get
            {
                switch (_installState)
                {
                    case ApkInstallState.Unselected: return L.Get("S0208");
                    case ApkInstallState.Installing: return L.Get("S0205");
                    case ApkInstallState.Success: return L.Get("S0202");
                    case ApkInstallState.Failed: return L.Get("S0203");
                    case ApkInstallState.PartiallyFailed: return L.Get("S0204");
                    case ApkInstallState.Skipped: return L.Get("S0016");
                    default: return L.Get("S0955");
                }
            }
        }

        public string ErrorText
        {
            get { return _errorText; }
            set { Set(ref _errorText, value, nameof(ErrorText)); }
        }

        /// <summary>每台设备的安装结果，悬停状态 chip 时展示。</summary>
        public string ResultDetails
        {
            get { return _resultDetails; }
            set { Set(ref _resultDetails, value, nameof(ResultDetails)); }
        }

        /// <summary>按设备拆分的安装结果，悬停卡片逐条展示。</summary>
        public ObservableCollection<ApkInstallDeviceResult> DeviceResults
        {
            get { return _deviceResults; }
        }

        /// <summary>替换逐设备结果，并同步生成纯文本供日志/详情复制。</summary>
        public void SetDeviceResults(IEnumerable<ApkInstallDeviceResult> results)
        {
            _deviceResults.Clear();
            if (results != null)
            {
                foreach (ApkInstallDeviceResult result in results)
                {
                    if (result != null) _deviceResults.Add(result);
                }
            }

            ResultDetails = string.Join("\r\n", _deviceResults.Select(r => r.DisplayLine));
            Raise(nameof(HasDeviceResults));
            Raise(nameof(HasStatusTip));
        }

        public bool HasError
        {
            get { return !string.IsNullOrWhiteSpace(_errorText); }
        }

        public bool HasResultDetails
        {
            get { return _deviceResults.Count > 0 || !string.IsNullOrWhiteSpace(_resultDetails); }
        }

        public bool HasDeviceResults
        {
            get { return _deviceResults.Count > 0; }
        }

        /// <summary>状态 chip 是否需要悬停提示（失败原因或逐设备结果）。</summary>
        public bool HasStatusTip
        {
            get { return HasResultDetails || HasDisplayError; }
        }

        /// <summary>用于统计文案：优先应用名，失败时回退文件名。</summary>
        public string DisplayName
        {
            get { return string.IsNullOrWhiteSpace(_label) ? Path.GetFileName(FilePath) : _label; }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private void Set<T>(ref T field, T value, string propertyName)
        {
            if (Equals(field, value)) return;
            field = value;
            Raise(propertyName);

            if (propertyName == nameof(Label))
            {
                Raise(nameof(DisplayName));
                Raise(nameof(Initial));
            }
            else if (propertyName == nameof(PackageName))
            {
                Raise(nameof(Initial));
                Raise(nameof(AvatarBrush));
            }
            else if (propertyName == nameof(MinSdkVersion))
            {
                Raise(nameof(MinSdkText));
            }
            else if (propertyName == nameof(VersionName))
            {
                Raise(nameof(VersionText));
            }
            else if (propertyName == nameof(IsDebug) || propertyName == nameof(IsTestOnly))
            {
                Raise(nameof(BuildTypeText));
                Raise(nameof(BuildTypeBackground));
                Raise(nameof(BuildTypeForeground));
                Raise(nameof(BuildTypeToolTip));
            }
            else if (propertyName == nameof(ErrorText))
            {
                Raise(nameof(HasError));
                Raise(nameof(HasDisplayError));
                Raise(nameof(HasStatusTip));
            }
            else if (propertyName == nameof(ResultDetails))
            {
                Raise(nameof(HasResultDetails));
                Raise(nameof(HasStatusTip));
            }
            else if (propertyName == nameof(SdkIncompatible))
            {
                Raise(nameof(HasDisplayError));
                Raise(nameof(HasStatusTip));
                Raise(nameof(SdkIncompatibleText));
            }
        }

        private void Raise(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        private static Brush CreateBrush(byte r, byte g, byte b)
        {
            SolidColorBrush brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }
}
