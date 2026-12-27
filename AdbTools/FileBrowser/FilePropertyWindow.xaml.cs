using AdbTools.Common;
using AdbTools.bean;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace AdbTools.FileBrowser
{
    /// <summary>属性窗口里的一行“字段名 / 字段值”。</summary>
    public sealed class PropertyField
    {
        public string Label { get; set; }
        public string Value { get; set; }
    }

    /// <summary>多选明细列表的一行，大小与权限状态在后台统计完成后异步刷新。</summary>
    public sealed class PropertyDetailRow : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        internal PropertyTarget Target { get; set; }
        public string Name { get; set; }
        public string FullPath { get; set; }
        public string TypeText { get; set; }
        public ImageSource Icon { get; set; }

        private string _sizeText = L.Get("S0695");
        public string SizeText
        {
            get { return _sizeText; }
            set
            {
                if (string.Equals(_sizeText, value, StringComparison.Ordinal)) return;
                _sizeText = value;
                Raise("SizeText");
            }
        }

        private string _stateText = L.Get("S1346");
        public string StateText
        {
            get { return _stateText; }
            set
            {
                if (string.Equals(_stateText, value, StringComparison.Ordinal)) return;
                _stateText = value;
                Raise("StateText");
            }
        }

        private Brush _stateBrush = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
        public Brush StateBrush
        {
            get { return _stateBrush; }
            set
            {
                if (ReferenceEquals(_stateBrush, value)) return;
                _stateBrush = value;
                Raise("StateBrush");
            }
        }

        private void Raise(string name)
        {
            PropertyChangedEventHandler handler = PropertyChanged;
            if (handler != null) handler(this, new PropertyChangedEventArgs(name));
        }
    }

    /// <summary>选中条目的不可变快照，属性窗口打开后不受文件列表刷新影响。</summary>
    internal sealed class PropertyTarget
    {
        public string Name { get; set; }
        public string DisplayName { get; set; }
        public string FullPath { get; set; }
        public string ParentPath { get; set; }
        public string TypeText { get; set; }
        public string LinkTarget { get; set; }
        public bool? LinkTargetIsDirectory { get; set; }
        public string Owner { get; set; }
        public string Group { get; set; }
        public string Permissions { get; set; }
        public int LinkCount { get; set; }
        public long Size { get; set; }
        public DateTime Modified { get; set; }
        public ImageSource Icon { get; set; }

        public bool IsDirectory { get; set; }
        public bool IsLink { get; set; }
        public bool IsAppEntry { get; set; }
        public bool IsAppDataFolder { get; set; }
        public bool Accessible { get; set; }
        public bool CanRunAs { get; set; }
        public bool ShouldStat { get; set; }

        public string AppLabel { get; set; }
        public string Package { get; set; }
        public string IdentityPackage { get; set; }

        public bool? CanWrite { get; set; }
        public DeviceTreeStats Stats { get; set; }
        public bool StatDone { get; set; }
        public string StatError { get; set; }
    }

    /// <summary>
    /// 文件 / 文件夹属性窗口：支持单选与任意多选组合，展示权限、所有者、修改时间、分区容量等基础信息，
    /// 文件夹与多选在后台异步统计逻辑大小、磁盘占用和递归数量，可取消、可复制为文本。
    /// </summary>
    public partial class FilePropertyWindow : Window
    {
        private static readonly Brush BrushWrite = Freeze(Color.FromRgb(0xEC, 0xFD, 0xF5));
        private static readonly Brush BorderWrite = Freeze(Color.FromRgb(0xA7, 0xF3, 0xD0));
        private static readonly Brush TextWrite = Freeze(Color.FromRgb(0x04, 0x78, 0x57));
        private static readonly Brush BrushRead = Freeze(Color.FromRgb(0xFF, 0xF7, 0xED));
        private static readonly Brush BorderRead = Freeze(Color.FromRgb(0xFE, 0xD7, 0xAA));
        private static readonly Brush TextRead = Freeze(Color.FromRgb(0xB4, 0x53, 0x09));
        private static readonly Brush BrushMix = Freeze(Color.FromRgb(0xF5, 0xF3, 0xFF));
        private static readonly Brush BorderMix = Freeze(Color.FromRgb(0xDD, 0xD6, 0xFE));
        private static readonly Brush TextMix = Freeze(Color.FromRgb(0x6D, 0x28, 0xD9));
        private static readonly Brush BrushUnknown = Freeze(Color.FromRgb(0xF1, 0xF5, 0xF9));
        private static readonly Brush BorderUnknown = Freeze(Color.FromRgb(0xCB, 0xD5, 0xE1));
        private static readonly Brush TextUnknown = Freeze(Color.FromRgb(0x64, 0x74, 0x8B));
        private static readonly Brush BrushDenied = Freeze(Color.FromRgb(0xFE, 0xF2, 0xF2));
        private static readonly Brush BorderDenied = Freeze(Color.FromRgb(0xFE, 0xCA, 0xCA));
        private static readonly Brush TextDenied = Freeze(Color.FromRgb(0xB9, 0x1C, 0x1C));

        private sealed class WriteView
        {
            public string Label;
            public Brush Background;
            public Brush Border;
            public Brush Foreground;
        }

        private readonly DeviceFileService _service;
        private readonly List<PropertyTarget> _targets;
        private readonly bool _multi;
        private readonly string _originFolder;
        private readonly bool _inPackageList;
        private readonly string _deviceName;

        /// <summary>标题栏设备图标的数据源：设备类型轮廓与 ROOT 角标取自该设备。</summary>
        public Device DeviceBadge { get; set; }

        private readonly ObservableCollection<PropertyField> _fields = new ObservableCollection<PropertyField>();
        private readonly ObservableCollection<PropertyField> _statFields = new ObservableCollection<PropertyField>();
        private readonly ObservableCollection<PropertyDetailRow> _rows = new ObservableCollection<PropertyDetailRow>();
        private readonly Dictionary<PropertyTarget, PropertyDetailRow> _rowMap =
            new Dictionary<PropertyTarget, PropertyDetailRow>();
        private readonly List<PropertyTarget> _statCandidates = new List<PropertyTarget>();

        private bool _closed;
        private bool _loaded;
        private volatile int _scanVersion;
        private bool _scanning;
        private int _scanQueueCount;
        private int _scanDone;
        private int _scanFailed;

        private DeviceVolumeInfo _volume;
        private bool _volumeQueried;
        private string _volumeError;
        private string _resolvedLink;

        private bool _checksumQueried;
        private FileChecksumResult _checksum;
        private string _checksumError;

        private bool _securityQueried;
        private FileSecurityInfo _securityInfo;
        private string _securityError;

        private string _baseFooter = string.Empty;
        private DispatcherTimer _footerTimer;

        internal FilePropertyWindow(DeviceFileService service, IList<DeviceFileEntry> entries,
            string originFolder, bool inPackageList, string runAsPackage, bool rootShell, string deviceName,
            Device device = null)
        {
            InitializeComponent();

            DeviceBadge = device;

            // 必须在 SourceInitialized 之前注册，否则拿不到窗口句柄，边缘缩放会失效
            CustomWindowHelper.EnableCustomChrome(this, chromeRoot, chromeContent, titleBar,
                enableResize: true, shadowMargin: 16, cornerRadius: 10);
            CustomWindowHelper.EnableTitleBarDrag(this, titleBar);
            CustomWindowHelper.EnableMinimize(this, windowMinButton);
            CustomWindowHelper.EnableMaximize(this, windowMaxButton, maximizeIcon, restoreIcon);

            _service = service;
            _originFolder = originFolder ?? "/";
            _inPackageList = inPackageList;
            _deviceName = deviceName ?? string.Empty;
            deviceText.Text = _deviceName;

            _targets = new List<PropertyTarget>();
            if (entries != null)
            {
                foreach (DeviceFileEntry entry in entries)
                {
                    if (entry == null) continue;
                    _targets.Add(BuildTarget(entry, runAsPackage, rootShell));
                }
            }
            _multi = _targets.Count > 1;

            foreach (PropertyTarget target in _targets)
            {
                if (target.ShouldStat) _statCandidates.Add(target);
            }

            basicFields.ItemsSource = _fields;
            statFields.ItemsSource = _statFields;
            detailList.ItemsSource = _rows;

            _footerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2400) };
            _footerTimer.Tick += (s, e) =>
            {
                _footerTimer.Stop();
                footerStatus.Text = _baseFooter;
            };

            WindowTitle = L.Get("S0120");
            SetupHero();
            SetupDetailRows();
            RefreshBasicFields();
            UpdateStatsUi();
        }

        public string WindowTitle { get; private set; }

        private static Brush Freeze(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private PropertyTarget BuildTarget(DeviceFileEntry entry, string runAsPackage, bool rootShell)
        {
            bool isApp = !string.IsNullOrEmpty(entry.Package);
            string fullPath = isApp ? "/data/data/" + entry.Package : entry.FullPath;
            string parent = isApp ? "/data/data" : ParentPathOf(fullPath);
            string appLabel = entry.AppLabel;
            string displayName = isApp && !string.IsNullOrEmpty(appLabel) ? appLabel : entry.Name;

            var target = new PropertyTarget
            {
                Name = entry.Name,
                DisplayName = displayName,
                FullPath = fullPath,
                ParentPath = parent,
                LinkTarget = entry.LinkTarget,
                LinkTargetIsDirectory = entry.LinkTargetIsDirectory,
                Owner = entry.Owner,
                Group = entry.Group,
                Permissions = entry.Permissions,
                LinkCount = entry.LinkCount,
                Size = entry.Size,
                Modified = entry.Modified,
                Icon = entry.Icon,
                IsDirectory = entry.IsDirectory,
                IsLink = isApp ? false : entry.IsLink,
                IsAppEntry = isApp,
                Accessible = isApp ? entry.CanOpen : true,
                CanRunAs = entry.CanRunAs,
                AppLabel = appLabel,
                Package = isApp ? entry.Package : entry.PackageHint,
                IdentityPackage = isApp
                    ? (entry.CanOpen && !rootShell ? entry.Package : null)
                    : runAsPackage
            };

            target.IsAppDataFolder = !isApp && IsAppDataFolderPath(fullPath, entry.PackageHint);
            target.ShouldStat = (target.IsDirectory && !target.IsLink) || isApp;

            if (isApp)
            {
                target.TypeText = L.Get("S1347");
            }
            else if (target.IsLink)
            {
                target.TypeText = target.LinkTargetIsDirectory == true ? L.Get("S1348")
                    : target.LinkTargetIsDirectory == false ? L.Get("S1349")
                        : L.Get("S1350");
            }
            else if (target.IsDirectory)
            {
                target.TypeText = target.IsAppDataFolder ? L.Get("S1351") : L.Get("S0069");
            }
            else
            {
                target.TypeText = DescribeFileType(entry.Name);
            }

            return target;
        }

        private static bool IsAppDataFolderPath(string path, string packageHint)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(packageHint)) return false;
            string normalized = DeviceFileService.Normalize(path);
            string parent = ParentPathOf(normalized);
            return string.Equals(parent, "/data/data", StringComparison.Ordinal)
                || parent.EndsWith("/Android/data", StringComparison.Ordinal)
                || parent.EndsWith("/Android/obb", StringComparison.Ordinal)
                || string.Equals(parent, "/data/user/0", StringComparison.Ordinal);
        }

        private static string DescribeFileType(string name)
        {
            string ext = Path.GetExtension(name ?? string.Empty).TrimStart('.');
            string upper = ext.ToUpperInvariant();
            string kind = FileIcons.DescribeFileKind(name);
            if (upper.Length > 0 && !string.Equals(kind, "文件", StringComparison.Ordinal))
            {
                return kind + " · " + upper;
            }
            return upper.Length > 0 ? upper + " " + L.Get("S0694") : kind;
        }

        private static string ParentPathOf(string path)
        {
            string normalized = DeviceFileService.Normalize(path);
            int index = normalized.LastIndexOf('/');
            if (index <= 0) return "/";
            return normalized.Substring(0, index);
        }

        private static string FormatDateTime(DateTime value)
        {
            return value == DateTime.MinValue ? "-" : value.ToString("yyyy-MM-dd HH:mm");
        }

        private static string FormatExact(long bytes)
        {
            return bytes.ToString("N0", CultureInfo.InvariantCulture);
        }

        private static string FormatOptional(string value)
        {
            return string.IsNullOrEmpty(value) ? "-" : value;
        }

        private static string FormatPermissions(PropertyTarget target)
        {
            string perm = target.Permissions;
            if (string.IsNullOrEmpty(perm)) return "-";
            string octal = ToOctal(perm);
            return string.IsNullOrEmpty(octal) ? perm : perm + " · " + octal;
        }

        /// <summary>把 rwxr-xr-x 这类 ls 权限串转成四位八进制；含 setuid、setgid、sticky 位。</summary>
        private static string ToOctal(string permissions)
        {
            string p = permissions.Trim();
            if (p.Length < 9) return null;
            int mode = 0;
            if (p[0] == 'r') mode |= 0400;
            if (p[1] == 'w') mode |= 0200;
            if (p[2] == 'x' || p[2] == 's') mode |= 0100;
            if (p[2] == 's' || p[2] == 'S') mode |= 04000;
            if (p[3] == 'r') mode |= 0040;
            if (p[4] == 'w') mode |= 0020;
            if (p[5] == 'x' || p[5] == 's') mode |= 0010;
            if (p[5] == 's' || p[5] == 'S') mode |= 02000;
            if (p[6] == 'r') mode |= 0004;
            if (p[7] == 'w') mode |= 0002;
            if (p[8] == 'x' || p[8] == 't') mode |= 0001;
            if (p[8] == 't' || p[8] == 'T') mode |= 01000;
            return Convert.ToString(mode, 8).PadLeft(4, '0');
        }

        private void SetupHero()
        {
            titleText.Text = L.Get("S0120");
            if (_targets.Count == 0)
            {
                heroName.Text = L.Get("S1352");
                heroPath.Text = string.Empty;
                writeBadgeText.Text = L.Get("S0944");
                return;
            }

            PropertyTarget first = _targets[0];
            ImageSource icon = first.Icon ?? FileIcons.Get("", true, false, false);
            heroIcon.Source = icon;

            if (_multi)
            {
                heroName.Text = L.Get("S1291") + " " + _targets.Count + " " + L.Get("S0704");
                heroPath.Text = LocationSummary();
                heroCountBadge.Visibility = Visibility.Visible;
                heroCountText.Text = _targets.Count > 99 ? "99+" : _targets.Count.ToString(CultureInfo.InvariantCulture);

                int files = _targets.Count(t => !t.IsDirectory && !t.IsLink && !t.IsAppEntry);
                int folders = _targets.Count(t => (t.IsDirectory && !t.IsLink) || t.IsAppEntry);
                int links = _targets.Count(t => t.IsLink);
                var parts = new List<string>();
                if (files > 0) parts.Add(" " + L.Get("S0694") + files);
                if (folders > 0) parts.Add(L.Get("S0069") + folders);
                if (links > 0) parts.Add(L.Get("S1350") + links);
                countBadgeText.Text = parts.Count > 0 ? string.Join(" · ", parts) : _targets.Count + L.Get("S0704");
                countBadge.Visibility = Visibility.Visible;
                typeBadgeText.Text = L.Get("S1353");
            }
            else
            {
                heroName.Text = first.DisplayName;
                heroPath.Text = first.FullPath;
                heroCountBadge.Visibility = Visibility.Collapsed;
                countBadge.Visibility = Visibility.Collapsed;
                typeBadgeText.Text = first.TypeText;
            }
            heroName.ToolTip = heroName.Text;
            heroPath.ToolTip = heroPath.Text;

            bool allApp = _targets.All(t => t.IsAppEntry);
            bool anyApp = _targets.Any(t => t.IsAppEntry || t.IsAppDataFolder) && !_multi;
            if (allApp && _multi)
            {
                appBadgeText.Text = L.Get("S1354") + " " + _targets.Count;
                appBadge.Visibility = Visibility.Visible;
            }
            else if (anyApp)
            {
                PropertyTarget appTarget = _targets.FirstOrDefault(t => t.IsAppEntry || t.IsAppDataFolder);
                string label = appTarget != null && !string.IsNullOrEmpty(appTarget.AppLabel)
                    ? appTarget.AppLabel
                    : (!string.IsNullOrEmpty(first.Package) ? first.Package : L.Get("S1355") + " ");
                appBadgeText.Text = L.Get("S1356") + label;
                appBadge.Visibility = Visibility.Visible;
            }
            else
            {
                appBadge.Visibility = Visibility.Collapsed;
            }

            UpdateWriteBadge();
        }

        private string LocationSummary()
        {
            if (_targets.Count == 0) return _originFolder;
            bool allApp = _targets.All(t => t.IsAppEntry);
            if (allApp) return L.Get("S2557");
            string firstParent = _targets[0].ParentPath;
            if (_targets.All(t => string.Equals(t.ParentPath, firstParent, StringComparison.Ordinal)))
            {
                return firstParent;
            }
            return !string.IsNullOrEmpty(_originFolder) ? _originFolder : L.Get("S1357");
        }

        private void UpdateWriteBadge()
        {
            WriteView view = EvaluateWrite();
            writeBadgeText.Text = view.Label;
            writeBadge.Background = view.Background;
            writeBadge.BorderBrush = view.Border;
            writeBadgeText.Foreground = view.Foreground;
        }

        private WriteView EvaluateWrite()
        {
            List<PropertyTarget> accessible = _targets.Where(t => t.Accessible).ToList();
            if (_targets.Count == 0) return UnknownWrite(L.Get("S0944"));
            if (accessible.Count == 0) return DeniedWrite(L.Get("S1263"));

            List<PropertyTarget> known = accessible.Where(t => t.CanWrite.HasValue).ToList();
            if (known.Count == 0)
            {
                return UnknownWrite(_scanning ? L.Get("S1346") : L.Get("S0944"));
            }

            bool anyWrite = known.Any(t => t.CanWrite == true);
            bool anyRead = known.Any(t => t.CanWrite == false);
            if (anyWrite && !anyRead)
            {
                return known.Count == accessible.Count ? WriteWrite(L.Get("S0724")) : UnknownWrite(L.Get("S1358"));
            }
            if (!anyWrite && anyRead)
            {
                return known.Count == accessible.Count ? ReadWrite(L.Get("S0725")) : UnknownWrite(L.Get("S1359"));
            }
            return MixWrite(L.Get("S1358"));
        }

        private static WriteView WriteWrite(string label)
        {
            return new WriteView { Label = label, Background = BrushWrite, Border = BorderWrite, Foreground = TextWrite };
        }

        private static WriteView ReadWrite(string label)
        {
            return new WriteView { Label = label, Background = BrushRead, Border = BorderRead, Foreground = TextRead };
        }

        private static WriteView MixWrite(string label)
        {
            return new WriteView { Label = label, Background = BrushMix, Border = BorderMix, Foreground = TextMix };
        }

        private static WriteView UnknownWrite(string label)
        {
            return new WriteView { Label = label, Background = BrushUnknown, Border = BorderUnknown, Foreground = TextUnknown };
        }

        private static WriteView DeniedWrite(string label)
        {
            return new WriteView { Label = label, Background = BrushDenied, Border = BorderDenied, Foreground = TextDenied };
        }

        private string WriteDescription(PropertyTarget target)
        {
            if (!target.Accessible) return L.Get("S1360");
            if (target.CanWrite == true) return L.Get("S1361");
            if (target.CanWrite == false) return L.Get("S1362");
            return _scanning ? L.Get("S1346") : L.Get("S1363");
        }

        private void SetupDetailRows()
        {
            if (!_multi)
            {
                detailColumn.Width = new GridLength(0);
                detailPanel.Visibility = Visibility.Collapsed;
                UpdateCopyPathButton();
                return;
            }

            detailColumn.Width = new GridLength(332);
            detailPanel.Visibility = Visibility.Visible;
            detailTitleText.Text = L.Get("S1364") + " " + _targets.Count;

            foreach (PropertyTarget target in _targets)
            {
                var row = new PropertyDetailRow
                {
                    Target = target,
                    Name = target.DisplayName,
                    FullPath = target.FullPath,
                    TypeText = target.TypeText,
                    Icon = target.Icon,
                    SizeText = InitialSizeText(target),
                    StateText = InitialStateText(target),
                    StateBrush = InitialStateBrush(target)
                };
                _rows.Add(row);
                _rowMap[target] = row;
            }
            UpdateCopyPathButton();
        }

        private string InitialSizeText(PropertyTarget target)
        {
            if (!target.Accessible) return L.Get("S1263");
            if (target.IsLink || !target.ShouldStat) return DeviceFileEntry.FormatSize(target.Size);
            if (target.StatDone)
            {
                if (!string.IsNullOrEmpty(target.StatError) || target.Stats == null) return L.Get("S1365");
                return DeviceFileEntry.FormatSize(target.Stats.LogicalBytes)
                    + (target.Stats.Incomplete ? " " + L.Get("S1366") : string.Empty);
            }
            return _scanning ? L.Get("S0695") : (_loaded ? L.Get("S1050") : L.Get("S1367"));
        }

        private string InitialStateText(PropertyTarget target)
        {
            if (!target.Accessible) return L.Get("S1263");
            return L.Get("S1346");
        }

        private Brush InitialStateBrush(PropertyTarget target)
        {
            if (!target.Accessible) return TextDenied;
            return TextUnknown;
        }

        private void RefreshBasicFields()
        {
            _fields.Clear();
            if (_targets.Count == 0)
            {
                _fields.Add(new PropertyField { Label = L.Get("S1368"), Value = L.Get("S0769") });
                return;
            }

            if (_multi)
            {
                BuildMultiFields();
            }
            else
            {
                BuildSingleFields(_targets[0]);
            }
        }

        private void AddField(string label, string value)
        {
            _fields.Add(new PropertyField { Label = label, Value = string.IsNullOrEmpty(value) ? "-" : value });
        }

        private void BuildSingleFields(PropertyTarget target)
        {
            AddField(L.Get("S0064"), target.DisplayName);
            AddField(L.Get("S1231"), target.FullPath);
            AddField(L.Get("S1369"), target.ParentPath);
            AddField(L.Get("S0067"), target.TypeText);
            AddField(L.Get("S0077"), SizeTextFor(target));
            AddField(L.Get("S0089"), FormatDateTime(target.Modified));
            AddField(L.Get("S0130"), FormatPermissions(target));
            AddField(L.Get("S1370"), FormatOptional(target.Owner));
            AddField(L.Get("S1371"), FormatOptional(target.Group));
            AddField(L.Get("S1372"), target.LinkCount > 0 ? target.LinkCount.ToString(CultureInfo.InvariantCulture) : "-");
            AddField(L.Get("S1373"), WriteDescription(target));
            AddField(L.Get("S1374"), SecurityContextText());
            AddField(L.Get("S1375"), MountOptionsText());

            if (SupportsChecksum(target))
            {
                AddField("MD5", ChecksumFieldText(true));
                AddField("SHA-256", ChecksumFieldText(false));
            }

            if (_volume != null)
            {
                AddField(L.Get("S1376"), FormatOptional(_volume.Filesystem) + " " + L.Get("S1377") + " " + FormatOptional(_volume.MountPoint));
                AddField(L.Get("S1378"), FormatVolumeSpace(_volume));
            }
            else if (_volumeQueried)
            {
                AddField(L.Get("S1376"), L.Get("S1379") + FormatOptional(_volumeError) + "）");
                AddField(L.Get("S1378"), L.Get("S0944"));
            }
            else
            {
                AddField(L.Get("S1376"), L.Get("S1380"));
                AddField(L.Get("S1378"), L.Get("S1380"));
            }

            if (target.IsLink)
            {
                AddField(L.Get("S1381"), FormatOptional(target.LinkTarget));
                AddField(L.Get("S1382"), target.LinkTargetIsDirectory == true ? L.Get("S0069")
                    : target.LinkTargetIsDirectory == false ? L.Get("S0694") : L.Get("S0944"));
                AddField(L.Get("S1383"), !string.IsNullOrEmpty(_resolvedLink) ? _resolvedLink
                    : (_scanning ? L.Get("S1384") : L.Get("S1385")));
            }

            if (target.IsAppEntry || target.IsAppDataFolder)
            {
                AddField(L.Get("S1386"), FormatOptional(target.AppLabel));
                AddField(L.Get("S1387"), FormatOptional(target.Package));
                if (target.IsAppEntry)
                {
                    AddField(L.Get("S1388"), target.Accessible
                        ? (string.IsNullOrEmpty(target.IdentityPackage) ? L.Get("S1389") : L.Get("S1390"))
                        : L.Get("S1391"));
                    AddField(L.Get("S1392"), target.CanRunAs ? L.Get("S1393") : L.Get("S1394"));
                }
                else
                {
                    AddField(L.Get("S1395"), target.FullPath);
                }
            }
        }

        private void BuildMultiFields()
        {
            int files = _targets.Count(t => !t.IsDirectory && !t.IsLink && !t.IsAppEntry);
            int folders = _targets.Count(t => (t.IsDirectory && !t.IsLink) || t.IsAppEntry);
            int links = _targets.Count(t => t.IsLink);
            int apps = _targets.Count(t => t.IsAppEntry);
            var parts = new List<string>();
            if (files > 0) parts.Add(L.Get("S0694") + files + " " + L.Get("S1148"));
            if (folders > 0) parts.Add(L.Get("S0069") + folders + L.Get("S1148"));
            if (links > 0) parts.Add(L.Get("S1350") + links + L.Get("S1148"));
            if (apps > 0) parts.Add(L.Get("S1396") + apps + L.Get("S1148"));
            AddField(L.Get("S0140"), _targets.Count + L.Get("S0704") + (parts.Count > 0 ? " · " + string.Join("、", parts) : string.Empty));
            AddField(L.Get("S1397"), LocationSummary());

            DateTime min = _targets.Where(t => t.Modified != DateTime.MinValue).Select(t => t.Modified).DefaultIfEmpty(DateTime.MinValue).Min();
            DateTime max = _targets.Where(t => t.Modified != DateTime.MinValue).Select(t => t.Modified).DefaultIfEmpty(DateTime.MinValue).Max();
            AddField(L.Get("S0089"), min == DateTime.MinValue
                ? "-"
                : (min == max ? FormatDateTime(min) : FormatDateTime(min) + " " + L.Get("S1398") + " " + FormatDateTime(max)));

            List<string> perms = _targets.Select(t => FormatPermissions(t)).Distinct(StringComparer.Ordinal).ToList();
            AddField(L.Get("S0130"), perms.Count == 1 ? perms[0] : L.Get("S1399") + " " + perms.Count + " " + L.Get("S1400"));

            List<string> owners = _targets.Select(t => FormatOptional(t.Owner)).Distinct(StringComparer.Ordinal).ToList();
            AddField(L.Get("S1370"), owners.Count == 1 ? owners[0] : L.Get("S1401"));

            List<string> groups = _targets.Select(t => FormatOptional(t.Group)).Distinct(StringComparer.Ordinal).ToList();
            AddField(L.Get("S1371"), groups.Count == 1 ? groups[0] : L.Get("S1401"));

            WriteView write = EvaluateWrite();
            AddField(L.Get("S1373"), write.Label + (write.Label == "读写" ? " " + L.Get("S1402")
                : write.Label == "只读" ? L.Get("S1403")
                    : write.Label == "不可访问" ? L.Get("S1404") : string.Empty));

            if (_volume != null)
            {
                AddField(L.Get("S1376"), FormatOptional(_volume.Filesystem) + " " + L.Get("S1377") + " " + FormatOptional(_volume.MountPoint));
                AddField(L.Get("S1378"), FormatVolumeSpace(_volume));
            }
            else if (_volumeQueried)
            {
                AddField(L.Get("S1376"), L.Get("S1379") + FormatOptional(_volumeError) + "）");
                AddField(L.Get("S1378"), L.Get("S0944"));
            }
            else
            {
                AddField(L.Get("S1376"), L.Get("S1380"));
                AddField(L.Get("S1378"), L.Get("S1380"));
            }
        }

        private static string FormatVolumeSpace(DeviceVolumeInfo volume)
        {
            if (volume == null) return "-";
            double usedPercent = volume.TotalBytes > 0 ? volume.UsedBytes * 100.0 / volume.TotalBytes : 0;
            return DeviceFileEntry.FormatSize(volume.AvailableBytes) +  " " + L.Get("S2558")  + " "
                + DeviceFileEntry.FormatSize(volume.TotalBytes) + " " + L.Get("S1405") + " "
                + usedPercent.ToString("F1", CultureInfo.InvariantCulture) + "%";
        }

        /// <summary>校验和只针对单个普通文件；文件夹、符号链接与应用条目不算。</summary>
        private static bool SupportsChecksum(PropertyTarget target)
        {
            return target != null && !target.IsDirectory && !target.IsLink && !target.IsAppEntry;
        }

        private string ChecksumFieldText(bool md5)
        {
            if (!_checksumQueried)
            {
                return _scanning ? L.Get("S1406") : (_loaded ? L.Get("S1407") : L.Get("S1408"));
            }
            if (_checksum == null)
            {
                return string.IsNullOrEmpty(_checksumError)
                    ? L.Get("S1409")
                    : L.Get("S1410") + _checksumError;
            }

            string value = md5 ? _checksum.Md5 : _checksum.Sha256;
            if (!string.IsNullOrEmpty(value)) return value;

            string reason = md5 ? _checksum.Md5Error : _checksum.Sha256Error;
            return string.IsNullOrEmpty(reason) ? L.Get("S1409") : L.Get("S1410") + reason;
        }

        private string SecurityContextText()
        {
            if (!_securityQueried)
            {
                return _scanning ? L.Get("S1380") : (_loaded ? L.Get("S1411") : L.Get("S1412"));
            }
            if (_securityInfo != null && !string.IsNullOrEmpty(_securityInfo.SelinuxContext))
            {
                return _securityInfo.SelinuxContext;
            }
            return string.IsNullOrEmpty(_securityError) ? L.Get("S0944") : L.Get("S1413") + _securityError;
        }

        private string MountOptionsText()
        {
            if (!_securityQueried)
            {
                return _scanning ? L.Get("S1380") : (_loaded ? L.Get("S1411") : L.Get("S1412"));
            }
            if (_securityInfo == null || string.IsNullOrEmpty(_securityInfo.MountOptions))
            {
                return string.IsNullOrEmpty(_securityError) ? L.Get("S0944") : L.Get("S1413") + _securityError;
            }

            string options = _securityInfo.MountOptions;
            string[] parts = options.Split(',');
            string suffix = string.Empty;
            if (Array.IndexOf(parts, "ro") >= 0) suffix += " " + L.Get("S2590");
            if (Array.IndexOf(parts, "noexec") >= 0) suffix += " " + L.Get("S2591");
            return options + suffix;
        }

        private string SizeTextFor(PropertyTarget target)
        {
            if (!target.Accessible) return L.Get("S1263");
            if (target.IsLink)
            {
                return DeviceFileEntry.FormatSize(target.Size) + " " + L.Get("S1414");
            }
            if (!target.ShouldStat)
            {
                return DeviceFileEntry.FormatSize(target.Size) + "（" + FormatExact(target.Size) + " " + L.Get("S0751");
            }

            if (target.StatDone)
            {
                if (!string.IsNullOrEmpty(target.StatError) || target.Stats == null)
                {
                    return L.Get("S1365") + (string.IsNullOrEmpty(target.StatError) ? string.Empty : "：" + target.StatError);
                }
                return DeviceFileEntry.FormatSize(target.Stats.LogicalBytes)
                    + "（" + FormatExact(target.Stats.LogicalBytes) + " " + L.Get("S0751")
                    + (target.Stats.Incomplete ? L.Get("S1415") : string.Empty);
            }
            return _scanning ? L.Get("S0695") : L.Get("S1416");
        }

        /// <summary>“部分统计”徽标的悬停内容：列出探测到的无权限路径，最多 12 条。</summary>
        private static string BuildInaccessibleTooltip(IEnumerable<DeviceTreeStats> statsList)
        {
            var paths = new List<string>();
            foreach (DeviceTreeStats stats in statsList)
            {
                if (stats == null || stats.InaccessiblePaths == null) continue;
                foreach (string path in stats.InaccessiblePaths)
                {
                    if (!string.IsNullOrEmpty(path) && !paths.Contains(path)) paths.Add(path);
                }
            }
            if (paths.Count == 0) return null;

            var builder = new StringBuilder();
            builder.Append(L.Get("S1417"));
            int limit = Math.Min(paths.Count, 12);
            for (int i = 0; i < limit; i++) builder.AppendLine().Append("• ").Append(paths[i]);
            if (paths.Count > limit) builder.AppendLine().Append(L.Get("S1418") + " ").Append(paths.Count - limit).Append(" " + L.Get("S1148"));
            return builder.ToString();
        }

        private void UpdateStatsUi()
        {
            statsStateText.ToolTip = null;
            if (_targets.Count == 0)
            {
                statsCard.Visibility = Visibility.Collapsed;
                emptyFolderCard.Visibility = Visibility.Collapsed;
                return;
            }

            if (!_multi)
            {
                PropertyTarget target = _targets[0];
                if (!target.ShouldStat)
                {
                    statsCard.Visibility = Visibility.Collapsed;
                    emptyFolderCard.Visibility = Visibility.Collapsed;
                    return;
                }

                statsCard.Visibility = Visibility.Visible;
                statsTitleText.Text = target.IsAppEntry ? L.Get("S1419") : L.Get("S0138");
                _statFields.Clear();

                if (!target.Accessible)
                {
                    statsStateText.Text = L.Get("S1263");
                    statsStateText.Foreground = TextDenied;
                    _statFields.Add(new PropertyField { Label = L.Get("S1420"), Value = L.Get("S1421") });
                    emptyFolderCard.Visibility = Visibility.Collapsed;
                }
                else if (target.StatDone)
                {
                    if (!string.IsNullOrEmpty(target.StatError) || target.Stats == null)
                    {
                        statsStateText.Text = L.Get("S1422");
                        statsStateText.Foreground = TextDenied;
                        _statFields.Add(new PropertyField { Label = L.Get("S1423"), Value = FormatOptional(target.StatError) });
                    }
                    else
                    {
                        DeviceTreeStats stats = target.Stats;
                        bool empty = stats.FileCount == 0 && stats.DirCount == 0 && stats.LinkCount == 0;
                        statsStateText.Text = stats.Incomplete ? L.Get("S1424") : L.Get("S1425");
                        statsStateText.Foreground = stats.Incomplete ? TextRead : TextWrite;
                        statsStateText.ToolTip = stats.Incomplete
                            ? BuildInaccessibleTooltip(new[] { stats })
                            : null;
                        _statFields.Add(new PropertyField
                        {
                            Label = " " + L.Get("S1426"),
                            Value = DeviceFileEntry.FormatSize(stats.LogicalBytes) + "（" + FormatExact(stats.LogicalBytes) + L.Get("S0751")
                        });
                        _statFields.Add(new PropertyField
                        {
                            Label = " " + L.Get("S0293"),
                            Value = DeviceFileEntry.FormatSize(stats.DiskBytes) + "（" + FormatExact(stats.DiskBytes) + L.Get("S0751")
                        });
                        _statFields.Add(new PropertyField { Label = L.Get("S1427"), Value = stats.FileCount + " " + L.Get("S1148") });
                        _statFields.Add(new PropertyField { Label = L.Get("S1428"), Value = stats.DirCount + L.Get("S1148") });
                        _statFields.Add(new PropertyField { Label = L.Get("S1350"), Value = stats.LinkCount + L.Get("S1148") });
                        if (!string.IsNullOrEmpty(stats.Warning))
                        {
                            _statFields.Add(new PropertyField
                            {
                                Label = L.Get("S1429"),
                                Value = L.Get("S1430") + stats.Warning
                            });
                        }
                        emptyFolderCard.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
                        if (empty) emptyFolderText.Text = L.Get("S1431");
                    }
                }
                else if (_scanning)
                {
                    statsStateText.Text = L.Get("S0695");
                    statsStateText.Foreground = TextMix;
                    _statFields.Add(new PropertyField { Label = L.Get("S1426"), Value = L.Get("S0695") });
                    _statFields.Add(new PropertyField { Label = L.Get("S0293"), Value = L.Get("S0695") });
                    _statFields.Add(new PropertyField { Label = L.Get("S1432"), Value = L.Get("S1433") });
                    emptyFolderCard.Visibility = Visibility.Collapsed;
                }
                else if (!_loaded)
                {
                    statsStateText.Text = L.Get("S1434");
                    statsStateText.Foreground = TextUnknown;
                    _statFields.Add(new PropertyField { Label = L.Get("S1420"), Value = L.Get("S1435") });
                    emptyFolderCard.Visibility = Visibility.Collapsed;
                }
                else
                {
                    statsStateText.Text = L.Get("S1050");
                    statsStateText.Foreground = TextRead;
                    _statFields.Add(new PropertyField { Label = L.Get("S1420"), Value = L.Get("S1436") });
                    emptyFolderCard.Visibility = Visibility.Collapsed;
                }

                scanProgress.Visibility = _scanning ? Visibility.Visible : Visibility.Collapsed;
                cancelScanButton.Visibility = _scanning ? Visibility.Visible : Visibility.Collapsed;
                return;
            }

            // 多选：始终显示汇总统计
            statsCard.Visibility = Visibility.Visible;
            emptyFolderCard.Visibility = Visibility.Collapsed;
            statsTitleText.Text = L.Get("S1437");
            _statFields.Clear();
            scanProgress.Visibility = _scanning ? Visibility.Visible : Visibility.Collapsed;
            cancelScanButton.Visibility = _scanning ? Visibility.Visible : Visibility.Collapsed;

            bool hasFolderCandidate = _statCandidates.Count > 0;
            if (!_loaded)
            {
                statsStateText.Text = L.Get("S1434");
                statsStateText.Foreground = TextUnknown;
            }
            else if (!hasFolderCandidate)
            {
                statsStateText.Text = _scanning ? L.Get("S1380") : L.Get("S1438");
                statsStateText.Foreground = _scanning ? TextMix : TextWrite;
            }
            else if (_scanning)
            {
                statsStateText.Text = L.Get("S1439") + " " + _scanDone + "/" + _scanQueueCount + " " + L.Get("S1168");
                statsStateText.Foreground = TextMix;
            }
            else
            {
                int blocked = _statCandidates.Count(t => !t.Accessible);
                bool canceled = _statCandidates.Any(t => t.Accessible && !t.StatDone);
                bool incomplete = blocked > 0 || _scanFailed > 0;
                if (canceled && blocked == 0 && _scanFailed == 0)
                {
                    statsStateText.Text = L.Get("S1050");
                    statsStateText.Foreground = TextRead;
                }
                else
                {
                    statsStateText.Text = (incomplete || canceled) ? L.Get("S1440") : L.Get("S1425");
                    statsStateText.Foreground = (incomplete || canceled) ? TextRead : TextWrite;
                    if (incomplete)
                    {
                        statsStateText.ToolTip = BuildInaccessibleTooltip(
                            _statCandidates.Where(t => t.Stats != null).Select(t => t.Stats));
                    }
                }
            }

            BuildMultiStatFields();
        }

        private bool IsCanceledState()
        {
            // 所有候选要么已完成、要么因取消未完成；这里主要由统计标题文本判断即可
            return !_scanning && _statCandidates.Any(t => t.Accessible && !t.StatDone);
        }

        private void BuildMultiStatFields()
        {
            long directBytes = 0;
            int directFiles = 0;
            int directLinks = 0;
            long folderLogical = 0;
            long folderDisk = 0;
            int recursiveFiles = 0;
            int recursiveDirs = 0;
            int recursiveLinks = 0;
            int selectedFolders = 0;
            int foldersDone = 0;
            int foldersAccessible = 0;
            int foldersBlocked = 0;
            int foldersFailed = 0;

            foreach (PropertyTarget target in _targets)
            {
                if (target.IsLink)
                {
                    directLinks++;
                    directBytes += target.Size;
                }
                else if (target.IsAppEntry || target.IsDirectory)
                {
                    selectedFolders++;
                    if (!target.Accessible)
                    {
                        foldersBlocked++;
                        continue;
                    }
                    foldersAccessible++;
                    if (target.StatDone)
                    {
                        foldersDone++;
                        if (!string.IsNullOrEmpty(target.StatError) || target.Stats == null)
                        {
                            foldersFailed++;
                        }
                        else
                        {
                            folderLogical += target.Stats.LogicalBytes;
                            folderDisk += target.Stats.DiskBytes;
                            recursiveFiles += target.Stats.FileCount;
                            recursiveDirs += target.Stats.DirCount;
                            recursiveLinks += target.Stats.LinkCount;
                        }
                    }
                }
                else
                {
                    directFiles++;
                    directBytes += target.Size;
                }
            }

            bool pending = _scanning && foldersDone < foldersAccessible;
            bool partial = foldersFailed > 0 || foldersBlocked > 0 || pending;
            long totalLogical = directBytes + folderLogical;
            string totalText = DeviceFileEntry.FormatSize(totalLogical) + "（" + FormatExact(totalLogical) + " " + L.Get("S0751");
            if (pending)
            {
                totalText += " " + L.Get("S1441") + " " + foldersDone + "/" + foldersAccessible + " " + L.Get("S1168");
            }
            else if (partial)
            {
                totalText += " " + L.Get("S1415");
            }
            _statFields.Add(new PropertyField { Label = L.Get("S1442"), Value = totalText });

            if (selectedFolders == 0)
            {
                _statFields.Add(new PropertyField { Label = L.Get("S0293"), Value = L.Get("S1443") });
            }
            else
            {
                _statFields.Add(new PropertyField
                {
                    Label = " " + L.Get("S1444"),
                    Value = DeviceFileEntry.FormatSize(folderDisk) + "（" + FormatExact(folderDisk) + L.Get("S0751")
                        + (pending ? " " + L.Get("S1445") : foldersFailed > 0 ? " " + L.Get("S1415") : string.Empty)
                });
            }

            _statFields.Add(new PropertyField { Label = L.Get("S1427"), Value = (directFiles + recursiveFiles) + " " + L.Get("S1148") });
            _statFields.Add(new PropertyField { Label = L.Get("S1446"), Value = (selectedFolders + recursiveDirs) + L.Get("S1148") });
            _statFields.Add(new PropertyField { Label = L.Get("S1447"), Value = (directLinks + recursiveLinks) + L.Get("S1148") });

            var notes = new List<string>();
            if (foldersBlocked > 0) notes.Add(foldersBlocked + " " + L.Get("S1448"));
            if (foldersFailed > 0) notes.Add(foldersFailed + L.Get("S1449"));
            if (foldersDone > 0 && _statCandidates.Any(t => t.StatDone && t.Stats != null && t.Stats.Incomplete))
            {
                notes.Add(L.Get("S1450"));
            }
            if (IsCanceledState()) notes.Add(L.Get("S1451"));
            if (notes.Count > 0)
            {
                _statFields.Add(new PropertyField { Label = L.Get("S1429"), Value = string.Join("；", notes) });
            }
        }

        private void UpdateDetailRowsAll()
        {
            if (!_multi) return;
            foreach (PropertyTarget target in _targets)
            {
                UpdateDetailRow(target);
            }
        }

        private void UpdateDetailRow(PropertyTarget target)
        {
            PropertyDetailRow row;
            if (!_rowMap.TryGetValue(target, out row)) return;

            row.SizeText = InitialSizeText(target);
            if (target.ShouldStat && target.Accessible && !target.StatDone && _scanning)
            {
                row.SizeText = L.Get("S0695");
            }
            if (!target.Accessible)
            {
                row.StateText = L.Get("S1263");
                row.StateBrush = TextDenied;
                return;
            }
            if (!target.CanWrite.HasValue)
            {
                row.StateText = _scanning ? L.Get("S1346") : L.Get("S0944");
                row.StateBrush = TextUnknown;
            }
            else if (target.CanWrite == true)
            {
                row.StateText = L.Get("S0724");
                row.StateBrush = TextWrite;
            }
            else
            {
                row.StateText = L.Get("S0725");
                row.StateBrush = TextRead;
            }
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            if (_loaded) return;
            _loaded = true;
            StartScan();
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            _closed = true;
            _scanVersion++;
            if (_footerTimer != null) _footerTimer.Stop();
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
                return;
            }
            if (_multi && e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control)
            {
                detailList.SelectAll();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.F5)
            {
                StartScan();
                e.Handled = true;
            }
        }

        private bool IsVersionActive(int version)
        {
            return !_closed && version == _scanVersion;
        }

        private void Ui(int version, Action action)
        {
            if (action == null) return;
            if (!IsVersionActive(version)) return;
            try
            {
                if (Dispatcher.CheckAccess())
                {
                    if (IsVersionActive(version)) action();
                }
                else
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (!IsVersionActive(version)) return;
                        try { action(); } catch { }
                    }));
                }
            }
            catch
            {
                // 窗口关闭过程中忽略界面更新
            }
        }

        private void StartScan()
        {
            if (_closed) return;
            int version = ++_scanVersion;

            _scanning = true;
            _scanQueueCount = _statCandidates.Count(t => t.Accessible);
            _scanDone = 0;
            _scanFailed = 0;
            _volume = null;
            _volumeQueried = false;
            _volumeError = null;
            _resolvedLink = null;
            _checksum = null;
            _checksumError = null;
            _checksumQueried = false;
            _securityInfo = null;
            _securityError = null;
            _securityQueried = false;

            foreach (PropertyTarget target in _targets)
            {
                target.CanWrite = null;
                if (target.ShouldStat && target.Accessible)
                {
                    target.Stats = null;
                    target.StatDone = false;
                    target.StatError = null;
                }
            }

            UpdateWriteBadge();
            RefreshBasicFields();
            UpdateDetailRowsAll();
            UpdateStatsUi();
            SetFooter(L.Get("S1452"));

            var thread = new Thread(() => ScanWorker(version))
            {
                IsBackground = true,
                Name = "file-property-scan"
            };
            thread.Start();
        }

        private Func<bool> CancelSelector(int version)
        {
            return () => !IsVersionActive(version);
        }

        private void ScanWorker(int version)
        {
            try
            {
                Func<bool> cancelled = CancelSelector(version);

                // 1. 写权限：按身份分组批量探测，避免多选时逐项启动 adb
                List<PropertyTarget> accessible = _targets.Where(t => t.Accessible).ToList();
                foreach (var group in accessible.GroupBy(t => t.IdentityPackage ?? string.Empty))
                {
                    if (!IsVersionActive(version)) return;
                    string package = group.Key.Length == 0 ? null : group.Key;
                    List<PropertyTarget> members = group.ToList();
                    for (int offset = 0; offset < members.Count; offset += 40)
                    {
                        if (!IsVersionActive(version)) return;
                        List<PropertyTarget> chunk = members.Skip(offset).Take(40).ToList();
                        List<string> paths = chunk.Select(t => t.FullPath).Distinct(StringComparer.Ordinal).ToList();
                        string probeError;
                        Dictionary<string, bool> writable = _service.ProbeWritablePaths(paths, package, cancelled, out probeError);
                        if (!IsVersionActive(version)) return;

                        foreach (PropertyTarget target in chunk)
                        {
                            bool value;
                            if (writable != null && writable.TryGetValue(target.FullPath, out value))
                            {
                                target.CanWrite = value;
                            }
                        }
                    }
                }
                Ui(version, () =>
                {
                    UpdateWriteBadge();
                    RefreshBasicFields();
                    UpdateDetailRowsAll();
                    UpdateStatsUi();
                });

                // 2. 分区容量
                if (!IsVersionActive(version)) return;
                PropertyTarget representative = _targets.FirstOrDefault(t => t.Accessible) ?? _targets.FirstOrDefault();
                if (representative != null)
                {
                    string volumeError;
                    DeviceVolumeInfo volume = _service.QueryVolume(representative.FullPath,
                        representative.IdentityPackage, cancelled, out volumeError);
                    if (!IsVersionActive(version)) return;
                    Ui(version, () =>
                    {
                        _volume = volume;
                        _volumeError = volumeError;
                        _volumeQueried = true;
                        RefreshBasicFields();
                    });
                }

                // 2.5 SELinux 上下文与挂载选项：仅单个目标展示，避免多选时含义不清
                if (!IsVersionActive(version)) return;
                if (!_multi && _targets.Count == 1)
                {
                    PropertyTarget securityTarget = _targets[0];
                    string securityError;
                    FileSecurityInfo securityInfo = _service.QuerySecurityInfo(
                        securityTarget.FullPath, securityTarget.IdentityPackage, cancelled, out securityError);
                    if (!IsVersionActive(version)) return;
                    Ui(version, () =>
                    {
                        _securityInfo = securityInfo;
                        _securityError = securityError;
                        _securityQueried = true;
                        RefreshBasicFields();
                    });
                }

                // 3. 单个符号链接解析最终目标
                if (!IsVersionActive(version)) return;
                if (!_multi && _targets.Count == 1 && _targets[0].IsLink && !string.IsNullOrEmpty(_targets[0].LinkTarget))
                {
                    PropertyTarget link = _targets[0];
                    string linkError;
                    string resolved = _service.ReadLinkResolved(link.FullPath, link.IdentityPackage, cancelled, out linkError);
                    if (!IsVersionActive(version)) return;
                    Ui(version, () =>
                    {
                        _resolvedLink = resolved;
                        RefreshBasicFields();
                    });
                }

                // 4. 文件夹递归统计：逐项执行，可取消，完成一项刷新一次
                List<PropertyTarget> queue = _statCandidates.Where(t => t.Accessible).ToList();
                // 同路径 + 同身份只扫一次：应用项和应用数据文件夹经常指向同一个目录
                var seenStats = new HashSet<string>(StringComparer.Ordinal);
                queue = queue.Where(t => seenStats.Add(
                    DeviceFileService.AliasPath(t.FullPath) + "\n" + (t.IdentityPackage ?? string.Empty))).ToList();
                int done = 0;
                int failed = 0;
                if (IsVersionActive(version) && queue.Count > 0)
                {
                    Ui(version, () => UpdateStatsUi());
                }

                // ScanTree 使用独立的 adb 进程，不占用共享 shell 字段；限 2 路并发，
                // TV 上既能缩短多目录等待，又不会把设备端 I/O 和 adbd 打满。
                Parallel.ForEach(queue,
                    new ParallelOptions { MaxDegreeOfParallelism = 2 },
                    target =>
                    {
                        if (!IsVersionActive(version)) return;

                        int startDone = Volatile.Read(ref done);
                        int startFailed = Volatile.Read(ref failed);
                        Ui(version, () =>
                        {
                            _scanDone = startDone;
                            _scanFailed = startFailed;
                            UpdateStatsUi();
                            PropertyDetailRow row;
                            if (_multi && _rowMap.TryGetValue(target, out row)) row.SizeText = L.Get("S0695");
                        });

                        string scanError;
                        DeviceTreeStats stats = _service.ScanTree(target.FullPath, target.IdentityPackage, cancelled, out scanError);
                        if (!IsVersionActive(version)) return;

                        target.Stats = stats;
                        target.StatDone = true;
                        target.StatError = stats != null && !string.IsNullOrEmpty(stats.Error)
                            ? stats.Error
                            : scanError;

                        int newFailed = string.IsNullOrEmpty(target.StatError)
                            ? Volatile.Read(ref failed)
                            : Interlocked.Increment(ref failed);
                        int newDone = Interlocked.Increment(ref done);

                        Ui(version, () =>
                        {
                            _scanDone = newDone;
                            _scanFailed = newFailed;
                            // 每项只更新统计区和当前行；基础字段在扫描结束后统一重建，避免多次全量刷新
                            UpdateStatsUi();
                            UpdateDetailRow(target);
                        });
                    });

                // 5. 校验和：仅单个普通文件，放在最后，避免与文件夹统计争抢设备 IO
                if (IsVersionActive(version) && !_multi && _targets.Count == 1
                    && SupportsChecksum(_targets[0]))
                {
                    PropertyTarget file = _targets[0];
                    Ui(version, () => SetFooter(L.Get("S2559")));
                    string checksumError;
                    FileChecksumResult checksum = _service.ComputeChecksums(
                        file.FullPath, file.IdentityPackage, cancelled, out checksumError);
                    if (!IsVersionActive(version)) return;

                    Ui(version, () =>
                    {
                        _checksum = checksum;
                        _checksumError = checksumError;
                        _checksumQueried = true;
                        RefreshBasicFields();
                    });
                }

                if (!IsVersionActive(version)) return;
                Ui(version, () =>
                {
                    _scanning = false;
                    UpdateWriteBadge();
                    RefreshBasicFields();
                    UpdateStatsUi();
                    UpdateDetailRowsAll();
                    bool singleFile = !_multi && _targets.Count == 1 && SupportsChecksum(_targets[0]);
                    if (_scanFailed > 0 || _statCandidates.Any(t => !t.Accessible))
                    {
                        SetFooter(L.Get("S1453"));
                    }
                    else if (singleFile && _checksum == null)
                    {
                        SetFooter(L.Get("S1454") + " " + FormatDateTime(DateTime.Now));
                    }
                    else
                    {
                        SetFooter((singleFile ? L.Get("S1455") : L.Get("S1425")) + " · " + FormatDateTime(DateTime.Now));
                    }
                });
            }
            catch (Exception ex)
            {
                Ui(version, () =>
                {
                    _scanning = false;
                    UpdateWriteBadge();
                    RefreshBasicFields();
                    UpdateStatsUi();
                    UpdateDetailRowsAll();
                    SetFooter(L.Get("S1456") + ex.Message);
                });
            }
        }

        private void cancelScanButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_scanning) return;
            _scanVersion++;
            _scanning = false;
            UpdateWriteBadge();
            RefreshBasicFields();
            UpdateStatsUi();
            UpdateDetailRowsAll();
            SetFooter(L.Get("S1457"));
        }

        private void refreshButton_Click(object sender, RoutedEventArgs e)
        {
            StartScan();
        }

        private void closeButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void SetFooter(string text)
        {
            _baseFooter = text ?? string.Empty;
            footerStatus.Text = _baseFooter;
        }

        private void ShowFooterTemp(string text)
        {
            footerStatus.Text = text;
            _footerTimer.Stop();
            _footerTimer.Start();
        }

        private void copyProperties_Click(object sender, RoutedEventArgs e)
        {
            var builder = new StringBuilder();
            builder.AppendLine(L.Get("S0120"));
            foreach (PropertyField field in _fields)
            {
                builder.AppendLine(field.Label + "：" + field.Value);
            }
            if (statsCard.Visibility == Visibility.Visible)
            {
                builder.AppendLine();
                builder.AppendLine(statsTitleText.Text + (string.IsNullOrEmpty(statsStateText.Text) ? string.Empty : "（" + statsStateText.Text + "）"));
                foreach (PropertyField field in _statFields)
                {
                    builder.AppendLine(field.Label + "：" + field.Value);
                }
            }
            if (_multi && _rows.Count > 0)
            {
                builder.AppendLine();
                builder.AppendLine(L.Get("S1458"));
                foreach (PropertyDetailRow row in _rows)
                {
                    builder.AppendLine("- " + row.Name + " · " + row.TypeText
                        + " " + L.Get("S1459") + " " + row.SizeText + " " + L.Get("S1460") + " " + row.StateText + " · " + row.FullPath);
                }
            }

            try
            {
                Clipboard.SetText(builder.ToString());
                ShowFooterTemp(L.Get("S1461"));
            }
            catch (Exception ex)
            {
                ShowFooterTemp(L.Get("S1462") + ex.Message);
            }
        }

        private void detailList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            UpdateCopyPathButton();
        }

        private void UpdateCopyPathButton()
        {
            if (copyPathButton == null) return;
            copyPathButton.IsEnabled = !_multi ? _targets.Count > 0 : detailList.SelectedItems.Count > 0;
            copyPathButton.ToolTip = _multi
                ? L.Get("S2560")
                : L.Get("S1463");
        }

        private void copyPath_Click(object sender, RoutedEventArgs e)
        {
            if (_targets.Count == 0 || !copyPathButton.IsEnabled) return;
            List<string> paths;
            if (_multi)
            {
                paths = detailList.SelectedItems.Cast<PropertyDetailRow>()
                    .Select(row => row.FullPath).Where(path => !string.IsNullOrEmpty(path)).ToList();
                if (paths.Count == 0)
                {
                    ShowFooterTemp(L.Get("S1464"));
                    return;
                }
            }
            else
            {
                paths = new List<string> { _targets[0].FullPath };
            }
            try
            {
                Clipboard.SetText(string.Join(Environment.NewLine, paths));
                ShowFooterTemp(_multi ? L.Get("S1214") + " " + paths.Count + " " + L.Get("S1465") : L.Get("S1466"));
            }
            catch (Exception ex)
            {
                ShowFooterTemp(L.Get("S1462") + ex.Message);
            }
        }
    }
}
