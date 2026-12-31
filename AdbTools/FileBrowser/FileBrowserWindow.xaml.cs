using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using AdbTools.bean;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

using AdbTools.Common;
using AdbTools.Windows;

namespace AdbTools.FileBrowser
{
    /// <summary>
    /// 设备文件浏览：目录列表、上传 / 下载文件与文件夹、新建 / 重命名 / 删除。
    /// 同一台设备只保留一个窗口；所有 adb 调用都在后台线程执行。
    /// </summary>
    public partial class FileBrowserWindow : Window
    {
        /// <summary>按设备序列号登记已打开的窗口。</summary>
        private static readonly Dictionary<string, FileBrowserWindow> OpenWindows =
            new Dictionary<string, FileBrowserWindow>(StringComparer.Ordinal);

        private static readonly SolidColorBrush NoticeErrorBrush = CreateBrush(0xDC, 0x26, 0x26);
        private static readonly SolidColorBrush NoticeNormalBrush = CreateBrush(0x37, 0x41, 0x51);

        /// <summary>位置下拉：当前项整行底色。</summary>
        private static readonly SolidColorBrush LocationActiveRowBrush = CreateBrush(0xEA, 0xF3, 0xFF);

        /// <summary>位置下拉：图标块的浅蓝底。</summary>
        private static readonly SolidColorBrush LocationBadgeIdleBrush = CreateBrush(0xEA, 0xF3, 0xFF);

        /// <summary>位置下拉：图标描边、对号与悬停文字用的主题蓝。</summary>
        private static readonly SolidColorBrush LocationAccentBrush = CreateBrush(0x2A, 0x9F, 0xFF);

        /// <summary>位置下拉：路径副标题的灰色。</summary>
        private static readonly SolidColorBrush LocationSubtitleBrush = CreateBrush(0x6B, 0x72, 0x80);

        /// <summary>位置下拉：读写标签的绿底与绿字。</summary>
        private static readonly SolidColorBrush LocationWritableTagBrush = CreateBrush(0xEC, 0xFD, 0xF5);
        private static readonly SolidColorBrush LocationWritableTextBrush = CreateBrush(0x05, 0x96, 0x69);

        /// <summary>位置下拉：只读标签的琥珀底与琥珀字。</summary>
        private static readonly SolidColorBrush LocationReadOnlyTagBrush = CreateBrush(0xFF, 0xF7, 0xED);
        private static readonly SolidColorBrush LocationReadOnlyTextBrush = CreateBrush(0xB4, 0x53, 0x09);

        private static SolidColorBrush CreateBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private readonly DeviceFileService _service;
        /// <summary>跨设备发送期间的目标设备服务，供取消与关闭窗口时一并中止。</summary>
        private DeviceFileService _sendTargetService;
        private readonly string _deviceName;
        private readonly string _serial;
        private readonly string _adbPath;

        /// <summary>
        /// 应用名 / 图标缓存使用的设备键（硬件序列号，与应用列表窗口一致）。
        /// 键不一致会导致缓存全部未命中，每次都要重新解析 APK。
        /// </summary>
        private readonly string _deviceKey;

        /// <summary>包名目录的名单匹配：包名至少包含一个点，且只含字母数字下划线。</summary>
        private static readonly Regex PackageNamePattern =
            new Regex(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$", RegexOptions.Compiled);

        /// <summary>解包目录/安装包的后缀：.apk、.apks，以及重名下载产生的 .apk.1 / .apk.2。</summary>
        private static readonly Regex ApkSuffixPattern =
            new Regex(@"\.apk(s)?(\.\d+)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>复制产生的后缀：<c>name (1)</c>、<c>name (2)</c>。</summary>
        private static readonly Regex CopySuffixPattern =
            new Regex(@"\s*\(\d+\)$", RegexOptions.Compiled);

        /// <summary>后台解析应用名的任务；切换目录 / 关闭窗口时停止。</summary>
        private AppLabelResolver _resolver;

        /// <summary>代次号：切目录或关闭窗口后丢弃在途的 APK 路径查询。</summary>
        private int _resolverGeneration;

        /// <summary>操作结果提示的自动隐藏计时器。</summary>
        private readonly DispatcherTimer _actionTipTimer = new DispatcherTimer();

        /// <summary>拖拽提示的兜底巡检：DragLeave 漏发时靠它把提示收掉。</summary>
        private readonly DragHintWatchdog _dropHintWatch;

        /// <summary>图片悬停预览的延时器：在行上停留一小会儿才真正去设备取图。</summary>
        private readonly DispatcherTimer _imagePreviewDelay = new DispatcherTimer();

        /// <summary>当前悬停的图片条目；为 null 表示没有待预览的目标。</summary>
        private DeviceFileEntry _imagePreviewEntry;

        /// <summary>预览令牌：切换条目后，晚到的解码结果直接丢弃，避免把上一张图显示出来。</summary>
        private int _imagePreviewToken;

        /// <summary>预览面板内容刚换过、布局尺寸还没重算（定位前需要先跑一遍布局）。</summary>
        private bool _imagePreviewLayoutDirty;

        /// <summary>转圈动画是否已在运行：重复进入加载态时不能重启，否则看起来像转了两次。</summary>
        private bool _imagePreviewSpinning;

        /// <summary>已解码的预览位图缓存（键为设备路径），回到看过的图片不再重复取。</summary>
        private readonly Dictionary<string, BitmapSource> _imagePreviewCache =
            new Dictionary<string, BitmapSource>(StringComparer.Ordinal);
        private readonly List<string> _imagePreviewCacheOrder = new List<string>();

        /// <summary>悬停多久才打开预览面板并开始读取（毫秒）：短划而过不弹面板、不发读取。</summary>
        private const int ImagePreviewDelayMs = 800;

        /// <summary>预览读取上限：超过这个大小只提示不加载，避免为了看一眼传几十 MB。</summary>
        private const int ImagePreviewMaxBytes = 20 * 1024 * 1024;

        /// <summary>预览缓存最多保留的张数（按 720px 宽估算，约 20 MB 内存）。</summary>
        private const int ImagePreviewCacheLimit = 12;

        /// <summary>当前列表里的条目，用于把异步解析出来的应用名、图标回填到对应行。</summary>
        private List<DeviceFileEntry> _visibleEntries = new List<DeviceFileEntry>();

        /// <summary>本次列表里还没解析出应用名的包（后台补齐用）。</summary>
        private List<string> _pendingPackages = new List<string>();

        /// <summary>包名 → APK 路径，供后台解析使用；没有待解析包时为 null。</summary>
        private Dictionary<string, string> _pendingApks;

        private string _currentPath = "/sdcard";
        /// <summary>当前真实目录读取失败，权限不足或不存在等；此时不允许上传、新建、粘贴等操作。</summary>
        private bool _currentPathInaccessible;
        private string _lastLocalDirectory;
        private bool _busy;
        private bool _dragValid;

        /// <summary>本批次统一使用的冲突处理方式（勾选「为所有冲突执行此操作」后生效）。</summary>
        private ConflictAction? _conflictAll;
        private int _lastProgressTick;
        private volatile bool _cancelRequested;
        private volatile bool _closed;
        private int _itemCount;

        /// <summary>
        /// 正在以哪个应用的身份（run-as）浏览其私有目录；为空表示普通 shell 模式。
        /// 非空时所有读写都由 <see cref="DeviceFileService.RunAsPackage"/> 带上 run-as 前缀。
        /// </summary>
        private string _runAsPackage;

        /// <summary>当前列表显示的是“应用列表”（而不是文件），此时路径栏等操作要区别对待。</summary>
        private bool _inPackageList;

        /// <summary>进入应用列表前的目录：从列表返回时回到这里。</summary>
        private string _packageListReturnPath = "/sdcard";

        /// <summary>
        /// 从应用列表双击进入的应用包名。root 设备不需要 run-as，
        /// 但“返回上级时要回到应用列表”这件事与身份无关，所以单独记一份。
        /// </summary>
        private string _appListEntryPackage;

        /// <summary>历史返回条目：普通路径需要连同身份一起还原，应用列表用单独标记。</summary>
        private sealed class NavHistoryEntry
        {
            public string Path;
            public bool FromPackageList;
            public string RunAsPackage;
            public string AppListEntryPackage;
            public double ScrollOffset;
        }

        /// <summary>双击进入新目录时记录的上层位置；切换位置根目录时清空。</summary>
        private readonly Stack<NavHistoryEntry> _navHistory = new Stack<NavHistoryEntry>();

        /// <summary>双击导航在途标记：避免列表尚未更新时再次压栈或后退。</summary>
        private bool _navInFlight;

        /// <summary>后退时待恢复的列表滚动位置； Navigate 完成后消费。</summary>
        private double? _pendingScrollRestore;

        /// <summary>
        /// 当前设备的 adb shell 是否已经是 root（adb root 过的设备、部分模拟器）。
        /// 这种设备所有应用目录都能直接读，不必用 run-as，也不需要提示需要 root。
        /// </summary>
        private bool _rootShell;

        /// <summary>应用列表是否显示全部应用（默认只看可访问的，本窗口内记住选择）。</summary>
        private bool _showAllPackages;

        /// <summary>最近一次读取的应用条目（全部，含不可访问），切换筛选时不必重新探测。</summary>
        private List<DeviceFileEntry> _allPackageEntries = new List<DeviceFileEntry>();

        /// <summary>应用列表状态栏的基础文案，选中项变化时在它后面追加“已选 N 项”。</summary>
        private string _packageStatusBase;

        /// <summary>
        /// 应用列表在路径栏显示的文案（不是真实路径）。
        /// 强调“私有数据”：这类目录在普通文件浏览里是打不开的，只有 debug 包能借 run-as 进入。
        /// </summary>
        private static string AppListPathText => L.Get("S0672");

        /// <summary>共享存储中的应用专属目录，对应 /sdcard/Android/data。</summary>
        private const string AndroidDataPath = "/sdcard/Android/data";

        /// <summary>共享存储中的应用 OBB 目录。</summary>
        private const string AndroidObbPath = "/sdcard/Android/obb";

        /// <summary>按包名定位弹窗里的一行应用，支持后台解析后刷新名称与图标。</summary>
        private sealed class PackageLocateItem : INotifyPropertyChanged
        {
            private string _label;
            private ImageSource _icon;
            private bool _isReading;

            public string Package { get; set; }
            public string ApkPath { get; set; }
            public bool IsSystem { get; set; }
            public bool HasCachedLabel { get; set; }
            public bool HasCachedIcon { get; set; }
            public bool LabelSettled { get; set; }
            public bool IconSettled { get; set; }

            /// <summary>后台正在解析应用信息：副标题显示读取提示，与已解析完的条目区分。</summary>
            public bool IsReading
            {
                get { return _isReading; }
                set
                {
                    if (_isReading == value) return;
                    _isReading = value;
                    OnPropertyChanged("IsReading");
                    OnPropertyChanged("Subtitle");
                }
            }

            public string Label
            {
                get { return _label; }
                set
                {
                    if (string.Equals(_label, value, StringComparison.Ordinal)) return;
                    _label = value;
                    OnPropertyChanged("Label");
                    OnPropertyChanged("Title");
                    OnPropertyChanged("Subtitle");
                }
            }

            public ImageSource Icon
            {
                get { return _icon; }
                set
                {
                    if (ReferenceEquals(_icon, value)) return;
                    _icon = value;
                    OnPropertyChanged("Icon");
                }
            }

            public string Title
            {
                get { return string.IsNullOrEmpty(Label) ? Package : Label; }
            }

            public string Subtitle
            {
                get
                {
                    if (IsReading) return L.Get("S1949");
                    return string.IsNullOrEmpty(Label) ? string.Empty : Package;
                }
            }

            public event PropertyChangedEventHandler PropertyChanged;

            private void OnPropertyChanged(string name)
            {
                PropertyChangedEventHandler handler = PropertyChanged;
                if (handler != null) handler(this, new PropertyChangedEventArgs(name));
            }
        }

        private List<PackageLocateItem> _locateAll = new List<PackageLocateItem>();
        private readonly Dictionary<string, PackageLocateItem> _locateByPackage =
            new Dictionary<string, PackageLocateItem>(StringComparer.OrdinalIgnoreCase);
        private AppLabelResolver _locateResolver;
        private bool _locateLoaded;
        private bool _locateLoading;
        private string _locateLastPackage;

        // Ctrl + 左键划过多选：是否处于按下状态、是否已真正开始滑动、起点
        private bool _ctrlDragSelecting;
        private bool _ctrlDragActive;
        private Point _dragStartPoint;

        /// <summary>
        /// 最近一次右键点中的条目，null 表示点在列表空白处。
        /// 右键不改动已选中的多选行，所以菜单里的操作对象必须取这份记录，
        /// 不能用 SelectedItem（否则会误操作别的行）。
        /// </summary>
        private DeviceFileEntry _contextEntry;

        /// <summary>设备内剪贴板：复制或剪切的源条目，只保存在本窗口，绑定设备序列号。</summary>
        private List<ClipboardItem> _clipboardItems;

        /// <summary>剪贴板里的条目是剪切来的，粘贴完成后需要删除源文件。</summary>
        private bool _clipboardCut;

        /// <summary>剪贴板所属设备序列号；切换设备后剪贴板失效。</summary>
        private string _clipboardSerial;

        /// <summary>最近一次探测到的存储根目录：内部存储，以及可读的 SD 卡与 U 盘。</summary>
        private List<StorageRoot> _storageRoots;

        /// <summary>最近一次探测的各位置根目录可写状态：路径 → 可写；缺键表示状态未知。</summary>
        private Dictionary<string, bool> _locationWritable;

        /// <summary>存储根目录探测是否在途，连点 SD 卡按钮时不重复起查询。</summary>
        private bool _storageProbeBusy;

        /// <summary>首屏列表是否已触发过存储探测；避免每次切目录都跑 dumpsys mount。</summary>
        private bool _initialStorageProbeDone;

        /// <summary>root/su 探测是否已在后台预热；避免用户点应用私有数据时才感到等待。</summary>
        private bool _rootProbeWarmStarted;

        /// <summary>本次目录的原始条目（未排序），点列头时基于它重新排。</summary>
        private List<DeviceFileEntry> _baseEntries = new List<DeviceFileEntry>();

        /// <summary>当前排序列：name / type / size / time / permissions。</summary>
        private string _sortKey = "name";

        /// <summary>当前是否升序。</summary>
        private bool _sortAscending = true;

        /// <summary>主列表筛选条件：名称、类型、大小档与时间档。</summary>
        private string _filterText = string.Empty;
        private string _filterType = "all";
        private string _filterSize = "all";
        private string _filterTime = "all";
        private int _filterBaseCount;
        private DispatcherTimer _filterDebounce;
        private bool _filterUiReady;
        private bool _resettingFilter;

        /// <summary>当前设备的收藏位置，首次访问时从数据库读取。</summary>
        private List<FileFavoriteEntry> _favorites;

        /// <summary>收藏夹最近一次关闭的时刻，用于防止关闭它的那次点击又把它重新展开。</summary>
        private int _favoritesPopupClosedTick;

        /// <summary>列头原始标题，用于切换排序时追加 ▲ / ▼。</summary>
        private readonly Dictionary<System.Windows.Controls.GridViewColumn, string> _headerTitles =
            new Dictionary<System.Windows.Controls.GridViewColumn, string>();

        /// <summary>标题栏设备图标的数据源：设备类型轮廓与 ROOT 角标取自该设备。</summary>
        public Device DeviceBadge { get; set; }

        public FileBrowserWindow(string adbPath, string serial, string deviceName, string deviceKey = null,
            Device device = null)
        {
            InitializeComponent();

            DeviceBadge = device;

            // 无边框窗口：统一自绘圆角/阴影/边缘缩放，最大化限制在系统工作区
            CustomWindowHelper.EnableCustomChrome(this, chromeRoot, chromeContent, titleBar,
                enableResize: true, shadowMargin: 16, cornerRadius: 10);
            CustomWindowHelper.EnableTitleBarDrag(this, titleBar);
            CustomWindowHelper.EnableMinimize(this, windowMinButton);
            CustomWindowHelper.EnableMaximize(this, windowMaxButton, maximizeIcon, restoreIcon);
            CustomWindowHelper.EnableClose(this, windowCloseButton);

            _actionTipTimer.Interval = TimeSpan.FromSeconds(5);
            _actionTipTimer.Tick += (s, e) =>
            {
                _actionTipTimer.Stop();
                actionTip.Visibility = Visibility.Collapsed;
            };

            _dropHintWatch = new DragHintWatchdog(this,
                () => dropHintBorder.Visibility == Visibility.Visible, HideDropHint);

            // 悬停到点才打开面板并读图：面板出现的同时就开始取数据，两者不再分开
            _imagePreviewDelay.Interval = TimeSpan.FromMilliseconds(ImagePreviewDelayMs);
            _imagePreviewDelay.Tick += (s, e) =>
            {
                _imagePreviewDelay.Stop();
                LoadImagePreview();
            };

            _deviceName = string.IsNullOrEmpty(deviceName) ? serial : deviceName;
            _serial = serial;

            _filterDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _filterDebounce.Tick += (s, args) =>
            {
                _filterDebounce.Stop();
                if (!_closed) SortAndBind();
            };
            filterTextBox.TextChanged += (s, args) => ScheduleFilter();
            filterTypeCombo.SelectionChanged += (s, args) => ScheduleFilterNow();
            filterSizeCombo.SelectionChanged += (s, args) => ScheduleFilterNow();
            filterTimeCombo.SelectionChanged += (s, args) => ScheduleFilterNow();
            _filterUiReady = true;
            _adbPath = (adbPath ?? string.Empty).Trim('"');
            _deviceKey = AppDeviceKey.Normalize(
                string.IsNullOrEmpty(deviceKey) ? serial : deviceKey);
            _service = new DeviceFileService(adbPath, serial);
            // 标题基于 XAML 中定义的基础标题追加设备名，改 XAML 的 Title 即可生效
            Title = Title + " - " + _deviceName;
            deviceText.Text = _deviceName;

            LoadSortPreference();
            InitSorting();
            InitColumnWidths();

            lock (OpenWindows)
            {
                OpenWindows[serial] = this;
            }
        }

        #region 《窗口生命周期》

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            // 存储探测改到首屏列表出来后再启动，避免 dumpsys mount / 写探针与列目录抢设备资源
            Navigate(_currentPath);
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (!_busy) return;

            if (!Dialogs.Confirm(
                L.Get("S1126"), L.Get("S0007"), this,
                L.Get("S0023"), danger: true, icon: MessageBoxImage.Warning))
            {
                e.Cancel = true;
                return;
            }

            _cancelRequested = true;
            _service.Cancel();
            DeviceFileService sendTarget = _sendTargetService;
            if (sendTarget != null) sendTarget.Cancel();
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            _closed = true;
            _actionTipTimer.Stop();
            _dropHintWatch.Stop();
            _imagePreviewDelay.Stop();
            if (_filterDebounce != null) _filterDebounce.Stop();
            StopLocateResolver();
            SetPreviewLoading(false);
            _service.CancelPreview();
            StopPackageResolver();

            lock (OpenWindows)
            {
                FileBrowserWindow existing;
                if (OpenWindows.TryGetValue(_serial, out existing) && ReferenceEquals(existing, this))
                {
                    OpenWindows.Remove(_serial);
                }
            }
        }

        /// <summary>该设备已有窗口就还原并带到前台。</summary>
        internal static bool TryActivate(string serial)
        {
            if (string.IsNullOrEmpty(serial)) return false;

            FileBrowserWindow window;
            lock (OpenWindows)
            {
                if (!OpenWindows.TryGetValue(serial, out window)) return false;
                if (window._closed || !window.IsLoaded)
                {
                    OpenWindows.Remove(serial);
                    return false;
                }
            }

            try
            {
                if (window.WindowState == WindowState.Minimized)
                {
                    window.WindowState = WindowState.Normal;
                }
                window.Activate();
            }
            catch { }
            return true;
        }

        /// <summary>主界面退出时关闭所有文件浏览窗口。</summary>
        internal static void CloseAll()
        {
            List<FileBrowserWindow> windows;
            lock (OpenWindows)
            {
                windows = new List<FileBrowserWindow>(OpenWindows.Values);
                OpenWindows.Clear();
            }

            foreach (FileBrowserWindow window in windows)
            {
                try { window.Close(); } catch { }
            }
        }

        #endregion

        #region 《目录浏览》

        private void Navigate(string path, string selectName = null, string favoritePath = null)
        {
            if (_busy) return;

            // 切换目录时悬停预览必然失效，直接收起并作废在途的读取
            HideImagePreview();

            string target = DeviceFileService.Normalize(path);

            // 在应用私有目录模式下输入了该应用目录之外的路径：退出应用模式，按普通 shell 处理
            if (!string.IsNullOrEmpty(_runAsPackage) && !IsInsideAppData(target))
            {
                ExitAppData();
            }
            // root 下没有 run-as 身份，但离开了这个应用目录也要忘掉“从应用列表进来”的记录
            if (!string.IsNullOrEmpty(_appListEntryPackage) && !IsInsideAppListEntry(target))
            {
                _appListEntryPackage = null;
            }
            _inPackageList = false;
            _currentPathInaccessible = false;
            packageFilterButton.Visibility = Visibility.Collapsed;
            ResetFilters();
            filterTypeCombo.IsEnabled = true;
            filterSizeCombo.IsEnabled = true;
            filterTimeCombo.IsEnabled = true;
            SetFileOpsEnabled(true);

            HideListNotice();
            SetStatus(L.Get("S1127") + " " + target + " …");
            StopPackageResolver();

            var thread = new Thread(() =>
            {
                string error;
                List<DeviceFileEntry> entries = _service.List(target, out error);

                // 目录名是包名时补上应用名与图标（缓存优先，未命中的留给后台解析）
                PreparePackageInfo(entries);

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed) return;

                    _currentPath = target;
                    _navInFlight = false;
                    _currentPathInaccessible = !string.IsNullOrEmpty(error);
                    pathBox.Text = target;
                    UpdateUpButton();
                    UpdateLocationButton();
                    _baseEntries = entries;
                    SortAndBind();
                    double? restoreScroll = _pendingScrollRestore;
                    _pendingScrollRestore = null;
                    if (restoreScroll.HasValue) RestoreListScroll(restoreScroll.Value);
                    // 首屏已经渲染，此时再后台探测存储卷，不再和列目录抢设备资源
                    if (!_initialStorageProbeDone)
                    {
                        _initialStorageProbeDone = true;
                        StartStorageProbe();
                    }
                    // 原来 root 探测在首屏前隐式完成；现在改到后台预热，点应用私有数据时不再现场等待
                    if (!_rootProbeWarmStarted)
                    {
                        _rootProbeWarmStarted = true;
                        var rootThread = new Thread(() =>
                        {
                            try { _service.IsShellRoot(); } catch { }
                        })
                        {
                            IsBackground = true,
                            Name = "root-probe"
                        };
                        rootThread.Start();
                    }
                    // 无权限访问目录时禁用上传、新建、粘贴等，与右键菜单的隐藏保持一致
                    if (_currentPathInaccessible) SetFileOpsEnabled(false);
                    UpdateClipboardButtons();
                    StartPackageResolver();

                    bool openSuccess = false;
                    if (!string.IsNullOrEmpty(error))
                    {
                        bool favoriteMissing = !string.IsNullOrEmpty(favoritePath)
                            && (error.IndexOf("不存在", StringComparison.Ordinal) >= 0
                                || error.IndexOf("No such file", StringComparison.OrdinalIgnoreCase) >= 0
                                || error.IndexOf("not a directory", StringComparison.OrdinalIgnoreCase) >= 0);
                        if (favoriteMissing)
                        {
                            // 收藏的位置已被删除或移动：给出明确说明，避免误以为是设备读取故障
                            ShowListNotice(L.Get("S1128"),
                                L.Get("S1129") + target, true, target != "/");
                            ShowActionTip(L.Get("S1130") + favoritePath, false);
                        }
                        else
                        {
                            // 权限不足、目录不存在这类问题直接盖在列表区域中央，比只在状态栏提示醒目
                            ShowListNotice(MapErrorTitle(error), BuildErrorDetail(error, target), true,
                                target != "/");
                        }
                        SetStatus(error);
                    }
                    else if (entries.Count == 0)
                    {
                        openSuccess = true;
                        ShowListNotice(L.Get("S1131"), L.Get("S1132") + target,
                            false, target != "/", true);
                        SetStatus(L.Get("S1131"));
                    }
                    else
                    {
                        openSuccess = true;
                        HideListNotice();
                        UpdateCountStatus();
                    }

                    if (!string.IsNullOrEmpty(selectName))
                    {
                        DeviceFileEntry match = entries.FirstOrDefault(
                            o => string.Equals(o.Name, selectName, StringComparison.Ordinal));
                        if (match != null)
                        {
                            fileList.SelectedItem = match;
                            fileList.ScrollIntoView(match);
                        }
                        else if (!string.IsNullOrEmpty(favoritePath) && string.IsNullOrEmpty(error))
                        {
                            openSuccess = false;
                            ShowActionTip(L.Get("S1133") + favoritePath, false);
                        }
                    }

                    // 从收藏夹打开成功才提示并收起收藏夹；失败时保留收藏夹方便重试或移除
                    if (!string.IsNullOrEmpty(favoritePath) && openSuccess)
                    {
                        ShowActionTip(L.Get("S1134") + favoritePath, true);
                        favoritesPopup.IsOpen = false;
                    }
                }));
            })
            {
                IsBackground = true,
                Name = "file-list"
            };
            thread.Start();
        }

        private void refresh_Click(object sender, RoutedEventArgs e)
        {
            if (_inPackageList)
            {
                ShowPackageList(true);
                return;
            }
            Navigate(_currentPath);
        }

        /// <summary>
        /// 查找：以当前目录为起点递归按名称查找，同时提供按占用排序的大文件清单。
        /// 结果窗口双击一行即回到该文件所在目录，不改变当前浏览状态直到用户确认。
        /// </summary>
        private void search_Click(object sender, RoutedEventArgs e)
        {
            string start = _inPackageList ? "/sdcard" : _currentPath;
            FileSearchWindow.ShowSingle(new FileSearchWindow(
                _adbPath, _serial, _deviceName, start, path => Navigate(path), DeviceBadge));
        }

        /// <summary>位置下拉里的一项：根目录、内部存储、外置卷、临时目录或应用私有数据。</summary>
        private sealed class LocationEntry
        {
            public string Path;
            public string Title;
            public string Subtitle;
            public Geometry Icon;

            /// <summary>点击后打开应用私有数据列表，而不是跳转到普通目录。</summary>
            public bool OpensAppData;

            /// <summary>点击后打开按包名定位弹窗。</summary>
            public bool OpensPackageLocate;
        }

        /// <summary>
        /// 位置按钮：根目录、内部存储、已插入的 SD 卡 / U 盘与临时目录收在一张下拉菜单里，
        /// 按钮图标跟随当前所在位置。点击先按已探测结果弹出菜单，再在后台刷新存储卷。
        /// </summary>
        private void location_Click(object sender, RoutedEventArgs e)
        {
            BuildLocationMenu();
            locationPopup.IsOpen = true;
            StartStorageProbe();
        }

        /// <summary>后台探测存储根目录，完成后切回 UI 线程刷新缓存与菜单；窗口已关闭时丢弃结果。</summary>
        private void StartStorageProbe()
        {
            if (_storageProbeBusy) return;
            _storageProbeBusy = true;

            var thread = new Thread(() =>
            {
                List<StorageRoot> roots = _service.ListStorageRoots(out _);

                // 只有根目录需要写权限标记；其它位置不逐个写探针，避免 TV 上无谓等待
                var probePaths = new List<string> { "/" };
                Dictionary<string, bool> writable = _service.ProbeWritablePaths(probePaths, out _);

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _storageProbeBusy = false;
                    if (_closed) return;
                    _storageRoots = roots;
                    _locationWritable = writable;
                    UpdateLocationButton();
                    if (locationPopup.IsOpen) BuildLocationMenu();
                }));
            })
            {
                IsBackground = true,
                Name = "storage-probe"
            };
            thread.Start();
        }

        /// <summary>
        /// 重建位置下拉的内容：根目录、内部存储、外置卷、临时目录依次排列，
        /// 当前所在位置那一行浅蓝常亮并带对号，其余行悬停变蓝，整行像一个按键。
        /// </summary>
        private void BuildLocationMenu()
        {
            locationMenuPanel.Children.Clear();
            Style itemStyle = TryFindResource("LocationMenuItemStyle") as Style;

            var entries = new List<LocationEntry>
            {
                new LocationEntry
                {
                    Path = "/",
                    Title = L.Get("S1135"),
                    Subtitle = L.Get("S1136"),
                    Icon = TryFindResource("IconNavRoot") as Geometry
                },
                new LocationEntry
                {
                    Path = "/sdcard",
                    Title = L.Get("S0722"),
                    Subtitle = "/sdcard",
                    Icon = TryFindResource("IconNavStorage") as Geometry
                }
            };

            if (_storageRoots != null)
            {
                foreach (StorageRoot root in _storageRoots)
                {
                    if (root.Kind == StorageRootKind.Internal) continue;
                    entries.Add(new LocationEntry
                    {
                        Path = root.Path,
                        Title = root.DisplayName,
                        Subtitle = root.Detail,
                        Icon = TryFindResource(root.Kind == StorageRootKind.UsbDrive
                            ? "IconNavUsb" : "IconNavStorage") as Geometry
                    });
                }
            }

            entries.Add(new LocationEntry
            {
                Path = "/data/local/tmp",
                Title = L.Get("S1137"),
                Subtitle = "/data/local/tmp",
                Icon = TryFindResource("IconTerminal") as Geometry
            });

            entries.Add(new LocationEntry
            {
                Path = "/data/data",
                Title = L.Get("S1138"),
                Subtitle = L.Get("S1139"),
                Icon = TryFindResource("IconNavAppData") as Geometry,
                OpensAppData = true
            });

            entries.Add(new LocationEntry
            {
                Path = AndroidDataPath,
                Title = L.Get("S1140"),
                Subtitle = AndroidDataPath,
                Icon = TryFindResource("IconNavAppExternal") as Geometry
            });

            entries.Add(new LocationEntry
            {
                Path = string.Empty,
                Title = L.Get("S1141"),
                Subtitle = L.Get("S1142"),
                Icon = TryFindResource("IconSearch") as Geometry,
                OpensPackageLocate = true
            });

            string current = _inPackageList ? string.Empty : NormalizeRootPath(_currentPath);
            bool inAppData = IsInAppDataView();
            bool inAndroidData = !string.IsNullOrEmpty(current)
                && IsSameOrDescendant(current, AndroidDataPath);

            foreach (LocationEntry entry in entries)
            {
                LocationEntry target = entry;
                bool active;
                if (target.OpensPackageLocate)
                {
                    active = false;
                }
                else if (target.OpensAppData)
                {
                    active = inAppData;
                }
                else if (target.Path == "/sdcard")
                {
                    // /sdcard/Android/data 有单独入口，浏览该目录时不重复点亮内部存储
                    active = !inAndroidData
                        && !string.IsNullOrEmpty(current)
                        && IsSameOrDescendant(current, target.Path);
                }
                else
                {
                    active = !string.IsNullOrEmpty(current)
                        && (target.Path == "/"
                            ? string.Equals(current, "/", StringComparison.Ordinal)
                            : IsSameOrDescendant(current, target.Path));
                }

                Button item = new Button
                {
                    Style = itemStyle,
                    Background = active ? LocationActiveRowBrush : Brushes.Transparent,
                    ToolTip = target.Subtitle
                };
                item.Click += (s, args) =>
                {
                    locationPopup.IsOpen = false;
                    if (_busy) return;
                    if (target.OpensPackageLocate)
                    {
                        OpenPackageLocate();
                        return;
                    }
                    // 切换位置根目录等于重新开始浏览，之前的上层记录不再适用
                    _navHistory.Clear();
                    if (target.OpensAppData)
                    {
                        OpenAppDataList();
                        return;
                    }
                    LeaveSpecialModes();
                    Navigate(target.Path);
                };
                bool canWrite;
                // 只有根目录做真实写探测；其它位置（内部存储、U 盘、临时目录等）默认可写，
                // 不再因为没探测而空着标签。
                bool? writable = target.OpensPackageLocate
                    ? (bool?)null
                    : _locationWritable != null
                        && _locationWritable.TryGetValue(target.Path, out canWrite)
                        ? canWrite
                        : (target.Path == "/" ? (bool?)null : true);
                // root 设备即使根分区当前只读，也还有 remount / 提权的可能，标成“部分可写”更准确
                bool partial = target.Path == "/"
                    && writable.HasValue
                    && !writable.Value
                    && _service.IsRootAvailable;
                item.Content = BuildLocationItemContent(target, active, writable, partial);
                locationMenuPanel.Children.Add(item);
            }
        }

        /// <summary>
        /// 位置菜单里的一行：左侧圆角图标块，中间标题与路径副标题，
        /// 右侧读写 / 部分可写 / 只读标签，当前项末尾再加对号。
        /// </summary>
        private FrameworkElement BuildLocationItemContent(LocationEntry entry, bool active, bool? writable, bool partiallyWritable = false)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var badge = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(7),
                Background = active ? LocationAccentBrush : LocationBadgeIdleBrush,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            badge.Child = new System.Windows.Shapes.Path
            {
                Data = entry.Icon,
                Width = 15,
                Height = 15,
                Stretch = Stretch.Uniform,
                Fill = Brushes.Transparent,
                Stroke = active ? Brushes.White : LocationAccentBrush,
                StrokeThickness = 1.4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            row.Children.Add(badge);

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock
            {
                Text = entry.Title,
                FontSize = 12.5,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            text.Children.Add(new TextBlock
            {
                Text = entry.Subtitle,
                FontSize = 11,
                Foreground = LocationSubtitleBrush,
                Margin = new Thickness(0, 1, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(text, 1);
            row.Children.Add(text);

            if (writable.HasValue || partiallyWritable)
            {
                bool canWrite = writable.GetValueOrDefault();
                string label = partiallyWritable ? L.Get("S1143") : canWrite ? L.Get("S0724") : L.Get("S0725");
                var tag = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 1.5, 6, 1.5),
                    Background = canWrite ? LocationWritableTagBrush : LocationReadOnlyTagBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0),
                    Child = new TextBlock
                    {
                        Text = label,
                        FontSize = 10.5,
                        Foreground = canWrite ? LocationWritableTextBrush : LocationReadOnlyTextBrush
                    }
                };
                Grid.SetColumn(tag, 2);
                row.Children.Add(tag);
            }

            if (active)
            {
                var check = new TextBlock
                {
                    Text = "✓",
                    FontSize = 13,
                    Foreground = LocationAccentBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 2, 0)
                };
                Grid.SetColumn(check, 3);
                row.Children.Add(check);
            }
            return row;
        }

        private void OpenPackageLocate()
        {
            if (_busy) return;
            HideImagePreview();
            // 保留上次的搜索条件与选中的应用，重新打开后直接定位到该应用
            locatePopup.IsOpen = true;

            if (_locateLoaded)
            {
                ApplyLocateFilter();
                locateSearchBox.Focus();
                return;
            }
            UpdateLocateButtons();
            if (_locateLoading) return;

            _locateLoading = true;
            locateStatusText.Text = L.Get("S0309");
            var thread = new Thread(() =>
            {
                string error;
                Dictionary<string, string> apkPaths = _service.ListPackageApkPaths(out error);
                List<string> packages;
                if (apkPaths != null && apkPaths.Count > 0)
                {
                    packages = apkPaths.Keys.ToList();
                    packages.Sort(StringComparer.OrdinalIgnoreCase);
                }
                else
                {
                    packages = _service.ListAllPackages(out error);
                    apkPaths = new Dictionary<string, string>(StringComparer.Ordinal);
                }
                List<string> systemNames = _service.ListSystemPackages(out _);
                var systemPackages = new HashSet<string>(systemNames, StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> labels = null;
                Dictionary<string, ImageSource> icons = null;
                HashSet<string> resolvedLabels = null;
                HashSet<string> failedIcons = null;
                try
                {
                    labels = AppLabelStore.GetLabels(_deviceKey, packages);
                    icons = AppIconStore.GetIcons(_deviceKey, packages);
                    resolvedLabels = AppLabelStore.GetResolvedNames(_deviceKey, packages);
                    failedIcons = AppLabelStore.GetIconFailed(_deviceKey, packages);
                }
                catch { }

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _locateLoading = false;
                    if (_closed) return;
                    if (packages.Count == 0)
                    {
                        _locateAll = new List<PackageLocateItem>();
                        locateList.ItemsSource = null;
                        locateStatusText.Text = string.IsNullOrEmpty(error) ? L.Get("S1144") : error;
                        UpdateLocateButtons();
                        return;
                    }

                    ImageSource fallbackIcon = FileIcons.GetPackageIcon(true);
                    var items = new List<PackageLocateItem>();
                    _locateByPackage.Clear();
                    foreach (string package in packages)
                    {
                        string label = null;
                        if (labels != null) labels.TryGetValue(package, out label);

                        string apkPath = null;
                        apkPaths.TryGetValue(package, out apkPath);

                        ImageSource icon = null;
                        bool hasIcon = icons != null && icons.TryGetValue(package, out icon) && icon != null;
                        if (!hasIcon) icon = fallbackIcon;

                        bool hasLabel = !string.IsNullOrEmpty(label);
                        bool labelSettled = hasLabel
                            || (resolvedLabels != null && resolvedLabels.Contains(package));
                        bool iconSettled = hasIcon
                            || (failedIcons != null && failedIcons.Contains(package));
                        var item = new PackageLocateItem
                        {
                            Package = package,
                            ApkPath = apkPath,
                            IsSystem = systemPackages.Contains(package),
                            Label = label,
                            Icon = icon,
                            HasCachedLabel = hasLabel,
                            HasCachedIcon = hasIcon,
                            LabelSettled = labelSettled,
                            IconSettled = iconSettled,
                            // 没有缓存名称且会被后台解析的条目先显示“正在读取应用信息…”
                            IsReading = !hasLabel && (!labelSettled || !iconSettled)
                                && !string.IsNullOrEmpty(apkPath)
                        };
                        items.Add(item);
                        _locateByPackage[package] = item;
                    }
                    _locateAll = items.OrderBy(o => o.Package, StringComparer.OrdinalIgnoreCase).ToList();
                    _locateLoaded = true;
                    ApplyLocateFilter();
                    StartLocateResolver();
                    if (locatePopup.IsOpen) locateSearchBox.Focus();
                }));
            })
            {
                IsBackground = true,
                Name = "package-locate-list"
            };
            thread.Start();
        }

        private void StartLocateResolver()
        {
            StopLocateResolver();
            var pending = new List<AppInfo>();
            foreach (PackageLocateItem item in _locateAll)
            {
                if (item.LabelSettled && item.IconSettled) continue;
                if (string.IsNullOrEmpty(item.ApkPath)) continue;
                pending.Add(new AppInfo
                {
                    PackageName = item.Package,
                    ApkPath = item.ApkPath,
                    IsSystem = item.IsSystem
                });
            }
            if (pending.Count == 0) return;

            var resolver = new AppLabelResolver(_adbPath, _serial, _deviceKey, Dispatcher,
                message => { }, 3);
            _locateResolver = resolver;
            resolver.ItemResolved += (app, label, version, done, total) =>
            {
                if (_closed) return;
                PackageLocateItem item;
                if (!_locateByPackage.TryGetValue(app.PackageName, out item)) return;

                item.IsReading = false;
                if (!string.IsNullOrEmpty(label)) item.Label = label;
            };
            resolver.ItemIconResolved += app =>
            {
                if (_closed) return;
                PackageLocateItem item;
                if (!_locateByPackage.TryGetValue(app.PackageName, out item)) return;
                ImageSource image = AppIconStore.GetIcon(_deviceKey, app.PackageName);
                if (image != null)
                {
                    item.Icon = image;
                }
            };
            resolver.Aborted += message =>
            {
                if (_closed) return;
                foreach (PackageLocateItem item in _locateAll)
                {
                    if (item.IsReading) item.IsReading = false;
                }
            };
            resolver.Start(pending);
        }

        private void StopLocateResolver()
        {
            if (_locateResolver != null)
            {
                _locateResolver.Stop();
                _locateResolver = null;
            }
        }

        private void locateSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            ApplyLocateFilter();
        }

        private void locateList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var selected = locateList.SelectedItem as PackageLocateItem;
            if (selected != null)
            {
                _locateLastPackage = selected.Package;
            }
            UpdateLocateButtons();
        }

        private void ApplyLocateFilter()
        {
            if (!_locateLoaded || _closed) return;
            string keyword = (locateSearchBox.Text ?? string.Empty).Trim();
            List<PackageLocateItem> filtered;
            if (keyword.Length == 0)
            {
                filtered = new List<PackageLocateItem>(_locateAll);
            }
            else
            {
                filtered = _locateAll.Where(o =>
                    o.Package.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0
                    || (!string.IsNullOrEmpty(o.Label)
                        && o.Label.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
            }
            locateList.ItemsSource = filtered;
            locateStatusText.Text = filtered.Count == 0
                ? L.Get("S1145")
                : " " + L.Get("S0729") + " " + _locateAll.Count + " " + L.Get("S1146")
                    + (keyword.Length > 0 ? L.Get("S1147") + filtered.Count + L.Get("S1148") : string.Empty);
            RestoreLocateSelection();
        }

        /// <summary>列表重建后若上次选中的应用仍在当前筛选结果里，自动选中并滚动到该行。</summary>
        private void RestoreLocateSelection()
        {
            if (!string.IsNullOrEmpty(_locateLastPackage))
            {
                PackageLocateItem match = null;
                foreach (object raw in locateList.Items)
                {
                    var candidate = raw as PackageLocateItem;
                    if (candidate != null
                        && string.Equals(candidate.Package, _locateLastPackage, StringComparison.OrdinalIgnoreCase))
                    {
                        match = candidate;
                        break;
                    }
                }
                if (match != null)
                {
                    locateList.SelectedItem = match;
                    locateList.ScrollIntoView(match);
                }
            }
            UpdateLocateButtons();
        }

        private void UpdateLocateButtons()
        {
            bool enabled = !_busy && locateList.SelectedItem is PackageLocateItem;
            locatePrivateButton.IsEnabled = enabled;
            locateExternalButton.IsEnabled = enabled;
            locateObbButton.IsEnabled = enabled;
            locateApkButton.IsEnabled = enabled;
        }

        private void locateTarget_Click(object sender, RoutedEventArgs e)
        {
            var item = locateList.SelectedItem as PackageLocateItem;
            var button = sender as Button;
            string target = button == null ? null : button.Tag as string;
            if (item == null || string.IsNullOrEmpty(target)) return;

            if (_busy) return;
            TryLocatePackageDirectory(item.Package, target);
        }


        /// <summary>
        /// 按包名打开目标目录：私有数据先判断 root 或 run-as 可访问性，
        /// 外部数据、OBB 与安装包目录在后台解析并确认存在后再跳转。
        /// </summary>
        private void TryLocatePackageDirectory(string package, string target)
        {
            if (string.IsNullOrEmpty(package)) return;
            SetStatus(L.Get("S1149") + " " + package + " …");

            var thread = new Thread(() =>
            {
                string error = null;
                string path = null;
                bool root = false;
                bool runAs = false;
                bool exists = true;
                try
                {
                    if (target == "private")
                    {
                        root = _service.IsShellRoot();
                        if (!root)
                        {
                            Dictionary<string, string> probe =
                                _service.ProbeRunAsBatch(new List<string> { package }, out error);
                            runAs = probe != null && probe.ContainsKey(package);
                        }
                        path = "/data/data/" + package;
                    }
                    else if (target == "apk")
                    {
                        List<string> apks = _service.ResolvePackageApkPaths(package, out error);
                        if (apks == null || apks.Count == 0)
                        {
                            exists = false;
                        }
                        else
                        {
                            path = DeviceFileService.ParentPath(apks[0]);
                        }
                    }
                    else
                    {
                        string parentRoot = target == "obb" ? AndroidObbPath : AndroidDataPath;
                        path = parentRoot + "/" + package;
                        exists = _service.IsDirectoryAsShell(path);
                        if (!exists && string.IsNullOrEmpty(error))
                        {
                            error = L.Get("S1150") + path;
                        }
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    exists = false;
                }

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed) return;
                    if (_busy)
                    {
                        SetStatus(L.Get("S1151"));
                        return;
                    }

                    if (target == "private")
                    {
                        if (root || runAs)
                        {
                            _rootShell = root;
                            EnterAppData(package);
                            ShowActionTip(L.Get("S1152") + path, true);
                        }
                        else
                        {
                            SetStatus(L.Get("S1153"));
                            ShowActionTip(
                                L.Get("S2552") + package + L.Get("S1154"),
                                false);
                        }
                        return;
                    }

                    if (path == null || !exists)
                    {
                        SetStatus(L.Get("S1155"));
                        ShowActionTip(string.IsNullOrEmpty(error) ? L.Get("S1155") : error, false);
                        return;
                    }

                    string targetLabel = target == "apk" ? L.Get("S0047") : target == "obb" ? L.Get("S0045") : L.Get("S1156");
                    PushNavHistory();
                    LeaveSpecialModes();
                    Navigate(path);
                    ShowActionTip(L.Get("S1157") + targetLabel + "：" + path, true);
                }));
            })
            {
                IsBackground = true,
                Name = "package-locate-open"
            };
            thread.Start();
        }

        /// <summary>位置按钮图标跟随当前所在位置：应用私有数据、临时目录、共享存储还是其它系统目录。</summary>
        private void UpdateLocationButton()
        {
            if (locationButton == null) return;

            bool inAppData = IsInAppDataView();
            string current = _inPackageList ? string.Empty : NormalizeRootPath(_currentPath);
            bool inTmp = !string.IsNullOrEmpty(current) && IsSameOrDescendant(current, "/data/local/tmp");
            bool inStorage = !string.IsNullOrEmpty(current) && InAnyStorageRoot(current);

            locationAppDataGlyph.Visibility = inAppData ? Visibility.Visible : Visibility.Collapsed;
            locationTmpGlyph.Visibility = !inAppData && inTmp ? Visibility.Visible : Visibility.Collapsed;
            locationStorageGlyph.Visibility = !inAppData && !inTmp && inStorage
                ? Visibility.Visible : Visibility.Collapsed;
            locationRootGlyph.Visibility = inAppData || inTmp || inStorage
                ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>当前是否在应用私有数据视图：应用列表，或站在可调试应用的数据目录里。</summary>
        private bool IsInAppDataView()
        {
            return _inPackageList
                || !string.IsNullOrEmpty(_runAsPackage)
                || !string.IsNullOrEmpty(_appListEntryPackage);
        }

        /// <summary>当前路径是否位于内部存储或某个已挂载外置卷内。</summary>
        private bool InAnyStorageRoot(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (IsSameOrDescendant(path, "/sdcard")) return true;
            if (_storageRoots == null) return false;
            foreach (StorageRoot root in _storageRoots)
            {
                if (IsSameOrDescendant(path, root.Path)) return true;
            }
            return false;
        }

        private void up_Click(object sender, RoutedEventArgs e)
        {
            GoBack();
        }

        private static ScrollViewer FindScrollViewer(DependencyObject root)
        {
            if (root == null) return null;
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                ScrollViewer viewer = child as ScrollViewer;
                if (viewer != null) return viewer;
                viewer = FindScrollViewer(child);
                if (viewer != null) return viewer;
            }
            return null;
        }

        private double CurrentListScrollOffset()
        {
            ScrollViewer viewer = FindScrollViewer(fileList);
            return viewer == null ? 0 : viewer.VerticalOffset;
        }

        private void RestoreListScroll(double offset)
        {
            // 立即布局并定位，不排队到后台优先级；ScrollToVerticalOffset 本身无动画，
            // 在同一帧里完成就不会让用户看到滚动过程。数据仍照常重新请求。
            fileList.UpdateLayout();
            ScrollViewer viewer = FindScrollViewer(fileList);
            if (viewer == null) return;
            viewer.UpdateLayout();
            viewer.ScrollToVerticalOffset(offset);
        }

        /// <summary>记录跳转前的位置；只用于双击进入目录，不用在刷新和原地操作上。</summary>
        private NavHistoryEntry CaptureNavEntry()
        {
            if (_inPackageList)
            {
                return new NavHistoryEntry
                {
                    Path = _packageListReturnPath,
                    FromPackageList = true,
                    RunAsPackage = _runAsPackage,
                    AppListEntryPackage = _appListEntryPackage,
                    ScrollOffset = CurrentListScrollOffset()
                };
            }
            return new NavHistoryEntry
            {
                Path = _currentPath,
                RunAsPackage = _runAsPackage,
                AppListEntryPackage = _appListEntryPackage,
                ScrollOffset = CurrentListScrollOffset()
            };
        }

        private void PushNavHistory()
        {
            if (_busy || _navInFlight) return;
            _navHistory.Push(CaptureNavEntry());
            _navInFlight = true;
        }

        /// <summary>优先回到历史位置；没有历史时保持原来的“返回上一级”行为。</summary>
        private void GoBack()
        {
            if (_busy || _navInFlight) return;
            if (_navHistory.Count == 0)
            {
                GoUp();
                return;
            }

            NavHistoryEntry entry = _navHistory.Pop();
            if (entry.FromPackageList)
            {
                ShowPackageList(false);
                RestoreListScroll(entry.ScrollOffset);
                return;
            }

            if (string.IsNullOrEmpty(entry.RunAsPackage)) ExitAppData();
            else
            {
                _runAsPackage = entry.RunAsPackage;
                _service.RunAsPackage = entry.RunAsPackage;
            }
            _appListEntryPackage = entry.AppListEntryPackage;
            _pendingScrollRestore = entry.ScrollOffset;
            Navigate(entry.Path);
        }

        /// <summary>
        /// 返回上一级目录：应用列表 → 进入前的目录；
        /// 应用私有目录根 → 回到应用列表；根目录 / 没有上级，直接忽略。
        /// </summary>
        private void GoUp()
        {
            // 已在根目录：这个按钮只表示“返回上级”，没有上级就什么也不做
            if (!_inPackageList
                && string.Equals(DeviceFileService.Normalize(_currentPath), "/", StringComparison.Ordinal))
            {
                return;
            }

            if (_inPackageList)
            {
                Navigate(_packageListReturnPath);
                return;
            }

            // root 设备从应用列表进入时没有 run-as 身份，但仍应在应用根回到应用列表，
            // 否则会普通上溯到 /data/data。
            if (string.IsNullOrEmpty(_runAsPackage) && !string.IsNullOrEmpty(_appListEntryPackage))
            {
                if (IsAppListEntryRoot(_currentPath))
                {
                    ShowPackageList(false);
                    return;
                }

                string parent = DeviceFileService.ParentPath(_currentPath);
                if (!IsInsideAppListEntry(parent)) _appListEntryPackage = null;
                Navigate(parent);
                return;
            }

            if (!string.IsNullOrEmpty(_runAsPackage))
            {
                if (IsAppDataRoot(_currentPath))
                {
                    // 从应用目录返回：直接用上次的应用列表，不再重新探测
                    ShowPackageList(false);
                    return;
                }

                string parent = DeviceFileService.ParentPath(_currentPath);
                if (!IsInsideAppData(parent))
                {
                    ShowPackageList(false);
                    return;
                }
                Navigate(parent);
                return;
            }

            Navigate(DeviceFileService.ParentPath(_currentPath));
        }

        /// <summary>
        /// 返回上级按钮只在确实有上级时可用：根目录 / 下禁用，避免点它变成原地刷新；
        /// </summary>
        private void UpdateUpButton()
        {
            if (upButton == null) return;

            bool atRoot = !_inPackageList
                && string.Equals(DeviceFileService.Normalize(_currentPath), "/", StringComparison.Ordinal);
            bool hasHistory = _navHistory.Count > 0;
            upButton.IsEnabled = hasHistory || !atRoot;
            upButton.ToolTip = hasHistory
                ? L.Get("S1158")
                : atRoot
                    ? L.Get("S2553")
                    : L.Get("S0024");
        }

        private void go_Click(object sender, RoutedEventArgs e)
        {
            if (_inPackageList)
            {
                // 主动点“前往”：重新读取应用列表
                ShowPackageList(true);
                return;
            }
            Navigate(pathBox.Text);
        }


        private void fileList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            // MouseDoubleClick 对右键双击也会触发：只允许左键双击进入目录/应用数据
            if (e.ChangedButton != MouseButton.Left) return;

            OpenEntry(fileList.SelectedItem as DeviceFileEntry);
        }

        /// <summary>右键菜单的「打开」：与双击同一套语义。</summary>
        private void contextOpen_Click(object sender, RoutedEventArgs e)
        {
            OpenEntry(_contextEntry ?? fileList.SelectedItem as DeviceFileEntry);
        }

        /// <summary>
        /// 打开一个条目：应用列表行进入其私有目录，目录进入，文件（含链接）下载。
        /// 双击与右键菜单都走这里，保证两种入口行为一致。
        /// </summary>
        private void OpenEntry(DeviceFileEntry entry)
        {
            if (entry == null || _busy) return;

            // 应用列表里的一行：进入该应用的私有目录
            if (entry.Package != null)
            {
                // 非 debug 包在 root 设备上同样可以进（CanOpen 已在构建列表时算好）
                if (entry.CanOpen)
                {
                    EnterAppData(entry.Package);
                }
                else
                {
                    SetStatus(L.Get("S1159"));
                }
                return;
            }

            if (_inPackageList) return;

            if (entry.IsDirectory)
            {
                PushNavHistory();
                Navigate(entry.FullPath);
                return;
            }

            // 符号链接可能是目录（如 /sdcard -> /storage/self/primary）：
            // 列目录时已经解析过目标类型，能直接决定进入还是下载；没解析出来才现场再问一次
            if (entry.IsLink)
            {
                if (entry.LinkTargetIsDirectory == true)
                {
                    PushNavHistory();
                    Navigate(entry.FullPath);
                }
                else if (entry.LinkTargetIsDirectory == false)
                {
                    DownloadEntries(new List<DeviceFileEntry> { entry });
                }
                else
                {
                    OpenLink(entry);
                }
                return;
            }

            DownloadEntries(new List<DeviceFileEntry> { entry });
        }

        /// <summary>解析符号链接指向：目录则进入，文件则下载。</summary>
        private void OpenLink(DeviceFileEntry entry)
        {
            if (_busy) return;

            _busy = true;
            SetStatus(L.Get("S1160") + entry.Name + " …");

            var thread = new Thread(() =>
            {
                bool isDirectory = _service.IsDirectory(entry.FullPath);

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed) return;

                    _busy = false;

                    if (isDirectory)
                    {
                        PushNavHistory();
                        Navigate(entry.FullPath);
                    }
                    else
                    {
                        DownloadEntries(new List<DeviceFileEntry> { entry });
                    }
                }));
            })
            {
                IsBackground = true,
                Name = "file-link"
            };
            thread.Start();
        }

        private void properties_Click(object sender, RoutedEventArgs e)
        {
            ShowProperties();
        }

        /// <summary>没有选中项时，用当前目录构造一个只用于属性统计的临时条目。</summary>
        private DeviceFileEntry CreateCurrentDirectoryEntry()
        {
            string path = DeviceFileService.Normalize(_currentPath);
            int slash = path.LastIndexOf('/');
            string name = path == "/" ? "/" : (slash >= 0 ? path.Substring(slash + 1) : path);
            return new DeviceFileEntry
            {
                Name = string.IsNullOrEmpty(name) ? path : name,
                FullPath = path,
                IsDirectory = true,
                Modified = DateTime.MinValue
            };
        }

        /// <summary>
        /// 打开属性窗口：有选中项时查看选中项；没有选中项时分析当前目录。
        /// </summary>
        private void ShowProperties()
        {
            if (_busy) return;
            List<DeviceFileEntry> selected = SelectedEntries();
            if (selected.Count == 0)
            {
                if (_inPackageList) return;
                selected = new List<DeviceFileEntry> { CreateCurrentDirectoryEntry() };
            }

            bool root = _rootShell || _service.IsShellRoot();
            var window = new FilePropertyWindow(_service, selected, _currentPath, _inPackageList,
                _runAsPackage, root, _deviceName, DeviceBadge);
            window.Owner = this;
            window.ShowDialog();
        }

        /// <summary>鼠标侧键下键（XButton1）作为后退快捷键，和工具栏后退按钮同一语义。</summary>
        private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.XButton1 || e.ButtonState != MouseButtonState.Pressed) return;

            GoBack();
            e.Handled = true;
        }

        /// <summary>
        /// 窗口级快捷键：不依赖焦点在哪个控件上。
        /// 路径输入框获得焦点时只接管 Enter（跳转），其余按键保留给输入框编辑。
        /// </summary>
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (pathBox.IsKeyboardFocusWithin)
            {
                if (e.Key == Key.Enter)
                {
                    Navigate(pathBox.Text);
                    e.Handled = true;
                }
                return;
            }
            if (filterTextBox.IsKeyboardFocusWithin || locateSearchBox.IsKeyboardFocusWithin
                || favoritesSearchBox.IsKeyboardFocusWithin)
            {
                return;
            }

            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            bool ctrlDown = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            bool shiftDown = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            bool altDown = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
            if (ctrlDown && shiftDown && !altDown && key == Key.A)
            {
                InvertSelection();
                e.Handled = true;
                return;
            }

            bool altOnly = (Keyboard.Modifiers & ModifierKeys.Alt) != 0
                && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0;
            if (altOnly && key == Key.Enter)
            {
                ShowProperties();
                e.Handled = true;
                return;
            }

            bool ctrlOnly = (Keyboard.Modifiers & ModifierKeys.Control) != 0
                && (Keyboard.Modifiers & (ModifierKeys.Alt | ModifierKeys.Shift)) == 0;
            if (ctrlOnly)
            {
                if (e.Key == Key.A)
                {
                    fileList.SelectAll();
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.C)
                {
                    BeginClipboard(false);
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.X)
                {
                    BeginClipboard(true);
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.V)
                {
                    paste_Click(this, null);
                    e.Handled = true;
                    return;
                }
            }

            if (e.Key == Key.F5)
            {
                if (_inPackageList) ShowPackageList(true);
                else Navigate(_currentPath);
                e.Handled = true;
            }
            else if (e.Key == Key.Back)
            {
                GoBack();
                e.Handled = true;
            }
            else if (e.Key == Key.Delete)
            {
                if (!_inPackageList) DeleteSelected();
                e.Handled = true;
            }
        }

        // ---------------------------------------------------------------- Ctrl + 左键划过多选

        private void fileList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // 只支持按住 Ctrl 的划过选择；点在滚动条上交给滚动条
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0
                || IsOverScrollBar(e.OriginalSource as DependencyObject))
            {
                _ctrlDragSelecting = false;
                return;
            }

            _ctrlDragSelecting = true;
            _ctrlDragActive = false;
            _dragStartPoint = e.GetPosition(fileList);
        }

        private void fileList_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (!_ctrlDragSelecting || e.LeftButton != MouseButtonState.Pressed)
            {
                return;
            }

            // 中途松开 Ctrl 视为结束
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
            {
                _ctrlDragSelecting = false;
                _ctrlDragActive = false;
                return;
            }

            Point point = e.GetPosition(fileList);

            // 移动超过阈值才开始选中，避免 Ctrl + 单击时误触
            if (!_ctrlDragActive)
            {
                if (Math.Abs(point.X - _dragStartPoint.X) < 5 && Math.Abs(point.Y - _dragStartPoint.Y) < 5)
                {
                    return;
                }

                _ctrlDragActive = true;
            }

            System.Windows.Controls.ListViewItem item = GetItemAt(point);
            if (item != null && !item.IsSelected)
            {
                item.IsSelected = true;
            }

            e.Handled = true;
        }

        private void fileList_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            _ctrlDragSelecting = false;
            _ctrlDragActive = false;
        }

        /// <summary>取坐标点下的列表项（不在任何项上时返回 null）。</summary>
        private System.Windows.Controls.ListViewItem GetItemAt(Point point)
        {
            HitTestResult hit = VisualTreeHelper.HitTest(fileList, point);
            if (hit == null) return null;

            return System.Windows.Controls.ItemsControl.ContainerFromElement(fileList, hit.VisualHit)
                as System.Windows.Controls.ListViewItem;
        }

        private static bool IsOverScrollBar(DependencyObject source)
        {
            return IsInsideVisual<System.Windows.Controls.Primitives.ScrollBar>(source);
        }

        /// <summary>沿视觉树向上查找是否落在某个控件内部（列头、滚动条等）。</summary>
        private static bool IsInsideVisual<T>(DependencyObject source) where T : DependencyObject
        {
            while (source != null)
            {
                if (source is T) return true;
                try
                {
                    source = VisualTreeHelper.GetParent(source);
                }
                catch
                {
                    return false;
                }
            }
            return false;
        }

        /// <summary>
        /// 列头与滚动条上不弹右键菜单：这两个位置的右键不属于列表内容，
        /// 菜单里的操作没有明确目标，交给滚动/排序本身更符合预期。
        /// </summary>
        private void fileList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            // 右键菜单会盖住预览浮层，先收起来
            HideImagePreview();

            DependencyObject source = e.OriginalSource as DependencyObject;
            if (IsOverScrollBar(source) || IsInsideVisual<GridViewColumnHeader>(source))
            {
                e.Handled = true;
            }
        }

        #endregion

        #region 《上传 / 下载》

        /// <summary>拖入时统计文件夹/文件数量并提示，同时判定是否允许放下。</summary>
        private void fileList_DragEnter(object sender, DragEventArgs e)
        {
            // 开始拖拽上传时收起预览，免得浮层挡住拖放提示
            HideImagePreview();
            EvaluateDrop(e.Data);
            e.Effects = _dragValid ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        /// <summary>拖拽过程中保持提示与光标一致（DragEnter 未触发时兜底再算一次）。</summary>
        private void fileList_DragOver(object sender, DragEventArgs e)
        {
            if (!_dragValid) EvaluateDrop(e.Data);
            e.Effects = _dragValid ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        /// <summary>
        /// 拖拽离开。列表项之间移动也会冒泡 DragLeave，
        /// 所以只有指针真正离开列表范围时才隐藏提示，避免闪烁。
        /// </summary>
        private void fileList_DragLeave(object sender, DragEventArgs e)
        {
            Point p = e.GetPosition(fileList);
            if (p.X >= 0 && p.Y >= 0 && p.X <= fileList.ActualWidth && p.Y <= fileList.ActualHeight)
            {
                return;
            }
            HideDropHint();
        }

        /// <summary>分析拖入的内容：统计文件夹/文件数量，并给出可拖拽与否的提示。</summary>
        private void EvaluateDrop(IDataObject data)
        {
            string[] paths = (data != null && data.GetDataPresent(DataFormats.FileDrop))
                ? data.GetData(DataFormats.FileDrop) as string[]
                : null;

            if (paths == null || paths.Length == 0)
            {
                _dragValid = false;
                ShowDropHint(L.Get("S1161"), false);
                return;
            }

            if (_inPackageList)
            {
                _dragValid = false;
                ShowDropHint(L.Get("S1162"), false);
                return;
            }

            if (_currentPathInaccessible)
            {
                _dragValid = false;
                ShowDropHint(L.Get("S1163"), false);
                return;
            }

            if (_busy)
            {
                _dragValid = false;
                ShowDropHint(L.Get("S1164"), false);
                return;
            }

            int folders = 0;
            int files = 0;
            int unsupported = 0;
            foreach (string path in paths)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    unsupported++;
                }
                else if (Directory.Exists(path))
                {
                    folders++;
                }
                else if (File.Exists(path))
                {
                    files++;
                }
                else
                {
                    unsupported++;
                }
            }

            if (folders == 0 && files == 0)
            {
                _dragValid = false;
                ShowDropHint(L.Get("S1165"), false);
                return;
            }

            _dragValid = true;

            string text;
            if (folders > 0 && files > 0)
            {
                text = L.Get("S1166") + " " + folders + " " + L.Get("S1167") + files + " " + L.Get("S1061");
            }
            else if (folders > 0)
            {
                text = L.Get("S1166") + " " + folders + " " + L.Get("S1168");
            }
            else
            {
                text = L.Get("S1166") + " " + files + " " + L.Get("S1061");
            }

            if (unsupported > 0)
            {
                text += "（" + unsupported + " " + L.Get("S1169");
            }

            ShowDropHint(text, true);
        }

        private void ShowDropHint(string text, bool valid)
        {
            dropHintText.Text = text;
            // 可用时主题蓝底白字；不可用时翻成白底深红字，蓝底上的浅色红字对比太低会发虚
            dropHintCard.Background = valid
                ? (Brush)FindResource("TipToastBackground")
                : Brushes.White;
            dropHintText.Foreground = valid
                ? Brushes.White
                : new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C));
            dropHintBorder.Visibility = Visibility.Visible;

            // 提示显示期间巡检鼠标状态，防止漏发的 DragLeave 让提示一直挂着
            _dropHintWatch.Start();
        }

        private void HideDropHint()
        {
            _dropHintWatch.Stop();
            dropHintBorder.Visibility = Visibility.Collapsed;
            _dragValid = false;
        }

        private void fileList_Drop(object sender, DragEventArgs e)
        {
            HideDropHint();

            if (_busy || _inPackageList) return;

            string[] paths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (paths == null || paths.Length == 0) return;

            var items = new List<TransferItem>();
            foreach (string path in paths)
            {
                try
                {
                    if (Directory.Exists(path))
                    {
                        items.Add(new TransferItem(true, path,
                            DeviceFileService.JoinDevicePath(_currentPath, new DirectoryInfo(path).Name)));
                    }
                    else if (File.Exists(path))
                    {
                        items.Add(new TransferItem(true, path,
                            DeviceFileService.JoinDevicePath(_currentPath, Path.GetFileName(path))));
                    }
                }
                catch
                {
                    // 单个路径异常不影响其它条目
                }
            }

            if (items.Count > 0) RunTransfer(L.Get("S1170"), items);
            e.Handled = true;
        }

        private void uploadFile_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || _inPackageList) return;

            var dialog = new OpenFileDialog
            {
                Title = L.Get("S1171"),
                Multiselect = true,
                CheckFileExists = true
            };
            if (dialog.ShowDialog(this) != true) return;

            var items = new List<TransferItem>();
            foreach (string file in dialog.FileNames)
            {
                items.Add(new TransferItem(true, file,
                    DeviceFileService.JoinDevicePath(_currentPath, Path.GetFileName(file))));
            }
            RunTransfer(L.Get("S1170"), items);
        }

        private void uploadFolder_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || _inPackageList) return;

            string folder = PickFolder(L.Get("S1172"), null);
            if (folder == null) return;

            string name = new DirectoryInfo(folder).Name;
            var items = new List<TransferItem>
            {
                new TransferItem(true, folder, DeviceFileService.JoinDevicePath(_currentPath, name))
            };
            RunTransfer(L.Get("S1170"), items);
        }

        private void download_Click(object sender, RoutedEventArgs e)
        {
            List<DeviceFileEntry> selected = SelectedEntries();
            if (selected.Count == 0)
            {
                SetStatus(_inPackageList
                    ? L.Get("S1173")
                    : L.Get("S1174"));
                return;
            }

            // 应用列表里的行没有真实路径：整批按「应用私有数据」处理
            if (_inPackageList || selected.All(o => o.Package != null))
            {
                DownloadAppData(selected);
                return;
            }

            DownloadEntries(selected);
        }

        /// <summary>
        /// 下载应用私有数据：每个应用对应一个本地目录（目标/包名），逐包串行取回。
        /// run-as 身份是单值，同一时刻只能以一个应用的身份读；root 设备则由普通 shell 直接读。
        /// </summary>
        private void DownloadAppData(List<DeviceFileEntry> apps)
        {
            if (_busy) return;

            List<DeviceFileEntry> openable = apps
                .Where(o => o.CanOpen && !string.IsNullOrEmpty(o.Package))
                .ToList();
            int skipped = apps.Count - openable.Count;

            if (openable.Count == 0)
            {
                SetStatus(_rootShell
                    ? L.Get("S1175")
                    : L.Get("S1176"));
                return;
            }

            string target = PickFolder(L.Get("S1177"), _lastLocalDirectory);
            if (target == null) return;
            _lastLocalDirectory = target;

            // 私有目录是逐文件写入的，本地同名文件会被静默覆盖，开始前统一确认一次
            if (openable.Exists(o => Directory.Exists(Path.Combine(target, o.Package))))
            {
                if (!Dialogs.Confirm(
                    L.Get("S1178"),
                    L.Get("S1179"), this, L.Get("S0015"), danger: true, icon: MessageBoxImage.Warning)) return;
            }

            var items = new List<TransferItem>();
            foreach (DeviceFileEntry entry in openable)
            {
                // root 设备用普通 shell 直接读，不必切换 run-as 身份；
                // 整目录 pull 交给 adb，避免为每个小文件单独起一个 adb 进程
                items.Add(_rootShell
                    ? new TransferItem(false, Path.Combine(target, entry.Package),
                        "/data/data/" + entry.Package, null, true)
                    : new TransferItem(false, Path.Combine(target, entry.Package),
                        "/data/data/" + entry.Package, entry.Package));
            }

            RunTransfer(L.Get("S1180"), items,
                skipped > 0 ? L.Get("S1181") + " " + skipped + " " + L.Get("S1182") : null);
        }

        private void DownloadEntries(List<DeviceFileEntry> entries)
        {
            if (_busy || _inPackageList || entries == null || entries.Count == 0) return;

            // 应用列表里的“应用条目”不是真实路径，不能当文件下载
            entries = entries.Where(o => o.Package == null).ToList();
            if (entries.Count == 0)
            {
                SetStatus(L.Get("S1183"));
                return;
            }

            // 应用私有目录里的文件夹由 DeviceFileService 递归逐个文件取回（run-as 不能用 pull）
            string target = PickFolder(L.Get("S1184"), _lastLocalDirectory);
            if (target == null) return;
            _lastLocalDirectory = target;

            var items = new List<TransferItem>();
            foreach (DeviceFileEntry entry in entries)
            {
                items.Add(new TransferItem(false, Path.Combine(target, entry.Name), entry.FullPath));
            }
            RunTransfer(L.Get("S1180"), items);
        }

        private void RunTransfer(string action, List<TransferItem> items, string note = null)
        {
            if (items == null || items.Count == 0) return;

            _busy = true;
            _cancelRequested = false;
            _conflictAll = null;
            // 新一批不沿用上一批的节流时间戳；往回拨 1 秒保证首条进度不被节流掉
            // （TickCount 约 25 天回绕一次，这里用 unchecked 让差值计算照常成立）
            _lastProgressTick = unchecked(Environment.TickCount - 1000);
            SetBusyUi(true, action + L.Get("S1185"));
            SetProgressBusy(true);

            // 每个条目整树传输（run-as 身份或 root 下的整目录 pull），不做「先扫描再逐文件」
            bool wholeEntry = _service.IsRunAsMode
                || items.Exists(o => o.RunAsPackage != null || o.TreeTransfer);

            var thread = new Thread(() =>
            {
                var stats = new TransferStats();
                var failed = new List<string>();

                // 批内进度前缀：run-as 下载时逐应用刷新，状态栏同时带上「第几个应用」
                string progressPrefix = action + L.Get("S1185");
                _service.Progress = text => UpdateStatus(progressPrefix + " · " + text);

                // 取消标志与目录缓存统一在这里重置。Transfer 内部不再重置，
                // 否则逐个文件/逐个应用调用时会把用户刚发出的取消请求抹掉。
                _service.BeginBatch();

                if (!wholeEntry)
                {
                    _service.ResolveConflict = info =>
                    {
                        try
                        {
                            return Dispatcher.Invoke(new Func<ConflictAction>(() => AskConflict(info)));
                        }
                        catch (Exception)
                        {
                            // 窗口已关闭或调度器已停止：按跳过处理，不要让后台线程崩掉
                            return ConflictAction.Skip;
                        }
                    };
                }

                try
                {
                    if (wholeEntry)
                    {
                        stats.Total = items.Count;
                        UpdateProgressTotal(stats.Total);

                        foreach (TransferItem item in items)
                        {
                            if (_cancelRequested) break;

                            // 每个应用一个身份：run-as 只能在自己的数据目录内活动
                            if (item.RunAsPackage != null) _service.RunAsPackage = item.RunAsPackage;

                            string label = ShortName(item);
                            progressPrefix = action + L.Get("S1186") + " " + label
                                + " (" + (stats.Done + 1) + "/" + stats.Total + ")";
                            UpdateStatus(progressPrefix);

                            string message;
                            if (!_service.Transfer(item.Upload, item.LocalPath, item.DevicePath, out message))
                            {
                                if (_cancelRequested) break;
                                failed.Add(label + "：" + message);
                            }

                            if (_cancelRequested) break;

                            stats.Done++;
                            stats.Failed = failed.Count;
                            ReportProgress(action, label, stats);
                        }
                    }
                    else
                    {
                        // 阶段1：扫描出全部条目（文件 + 子文件夹），进度按条目总数统计。
                        // 文件夹不论是否已存在都算一项（总数与进度保持不变），
                        // 只是「本来就有」的那些在汇总里不算「新建」。
                        UpdateStatus(action + L.Get("S1187"));
                        var entries = new List<TransferEntry>();
                        foreach (TransferItem item in items)
                        {
                            if (_cancelRequested) break;

                            string scanError;
                            List<TransferEntry> part = _service.Scan(
                                item.Upload, item.LocalPath, item.DevicePath, out scanError);

                            if (!string.IsNullOrEmpty(scanError)) failed.Add(ShortName(item) + "：" + scanError);
                            entries.AddRange(part);
                        }

                        stats.Total = entries.Count;
                        stats.TotalFiles = entries.Count(o => !o.IsDirectory);
                        stats.TotalDirs = stats.Total - stats.TotalFiles;
                        stats.Failed = failed.Count;
                        UpdateProgressTotal(stats.Total);

                        // 阶段2：逐个条目传，文件前判断冲突
                        foreach (TransferEntry entry in entries)
                        {
                            if (_cancelRequested) break;

                            string entryName = Path.GetFileName(entry.LocalPath);

                            string message;
                            TransferOutcome outcome = _service.TransferFile(entry, out message);

                            // 文件夹只建目录：成功或失败都算已处理，失败项单独计数
                            if (entry.IsDirectory)
                            {
                                if (_cancelRequested) break;

                                if (outcome == TransferOutcome.Failed)
                                {
                                    failed.Add(entryName + "：" + message);
                                    stats.Failed = failed.Count;
                                }
                                else if (entry.TargetExisted)
                                {
                                    // 目标处本来就有这个文件夹：算一项已处理，但不算「新建」
                                    stats.ExistedDirectories++;
                                }
                                else
                                {
                                    stats.AddedDirectories++;
                                }

                                stats.Done++;
                                stats.DoneDirs++;
                                ReportProgress(action, entryName, stats);
                                continue;
                            }

                            // 用户点了取消（弹窗里的「取消」或状态栏「取消」）：
                            // 这一项不算跳过，直接中止整批
                            if (_cancelRequested) break;

                            stats.Done++;
                            stats.DoneFiles++;
                            if (outcome == TransferOutcome.Skipped) stats.Skipped++;
                            else if (outcome == TransferOutcome.Overwritten) stats.Overwritten++;
                            else if (outcome == TransferOutcome.KeptBoth) stats.KeptBoth++;
                            else if (outcome == TransferOutcome.Success) stats.Added++;
                            else if (outcome == TransferOutcome.Failed)
                            {
                                if (_cancelRequested) break;
                                failed.Add(entryName + "：" + message);
                            }

                            stats.Failed = failed.Count;
                            ReportProgress(action, entryName, stats);
                        }
                    }
                }
                finally
                {
                    _service.Progress = null;
                    _service.ResolveConflict = null;
                    // 批量下载应用数据期间临时切过身份，结束后回到当前浏览状态
                    if (items.Exists(o => o.RunAsPackage != null)) _service.RunAsPackage = _runAsPackage;
                }

                bool cancelled = _cancelRequested;

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed) return;

                    _busy = false;
                    _cancelRequested = false;
                    _conflictAll = null;
                    SetBusyUi(false, null);
                    SetProgressBusy(false);

                    // 汇总把文件和文件夹分开给进度：两类单位不同，混在一起时
                    // 「151/161」与「新建 86」看起来会对不上
                    string progress;
                    if (stats.TotalFiles + stats.TotalDirs > 0)
                    {
                        var parts = new List<string>();
                        if (stats.TotalFiles > 0)
                            parts.Add(L.Get("S0694") + " " + stats.DoneFiles + "/" + stats.TotalFiles);
                        if (stats.TotalDirs > 0)
                            parts.Add(L.Get("S0069") + " " + stats.DoneDirs + "/" + stats.TotalDirs);
                        progress = string.Join("，", parts);
                    }
                    else
                    {
                        // 应用私有数据整目录传输：按应用 / 顶层条目计数
                        progress = stats.Total > 0 ? stats.Done + "/" + stats.Total : L.Get("S1188");
                    }

                    string summary = (cancelled ? action + L.Get("S1050") : action + L.Get("S0237"))
                        + "（" + progress + "）";
                    if (!string.IsNullOrEmpty(note)) summary += "，" + note;

                    // 文件用「新增」，文件夹用「新建」：目标处本来就有文件夹时只提示已存在，
                    // 不能再把它说成「新建」，否则和总数里的文件夹数对不上。
                    var added = new List<string>();
                    if (stats.Added > 0) added.Add(L.Get("S1189") + " " + stats.Added + " " + L.Get("S1061"));
                    if (stats.AddedDirectories > 0) added.Add(L.Get("S0339") + stats.AddedDirectories + L.Get("S1168"));
                    if (added.Count > 0) summary += "，" + string.Join("、", added);
                    if (stats.ExistedDirectories > 0)
                        summary += "，" + stats.ExistedDirectories + " " + L.Get("S1190");
                    if (stats.Overwritten > 0) summary += L.Get("S1191") + " " + stats.Overwritten + " " + L.Get("S1061");
                    if (stats.KeptBoth > 0) summary += L.Get("S1192") + stats.KeptBoth + L.Get("S1061");
                    if (stats.Skipped > 0) summary += L.Get("S1193") + stats.Skipped + L.Get("S1061");
                    if (stats.Failed > 0) summary += L.Get("S1194") + stats.Failed + L.Get("S0704");
                    SetStatus(summary);

                    if (failed.Count > 0)
                    {
                        Dialogs.Show(
                            L.Get("S1195") + action + L.Get("S1196") + string.Join("\r\n", failed.Take(10)),
                            L.Get("S0007"), MessageBoxImage.Warning, this);
                    }
                    else
                    {
                        ShowActionTip(summary, true);
                    }

                    // 上传会改变当前目录内容，下载不影响；统一刷新一次最简单。
                    // 应用列表不是真实目录，刷新会把窗口带到上一个目录，这里必须跳过。
                    if (!_inPackageList) Navigate(_currentPath);
                }));
            })
            {
                IsBackground = true,
                Name = "file-transfer"
            };
            thread.Start();
        }

        /// <summary>冲突询问（UI 线程）。本批已选择「全部应用」时不再弹窗。</summary>
        private ConflictAction AskConflict(ConflictInfo info)
        {
            if (_closed) return ConflictAction.Skip;
            if (_conflictAll.HasValue) return _conflictAll.Value;

            ConflictDialog dialog = new ConflictDialog(info) { Owner = this };
            bool? result = dialog.ShowDialog();

            if (_closed) return ConflictAction.Skip;

            if (dialog.Cancelled || result != true)
            {
                _cancelRequested = true;
                _service.Cancel();
                DeviceFileService sendTarget = _sendTargetService;
                if (sendTarget != null) sendTarget.Cancel();
                return ConflictAction.Skip;
            }

            if (dialog.ApplyToAll) _conflictAll = dialog.Action;
            return dialog.Action;
        }

        /// <summary>获取所有其它已连接设备：按 adb 序列号排除当前设备自己。</summary>
        private List<Device> GetSendTargetDevices()
        {
            var result = new List<Device>();
            List<Device> connected = App.MainWindowInstance?.GetTrayDevices();
            if (connected == null) return result;
            foreach (Device device in connected)
            {
                if (device == null || string.IsNullOrEmpty(device.DeviceMark)) continue;
                if (string.Equals(device.DeviceMark, _serial, StringComparison.Ordinal)) continue;
                result.Add(device);
            }
            return result;
        }

        private void PopulateSendToDeviceMenu(List<Device> devices)
        {
            ctxSendToDeviceMenuItem.Items.Clear();
            if (devices.Count == 0)
            {
                ctxSendToDeviceMenuItem.Items.Add(new MenuItem
                {
                    Header = L.Get("S1197"),
                    IsEnabled = false
                });
                return;
            }

            Geometry phoneIcon = TryFindResource("IconDevicePhone") as Geometry;
            foreach (Device device in devices)
            {
                Device target = device;
                string serial = target.DeviceMark;
                string name = string.IsNullOrEmpty(target.ShowDeviceName) ? serial : target.ShowDeviceName;
                var item = new MenuItem { Header = name, ToolTip = serial };
                if (phoneIcon != null) MenuIcon.SetData(item, phoneIcon);
                item.Click += (s, e) => Dispatcher.BeginInvoke(new Action(() => SendToDevice(target)));
                ctxSendToDeviceMenuItem.Items.Add(item);
            }
        }

        /// <summary>右键「发送到设备」：先选目标设备，再用轻型文件夹选择器选目标文件夹。</summary>
        private void SendToDevice(Device target)
        {
            if (_busy || _inPackageList || target == null || string.IsNullOrEmpty(target.DeviceMark)) return;
            string targetSerial = target.DeviceMark;
            string targetName = string.IsNullOrEmpty(target.ShowDeviceName) ? targetSerial : target.ShowDeviceName;
            List<DeviceFileEntry> selected = SelectedEntries()
                .Where(o => o.Package == null && !string.IsNullOrEmpty(o.FullPath))
                .ToList();
            if (selected.Count == 0)
            {
                SetStatus(L.Get("S1198"));
                return;
            }

            var picker = new FolderPickerWindow(_adbPath, targetSerial, targetName, target,
                _deviceName, selected.Count) { Owner = this };
            if (picker.ShowDialog() != true || string.IsNullOrEmpty(picker.SelectedPath)) return;
            RunSendToDevice(targetSerial, targetName, selected, picker.SelectedPath);
        }

        /// <summary>
        /// 跨设备发送：源设备 pull 到 PC 临时目录，再 push 到目标设备用户选定的文件夹。
        /// ADB 没有设备间直连，必然经 PC 中转；两段都复用 DeviceFileService 的传输与冲突处理。
        /// </summary>
        private void RunSendToDevice(string targetSerial, string targetName,
            List<DeviceFileEntry> entries, string targetFolder)
        {
            if (_busy || entries == null || entries.Count == 0 || string.IsNullOrEmpty(targetFolder)) return;

            string action = L.Get("S0104");
            _busy = true;
            _cancelRequested = false;
            _conflictAll = null;
            _lastProgressTick = unchecked(Environment.TickCount - 1000);
            SetBusyUi(true, action + L.Get("S1186") + " " + targetName);
            SetProgressBusy(true);

            DeviceFileService sourceService = _service;
            var targetService = new DeviceFileService(_adbPath, targetSerial);
            _sendTargetService = targetService;

            var thread = new Thread(() =>
            {
                string tempRoot = Path.Combine(Globals.CacheDirectory,
                    "send-to-device-" + Guid.NewGuid().ToString("N"));
                var stats = new TransferStats();
                var failed = new List<string>();
                var uploadGroups = new List<SendDownloadGroup>();
                bool cancelled;

                try
                {
                    Directory.CreateDirectory(tempRoot);
                    sourceService.BeginBatch();
                    sourceService.ResolveConflict = null;
                    sourceService.Progress = text => UpdateStatus(action + L.Get("S1199") + " " + text);

                    // 阶段1：扫描源设备上的选中项，下载到 PC 临时目录
                    UpdateStatus(action + L.Get("S1200"));
                    var downloadGroups = new List<SendDownloadGroup>();
                    foreach (DeviceFileEntry entry in entries)
                    {
                        if (_cancelRequested) break;
                        string localPath = Path.Combine(tempRoot, entry.Name);
                        string scanError;
                        List<TransferEntry> part = sourceService.Scan(false, localPath, entry.FullPath, out scanError);
                        if (!string.IsNullOrEmpty(scanError))
                        {
                            failed.Add(entry.Name + "：" + scanError);
                            continue;
                        }
                        downloadGroups.Add(new SendDownloadGroup
                        {
                            Name = entry.Name,
                            LocalPath = localPath,
                            Entries = part
                        });
                    }

                    var allDownload = downloadGroups.SelectMany(o => o.Entries).ToList();
                    stats.Total = allDownload.Count;
                    stats.TotalFiles = allDownload.Count(o => !o.IsDirectory);
                    stats.TotalDirs = stats.Total - stats.TotalFiles;
                    stats.Failed = failed.Count;
                    UpdateProgressTotal(stats.Total);

                    foreach (SendDownloadGroup group in downloadGroups)
                    {
                        if (_cancelRequested) break;
                        bool groupOk = true;
                        foreach (TransferEntry te in group.Entries)
                        {
                            if (_cancelRequested) break;
                            string name = Path.GetFileName(te.LocalPath);
                            string message;
                            TransferOutcome outcome = sourceService.TransferFile(te, out message);
                            if (te.IsDirectory) { stats.Done++; stats.DoneDirs++; }
                            else { stats.Done++; stats.DoneFiles++; }
                            if (outcome == TransferOutcome.Failed)
                            {
                                failed.Add(name + "：" + message);
                                stats.Failed = failed.Count;
                                groupOk = false;
                            }
                            ReportProgress(action, name, stats);
                        }
                        if (groupOk && !_cancelRequested) uploadGroups.Add(group);
                    }

                    // 阶段2：把临时目录里的完整副本上传到目标设备选定文件夹
                    if (!_cancelRequested && uploadGroups.Count > 0)
                    {
                        targetService.BeginBatch();
                        targetService.ResolveConflict = info =>
                        {
                            if (info != null)
                            {
                                // 发送是设备到设备，经 PC 中转，弹窗不应显示成「上传 电脑端 → 设备端」
                                info.IsDeviceToDevice = true;
                                info.IsMove = false;

                                // 把中转用的本地临时路径还原成源设备真实路径，便于核对
                                string relative = info.SourcePath;
                                if (!string.IsNullOrEmpty(relative))
                                {
                                    string prefix = tempRoot.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                                    if (relative.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                                        relative = relative.Substring(prefix.Length);
                                    int firstSep = relative.IndexOfAny(new[] { '\\', '/' });
                                    string topName = firstSep >= 0 ? relative.Substring(0, firstSep) : relative;
                                    string rest = firstSep >= 0
                                        ? relative.Substring(firstSep + 1).Replace('\\', '/') : string.Empty;
                                    DeviceFileEntry sourceEntry = entries.FirstOrDefault(o =>
                                        string.Equals(o.Name, topName, StringComparison.OrdinalIgnoreCase));
                                    if (sourceEntry != null)
                                    {
                                        info.SourcePath = string.IsNullOrEmpty(rest)
                                            ? sourceEntry.FullPath
                                            : DeviceFileService.JoinDevicePath(sourceEntry.FullPath, rest);
                                        if (!sourceEntry.IsDirectory)
                                        {
                                            info.SourceSize = sourceEntry.Size;
                                            if (sourceEntry.Modified != DateTime.MinValue)
                                                info.SourceModified = sourceEntry.Modified;
                                        }
                                    }
                                }
                            }
                            try
                            {
                                return Dispatcher.Invoke(new Func<ConflictAction>(() => AskConflict(info)));
                            }
                            catch (Exception)
                            {
                                return ConflictAction.Skip;
                            }
                        };
                        targetService.Progress = text =>
                            UpdateStatus(action + L.Get("S1201") + " " + targetName + " · " + text);

                        var uploadStats = new TransferStats();
                        var uploadEntries = new List<TransferEntry>();
                        UpdateStatus(action + L.Get("S1202"));
                        foreach (SendDownloadGroup group in uploadGroups)
                        {
                            if (_cancelRequested) break;
                            string devicePath = DeviceFileService.JoinDevicePath(targetFolder, group.Name);
                            string scanError;
                            List<TransferEntry> part = targetService.Scan(true, group.LocalPath, devicePath, out scanError);
                            if (!string.IsNullOrEmpty(scanError))
                            {
                                failed.Add(group.Name + "：" + scanError);
                                continue;
                            }
                            uploadEntries.AddRange(part);
                        }

                        uploadStats.Total = uploadEntries.Count;
                        uploadStats.TotalFiles = uploadEntries.Count(o => !o.IsDirectory);
                        uploadStats.TotalDirs = uploadStats.Total - uploadStats.TotalFiles;
                        uploadStats.Failed = failed.Count;
                        UpdateProgressTotal(uploadStats.Total);

                        foreach (TransferEntry te in uploadEntries)
                        {
                            if (_cancelRequested) break;
                            string name = Path.GetFileName(te.LocalPath);
                            string message;
                            TransferOutcome outcome = targetService.TransferFile(te, out message);

                            if (te.IsDirectory)
                            {
                                if (_cancelRequested) break;
                                if (outcome == TransferOutcome.Failed)
                                {
                                    failed.Add(name + "：" + message);
                                    uploadStats.Failed = failed.Count;
                                }
                                else if (te.TargetExisted) uploadStats.ExistedDirectories++;
                                else uploadStats.AddedDirectories++;
                                uploadStats.Done++;
                                uploadStats.DoneDirs++;
                                ReportProgress(action, name, uploadStats);
                                continue;
                            }

                            if (_cancelRequested) break;
                            uploadStats.Done++;
                            uploadStats.DoneFiles++;
                            if (outcome == TransferOutcome.Skipped) uploadStats.Skipped++;
                            else if (outcome == TransferOutcome.Overwritten) uploadStats.Overwritten++;
                            else if (outcome == TransferOutcome.KeptBoth) uploadStats.KeptBoth++;
                            else if (outcome == TransferOutcome.Success) uploadStats.Added++;
                            else if (outcome == TransferOutcome.Failed)
                            {
                                failed.Add(name + "：" + message);
                                uploadStats.Failed = failed.Count;
                            }
                            ReportProgress(action, name, uploadStats);
                        }
                        stats = uploadStats;
                    }
                }
                finally
                {
                    sourceService.Progress = null;
                    sourceService.ResolveConflict = null;
                    targetService.Progress = null;
                    targetService.ResolveConflict = null;
                    _sendTargetService = null;
                    try
                    {
                        if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
                    }
                    catch (Exception)
                    {
                        // 临时目录清理失败不影响本次发送结果
                    }
                }

                cancelled = _cancelRequested;
                var finalStats = stats;
                var finalFailed = failed;

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed) return;
                    _busy = false;
                    _cancelRequested = false;
                    _conflictAll = null;
                    SetBusyUi(false, null);
                    SetProgressBusy(false);

                    string progress;
                    if (finalStats.TotalFiles + finalStats.TotalDirs > 0)
                    {
                        var parts = new List<string>();
                        if (finalStats.TotalFiles > 0)
                            parts.Add(L.Get("S0694") + " " + finalStats.DoneFiles + "/" + finalStats.TotalFiles);
                        if (finalStats.TotalDirs > 0)
                            parts.Add(L.Get("S0069") + " " + finalStats.DoneDirs + "/" + finalStats.TotalDirs);
                        progress = string.Join("，", parts);
                    }
                    else
                    {
                        progress = finalStats.Total > 0 ? finalStats.Done + "/" + finalStats.Total : L.Get("S1188");
                    }

                    string summary = (cancelled ? action + L.Get("S1050") : action + L.Get("S0237"))
                        + "（" + progress + "）· " + targetName;
                    var added = new List<string>();
                    if (finalStats.Added > 0) added.Add(L.Get("S1189") + " " + finalStats.Added + " " + L.Get("S1061"));
                    if (finalStats.AddedDirectories > 0) added.Add(L.Get("S0339") + finalStats.AddedDirectories + L.Get("S1168"));
                    if (added.Count > 0) summary += "，" + string.Join("、", added);
                    if (finalStats.ExistedDirectories > 0)
                        summary += "，" + finalStats.ExistedDirectories + " " + L.Get("S1190");
                    if (finalStats.Overwritten > 0) summary += L.Get("S1191") + " " + finalStats.Overwritten + " " + L.Get("S1061");
                    if (finalStats.KeptBoth > 0) summary += L.Get("S1192") + finalStats.KeptBoth + L.Get("S1061");
                    if (finalStats.Skipped > 0) summary += L.Get("S1193") + finalStats.Skipped + L.Get("S1061");
                    if (finalStats.Failed > 0) summary += L.Get("S1194") + finalStats.Failed + L.Get("S0704");
                    SetStatus(summary);

                    if (finalFailed.Count > 0)
                    {
                        Dialogs.Show(
                            L.Get("S1195") + action + L.Get("S1196") + string.Join("\r\n", finalFailed.Take(10)),
                            L.Get("S0007"), MessageBoxImage.Warning, this);
                    }
                    else
                    {
                        ShowActionTip(summary, true);
                    }

                    if (!_inPackageList) Navigate(_currentPath);

                    FileBrowserWindow targetWindow;
                    lock (OpenWindows)
                    {
                        OpenWindows.TryGetValue(targetSerial, out targetWindow);
                    }
                    if (targetWindow != null && !targetWindow._closed)
                    {
                        targetWindow.Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (!targetWindow._closed && !targetWindow._busy && !targetWindow._inPackageList)
                                targetWindow.Navigate(targetWindow._currentPath);
                        }));
                    }
                }));
            })
            {
                IsBackground = true,
                Name = "send-to-device"
            };
            thread.Start();
        }

        /// <summary>发送阶段里一个选中项对应的下载分组。</summary>
        private sealed class SendDownloadGroup
        {
            public string Name;
            public string LocalPath;
            public List<TransferEntry> Entries;
        }

        /// <summary>进度条切到不确定态（扫描、run-as 整目录传输时用）。</summary>
        private void SetProgressBusy(bool busy)
        {
            transferBar.IsIndeterminate = busy;

            if (busy)
            {
                transferBar.Maximum = 1;
                transferBar.Value = 0;
                transferProgressText.Text = L.Get("S0695");

                // 不确定态用整体透明度呼吸，比在模板里写 Storyboard 更稳
                transferBar.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, 0.5,
                    TimeSpan.FromMilliseconds(900))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever
                });
            }
            else
            {
                StopProgressPulse();
            }
        }

        /// <summary>结束呼吸动画并恢复正常不透明度。</summary>
        private void StopProgressPulse()
        {
            transferBar.BeginAnimation(OpacityProperty, null);
            transferBar.Opacity = 1;
        }

        private void UpdateProgressTotal(int total)
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed) return;
                    transferBar.IsIndeterminate = total <= 0;
                    transferBar.Maximum = total <= 0 ? 1 : total;
                    transferBar.Value = 0;
                    transferProgressText.Text = total <= 0 ? L.Get("S1188") : "0/" + total;
                    if (total > 0) StopProgressPulse();
                }));
            }
            catch (Exception)
            {
                // 窗口已关闭
            }
        }

        /// <summary>刷新「已完成/总数」进度；按 80ms 节流，避免大量小文件刷爆 UI。</summary>
        private void ReportProgress(string action, string name, TransferStats stats)
        {
            int now = Environment.TickCount;
            if (stats.Done < stats.Total && now - _lastProgressTick < 80) return;
            _lastProgressTick = now;

            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed) return;

                    transferBar.IsIndeterminate = false;
                    transferBar.Maximum = stats.Total <= 0 ? 1 : stats.Total;
                    transferBar.Value = Math.Min(stats.Done, stats.Total);
                    transferProgressText.Text = stats.Done + "/" + stats.Total;

                    // 过程中只给基础提示：当前项目 + 已完成/总数。
                    // 新增/覆盖/跳过这类分类数量逐项跳变没意义，等整批结束时在汇总里一次性给出。
                    string text = action + L.Get("S1185");
                    if (!string.IsNullOrEmpty(name)) text += " · " + name;
                    if (stats.Total > 0) text += "    " + stats.Done + "/" + stats.Total;
                    SetStatus(text);
                }));
            }
            catch (Exception)
            {
                // 窗口已关闭
            }
        }

        /// <summary>一批传输的计数：Done 为已处理条目数（含文件夹），其余是其中各类结果的数量。</summary>
        private struct TransferStats
        {
            /// <summary>已处理的条目数（文件 + 文件夹，含覆盖/重命名/跳过/失败）。</summary>
            public int Done;

            /// <summary>本批条目总数（文件 + 文件夹）。</summary>
            public int Total;

            /// <summary>扫描出来的文件数 / 文件夹数，用于把汇总拆成两类各自的进度。</summary>
            public int TotalFiles;
            public int TotalDirs;

            /// <summary>已处理的文件数 / 文件夹数。</summary>
            public int DoneFiles;
            public int DoneDirs;

            /// <summary>文件里目标原本没有同名项、直接写入的数量。</summary>
            public int Added;

            /// <summary>真正新建的文件夹数量（目标处已存在的已剔除，与文件的新增分开统计）。</summary>
            public int AddedDirectories;

            /// <summary>目标处本来就有、未重复创建的文件夹数量（仍计入总数与进度）。</summary>
            public int ExistedDirectories;

            public int Overwritten;
            public int KeptBoth;
            public int Skipped;

            /// <summary>失败项数（文件 + 文件夹）。</summary>
            public int Failed;
        }

        private void cancelTransfer_Click(object sender, RoutedEventArgs e)
        {
            if (!_busy) return;

            _cancelRequested = true;
            _service.Cancel();
            DeviceFileService sendTarget = _sendTargetService;
            if (sendTarget != null) sendTarget.Cancel();
            SetStatus(L.Get("S1203"));
        }

        #endregion

        #region 《新建 / 重命名 / 删除》

        private void newFolder_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || _inPackageList) return;

            var input = new InputWindow
            {
                Title = L.Get("S0107"),
                Owner = this,
                Hint = L.Get("S1204") + " " + _currentPath + " " + L.Get("S1205"),
                HintHighlight = _currentPath
            };
            if (input.ShowDialog() != true) return;

            string name = (input.Result ?? string.Empty).Trim();
            if (!IsValidName(name)) return;

            string path = DeviceFileService.JoinDevicePath(_currentPath, name);
            RunOperation(L.Get("S0107"),
                () =>
                {
                    string error;
                    return _service.Mkdir(path, out error) ? null : error;
                },
                () => Navigate(_currentPath, name));
        }

        private void copyItems_Click(object sender, RoutedEventArgs e)
        {
            BeginClipboard(false);
        }

        private void cutItems_Click(object sender, RoutedEventArgs e)
        {
            BeginClipboard(true);
        }

        /// <summary>把选中项放入设备内剪贴板：记录源路径与当时的访问身份。</summary>
        private void BeginClipboard(bool cut)
        {
            if (_busy) return;

            List<DeviceFileEntry> selected = SelectedEntries();
            if (selected.Count == 0)
            {
                ShowActionTip(L.Get("S1206") + (cut ? L.Get("S0113") : L.Get("S0112")) + L.Get("S1207"), false);
                return;
            }
            if (!CanClipboardSelection(selected))
            {
                ShowActionTip(_inPackageList
                    ? (selected.Count > 1
                        ? L.Get("S1208") + (cut ? L.Get("S0113") : L.Get("S0112")) + L.Get("S1209")
                        : L.Get("S1210") + (cut ? L.Get("S0113") : L.Get("S0112")) + L.Get("S1211"))
                    : L.Get("S1212") + (cut ? L.Get("S0113") : L.Get("S0112")), false);
                return;
            }

            _clipboardItems = selected.Select(ToClipboardItem).ToList();
            _clipboardCut = cut;
            _clipboardSerial = _serial;
            UpdateClipboardButtons();

            ShowActionTip((cut ? L.Get("S1213") + " " : L.Get("S1214") + " ") + _clipboardItems.Count
                + " " + L.Get("S1215"), true);
        }

        /// <summary>选中条目转换成剪贴板项；应用列表里的应用行按 /data/data/包名 处理。</summary>
        private ClipboardItem ToClipboardItem(DeviceFileEntry entry)
        {
            if (entry.Package != null)
            {
                return new ClipboardItem
                {
                    FullPath = "/data/data/" + entry.Package,
                    Name = entry.Package,
                    IsDirectory = true,
                    IsLink = false,
                    LinkTarget = null,
                    // root 设备用普通 shell 直接读，不必切到 run-as 身份
                    RunAsPackage = _rootShell ? null : entry.Package
                };
            }

            return new ClipboardItem
            {
                FullPath = entry.FullPath,
                Name = entry.Name,
                IsDirectory = entry.IsDirectory,
                IsLink = entry.IsLink,
                LinkTarget = entry.LinkTarget,
                RunAsPackage = _runAsPackage
            };
        }

        /// <summary>粘贴目标：单选了一个文件夹就粘进它，否则粘到当前目录。</summary>
        private string PasteTargetFolder()
        {
            if (fileList.SelectedItems != null && fileList.SelectedItems.Count == 1)
            {
                DeviceFileEntry selected = fileList.SelectedItem as DeviceFileEntry;
                if (selected != null && selected.Package == null && selected.IsDirectory)
                {
                    return selected.FullPath;
                }
            }
            return _currentPath;
        }

        private void paste_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || _inPackageList) return;
            if (_currentPathInaccessible)
            {
                ShowActionTip(L.Get("S1216"), false);
                return;
            }
            if (_clipboardItems == null || _clipboardItems.Count == 0)
            {
                ShowActionTip(L.Get("S1217"), false);
                return;
            }
            if (!string.Equals(_clipboardSerial, _serial, StringComparison.Ordinal))
            {
                _clipboardItems = null;
                UpdateClipboardButtons();
                ShowActionTip(L.Get("S1218"), false);
                return;
            }

            string targetFolder = PasteTargetFolder();
            string targetNorm = NormalizeRootPath(targetFolder);

            foreach (ClipboardItem item in _clipboardItems)
            {
                if (!item.IsDirectory) continue;
                string sourceNorm = NormalizeRootPath(item.FullPath);
                if (IsSameOrDescendant(targetNorm, sourceNorm))
                {
                    ShowActionTip(L.Get("S1219"), false);
                    return;
                }
            }

            if (_clipboardCut && _clipboardItems.All(o =>
                    string.Equals(NormalizeRootPath(DeviceFileService.ParentPath(o.FullPath)),
                        targetNorm, StringComparison.Ordinal)))
            {
                ShowActionTip(L.Get("S1220"), false);
                return;
            }

            RunClipboardPaste(targetFolder, _runAsPackage);
        }

        /// <summary>把 /sdcard 与 /storage/emulated/0 这类等价路径归一到同一写法再比较。</summary>
        private static string NormalizeRootPath(string path)
        {
            string value = DeviceFileService.Normalize(path);
            const string Emulated = "/storage/emulated/0";
            const string SelfPrimary = "/storage/self/primary";
            const string Sdcard = "/sdcard";

            if (string.Equals(value, Emulated, StringComparison.Ordinal)
                || string.Equals(value, SelfPrimary, StringComparison.Ordinal))
            {
                return Sdcard;
            }
            if (value.StartsWith(Emulated + "/", StringComparison.Ordinal))
            {
                return Sdcard + value.Substring(Emulated.Length);
            }
            if (value.StartsWith(SelfPrimary + "/", StringComparison.Ordinal))
            {
                return Sdcard + value.Substring(SelfPrimary.Length);
            }
            return value;
        }

        private static bool IsSameOrDescendant(string path, string ancestor)
        {
            if (string.Equals(path, ancestor, StringComparison.Ordinal)) return true;
            if (ancestor == "/") return path.StartsWith("/", StringComparison.Ordinal);
            return path.StartsWith(ancestor + "/", StringComparison.Ordinal);
        }

        /// <summary>
        /// 在设备端逐条目复制或移动：扫描源树、逐项询问冲突、复制，剪切在全部复制成功后删除源。
        /// 不经过本机磁盘，进度与取消复用传输条。
        /// </summary>
        private void RunClipboardPaste(string targetFolder, string targetPackage)
        {
            List<ClipboardItem> items = new List<ClipboardItem>(_clipboardItems);
            bool isCut = _clipboardCut;
            string action = isCut ? L.Get("S0661") : L.Get("S0112");

            _busy = true;
            _cancelRequested = false;
            _conflictAll = null;
            _lastProgressTick = unchecked(Environment.TickCount - 1000);
            SetBusyUi(true, action + L.Get("S1221"));
            SetProgressBusy(true);

            var thread = new Thread(() =>
            {
                var stats = new TransferStats();
                var failed = new List<string>();
                bool sourcesDeleted = false;
                bool cancelled = false;

                _service.BeginBatch();
                _service.ResolveConflict = info =>
                {
                    try
                    {
                        return Dispatcher.Invoke(new Func<ConflictAction>(() => AskConflict(info)));
                    }
                    catch (Exception)
                    {
                        // 窗口已关闭或调度器已停止：按跳过处理，不要让后台线程崩掉
                        return ConflictAction.Skip;
                    }
                };

                try
                {
                    if (!_service.CanWritePath(targetFolder, targetPackage))
                    {
                        failed.Add(L.Get("S1222") + targetFolder);
                        stats.Failed = failed.Count;
                    }
                    else
                    {
                        UpdateStatus(action + L.Get("S1187"));
                        var entries = new List<DeviceCopyEntry>();
                        foreach (ClipboardItem item in items)
                        {
                            if (_cancelRequested) break;

                            string scanError;
                            List<DeviceCopyEntry> part = _service.ScanCopy(
                                item.FullPath, item.IsDirectory, item.IsLink, item.LinkTarget,
                                DeviceFileService.JoinDevicePath(targetFolder, item.Name),
                                item.RunAsPackage, targetPackage, isCut, out scanError);

                            if (!string.IsNullOrEmpty(scanError))
                            {
                                failed.Add(item.Name + "：" + scanError);
                                continue;
                            }
                            entries.AddRange(part);
                        }

                        stats.Total = entries.Count;
                        stats.TotalFiles = entries.Count(o => !o.IsDirectory);
                        stats.TotalDirs = stats.Total - stats.TotalFiles;
                        stats.Failed = failed.Count;
                        UpdateProgressTotal(stats.Total);

                        foreach (DeviceCopyEntry entry in entries)
                        {
                            if (_cancelRequested) break;

                            string entryName = DeviceFileService.Normalize(entry.SourcePath);
                            int slash = entryName.LastIndexOf('/');
                            if (slash >= 0) entryName = entryName.Substring(slash + 1);

                            string message;
                            TransferOutcome outcome = _service.CopyEntryDevice(entry, out message);

                            if (entry.IsDirectory)
                            {
                                if (_cancelRequested) break;

                                if (outcome == TransferOutcome.Failed)
                                {
                                    failed.Add(entryName + "：" + message);
                                    stats.Failed = failed.Count;
                                }
                                else if (entry.TargetExisted)
                                {
                                    stats.ExistedDirectories++;
                                }
                                else
                                {
                                    stats.AddedDirectories++;
                                }

                                stats.Done++;
                                stats.DoneDirs++;
                                ReportProgress(action, entryName, stats);
                                continue;
                            }

                            if (_cancelRequested) break;

                            stats.Done++;
                            stats.DoneFiles++;
                            if (outcome == TransferOutcome.Skipped) stats.Skipped++;
                            else if (outcome == TransferOutcome.Overwritten) stats.Overwritten++;
                            else if (outcome == TransferOutcome.KeptBoth) stats.KeptBoth++;
                            else if (outcome == TransferOutcome.Success) stats.Added++;
                            else if (outcome == TransferOutcome.Failed)
                            {
                                failed.Add(entryName + "：" + message);
                            }

                            stats.Failed = failed.Count;
                            ReportProgress(action, entryName, stats);
                        }

                        cancelled = _cancelRequested;

                        // 剪切：只有全部条目都复制成功且没有被跳过、取消，才删除源文件，
                        // 否则保留全部源，避免半移动状态让用户分不清哪些文件还在
                        if (isCut && !cancelled && failed.Count == 0 && stats.Skipped == 0)
                        {
                            UpdateStatus(L.Get("S1223"));
                            bool deleteFailed = false;
                            foreach (ClipboardItem item in items)
                            {
                                if (_cancelRequested)
                                {
                                    cancelled = true;
                                    break;
                                }

                                string deleteError;
                                if (!_service.DeleteAs(item.FullPath, item.RunAsPackage, out deleteError))
                                {
                                    deleteFailed = true;
                                    failed.Add(item.Name + "：" + deleteError);
                                }
                            }
                            sourcesDeleted = !cancelled && !deleteFailed;
                        }
                    }
                }
                finally
                {
                    _service.ResolveConflict = null;
                }

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed) return;

                    _busy = false;
                    _cancelRequested = false;
                    _conflictAll = null;
                    SetBusyUi(false, null);
                    SetProgressBusy(false);

                    string progress;
                    if (stats.TotalFiles + stats.TotalDirs > 0)
                    {
                        var parts = new List<string>();
                        if (stats.TotalFiles > 0)
                            parts.Add(L.Get("S0694") + " " + stats.DoneFiles + "/" + stats.TotalFiles);
                        if (stats.TotalDirs > 0)
                            parts.Add(L.Get("S0069") + " " + stats.DoneDirs + "/" + stats.TotalDirs);
                        progress = string.Join("，", parts);
                    }
                    else
                    {
                        progress = stats.Total > 0 ? stats.Done + "/" + stats.Total : L.Get("S1224");
                    }

                    string summary = (cancelled ? action + L.Get("S1050") : action + L.Get("S0237"))
                        + "（" + progress + "）";

                    var added = new List<string>();
                    if (stats.Added > 0) added.Add(L.Get("S1189") + " " + stats.Added + " " + L.Get("S1061"));
                    if (stats.AddedDirectories > 0) added.Add(L.Get("S0339") + stats.AddedDirectories + L.Get("S1168"));
                    if (added.Count > 0) summary += "，" + string.Join("、", added);
                    if (stats.ExistedDirectories > 0)
                        summary += "，" + stats.ExistedDirectories + " " + L.Get("S1190");
                    if (stats.Overwritten > 0) summary += L.Get("S1191") + " " + stats.Overwritten + " " + L.Get("S1061");
                    if (stats.KeptBoth > 0) summary += L.Get("S1192") + stats.KeptBoth + L.Get("S1061");
                    if (stats.Skipped > 0) summary += L.Get("S1193") + stats.Skipped + L.Get("S1061");
                    if (stats.Failed > 0) summary += L.Get("S1194") + stats.Failed + L.Get("S0704");
                    if (isCut && sourcesDeleted) summary += L.Get("S1225") + items.Count + L.Get("S1226");
                    else if (isCut && !sourcesDeleted) summary += L.Get("S1227");
                    SetStatus(summary);

                    if (failed.Count > 0)
                    {
                        Dialogs.Show(
                            L.Get("S1195") + action + L.Get("S1196") + string.Join("\r\n", failed.Take(10)),
                            L.Get("S0007"), MessageBoxImage.Warning, this);
                    }
                    else
                    {
                        ShowActionTip(summary, true);
                    }

                    if (isCut && sourcesDeleted)
                    {
                        _clipboardItems = null;
                        _clipboardCut = false;
                        UpdateClipboardButtons();
                    }

                    if (!_inPackageList) Navigate(_currentPath);
                }));
            })
            {
                IsBackground = true,
                Name = "file-clipboard"
            };
            thread.Start();
        }

        private void rename_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || _inPackageList) return;

            DeviceFileEntry entry = fileList.SelectedItem as DeviceFileEntry;
            if (entry == null || entry.Package != null)
            {
                SetStatus(L.Get("S1228"));
                return;
            }

            var input = new InputWindow
            {
                Title = L.Get("S0017"),
                Owner = this,
                Hint = L.Get("S1229") + entry.Name,
                HintHighlight = entry.Name
            };
            input.content.Text = entry.Name;
            input.content.SelectAll();
            if (input.ShowDialog() != true) return;

            string newName = (input.Result ?? string.Empty).Trim();
            if (newName == entry.Name) return;
            if (!IsValidName(newName)) return;

            RunOperation(L.Get("S0017"),
                () =>
                {
                    string error;
                    return _service.Rename(entry.FullPath, newName, out error) ? null : error;
                },
                () => Navigate(_currentPath, newName));
        }

        /// <summary>选中项自身的名称，不含所在目录。</summary>
        private void copyName_Click(object sender, RoutedEventArgs e)
        {
            DeviceFileEntry entry = fileList.SelectedItem as DeviceFileEntry;
            if (entry == null)
            {
                ShowActionTip(L.Get("S1230"), false);
                return;
            }

            CopyToClipboard(entry.Name, L.Get("S0064"));
        }

        /// <summary>选中项的完整访问路径，包含它自己的名称。</summary>
        private void copyPath_Click(object sender, RoutedEventArgs e)
        {
            DeviceFileEntry entry = fileList.SelectedItem as DeviceFileEntry;
            if (entry == null)
            {
                ShowActionTip(L.Get("S1230"), false);
                return;
            }

            CopyToClipboard(entry.FullPath, L.Get("S1231"));
        }

        /// <summary>写剪贴板并弹出统一的结果提示；剪贴板偶发被其它进程占用，失败时也走同一条提示。</summary>
        private void CopyToClipboard(string text, string label)
        {
            if (string.IsNullOrEmpty(text))
            {
                ShowActionTip(L.Get("S1232") + label, false);
                return;
            }

            try
            {
                Clipboard.SetText(text);
                ShowActionTip(L.Get("S1214") + label + "：" + text, true);
            }
            catch (Exception)
            {
                ShowActionTip(L.Get("S1233"), false);
            }
        }

        private void delete_Click(object sender, RoutedEventArgs e)
        {
            DeleteSelected();
        }

        private void DeleteSelected()
        {
            if (_busy || _inPackageList) return;

            List<DeviceFileEntry> selected = SelectedEntries();
            if (selected.Count == 0)
            {
                SetStatus(L.Get("S1234"));
                return;
            }

            string names = string.Join("\r\n", selected.Take(10).Select(o => o.Name));
            if (selected.Count > 10) names += L.Get("S1235") + " " + selected.Count + " " + L.Get("S1236");

            // 应用私有目录（run-as 或 root 直接进入）都要额外提醒风险
            bool inAppData = !string.IsNullOrEmpty(_runAsPackage)
                || _currentPath.StartsWith("/data/data/", StringComparison.Ordinal);

            string warning = inAppData
                ? L.Get("S1237")
                : L.Get("S1238");

            if (!Dialogs.Confirm(
                L.Get("S1239") + names + "\r\n\r\n" + warning,
                L.Get("S1240"), this, L.Get("S0119"), danger: true, icon: MessageBoxImage.Warning)) return;

            RunOperation(L.Get("S0119"),
                progress =>
                {
                    int done = 0;
                    foreach (DeviceFileEntry entry in selected)
                    {
                        if (_cancelRequested) break;

                        string error;
                        if (!_service.Delete(entry.FullPath, out error))
                        {
                            return entry.Name + "：" + error;
                        }

                        done++;
                        progress(done);
                    }
                    return null;
                },
                selected.Count,
                null);
        }

        private void RunOperation(string action, Func<string> operation, Action onSuccess)
        {
            RunOperation(action, progress => operation(), 0, onSuccess);
        }

        /// <summary>
        /// 执行一次文件操作。<paramref name="total"/> 大于 0 时显示逐项进度，
        /// 操作内部通过 progress 回调上报已完成数量（回调内部会切回 UI 线程）。
        /// </summary>
        private void RunOperation(string action, Func<Action<int>, string> operation,
            int total, Action onSuccess)
        {
            if (_busy) return;

            _busy = true;
            _cancelRequested = false;
            SetBusyUi(true, action + L.Get("S1221"));

            if (total > 0)
            {
                UpdateProgressTotal(total);
            }
            else
            {
                // 没有可统计的条目：清掉上一次残留的数值，避免显示为已完成
                transferBar.IsIndeterminate = true;
                transferBar.Maximum = 1;
                transferBar.Value = 0;
                transferProgressText.Text = string.Empty;
            }

            var thread = new Thread(() =>
            {
                string error = operation(done => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed) return;

                    transferBar.IsIndeterminate = false;
                    transferBar.Maximum = total;
                    transferBar.Value = Math.Min(done, total);
                    transferProgressText.Text = done + "/" + total;
                    SetStatus(action + L.Get("S1186") + " " + done + "/" + total);
                })));

                bool cancelled = _cancelRequested && total > 0;

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed) return;

                    _busy = false;
                    _cancelRequested = false;
                    SetBusyUi(false, null);

                    if (cancelled)
                    {
                        SetStatus(action + L.Get("S1050"));
                        ShowActionTip(action + L.Get("S1050"), false);
                        Navigate(_currentPath);
                        return;
                    }

                    if (!string.IsNullOrEmpty(error))
                    {
                        SetStatus(action + L.Get("S1196") + error);
                        Dialogs.Show(action + L.Get("S1196") + error, L.Get("S0007"),
                            MessageBoxImage.Warning, this);
                        return;
                    }

                    ShowActionTip(action + L.Get("S0202"), true);
                    if (onSuccess != null) onSuccess();
                    else Navigate(_currentPath);
                }));
            })
            {
                IsBackground = true,
                Name = "file-op"
            };
            thread.Start();
        }

        private bool IsValidName(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                SetStatus(L.Get("S0909"));
                return false;
            }
            if (name.IndexOf('/') >= 0 || name == "." || name == "..")
            {
                SetStatus(L.Get("S2554"));
                return false;
            }
            return true;
        }

        #endregion

        #region 《图片悬停预览》

        /// <summary>
        /// 鼠标在列表上移动：命中图片文件行后开始计时，停留够 <see cref="ImagePreviewDelayMs"/> 才打开预览面板
        /// 并在同一时刻开始读取（转圈 → 图片）。停留不足划走不会有任何浮层闪烁；移到不可预览的行立刻收起。
        /// </summary>
        private void fileList_MouseMove(object sender, MouseEventArgs e)
        {
            // 拖拽或 Ctrl 划选过程中不弹预览，浮层跟着跳会干扰操作
            if (_closed || _inPackageList || _busy || e.LeftButton == MouseButtonState.Pressed)
            {
                HideImagePreview();
                return;
            }

            Point point = e.GetPosition(fileList);
            System.Windows.Controls.ListViewItem item = GetItemAt(point);
            DeviceFileEntry entry = item == null ? null : item.DataContext as DeviceFileEntry;

            if (entry == null || !entry.IsImage)
            {
                // 移到不可预览的行（文件夹、非图片文件、空白处）就收起面板
                HideImagePreview();
                return;
            }

            if (ReferenceEquals(entry, _imagePreviewEntry))
            {
                if (imagePreview.Visibility == Visibility.Visible) PositionImagePreview(point);
                return;
            }

            // 换了目标：先收掉上一张并作废它的结果，面板要等停留到点才打开，
            // 这样快速划过一整列图片时不会一路闪浮层
            HideImagePreviewContent();
            _imagePreviewEntry = entry;
            _imagePreviewDelay.Stop();
            _imagePreviewDelay.Start();
        }

        private void fileList_MouseLeave(object sender, MouseEventArgs e)
        {
            HideImagePreview();
        }

        /// <summary>滚动时行会从光标下滑走，直接收起浮层，避免它停在旧位置。</summary>
        private void fileList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            HideImagePreview();
        }

        /// <summary>取回当前悬停的图片：有缓存直接显示，没有就只读文件开头的一段字节。</summary>
        private void LoadImagePreview()
        {
            DeviceFileEntry entry = _imagePreviewEntry;
            if (entry == null || _closed) return;

            int token = ++_imagePreviewToken;
            Point point = Mouse.GetPosition(fileList);

            BitmapSource cached = GetCachedPreview(entry.FullPath);
            if (cached != null)
            {
                ShowImagePreview(entry, cached, null, point);
                return;
            }

            if (entry.Size > ImagePreviewMaxBytes)
            {
                ShowImagePreview(entry, null,
                    L.Get("S1241") + DeviceFileEntry.FormatSize(entry.Size) + L.Get("S1242"), point);
                return;
            }

            // 停留到点后才打开面板：先摆出转圈，图片解码完再替换
            ShowImagePreview(entry, null, null, point, loading: true);

            string path = entry.FullPath;
            var thread = new Thread(() =>
            {
                bool truncated;
                string error;
                byte[] data = _service.ReadPrefix(path, ImagePreviewMaxBytes, out truncated, out error);
                BitmapSource image = data == null ? null : ImagePreview.Decode(data);

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    // 晚到的结果（鼠标已经移到别的行、或者换了目录）直接丢弃
                    if (_closed || token != _imagePreviewToken) return;

                    if (image == null)
                    {
                        ShowImagePreview(entry, null, truncated
                            ? L.Get("S1241") + DeviceFileEntry.FormatSize(entry.Size) + L.Get("S1242")
                            : (error ?? L.Get("S1243")), Mouse.GetPosition(fileList));
                        return;
                    }

                    CachePreview(path, image);
                    ShowImagePreview(entry, image, null, Mouse.GetPosition(fileList));
                }));
            })
            {
                IsBackground = true,
                Name = "image-preview"
            };
            thread.Start();
        }

        /// <summary>
        /// 把预览状态放进浮层并显示（面板一旦显示就不再隐藏，只切换内容）：
        /// <paramref name="loading"/> 为 true 时显示转圈动画，<paramref name="image"/> 非空时显示图片，
        /// 两者都没有时显示 <paramref name="note"/> 说明文字。
        /// </summary>
        private void ShowImagePreview(DeviceFileEntry entry, BitmapSource image, string note, Point point,
            bool loading = false)
        {
            if (_closed) return;

            SetPreviewLoading(loading && image == null);

            imagePreviewImage.Source = image;
            imagePreviewImage.Visibility = image != null ? Visibility.Visible : Visibility.Collapsed;

            string detail;
            if (image != null)
            {
                detail = image.PixelWidth + " × " + image.PixelHeight
                    + " · " + DeviceFileEntry.FormatSize(entry.Size);
            }
            else
            {
                detail = loading ? L.Get("S1244") : (note ?? L.Get("S1245"));
            }

            imagePreviewText.Text = entry.Name + "\n" + detail;
            imagePreviewPath.Text = entry.FullPath;

            imagePreview.Visibility = Visibility.Visible;
            // 内容变了尺寸也会变，定位前必须重新走一遍布局
            _imagePreviewLayoutDirty = true;
            PositionImagePreview(point);
        }

        /// <summary>开关转圈动画：不显示时把动画停掉，避免隐藏后还在空转。</summary>
        private void SetPreviewLoading(bool loading)
        {
            if (loading)
            {
                imagePreviewLoading.Visibility = Visibility.Visible;

                // 已经在转了就直接返回：重新 BeginAnimation 会把角度拉回 0，
                // 悬停时先进入加载态、延时到点又进入一次，看上去就像「转了两圈」
                if (_imagePreviewSpinning) return;
                _imagePreviewSpinning = true;

                var spin = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                };
                imagePreviewSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, spin);
                return;
            }

            _imagePreviewSpinning = false;
            imagePreviewSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            imagePreviewLoading.Visibility = Visibility.Collapsed;
        }

        /// <summary>按鼠标位置摆放浮层：优先右下，放不下改左侧，再不行贴边。</summary>
        private void PositionImagePreview(Point point)
        {
            if (imagePreview.Visibility != Visibility.Visible) return;

            // 容器在极早期（还没走过布局）可能没有尺寸，退回用列表本身的大小算边界，
            // 否则浮层不受约束，会跟着光标被推到状态栏甚至窗口外面
            double hostWidth = previewLayer.ActualWidth > 0 ? previewLayer.ActualWidth : fileList.ActualWidth;
            double hostHeight = previewLayer.ActualHeight > 0 ? previewLayer.ActualHeight : fileList.ActualHeight;

            // 窗口拉得很小时让图片自己缩，保证「图片 + 三行文字」整体放得下
            double maxHeight = hostHeight > 0 ? Math.Min(372, Math.Max(80, hostHeight - 150)) : 372;
            double maxWidth = hostWidth > 0 ? Math.Min(492, Math.Max(160, hostWidth - 60)) : 492;

            if (Math.Abs(imagePreviewImage.MaxHeight - maxHeight) > 0.5)
            {
                imagePreviewImage.MaxHeight = maxHeight;
                _imagePreviewLayoutDirty = true;
            }
            if (Math.Abs(imagePreviewImage.MaxWidth - maxWidth) > 0.5)
            {
                imagePreviewImage.MaxWidth = maxWidth;
                _imagePreviewLayoutDirty = true;
            }

            // 内容（转圈 → 图片）或尺寸上限刚变过时，布局还没跑，DesiredSize 仍是上一轮的。
            // 这里强制重算并同步跑完布局，拿最终的真实尺寸来夹紧，
            // 否则会按加载卡片的尺寸算位置，图片加载完成后下半部分被窗口截断。
            if (_imagePreviewLayoutDirty)
            {
                _imagePreviewLayoutDirty = false;
                imagePreview.InvalidateMeasure();
                previewLayer.UpdateLayout();
            }

            double width = imagePreview.ActualWidth > 0 ? imagePreview.ActualWidth : 240;
            double height = imagePreview.ActualHeight > 0 ? imagePreview.ActualHeight : 150;

            double left = point.X + 20;
            if (hostWidth > 0)
            {
                // 右侧放不下改到光标左侧，两侧都放不下就贴边（至少保证左上角可见）
                if (left + width > hostWidth - 8) left = point.X - width - 20;
                left = Math.Max(8, Math.Min(left, hostWidth - width - 8));
            }

            double top = point.Y + 18;
            if (hostHeight > 0)
            {
                // 下方放不下就整体上移，保证浮层完整落在列表区域里
                top = Math.Max(8, Math.Min(top, hostHeight - height - 8));
            }

            Canvas.SetLeft(imagePreview, left);
            Canvas.SetTop(imagePreview, top);
        }

        /// <summary>收起浮层并作废尚未返回的预览结果（不改动当前悬停目标）。</summary>
        private void HideImagePreviewContent()
        {
            _imagePreviewDelay.Stop();
            _imagePreviewToken++;
            _service.CancelPreview();
            SetPreviewLoading(false);

            if (imagePreview.Visibility == Visibility.Collapsed) return;

            imagePreview.Visibility = Visibility.Collapsed;
            imagePreviewImage.Source = null;
            imagePreviewImage.Visibility = Visibility.Collapsed;
            imagePreviewText.Text = string.Empty;
            imagePreviewPath.Text = string.Empty;
        }

        /// <summary>收起浮层并忘掉悬停目标（离开列表、滚动、切换目录时用）。</summary>
        private void HideImagePreview()
        {
            _imagePreviewEntry = null;
            HideImagePreviewContent();
        }

        private BitmapSource GetCachedPreview(string path)
        {
            BitmapSource image;
            return _imagePreviewCache.TryGetValue(path, out image) ? image : null;
        }

        private void CachePreview(string path, BitmapSource image)
        {
            if (image == null) return;

            if (!_imagePreviewCache.ContainsKey(path))
            {
                _imagePreviewCacheOrder.Add(path);
                while (_imagePreviewCacheOrder.Count > ImagePreviewCacheLimit)
                {
                    _imagePreviewCache.Remove(_imagePreviewCacheOrder[0]);
                    _imagePreviewCacheOrder.RemoveAt(0);
                }
            }
            _imagePreviewCache[path] = image;
        }

        #endregion

        #region 《应用私有数据（run-as）》

        /// <summary>从位置下拉进入应用私有数据列表；从普通目录点进来时记住返回位置。</summary>
        private void OpenAppDataList()
        {
            if (_busy) return;

            if (!_inPackageList && string.IsNullOrEmpty(_runAsPackage))
            {
                _packageListReturnPath = _currentPath;
            }
            // 主动进入：重新读取（应用有安装/卸载时能刷新）
            ShowPackageList(true);
        }

        /// <summary>
        /// 显示应用列表。<paramref name="reload"/> = false 时直接用上次的结果
        /// （从应用目录返回时用：不必重新探测，几乎瞬间回到列表）；
        /// 点「应用私有数据」菜单项、刷新、前往等主动操作传 true。
        /// </summary>
        private void ShowPackageList(bool reload)
        {
            if (_busy) return;

            ResetFilters();
            filterTypeCombo.IsEnabled = false;
            filterSizeCombo.IsEnabled = false;
            filterTimeCombo.IsEnabled = false;

            // 已有缓存且不是主动刷新：立刻回到列表，不再重复探测（约 0.6 秒）
            if (!reload && _allPackageEntries.Count > 0)
            {
                _inPackageList = true;
                _currentPathInaccessible = false;
                ExitAppData();
                _appListEntryPackage = null;
                pathBox.Text = AppListPathText;
                UpdateUpButton();
                UpdateLocationButton();
                ApplyPackageFilter();
                return;
            }

            _busy = true;
            _inPackageList = true;
            _currentPathInaccessible = false;
            ExitAppData();
            _appListEntryPackage = null;
            UpdateUpButton();
            UpdateLocationButton();
            StopPackageResolver();
            HideListNotice();
            pathBox.Text = AppListPathText;
            fileList.ItemsSource = null;
            packageFilterButton.Visibility = Visibility.Collapsed;
            SetStatus(L.Get("S1246"));

            var thread = new Thread(() =>
            {
                string error;
                List<DeviceFileEntry> entries;
                try
                {
                    entries = LoadPackageEntries(out error);
                }
                catch (Exception ex)
                {
                    // 后台线程里的异常不能放到外面：会直接结束进程
                    entries = new List<DeviceFileEntry>();
                    error = L.Get("S0872") + ex.Message;
                }

                // 补上应用名与图标（缓存优先，未命中的留给后台解析）
                PreparePackageInfo(entries);

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed) return;

                    _busy = false;

                    if (!string.IsNullOrEmpty(error))
                    {
                        _allPackageEntries = new List<DeviceFileEntry>();
                        _baseEntries = new List<DeviceFileEntry>();
                        _visibleEntries = new List<DeviceFileEntry>();
                        _itemCount = 0;
                        fileList.ItemsSource = null;
                        packageFilterButton.Visibility = Visibility.Collapsed;
                        SetFileOpsEnabled(false);
                        ShowListNotice(L.Get("S1064"), error, true, false);
                        SetStatus(error);
                        return;
                    }

                    _allPackageEntries = entries;
                    ApplyPackageFilter();
                }));
            })
            {
                IsBackground = true,
                Name = "app-package-list"
            };
            thread.Start();
        }

        /// <summary>
        /// 按「只看可访问 / 显示全部」重新绑定应用列表并更新状态栏。
        /// 默认只看可访问（debug 包，root 设备则是全部），被隐藏的数量在状态栏与按钮上提示。
        /// </summary>
        private void ApplyPackageFilter()
        {
            if (_closed) return;

            // 应用列表不是真实目录：上传、新建、重命名、删除都不可用，
            // 但可以多选应用，批量下载它们各自的私有数据目录
            SetFileOpsEnabled(false);
            downloadButton.IsEnabled = true;

            int total = _allPackageEntries.Count;
            int accessible = _allPackageEntries.Count(o => o.CanOpen);

            if (total == 0)
            {
                _itemCount = 0;
                _baseEntries = new List<DeviceFileEntry>();
                _visibleEntries = new List<DeviceFileEntry>();
                fileList.ItemsSource = null;
                packageFilterButton.Visibility = Visibility.Collapsed;
                ShowListNotice(L.Get("S1247"),
                    L.Get("S1248")
                    + L.Get("S1249"),
                    false, false);
                _packageStatusBase = L.Get("S1247");
                statusText.Text = _packageStatusBase;
                return;
            }

            // 没有可访问的应用时先给空态，仍保留“显示全部”入口
            if (accessible == 0 && !_showAllPackages)
            {
                _itemCount = 0;
                _baseEntries = new List<DeviceFileEntry>();
                _visibleEntries = new List<DeviceFileEntry>();
                fileList.ItemsSource = null;
                packageFilterButton.Content = L.Get("S1250") + total + "）";
                packageFilterButton.Visibility = Visibility.Visible;
                ShowListNotice(L.Get("S1251"),
                    L.Get("S1252")
                    + L.Get("S1253")
                    + L.Get("S1254"),
                    false, false);
                _packageStatusBase = L.Get("S1251");
                statusText.Text = _packageStatusBase;
                return;
            }

            List<DeviceFileEntry> visible = _showAllPackages
                ? new List<DeviceFileEntry>(_allPackageEntries)
                : _allPackageEntries.Where(o => o.CanOpen).ToList();

            _baseEntries = visible;
            SortAndBind();
            StartPackageResolver();

            bool hasHidden = accessible < total;
            packageFilterButton.Visibility = hasHidden ? Visibility.Visible : Visibility.Collapsed;
            if (hasHidden)
            {
                packageFilterButton.Content = _showAllPackages
                    ? L.Get("S1255")
                    : L.Get("S1250") + (total - accessible) + "）";
            }

            HideListNotice();

            string text;
            if (_rootShell)
            {
                // root 设备所有应用目录都能直接读，不需要区分 debug
                text = L.Get("S0729") + " " + total + " " + L.Get("S1256");
            }
            else if (_showAllPackages)
            {
                text = L.Get("S0729") + " " + total + " " + L.Get("S1257") + " " + accessible + " " + L.Get("S1258");
            }
            else
            {
                text = L.Get("S0729") + " " + accessible + " " + L.Get("S1259") + " " + (total - accessible) + " " + L.Get("S1260");
            }
            text += " " + L.Get("S1261");

            _packageStatusBase = text;
            statusText.Text = text;
        }

        private void packageFilter_Click(object sender, RoutedEventArgs e)
        {
            if (_allPackageEntries.Count == 0) return;

            _showAllPackages = !_showAllPackages;
            ApplyPackageFilter();
        }

        /// <summary>
        /// 读取第三方应用并批量探测 run-as 是否可用（设备端一条命令完成）。
        /// 返回「可访问优先、再按包名排序」的条目；<paramref name="error"/> 非空表示整体失败。
        /// </summary>
        private List<DeviceFileEntry> LoadPackageEntries(out string error)
        {
            // shell 已经是 root 的设备（adb root / 模拟器）：所有应用目录都能直接读
            _rootShell = _service.IsShellRoot();

            List<string> packages = _service.ListThirdPartyPackages(out error);

            // 一次批量探测：设备端循环执行 run-as，返回 包名 → uid 行
            string probeError;
            Dictionary<string, string> accessible = _service.ProbeRunAsBatch(packages, out probeError);
            if (string.IsNullOrEmpty(error) && packages.Count > 0 && accessible.Count == 0
                && !string.IsNullOrEmpty(probeError))
            {
                error = probeError;
            }

            var entries = new List<DeviceFileEntry>();
            foreach (string package in packages)
            {
                string uid;
                bool canRunAs = accessible.TryGetValue(package, out uid);
                bool canOpen = canRunAs || _rootShell;

                // 两列分工：类型列说明“能不能打开”，权限列说明“以什么身份/为什么打不开”。
                // root 设备上非 debug 包同样可打开，不会因为标注而进不去。
                entries.Add(new DeviceFileEntry
                {
                    Name = package,
                    Package = package,
                    CanRunAs = canRunAs,
                    CanOpen = canOpen,
                    IsDirectory = true,      // 体积列按目录显示 “-”
                    IconOverride = FileIcons.GetPackageIcon(canOpen),
                    TypeTextOverride = canOpen ? L.Get("S1262") : L.Get("S1263"),
                    Permissions = canRunAs ? ShortUid(uid) : (_rootShell ? "root" : L.Get("S1264"))
                });
            }

            // 可访问的排在前面，其余按包名排序
            entries.Sort((a, b) =>
            {
                if (a.CanRunAs != b.CanRunAs) return a.CanRunAs ? -1 : 1;
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
            return entries;
        }

        /// <summary>“uid=10184(u0_a184)” → “u0_a184”（权限列放不下整串）。</summary>
        private static string ShortUid(string value)
        {
            int open = value.IndexOf('(');
            int close = value.IndexOf(')', open + 1);
            if (open > 0 && close > open) return value.Substring(open + 1, close - open - 1);
            return value;
        }

        /// <summary>
        /// 进入某个应用的私有目录（/data/data/包名）。
        /// shell 已是 root 时用普通身份直接进（root 反而不能用 run-as 读别的应用），
        /// 否则用 run-as 以该应用身份进。
        /// </summary>
        private void EnterAppData(string package)
        {
            if (string.IsNullOrEmpty(package) || _busy) return;

            PushNavHistory();
            _inPackageList = false;
            _appListEntryPackage = package;

            if (_rootShell)
            {
                ExitAppData();
            }
            else
            {
                _runAsPackage = package;
                _service.RunAsPackage = package;
            }

            Navigate("/data/data/" + package);
        }

        /// <summary>退出应用私有目录模式（回到普通 shell 身份）。</summary>
        private void ExitAppData()
        {
            _runAsPackage = null;
            _service.RunAsPackage = null;
        }

        /// <summary>从应用列表 / 应用目录回到普通浏览（根目录、SD 卡、临时目录等按钮）。</summary>
        private void LeaveSpecialModes()
        {
            _inPackageList = false;
            _appListEntryPackage = null;
            ExitAppData();
        }

        private bool IsAppDataRoot(string path)
        {
            if (string.IsNullOrEmpty(_runAsPackage)) return false;
            return string.Equals(DeviceFileService.Normalize(path),
                "/data/data/" + _runAsPackage, StringComparison.Ordinal);
        }

        private bool IsInsideAppData(string path)
        {
            if (string.IsNullOrEmpty(_runAsPackage)) return false;

            string root = "/data/data/" + _runAsPackage;
            string value = DeviceFileService.Normalize(path);
            return string.Equals(value, root, StringComparison.Ordinal)
                || value.StartsWith(root + "/", StringComparison.Ordinal);
        }

        /// <summary>当前路径是否正好是从应用列表进入的那个应用目录根。</summary>
        private bool IsAppListEntryRoot(string path)
        {
            if (string.IsNullOrEmpty(_appListEntryPackage)) return false;
            return string.Equals(DeviceFileService.Normalize(path),
                "/data/data/" + _appListEntryPackage, StringComparison.Ordinal);
        }

        /// <summary>当前路径是否还在从应用列表进入的那个应用目录内。</summary>
        private bool IsInsideAppListEntry(string path)
        {
            if (string.IsNullOrEmpty(_appListEntryPackage)) return false;

            string root = "/data/data/" + _appListEntryPackage;
            string value = DeviceFileService.Normalize(path);
            return string.Equals(value, root, StringComparison.Ordinal)
                || value.StartsWith(root + "/", StringComparison.Ordinal);
        }

        #endregion

        #region 《目录名为包名时补应用名与图标》

        /// <summary>
        /// 目录名恰好是包名时（/data/data、/sdcard/Android/data 等，路径前缀无关），
        /// 批量读取应用名与图标缓存填到条目上；没解析出来的包名留在待办里由后台补齐。
        /// 缓存不可用时保持"包名 + 文件夹图标"兜底，不抛错。
        /// </summary>
        private void PreparePackageInfo(List<DeviceFileEntry> entries)
        {
            _pendingPackages = new List<string>();
            _pendingApks = null;

            // 只有文件夹参与：目录名可能是包名（/data/data、/sdcard/Android/data 等）
            var candidates = new List<DeviceFileEntry>();
            foreach (DeviceFileEntry entry in entries)
            {
                entry.PackageHint = GuessPackageName(entry);
                if (entry.PackageHint != null) candidates.Add(entry);
            }
            if (candidates.Count == 0) return;

            List<string> names = candidates
                .Select(o => o.PackageHint)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            Dictionary<string, string> labels;
            Dictionary<string, ImageSource> icons;
            HashSet<string> resolvedEmpty;
            HashSet<string> failedIcons;
            try
            {
                labels = AppLabelStore.GetLabels(_deviceKey, names);
                icons = AppIconStore.GetIcons(_deviceKey, names);
                resolvedEmpty = AppLabelStore.GetResolvedNames(_deviceKey, names);
                failedIcons = AppLabelStore.GetIconFailed(_deviceKey, names);
            }
            catch
            {
                return;   // 缓存库不可用：保持包名 + 文件夹图标
            }

            // 文件管理展示应用信息也算使用过缓存，刷新该设备所有缓存行的使用时间
            AppLabelStore.TouchDevice(_deviceKey);

            // 多个目录可能推断出同一个包名（如 com.foo 与 com.foo (1)），待办按包名去重
            var pending = new HashSet<string>(StringComparer.Ordinal);
            foreach (DeviceFileEntry entry in candidates)
            {
                string label;
                bool hasLabel = labels.TryGetValue(entry.PackageHint, out label) && !string.IsNullOrEmpty(label);
                if (hasLabel)
                {
                    entry.AppLabel = label;
                }

                ImageSource icon;
                bool hasIcon = icons.TryGetValue(entry.PackageHint, out icon) && icon != null;
                if (hasIcon)
                {
                    entry.IconOverride = icon;
                }

                // 名称或图标任一未缓存且没有失败标记时才进待办，已缓存或确定拿不到的不再重复读取设备
                bool labelSettled = hasLabel || resolvedEmpty.Contains(entry.PackageHint);
                bool iconSettled = hasIcon || failedIcons.Contains(entry.PackageHint);
                if (!labelSettled || !iconSettled)
                {
                    pending.Add(entry.PackageHint);
                }
            }

            if (pending.Count == 0) return;

            // 只记下待解析包名；pm list packages -f 放到首屏渲染后由解析器后台取，
            // 避免 TV 上应用多时阻塞目录列表显示。
            _pendingPackages = pending.ToList();
        }

        /// <summary>
        /// 后台解析应用名与图标（复用应用列表的 AppLabelResolver，结果同样写入缓存库）。
        /// 解析完成的回调在 UI 线程，直接回填到对应行。
        /// </summary>
        /// <param name="forcePackages">
        /// 非空表示只强制解析这几个包（右键「解析应用」，支持多选）；
        /// 解析器把从设备取到的新名称/图标直接覆盖写回缓存，不删除旧数据。
        /// </param>
        private void StartPackageResolver(IList<string> forcePackages = null)
        {
            StopPackageResolver();
            int generation = _resolverGeneration;

            // 平时只解析缓存未命中的包；右键「解析应用」时只强制解析选中的那几个包
            bool force = forcePackages != null && forcePackages.Count > 0;
            List<string> names = force ? new List<string>(forcePackages) : _pendingPackages;
            if (names == null || names.Count == 0) return;

            // 首屏渲染后才真正拉 pm -f：TV 应用多时这条命令可能十几秒，不能卡在列表出现之前
            if (_pendingApks == null)
            {
                var fetchThread = new Thread(() =>
                {
                    Dictionary<string, string> paths = null;
                    try { paths = _service.ListPackageApkPaths(out _); }
                    catch { }

                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_closed || generation != _resolverGeneration) return;
                        if (paths != null) _pendingApks = paths;
                        LaunchPackageResolver(names, force, generation);
                    }));
                })
                {
                    IsBackground = true,
                    Name = "package-apk-paths"
                };
                fetchThread.Start();
                return;
            }

            LaunchPackageResolver(names, force, generation);
        }

        /// <summary>APK 路径就绪后再真正启动解析器；旧目录的回调直接丢弃。</summary>
        private void LaunchPackageResolver(List<string> names, bool force, int generation)
        {
            if (_closed || generation != _resolverGeneration) return;

            var apps = new List<AppInfo>();
            foreach (string package in names)
            {
                string apkPath;
                if (_pendingApks == null
                    || !_pendingApks.TryGetValue(package, out apkPath)
                    || string.IsNullOrEmpty(apkPath)) continue;
                apps.Add(new AppInfo { PackageName = package, ApkPath = apkPath });
            }
            if (apps.Count == 0) return;

            _resolver = new AppLabelResolver(_adbPath, _serial, _deviceKey, Dispatcher,
                message => { }, 4, force);

            _resolver.ItemResolved += (app, label, version, done, total) =>
            {
                if (!string.IsNullOrEmpty(label)) ApplyLabelToEntries(app.PackageName, label);

                // 全部解析完后恢复“共 N 项 / 可访问 N 个”的状态栏，不要停在进度上
                if (done >= total) UpdateCountStatus();
                else SetStatus(L.Get("S1265") + " " + done + "/" + total);
            };

            _resolver.ItemIconResolved += app =>
            {
                ImageSource icon = AppIconStore.GetIcon(_deviceKey, app.PackageName);
                if (icon != null) ApplyIconToEntries(app.PackageName, icon);
            };

            _resolver.Start(apps);
            SetStatus(L.Get("S2555") + apps.Count);
        }

        private void StopPackageResolver()
        {
            _resolverGeneration++;
            AppLabelResolver resolver = _resolver;
            _resolver = null;
            if (resolver == null) return;

            try { resolver.Stop(); } catch { }
        }

        private void ApplyLabelToEntries(string package, string label)
        {
            foreach (DeviceFileEntry entry in AllKnownEntries())
            {
                // 目录/APK 的条目名不一定等于包名，按推断出来的 PackageHint 匹配
                if (string.Equals(entry.PackageHint ?? entry.Name, package, StringComparison.Ordinal))
                {
                    entry.AppLabel = label;
                }
            }
        }

        private void ApplyIconToEntries(string package, ImageSource icon)
        {
            foreach (DeviceFileEntry entry in AllKnownEntries())
            {
                if (string.Equals(entry.PackageHint ?? entry.Name, package, StringComparison.Ordinal))
                {
                    entry.IconOverride = icon;
                }
            }
        }

        /// <summary>当前可见条目 + 应用列表的全部条目（“显示全部”切换后也能拿到解析结果）。</summary>
        private IEnumerable<DeviceFileEntry> AllKnownEntries()
        {
            foreach (DeviceFileEntry entry in _visibleEntries) yield return entry;

            if (!ReferenceEquals(_visibleEntries, _allPackageEntries))
            {
                foreach (DeviceFileEntry entry in _allPackageEntries) yield return entry;
            }
        }

        /// <summary>目录名是否像包名：至少包含一个点，仅字母数字下划线。</summary>
        private static bool IsPackageName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 128) return false;
            if (!PackageNamePattern.IsMatch(name)) return false;

            // 末段必须含字母：排除 v1.2.3、2024.01.02 这类版本号/日期式文件名
            int index = name.LastIndexOf('.');
            for (int i = index + 1; i < name.Length; i++)
            {
                char c = name[i];
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_') return true;
            }
            return false;
        }

        /// <summary>
        /// 从目录名推断包名：先剥掉 .apk、-1、 (1) 这类下载/复制后缀，再按包名规则匹配。
        /// 只处理文件夹——文件不参与识别：安装包未必已安装，靠读 APK 解析会产生大量设备交互，
        /// 安装包的解析交给安装流程。
        /// </summary>
        private static string GuessPackageName(DeviceFileEntry entry)
        {
            if (entry == null || !entry.IsDirectory || string.IsNullOrEmpty(entry.Name)) return null;

            string name = ApkSuffixPattern.Replace(entry.Name, string.Empty);
            return MatchPackageName(name);
        }

        /// <summary>剥掉复制/下载后缀后匹配包名，取能匹配的最长前缀。</summary>
        private static string MatchPackageName(string name)
        {
            if (IsPackageName(name)) return name;

            string trimmed = CopySuffixPattern.Replace(name, string.Empty);
            if (!string.Equals(trimmed, name, StringComparison.Ordinal) && IsPackageName(trimmed)) return trimmed;

            // com.foo.bar-1 / com.foo.bar-copy：'-' 不是合法包名字符，逐段向左剥
            int dash = trimmed.LastIndexOf('-');
            while (dash > 0)
            {
                string head = trimmed.Substring(0, dash);
                if (IsPackageName(head)) return head;
                dash = head.LastIndexOf('-');
            }

            return null;
        }

        #endregion

        #region 《列头排序》

        /// <summary>记下列头原始标题并接管列头点击（同一个列再点一次切换升降序）。</summary>
        private void InitSorting()
        {
            var gridView = fileList.View as System.Windows.Controls.GridView;
            if (gridView != null)
            {
                foreach (System.Windows.Controls.GridViewColumn column in gridView.Columns)
                {
                    string title = column.Header as string;
                    if (!string.IsNullOrEmpty(title)) _headerTitles[column] = title;
                }
            }

            fileList.AddHandler(System.Windows.Controls.GridViewColumnHeader.ClickEvent,
                new RoutedEventHandler(Header_Click));

            UpdateHeaderArrows();
        }

        #region 《列宽按比例锁定》

        /// <summary>
        /// 各列宽度占比：名称、类型、大小、修改时间、权限，总和为 1。
        /// 窗口缩放时按当前可用宽度重新分配；列头拖动已在样式里去掉，
        /// 所以列宽始终由这组比例决定，不会出现各列被拖乱的情况。
        /// </summary>
        private static readonly double[] ColumnWidthRatios = { 0.45, 0.10, 0.12, 0.19, 0.14 };

        private System.Windows.Controls.GridView _fileGridView;
        private ScrollViewer _listScrollViewer;
        private bool _columnWidthsUpdating;

        private void InitColumnWidths()
        {
            _fileGridView = fileList.View as System.Windows.Controls.GridView;
            if (_fileGridView == null) return;

            fileList.SizeChanged += FileList_SizeChanged;
            fileList.Loaded += FileList_Loaded;
            UpdateColumnWidths();
        }

        private void FileList_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateColumnWidths();
        }

        /// <summary>
        /// 拿到列表内部的 ScrollViewer。只监听 ListView 的 SizeChanged 是不够的：
        /// 换到文件多的目录时竖向滚动条出现，视口宽度会变小，而 ListView 自身尺寸没变。
        /// </summary>
        private void FileList_Loaded(object sender, RoutedEventArgs e)
        {
            _listScrollViewer = FindVisualChild<ScrollViewer>(fileList);
            if (_listScrollViewer != null)
            {
                _listScrollViewer.ScrollChanged += ListScrollViewer_ScrollChanged;
            }

            UpdateColumnWidths();
        }

        private void ListScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            // 只有视口宽度变化（滚动条出现/消失）才需要重算列宽
            if (e.ViewportWidthChange != 0) UpdateColumnWidths();
        }

        /// <summary>按当前视口宽度重算各列宽度，取整后始终小于视口，避免横向滚动条。</summary>
        private void UpdateColumnWidths()
        {
            if (_columnWidthsUpdating || _fileGridView == null) return;

            // 优先用滚动视口宽度（已扣除竖向滚动条和边框），拿不到时退回控件宽度
            double available = _listScrollViewer != null && _listScrollViewer.ViewportWidth > 0
                ? _listScrollViewer.ViewportWidth
                : fileList.ActualWidth - 20;

            // 再留 1px 余量：列宽总和与视口相等时，浮点舍入也会判成“略宽”而冒出横向滚动条
            available -= 1;
            if (available <= 0) return;

            _columnWidthsUpdating = true;
            try
            {
                int count = Math.Min(ColumnWidthRatios.Length, _fileGridView.Columns.Count);
                for (int i = 0; i < count; i++)
                {
                    _fileGridView.Columns[i].Width =
                        Math.Max(48, Math.Floor(available * ColumnWidthRatios[i]));
                }
            }
            finally
            {
                _columnWidthsUpdating = false;
            }
        }

        /// <summary>在视觉树里查找第一个指定类型的子元素（用于取 ListView 内部的 ScrollViewer）。</summary>
        private static T FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            if (parent == null) return null;

            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);

                T typed = child as T;
                if (typed != null) return typed;

                T nested = FindVisualChild<T>(child);
                if (nested != null) return nested;
            }
            return null;
        }

        #endregion

        private void Header_Click(object sender, RoutedEventArgs e)
        {
            var header = e.OriginalSource as System.Windows.Controls.GridViewColumnHeader;
            if (header == null) return;

            string key = SortKeyOf(header.Content as string);
            if (key == null) return;   // 填充列、非排序列

            if (string.Equals(_sortKey, key, StringComparison.Ordinal))
            {
                _sortAscending = !_sortAscending;
            }
            else
            {
                _sortKey = key;
                _sortAscending = true;
            }

            UpdateHeaderArrows();
            SortAndBind();
            SaveSortPreference();
            SetStatus(_itemCount + " " + L.Get("S1266") + SortTitle(_sortKey) + (_sortAscending ? L.Get("S1267") : L.Get("S1268")));
            e.Handled = true;
        }

        /// <summary>读取上次的排序列与方向：配置缺失或值非法时回到“名称升序”。</summary>
        private void LoadSortPreference()
        {
            try
            {
                string key = Globals.AppSettings.FILE_SORT_KEY;
                if (IsSortKey(key)) _sortKey = key;
                _sortAscending = Globals.AppSettings.FILE_SORT_ASC;
            }
            catch
            {
                // 配置不可用时按默认排序，不影响使用
            }
        }

        /// <summary>把当前排序写回配置，下次打开文件管理直接沿用。</summary>
        private void SaveSortPreference()
        {
            try
            {
                Globals.AppSettings.FILE_SORT_KEY = _sortKey;
                Globals.AppSettings.FILE_SORT_ASC = _sortAscending;
            }
            catch
            {
                // 配置写入失败不影响本次排序结果
            }
        }

        private static bool IsSortKey(string key)
        {
            return key == "name" || key == "type" || key == "size"
                || key == "time" || key == "permissions";
        }

        /// <summary>按当前筛选与排序规则生成可见列表并重新绑定。</summary>
        private void SortAndBind()
        {
            if (_closed) return;

            ReadFilterState();
            List<DeviceFileEntry> filtered = ApplyFilter(_baseEntries);
            List<DeviceFileEntry> sorted = ApplySort(filtered);
            _visibleEntries = sorted;
            _itemCount = sorted.Count;
            _filterBaseCount = _baseEntries.Count;
            _contextEntry = null;
            fileList.ItemsSource = sorted;
            UpdateCountStatus();
        }

        private void ScheduleFilter()
        {
            if (_closed || !_filterUiReady || _resettingFilter) return;
            if (_filterDebounce == null)
            {
                SortAndBind();
                return;
            }
            _filterDebounce.Stop();
            _filterDebounce.Start();
        }

        private void ScheduleFilterNow()
        {
            if (_closed || !_filterUiReady || _resettingFilter) return;
            if (_filterDebounce != null) _filterDebounce.Stop();
            SortAndBind();
        }

        private void filterToggle_Click(object sender, RoutedEventArgs e)
        {
            bool show = filterBar.Visibility != Visibility.Visible;
            filterBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            UpdateFilterButtonState();
            if (show && filterTextBox != null)
            {
                filterTextBox.Focus();
                filterTextBox.SelectAll();
            }
        }

        private void UpdateFilterButtonState()
        {
            if (filterButton == null || filterBar == null) return;
            bool open = filterBar.Visibility == Visibility.Visible;
            bool active = HasActiveFilter();
            if (active)
            {
                filterButton.Background = new SolidColorBrush(Color.FromRgb(0x7C, 0x3A, 0xED));
                filterButton.ToolTip = L.Get("S1269");
            }
            else if (open)
            {
                filterButton.Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x9F, 0xFF));
                filterButton.ToolTip = L.Get("S1270");
            }
            else
            {
                filterButton.Background = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
                filterButton.ToolTip = L.Get("S1271");
            }
        }

        private void filterClear_Click(object sender, RoutedEventArgs e)
        {
            ResetFilters();
            SortAndBind();
        }

        private void ResetFilters()
        {
            _resettingFilter = true;
            try
            {
                if (filterTextBox != null) filterTextBox.Text = string.Empty;
                if (filterTypeCombo != null) filterTypeCombo.SelectedIndex = 0;
                if (filterSizeCombo != null) filterSizeCombo.SelectedIndex = 0;
                if (filterTimeCombo != null) filterTimeCombo.SelectedIndex = 0;
            }
            finally
            {
                _resettingFilter = false;
            }
            if (_filterDebounce != null) _filterDebounce.Stop();
            _filterText = string.Empty;
            _filterType = "all";
            _filterSize = "all";
            _filterTime = "all";
            if (filterClearButton != null) filterClearButton.IsEnabled = false;
            UpdateFilterButtonState();
        }

        private void ReadFilterState()
        {
            if (!_filterUiReady) return;
            _filterText = (filterTextBox.Text ?? string.Empty).Trim();
            _filterType = ComboTag(filterTypeCombo);
            _filterSize = ComboTag(filterSizeCombo);
            _filterTime = ComboTag(filterTimeCombo);
            filterClearButton.IsEnabled = HasActiveFilter();
            UpdateFilterButtonState();
        }

        private static string ComboTag(ComboBox combo)
        {
            var item = combo == null ? null : combo.SelectedItem as ComboBoxItem;
            return item == null ? "all" : (item.Tag as string ?? "all");
        }

        private bool HasActiveFilter()
        {
            return _filterText.Length > 0
                || _filterType != "all" || _filterSize != "all" || _filterTime != "all";
        }

        private List<DeviceFileEntry> ApplyFilter(List<DeviceFileEntry> entries)
        {
            if (entries == null || entries.Count == 0) return new List<DeviceFileEntry>();
            if (!HasActiveFilter()) return new List<DeviceFileEntry>(entries);
            return entries.Where(MatchesFilter).ToList();
        }

        private bool MatchesFilter(DeviceFileEntry entry)
        {
            if (entry == null) return false;

            if (_filterText.Length > 0)
            {
                bool nameMatch = !string.IsNullOrEmpty(entry.Name)
                    && entry.Name.IndexOf(_filterText, StringComparison.OrdinalIgnoreCase) >= 0;
                bool labelMatch = !string.IsNullOrEmpty(entry.AppLabel)
                    && entry.AppLabel.IndexOf(_filterText, StringComparison.OrdinalIgnoreCase) >= 0;
                if (!nameMatch && !labelMatch) return false;
            }

            if (_filterType != "all")
            {
                if (_filterType == "folder")
                {
                    if (!entry.IsDirectory) return false;
                }
                else if (entry.IsDirectory)
                {
                    return false;
                }
                else
                {
                    string kind = FileIcons.GetKind(entry.Name);
                    switch (_filterType)
                    {
                        case "image": if (kind != "image") return false; break;
                        case "video": if (kind != "video") return false; break;
                        case "audio": if (kind != "audio") return false; break;
                        case "apk": if (kind != "apk") return false; break;
                        case "database": if (kind != "database") return false; break;
                        case "archive": if (kind != "archive") return false; break;
                        case "text":
                            if (kind != "text" && kind != "markdown" && kind != "config"
                                && kind != "code" && kind != "web" && kind != "script"
                                && kind != "subtitle")
                            {
                                return false;
                            }
                            break;
                        case "other":
                            if (kind == "image" || kind == "video" || kind == "audio"
                                || kind == "apk" || kind == "database" || kind == "archive"
                                || kind == "text" || kind == "markdown" || kind == "config"
                                || kind == "code" || kind == "web" || kind == "script"
                                || kind == "subtitle")
                            {
                                return false;
                            }
                            break;
                    }
                }
            }

            if (_filterSize != "all")
            {
                // 只有普通文件参与大小筛选，目录、符号链接与应用条目排除
                if (entry.IsDirectory || entry.IsLink || !string.IsNullOrEmpty(entry.Package)) return false;
                long min = 0;
                switch (_filterSize)
                {
                    case "100k": min = 100L * 1024; break;
                    case "1m": min = 1L * 1024 * 1024; break;
                    case "10m": min = 10L * 1024 * 1024; break;
                    case "50m": min = 50L * 1024 * 1024; break;
                    case "100m": min = 100L * 1024 * 1024; break;
                    case "200m": min = 200L * 1024 * 1024; break;
                    case "300m": min = 300L * 1024 * 1024; break;
                    case "500m": min = 500L * 1024 * 1024; break;
                    case "750m": min = 750L * 1024 * 1024; break;
                    case "1g": min = 1024L * 1024 * 1024; break;
                }
                if (min > 0 && entry.Size < min) return false;
            }

            if (_filterTime != "all")
            {
                if (!string.IsNullOrEmpty(entry.Package) || entry.Modified == DateTime.MinValue) return false;
                DateTime now = DateTime.Now;
                DateTime threshold;
                if (_filterTime == "today") threshold = now.Date;
                else if (_filterTime == "3d") threshold = now.AddDays(-3);
                else if (_filterTime == "7d") threshold = now.AddDays(-7);
                else if (_filterTime == "15d") threshold = now.AddDays(-15);
                else if (_filterTime == "30d") threshold = now.AddDays(-30);
                else if (_filterTime == "45d") threshold = now.AddDays(-45);
                else if (_filterTime == "60d") threshold = now.AddDays(-60);
                else if (_filterTime == "75d") threshold = now.AddDays(-75);
                else if (_filterTime == "90d") threshold = now.AddDays(-90);
                else threshold = DateTime.MinValue;
                if (entry.Modified < threshold) return false;
            }

            return true;
        }

        /// <summary>
        /// 右键按下时修正选中状态，并记录操作目标。
        /// 与资源管理器一致：右键未选中的行 → 只选中它；右键已选中的行 → 保持多选不动；
        /// 右键空白 → 清空选择。菜单里的操作对象始终取 <see cref="_contextEntry"/>。
        /// </summary>
        /// <summary>
        /// 空目录 / 错误提示层盖住了列表，右键时在这里弹出同一份文件菜单，
        /// 否则空目录里无法粘贴、上传或新建文件夹。
        /// </summary>
        private void listNotice_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            HideImagePreview();
            _contextEntry = null;
            fileList.UnselectAll();

            fileContextMenu.PlacementTarget = listNotice;
            fileContextMenu.IsOpen = true;
            e.Handled = true;
        }

        private void fileList_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            DependencyObject source = e.OriginalSource as DependencyObject;

            // 列头与滚动条上右键不是针对列表内容：不动选择，也不弹菜单
            if (IsOverScrollBar(source) || IsInsideVisual<GridViewColumnHeader>(source)) return;

            ListViewItem item = source == null
                ? null
                : fileList.ContainerFromElement(source) as ListViewItem;

            if (item == null)
            {
                fileList.UnselectAll();
            }
            else if (!item.IsSelected)
            {
                // 右键未选中的行：改为单选这一行，避免菜单操作到别的行
                // （Extended 模式下设置 SelectedItem 会清空其它选择）
                fileList.SelectedItem = item.DataContext;
            }

            _contextEntry = item == null ? null : item.DataContext as DeviceFileEntry;
        }

        /// <summary>
        /// 右键菜单弹出时按当前选择与所在模式刷新每一项的可见性与可用性。
        /// 应用列表没有真实路径，只保留打开/下载应用数据/解析应用/筛选/刷新。
        /// </summary>
        private void FileContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            DeviceFileEntry target = _contextEntry;
            int selectedCount = fileList.SelectedItems == null ? 0 : fileList.SelectedItems.Count;

            bool hasTarget = target != null;
            bool idle = !_busy;
            bool singleSelection = selectedCount == 1;
            bool isAppRow = hasTarget && !string.IsNullOrEmpty(target.Package);
            bool fileMode = !_inPackageList;

            // 打开：目录进入、文件下载、应用行进入其数据目录
            ctxOpenMenuItem.Visibility = hasTarget ? Visibility.Visible : Visibility.Collapsed;
            ctxOpenMenuItem.IsEnabled = idle;

            // 下载：应用列表里即「下载选中应用的数据」，可多选；
            // 多选里只要有一个可访问的应用就能下载（其余会被跳过并提示）
            bool downloadable = !isAppRow
                || fileList.SelectedItems.Cast<DeviceFileEntry>().Any(o => o.CanOpen);
            ctxDownloadMenuItem.Visibility = hasTarget ? Visibility.Visible : Visibility.Collapsed;
            ctxDownloadMenuItem.IsEnabled = idle && downloadable;
            if (isAppRow)
            {
                ctxDownloadMenuItem.Header = selectedCount > 1
                    ? L.Get("S1272") + selectedCount + " " + L.Get("S1236")
                    : L.Get("S1273");
            }
            else
            {
                ctxDownloadMenuItem.Header = L.Get("S0103");
            }

            // 当前文件夹组：上传、新建与粘贴落到当前目录或选中的文件夹，与选中了哪些项无关；
            // 当前目录无权限访问时整组与粘贴都不显示
            bool folderOps = fileMode && !_currentPathInaccessible;
            ctxSepFileOps.Visibility = folderOps ? Visibility.Visible : Visibility.Collapsed;
            ctxFolderGroupMenuItem.Visibility = folderOps ? Visibility.Visible : Visibility.Collapsed;
            ctxFolderGroupText.Text = L.Get("S1274") + " " + DirectoryLabel(_currentPath);
            ctxFolderGroupMenuItem.ToolTip = _currentPath;

            Visibility uploadVisibility = folderOps ? Visibility.Visible : Visibility.Collapsed;
            ctxUploadFileMenuItem.Visibility = uploadVisibility;
            ctxUploadFolderMenuItem.Visibility = uploadVisibility;
            ctxNewFolderMenuItem.Visibility = uploadVisibility;
            ctxUploadFileMenuItem.IsEnabled = idle;
            ctxUploadFolderMenuItem.IsEnabled = idle;
            ctxNewFolderMenuItem.IsEnabled = idle;

            bool clipboardValid = _clipboardItems != null && _clipboardItems.Count > 0
                && string.Equals(_clipboardSerial, _serial, StringComparison.Ordinal);
            ctxPasteMenuItem.Visibility = uploadVisibility;
            ctxPasteMenuItem.IsEnabled = idle && clipboardValid;
            ctxPasteMenuItem.Header = clipboardValid
                ? L.Get("S1275") + _clipboardItems.Count + " " + L.Get("S1236")
                : L.Get("S0110");
            ctxPasteMenuItem.ToolTip = clipboardValid
                ? (_clipboardCut ? L.Get("S1276") + " " : L.Get("S1277") + " ") + _clipboardItems.Count
                    + " " + L.Get("S1278") + " " + PasteTargetFolder()
                : L.Get("S1217");

            // 选中项组：重命名只支持单选，删除、复制、剪切支持多选
            bool selectionGroup = fileMode && hasTarget;
            // 应用列表里的应用行同样可以复制 / 剪切单个应用的数据目录
            bool clipboardGroup = hasTarget && (fileMode || isAppRow);
            ctxSepEdit.Visibility = clipboardGroup ? Visibility.Visible : Visibility.Collapsed;
            ctxSelectionGroupMenuItem.Visibility = clipboardGroup ? Visibility.Visible : Visibility.Collapsed;
            ctxRenameMenuItem.Visibility = uploadVisibility;
            ctxDeleteMenuItem.Visibility = uploadVisibility;
            ctxRenameMenuItem.IsEnabled = idle && singleSelection;
            ctxDeleteMenuItem.IsEnabled = idle;

            // 符号链接按链接本身复制，不跟随目标；从应用私有目录进入的应用列表只允许单选后复制或剪切
            ctxCopyItemsMenuItem.Visibility = clipboardGroup ? Visibility.Visible : Visibility.Collapsed;
            ctxCutItemsMenuItem.Visibility = ctxCopyItemsMenuItem.Visibility;
            List<DeviceFileEntry> clipboardSelection = hasTarget
                ? fileList.SelectedItems.Cast<DeviceFileEntry>().ToList()
                : new List<DeviceFileEntry>();
            bool canClipSelection = idle && CanClipboardSelection(clipboardSelection);
            ctxCopyItemsMenuItem.IsEnabled = canClipSelection;
            ctxCutItemsMenuItem.IsEnabled = canClipSelection;

            // 复制：只作用于选中项，提供条目名与含文件名的完整路径，多选时无法确定复制哪一个
            ctxCopyNameMenuItem.Visibility = selectionGroup ? Visibility.Visible : Visibility.Collapsed;
            ctxCopyPathMenuItem.Visibility = ctxCopyNameMenuItem.Visibility;
            ctxCopyNameMenuItem.IsEnabled = idle && singleSelection;
            ctxCopyPathMenuItem.IsEnabled = idle && singleSelection;
            ctxPropertiesMenuItem.Visibility = hasTarget ? Visibility.Visible : Visibility.Collapsed;
            ctxPropertiesMenuItem.IsEnabled = idle;

            List<DeviceFileEntry> menuSelection = fileList.SelectedItems == null
                ? new List<DeviceFileEntry>()
                : fileList.SelectedItems.Cast<DeviceFileEntry>().ToList();

            // 发送到设备：二级菜单列出所有其它已连接设备（按序列号排除自己），
            // 只作用于有真实路径的选中项，不做跨设备复制 / 剪切
            List<Device> sendTargets = GetSendTargetDevices();
            bool canSendToDevice = idle && fileMode && menuSelection.Count > 0
                && CanClipboardSelection(menuSelection)
                && !menuSelection.Any(o => o.Package != null);
            ctxSendToDeviceMenuItem.Visibility = canSendToDevice
                ? Visibility.Visible : Visibility.Collapsed;
            ctxSendToDeviceMenuItem.IsEnabled = canSendToDevice && sendTargets.Count > 0;
            ctxSendToDeviceMenuItem.ToolTip = sendTargets.Count > 0
                ? L.Get("S1279") + " " + menuSelection.Count + " " + L.Get("S1280")
                : L.Get("S1281");
            PopulateSendToDeviceMenu(sendTargets);

            // 收藏夹按当前设备保存，只记录位置，不复制或改动设备文件
            bool favoriteFolderAvailable = folderOps;
            ctxFavoriteFolderMenuItem.Visibility = favoriteFolderAvailable
                ? Visibility.Visible : Visibility.Collapsed;
            ctxFavoriteFolderMenuItem.IsEnabled = idle;
            bool folderFavorited = favoriteFolderAvailable && FindFavorite(_currentPath) != null;
            ctxFavoriteFolderMenuItem.Header = folderFavorited ? L.Get("S1282") : L.Get("S0108");
            ctxFavoriteFolderMenuItem.ToolTip = folderFavorited
                ? L.Get("S1283")
                : L.Get("S0109");
            MenuIcon.SetData(ctxFavoriteFolderMenuItem,
                TryFindResource(folderFavorited ? "IconStarRemove" : "IconStar") as Geometry);

            bool favoriteItemAvailable = selectionGroup && hasTarget;
            ctxFavoriteItemMenuItem.Visibility = favoriteItemAvailable
                ? Visibility.Visible : Visibility.Collapsed;
            ctxFavoriteItemMenuItem.IsEnabled = idle && menuSelection.Count > 0;
            if (favoriteItemAvailable)
            {
                bool allFavorited = menuSelection.Count > 0
                    && menuSelection.All(o => FindFavorite(o.FullPath) != null);
                ctxFavoriteItemMenuItem.Header = allFavorited
                    ? (menuSelection.Count > 1 ? L.Get("S1284") : L.Get("S1285"))
                    : (menuSelection.Count > 1 ? L.Get("S1286") : L.Get("S0117"));
                ctxFavoriteItemMenuItem.ToolTip = allFavorited
                    ? L.Get("S1287")
                    : L.Get("S0118");
                MenuIcon.SetData(ctxFavoriteItemMenuItem,
                    TryFindResource(allFavorited ? "IconStarRemove" : "IconStar") as Geometry);
            }

            bool canRescan = fileMode && idle && menuSelection.Count > 0
                && menuSelection.All(o => IsInSharedStorage(o.FullPath) && !o.IsLink);
            ctxRescanMediaMenuItem.Visibility = fileMode && hasTarget ? Visibility.Visible : Visibility.Collapsed;
            ctxRescanMediaMenuItem.IsEnabled = canRescan;
            ctxRescanMediaMenuItem.ToolTip = canRescan
                ? L.Get("S0128")
                : L.Get("S1288");

            bool canRepair = _inPackageList && idle && menuSelection.Any(o =>
                !string.IsNullOrEmpty(o.Package) && (o.CanOpen || _rootShell));
            ctxRepairAppPermissionMenuItem.Visibility = _inPackageList && hasTarget
                ? Visibility.Visible : Visibility.Collapsed;
            ctxRepairAppPermissionMenuItem.IsEnabled = canRepair;
            ctxRepairAppPermissionMenuItem.ToolTip = canRepair
                ? L.Get("S0123")
                : L.Get("S1289");

            if (clipboardGroup)
            {
                ctxSelectionGroupText.Text = selectedCount > 1
                    ? L.Get("S1290") + " " + selectedCount + " " + L.Get("S0704")
                    : L.Get("S1290") + " " + target.Name;
                ctxSelectionGroupMenuItem.ToolTip = selectedCount > 1
                    ? L.Get("S1291") + " " + selectedCount + " " + L.Get("S0704")
                    : (isAppRow ? "/data/data/" + target.Package : target.FullPath);
            }

            ctxSepPackage.Visibility = hasTarget || folderOps ? Visibility.Visible : Visibility.Collapsed;

            // 解析应用：选中项里只要有一个应用行/包名目录就可用，执行时只处理这些项
            int resolvableCount = ResolvablePackages().Count;
            ctxResolveAppMenuItem.Visibility = resolvableCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            ctxResolveAppMenuItem.IsEnabled = idle;
            ctxResolveAppMenuItem.Header = resolvableCount > 1
                ? L.Get("S1292") + resolvableCount + " " + L.Get("S1293")
                : L.Get("S0124");

            // 应用列表里存在不可访问的应用时才有筛选的意义
            bool canFilter = _inPackageList && _allPackageEntries.Exists(o => !o.CanOpen);
            ctxFilterMenuItem.Visibility = canFilter ? Visibility.Visible : Visibility.Collapsed;
            ctxFilterMenuItem.IsEnabled = idle;
            ctxFilterMenuItem.Header = _showAllPackages ? L.Get("S1255") : L.Get("S0126");

            ctxRefreshMenuItem.IsEnabled = idle;
        }

        private bool IsInSharedStorage(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string target = NormalizeRootPath(path);
            if (IsSameOrDescendant(target, "/sdcard")) return true;
            if (_storageRoots != null)
            {
                foreach (StorageRoot root in _storageRoots)
                {
                    if (root.Kind != StorageRootKind.Internal && IsSameOrDescendant(target, root.Path))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private void rescanMedia_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            List<DeviceFileEntry> selected = SelectedEntries();
            List<string> paths = selected
                .Where(o => IsInSharedStorage(o.FullPath) && !o.IsLink)
                .Select(o => o.FullPath)
                .ToList();
            if (paths.Count == 0)
            {
                ShowActionTip(L.Get("S1288"), false);
                return;
            }

            SetStatus(L.Get("S1294"));
            var thread = new Thread(() =>
            {
                string message;
                bool ok = _service.RescanMedia(paths, out message);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed) return;
                    UpdateCountStatus();
                    ShowActionTip(ok ? message : (string.IsNullOrEmpty(message) ? L.Get("S1077") : message), ok);
                }));
            })
            {
                IsBackground = true,
                Name = "media-rescan"
            };
            thread.Start();
        }

        private void repairAppPermission_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || !_inPackageList) return;
            List<DeviceFileEntry> apps = SelectedEntries()
                .Where(o => !string.IsNullOrEmpty(o.Package) && (o.CanOpen || _rootShell))
                .ToList();
            if (apps.Count == 0)
            {
                ShowActionTip(L.Get("S1289"), false);
                return;
            }

            if (!Dialogs.Confirm(
                L.Get("S1295")
                + L.Get("S1296")
                + L.Get("S1297"),
                L.Get("S0122"), this, L.Get("S1298"), danger: true, icon: MessageBoxImage.Warning))
            {
                return;
            }

            _busy = true;
            _cancelRequested = false;
            SetBusyUi(true, L.Get("S1299"));
            SetProgressBusy(true);
            transferBar.IsIndeterminate = true;

            var thread = new Thread(() =>
            {
                int done = 0;
                int failed = 0;
                string firstError = null;
                foreach (DeviceFileEntry app in apps)
                {
                    if (_cancelRequested || _closed) break;
                    int current = done + failed + 1;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (!_closed) SetStatus(L.Get("S1300") + " " + app.Package + " " + L.Get("S1301") + " " + current + "/" + apps.Count);
                    }));

                    string message;
                    bool ok;
                    try
                    {
                        ok = _service.RepairAppDataPermissions(app.Package,
                            "/data/data/" + app.Package, () => _cancelRequested || _closed, out message);
                    }
                    catch (Exception ex)
                    {
                        ok = false;
                        message = ex.Message;
                    }
                    if (ok) done++;
                    else
                    {
                        failed++;
                        if (firstError == null)
                        {
                            firstError = app.Package + "：" + (string.IsNullOrEmpty(message) ? L.Get("S1302") : message);
                        }
                    }
                }

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed) return;
                    _busy = false;
                    _cancelRequested = false;
                    SetProgressBusy(false);
                    SetBusyUi(false, null);
                    UpdateCountStatus();

                    if (failed == 0)
                    {
                        ShowActionTip(L.Get("S1303") + " " + done + " " + L.Get("S1304"), true);
                    }
                    else if (done > 0)
                    {
                        ShowActionTip(L.Get("S1303") + " " + done + " " + L.Get("S1305") + " " + failed + " " + L.Get("S1148") + (firstError != null ? "：" + firstError : string.Empty), false);
                    }
                    else
                    {
                        ShowActionTip(L.Get("S1306") + (firstError != null ? "：" + firstError : string.Empty), false);
                    }
                }));
            })
            {
                IsBackground = true,
                Name = "repair-app-permissions"
            };
            thread.Start();
        }

        /// <summary>取设备路径的末级名称，用于菜单里说明操作目标；根目录显示 “/”。</summary>
        private static string DirectoryLabel(string path)
        {
            string value = DeviceFileService.Normalize(path);
            if (value == "/") return "/";

            int index = value.LastIndexOf('/');
            return index >= 0 ? value.Substring(index + 1) : value;
        }

        /// <summary>
        /// 重新解析选中的应用（支持多选）：不重列目录、不清列表、不重载应用列表。
        /// 选中项里只有应用行和包名目录参与解析，其余条目直接忽略。
        /// </summary>
        private void resolveAppMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;

            List<string> packages = ResolvablePackages();
            if (packages.Count == 0)
            {
                SetStatus(L.Get("S1307"));
                return;
            }

            SetStatus(L.Get("S1308") + " " + packages.Count + " " + L.Get("S1309"));

            var thread = new Thread(() =>
            {
                // 缓存命中时 _pendingApks 可能为空；只补取 APK 路径，不动列表数据
                bool missing = false;
                foreach (string package in packages)
                {
                    if (_pendingApks == null || !_pendingApks.ContainsKey(package))
                    {
                        missing = true;
                        break;
                    }
                }

                Dictionary<string, string> paths = missing ? _service.ListPackageApkPaths(out _) : null;

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed) return;

                    if (paths != null)
                    {
                        // APK 路径表在 UI 线程合并，避免与后台解析同时读写
                        if (_pendingApks == null) _pendingApks = paths;
                        else foreach (KeyValuePair<string, string> pair in paths) _pendingApks[pair.Key] = pair.Value;
                    }

                    StartPackageResolver(packages);

                    // 解析器没能启动（拿不到 APK 路径）时给个明确反馈，不要停在“正在获取”
                    if (_resolver == null) SetStatus(L.Get("S1310"));
                }));
            })
            {
                IsBackground = true,
                Name = "refresh-packages"
            };
            thread.Start();
        }

        /// <summary>
        /// 当前选中项里能解析包名信息的应用：应用列表的应用行，或目录名恰好是包名的文件夹。
        /// 多选时只取满足条件的项，同名包只保留一次。
        /// </summary>
        private List<string> ResolvablePackages()
        {
            var packages = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (DeviceFileEntry entry in SelectedEntries())
            {
                string package = ResolvablePackageOf(entry);
                if (package != null && seen.Add(package)) packages.Add(package);
            }
            return packages;
        }

        private string ResolvablePackageOf(DeviceFileEntry entry)
        {
            if (entry == null) return null;

            // 应用列表里的应用行：包名就在 Package 字段
            if (!string.IsNullOrEmpty(entry.Package)) return entry.Package;

            if (_inPackageList) return null;

            // 目录名推断出来的包名（进入目录时已算好；文件不参与识别）
            return entry.IsDirectory ? entry.PackageHint : null;
        }

        private List<DeviceFileEntry> ApplySort(List<DeviceFileEntry> entries)
        {
            var sorted = entries == null ? new List<DeviceFileEntry>() : new List<DeviceFileEntry>(entries);
            if (sorted.Count > 1) sorted.Sort(CompareEntries);
            return sorted;
        }

        /// <summary>文件夹始终排在前面（与资源管理器习惯一致），其余按当前列比较。</summary>
        private int CompareEntries(DeviceFileEntry a, DeviceFileEntry b)
        {
            if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;

            int result = CompareByKey(a, b);
            if (result == 0)
            {
                result = NaturalStringComparer.Instance.Compare(a.Name, b.Name);
            }
            return _sortAscending ? result : -result;
        }

        private int CompareByKey(DeviceFileEntry a, DeviceFileEntry b)
        {
            switch (_sortKey)
            {
                case "type":
                    return string.Compare(a.TypeText, b.TypeText, StringComparison.CurrentCultureIgnoreCase);
                case "size":
                    return a.Size.CompareTo(b.Size);
                case "time":
                    return a.Modified.CompareTo(b.Modified);
                case "permissions":
                    return string.Compare(a.Permissions ?? string.Empty, b.Permissions ?? string.Empty,
                        StringComparison.Ordinal);
                default:
                    return NaturalStringComparer.Instance.Compare(a.Name, b.Name);
            }
        }

        /// <summary>列头标题（可能带 ▲/▼）→ 排序键；不参与排序的列返回 null。</summary>
        private static string SortKeyOf(string title)
        {
            if (title == null) return null;

            string text = title.Replace("▲", string.Empty).Replace("▼", string.Empty).Trim();
            switch (text)
            {
                case "名称": return "name";
                case "类型": return "type";
                case "大小": return "size";
                case "修改时间": return "time";
                case "权限": return "permissions";
                default: return null;
            }
        }

        private static string SortTitle(string key)
        {
            switch (key)
            {
                case "type": return L.Get("S0067");
                case "size": return L.Get("S0077");
                case "time": return L.Get("S0089");
                case "permissions": return L.Get("S0130");
                default: return L.Get("S0064");
            }
        }

        private void UpdateHeaderArrows()
        {
            foreach (KeyValuePair<System.Windows.Controls.GridViewColumn, string> pair in _headerTitles)
            {
                bool active = string.Equals(SortKeyOf(pair.Value), _sortKey, StringComparison.Ordinal);
                pair.Key.Header = active ? pair.Value + (_sortAscending ? " ▲" : " ▼") : pair.Value;
            }
        }

        #endregion

        #region 《收藏夹》

        private List<FileFavoriteEntry> Favorites
        {
            get
            {
                if (_favorites == null) _favorites = FileFavoriteStore.Load(_deviceKey);
                return _favorites;
            }
        }

        private FileFavoriteEntry FindFavorite(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string normalized = DeviceFileService.Normalize(path);
            return Favorites.FirstOrDefault(
                f => string.Equals(f.Path, normalized, StringComparison.Ordinal));
        }

        private bool AddFavoritePath(string path, bool isDirectory)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string normalized = DeviceFileService.Normalize(path);
            if (FindFavorite(normalized) != null) return false;
            if (!FileFavoriteStore.Add(_deviceKey, normalized, isDirectory)) return false;
            Favorites.Add(new FileFavoriteEntry { Path = normalized, IsDirectory = isDirectory });
            return true;
        }

        private bool RemoveFavoritePath(string path)
        {
            FileFavoriteEntry entry = FindFavorite(path);
            if (entry == null) return false;
            if (!FileFavoriteStore.Remove(_deviceKey, entry.Path)) return false;
            Favorites.Remove(entry);
            return true;
        }

        private void favorites_Click(object sender, RoutedEventArgs e)
        {
            // 点击收藏夹按钮时 Popup 可能已先因点击外部而收起，本轮输入里不再重新展开
            int sinceClosed = unchecked(Environment.TickCount - _favoritesPopupClosedTick);
            if (_favoritesPopupClosedTick != 0 && sinceClosed >= 0 && sinceClosed < 250)
            {
                _favoritesPopupClosedTick = 0;
                return;
            }
            if (favoritesPopup.IsOpen)
            {
                favoritesPopup.IsOpen = false;
                return;
            }
            RebuildFavoritesRows();
            favoritesPopup.IsOpen = true;
            // Popup 内容刚打开时还没完成布局，延后到输入优先级再聚焦搜索框
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (favoritesPopup.IsOpen && favoritesSearchBox != null)
                {
                    favoritesSearchBox.Focus();
                    favoritesSearchBox.SelectAll();
                }
            }), DispatcherPriority.Input);
        }

        private void favoritesPopup_Closed(object sender, EventArgs e)
        {
            _favoritesPopupClosedTick = Environment.TickCount;
        }

        private void favoritesSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (favoritesMenuPanel == null || favoritesListHost == null) return;
            RebuildFavoritesRows();
        }

        private void RebuildFavoritesRows()
        {
            if (favoritesMenuPanel == null) return;

            string query = (favoritesSearchBox == null ? string.Empty : favoritesSearchBox.Text ?? string.Empty).Trim();
            List<FileFavoriteEntry> all = Favorites;
            List<FileFavoriteEntry> visible = string.IsNullOrEmpty(query)
                ? all
                : all.Where(f => FavoriteDisplayName(f).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                    || f.Path.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToList();

            favoritesMenuPanel.Children.Clear();
            foreach (FileFavoriteEntry item in visible)
            {
                favoritesMenuPanel.Children.Add(BuildFavoriteRow(item));
            }

            bool hasAny = all.Count > 0;
            bool hasVisible = visible.Count > 0;
            favoritesListHost.Visibility = hasVisible ? Visibility.Visible : Visibility.Collapsed;
            favoritesEmptyPanel.Visibility = hasVisible ? Visibility.Collapsed : Visibility.Visible;

            if (!hasAny)
            {
                favoritesCountText.Text = L.Get("S0032");
                favoritesEmptyTitle.Text = L.Get("S0033");
                favoritesEmptyHint.Text = L.Get("S0034");
            }
            else if (!hasVisible)
            {
                favoritesCountText.Text = L.Get("S0729") + " " + all.Count + " " + L.Get("S0704");
                favoritesEmptyTitle.Text = L.Get("S1311");
                favoritesEmptyHint.Text = L.Get("S1312");
            }
            else if (string.IsNullOrEmpty(query))
            {
                favoritesCountText.Text = L.Get("S0729") + " " + all.Count + " " + L.Get("S0704");
            }
            else
            {
                favoritesCountText.Text = L.Get("S0703") + " " + visible.Count + " / " + all.Count + " " + L.Get("S0704");
            }
        }

        private FrameworkElement BuildFavoriteRow(FileFavoriteEntry entry)
        {
            var row = new Grid { Margin = new Thickness(0, 1, 0, 1) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var open = new Button
            {
                Style = TryFindResource("LocationMenuItemStyle") as Style,
                ToolTip = entry.Path,
                Tag = entry,
                Padding = new Thickness(8, 7, 8, 7)
            };
            open.Click += (s, args) => OpenFavorite((FileFavoriteEntry)((Button)s).Tag);

            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            bool folder = entry.IsDirectory;
            var badge = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(8),
                Background = folder ? CreateBrush(0xFE, 0xF3, 0xC7) : CreateBrush(0xEA, 0xF3, 0xFF),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            badge.Child = new System.Windows.Shapes.Path
            {
                Data = TryFindResource(folder ? "IconFolder" : "IconDoc") as Geometry,
                Width = 15,
                Height = 15,
                Stretch = Stretch.Uniform,
                Fill = Brushes.Transparent,
                Stroke = folder ? CreateBrush(0xD9, 0x77, 0x06) : LocationAccentBrush,
                StrokeThickness = 1.5,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            content.Children.Add(badge);

            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(new TextBlock
            {
                Text = FavoriteDisplayName(entry),
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = CreateBrush(0x1F, 0x29, 0x37),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            texts.Children.Add(new TextBlock
            {
                Text = entry.Path,
                FontSize = 11,
                Foreground = LocationSubtitleBrush,
                Margin = new Thickness(0, 1, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(texts, 1);
            content.Children.Add(texts);

            var tag = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1.5, 6, 1.5),
                Background = folder ? CreateBrush(0xFE, 0xF3, 0xC7) : CreateBrush(0xEA, 0xF3, 0xFF),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                Child = new TextBlock
                {
                    Text = folder ? L.Get("S0069") : L.Get("S0694"),
                    FontSize = 10.5,
                    Foreground = folder ? CreateBrush(0xB4, 0x53, 0x09) : CreateBrush(0x25, 0x63, 0xEB)
                }
            };
            Grid.SetColumn(tag, 2);
            content.Children.Add(tag);

            open.Content = content;
            row.Children.Add(open);

            var remove = new Button
            {
                Style = TryFindResource("FavoriteRemoveButtonStyle") as Style,
                Content = "✕",
                Tag = entry,
                ToolTip = L.Get("S1313"),
                Margin = new Thickness(4, 0, 2, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            remove.Click += (s, args) =>
            {
                args.Handled = true;
                RemoveFavoriteFromPopup((FileFavoriteEntry)((Button)s).Tag);
            };
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);

            return row;
        }

        private void RemoveFavoriteFromPopup(FileFavoriteEntry entry)
        {
            if (entry == null) return;
            string name = FavoriteDisplayName(entry);
            bool wasOpen = favoritesPopup.IsOpen;
            bool confirmed = Dialogs.Confirm(
                L.Get("S1314") + name + L.Get("S1315") + entry.Path,
                L.Get("S1316"), this, L.Get("S1317"), danger: true, icon: MessageBoxImage.Question);
            if (!confirmed)
            {
                // 确认框会让窗口短暂失去激活，返回后恢复收藏夹展开状态
                if (wasOpen && !favoritesPopup.IsOpen) favoritesPopup.IsOpen = true;
                return;
            }
            if (!RemoveFavoritePath(entry.Path))
            {
                ShowActionTip(L.Get("S1318"), false);
                if (wasOpen && !favoritesPopup.IsOpen) favoritesPopup.IsOpen = true;
                return;
            }
            RebuildFavoritesRows();
            if (wasOpen && !favoritesPopup.IsOpen) favoritesPopup.IsOpen = true;
            ShowActionTip(L.Get("S1319") + name, true);
        }

        private void OpenFavorite(FileFavoriteEntry entry)
        {
            if (entry == null) return;
            if (_busy)
            {
                ShowActionTip(L.Get("S1151"), false);
                return;
            }
            // 打开成功后在 Navigate 回调里提示并收起；失败时保持收藏夹展开
            _navHistory.Clear();
            LeaveSpecialModes();
            if (entry.IsDirectory)
            {
                Navigate(entry.Path, null, entry.Path);
            }
            else
            {
                string name = entry.Path == "/"
                    ? string.Empty
                    : entry.Path.Substring(entry.Path.LastIndexOf('/') + 1);
                Navigate(DeviceFileService.ParentPath(entry.Path), name, entry.Path);
            }
        }

        private void favoriteItem_Click(object sender, RoutedEventArgs e)
        {
            if (_inPackageList) return;
            List<DeviceFileEntry> selected = SelectedEntries();
            if (selected.Count == 0) return;
            bool allFavorited = selected.All(o => FindFavorite(o.FullPath) != null);
            int changed = 0;
            foreach (DeviceFileEntry item in selected)
            {
                if (allFavorited)
                {
                    if (RemoveFavoritePath(item.FullPath)) changed++;
                }
                else if (FindFavorite(item.FullPath) == null
                    && AddFavoritePath(item.FullPath, item.IsDirectory))
                {
                    changed++;
                }
            }
            if (changed == 0)
            {
                ShowActionTip(allFavorited ? L.Get("S1320") : L.Get("S1321"), false);
                return;
            }
            ShowActionTip(allFavorited
                ? L.Get("S1322") + " " + changed + " " + L.Get("S0704")
                : L.Get("S1323") + changed + L.Get("S0704"), true);
        }

        private void favoriteFolder_Click(object sender, RoutedEventArgs e)
        {
            if (_inPackageList || _currentPathInaccessible) return;
            string path = _currentPath;
            if (FindFavorite(path) != null)
            {
                if (RemoveFavoritePath(path))
                {
                    ShowActionTip(L.Get("S1324"), true);
                }
                else
                {
                    ShowActionTip(L.Get("S1325"), false);
                }
                return;
            }
            if (AddFavoritePath(path, true))
            {
                ShowActionTip(L.Get("S1326"), true);
            }
            else
            {
                ShowActionTip(L.Get("S1321"), false);
            }
        }

        private static string FavoriteDisplayName(FileFavoriteEntry entry)
        {
            string path = entry == null ? string.Empty : DeviceFileService.Normalize(entry.Path);
            if (path == "/") return L.Get("S1135");
            int index = path.LastIndexOf('/');
            string name = index >= 0 && index < path.Length - 1 ? path.Substring(index + 1) : path;
            return string.IsNullOrEmpty(name) ? path : name;
        }

        #endregion

        #region 《辅助》

        private List<DeviceFileEntry> SelectedEntries()
        {
            return fileList.SelectedItems.Cast<DeviceFileEntry>().ToList();
        }

        /// <summary>在列表区域中央显示提示（空目录 / 无权限 / 读取失败）。</summary>
        /// <param name="showDropHint">
        /// 是否允许直接拖拽上传。只有「空目录」为 true；权限不足、读取失败、应用列表等
        /// 场景必须关掉，否则覆盖层会把不该接收的拖放也接住。
        /// </param>
        private void ShowListNotice(string title, string detail, bool isError, bool showBack,
            bool showDropHint = false)
        {
            noticeTitle.Text = title;
            noticeTitle.Foreground = isError ? NoticeErrorBrush : NoticeNormalBrush;
            noticeDetail.Text = detail;
            noticeDropHint.Visibility = showDropHint ? Visibility.Visible : Visibility.Collapsed;
            listNotice.AllowDrop = showDropHint;
            noticeBackButton.Visibility = showBack ? Visibility.Visible : Visibility.Collapsed;
            listNotice.Visibility = Visibility.Visible;
        }

        private void HideListNotice()
        {
            listNotice.Visibility = Visibility.Collapsed;
            listNotice.AllowDrop = false;
            HideDropHint();
        }

        /// <summary>把服务层返回的原因归纳成一句话标题。</summary>
        private static string MapErrorTitle(string error)
        {
            if (error.IndexOf("run-as", StringComparison.OrdinalIgnoreCase) >= 0
                || error.IndexOf("调试包", StringComparison.Ordinal) >= 0
                || error.IndexOf("应用不存在", StringComparison.Ordinal) >= 0)
            {
                return L.Get("S1327");
            }
            if (error.IndexOf("设备已断开", StringComparison.Ordinal) >= 0
                || error.IndexOf("设备已离线", StringComparison.Ordinal) >= 0
                || error.IndexOf("设备未连接", StringComparison.Ordinal) >= 0
                || error.IndexOf("未授权调试", StringComparison.Ordinal) >= 0
                || error.IndexOf("连接已断开", StringComparison.Ordinal) >= 0)
            {
                return L.Get("S1328");
            }
            if (error.IndexOf("权限", StringComparison.Ordinal) >= 0) return L.Get("S1108");
            if (error.IndexOf("只读", StringComparison.Ordinal) >= 0) return L.Get("S2587");
            if (error.IndexOf("空间不足", StringComparison.Ordinal) >= 0) return L.Get("S1014");
            if (error.IndexOf("缺少所需命令", StringComparison.Ordinal) >= 0) return L.Get("S1125");
            if (error.IndexOf("不存在", StringComparison.Ordinal) >= 0) return L.Get("S2588");
            if (error.IndexOf("不是文件夹", StringComparison.Ordinal) >= 0) return L.Get("S1110");
            if (error.IndexOf("超时", StringComparison.Ordinal) >= 0) return L.Get("S2589");
            if (error.IndexOf("device", StringComparison.OrdinalIgnoreCase) >= 0
                && error.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return L.Get("S1328");
            }
            return L.Get("S0671");
        }

        /// <summary>错误详情：路径 + 原因 + 针对性建议。</summary>
        private string BuildErrorDetail(string error, string path)
        {
            string hint = string.Empty;
            if (!string.IsNullOrEmpty(_runAsPackage)
                && error.IndexOf("权限", StringComparison.Ordinal) >= 0)
            {
                hint = L.Get("S1329") + " " + _runAsPackage + " " + L.Get("S1330")
                     + L.Get("S1331");
            }
            else if (_rootShell && error.IndexOf("权限", StringComparison.Ordinal) >= 0)
            {
                hint = L.Get("S1332");
            }
            else if (error.IndexOf("权限", StringComparison.Ordinal) >= 0)
            {
                hint = L.Get("S1333")
                     + L.Get("S2556")
                     + L.Get("S1334");
            }
            else if (error.IndexOf("不存在", StringComparison.Ordinal) >= 0)
            {
                hint = L.Get("S1335");
            }

            return L.Get("S1336") + path + L.Get("S1337") + error + hint;
        }

        private void noticeBack_Click(object sender, RoutedEventArgs e)
        {
            GoUp();
        }

        private void noticeRefresh_Click(object sender, RoutedEventArgs e)
        {
            if (_inPackageList) ShowPackageList(true);
            else Navigate(_currentPath);
        }

        private string PickFolder(string title, string initial)
        {
            using (var dialog = new WinForms.FolderBrowserDialog())
            {
                dialog.Description = title;
                dialog.ShowNewFolderButton = true;
                if (!string.IsNullOrEmpty(initial) && Directory.Exists(initial))
                {
                    dialog.SelectedPath = initial;
                }
                return dialog.ShowDialog() == WinForms.DialogResult.OK ? dialog.SelectedPath : null;
            }
        }

        /// <summary>
        /// 应用列表里没有真实设备路径，文件类操作都不适用，直接禁用对应按钮；
        /// 进入任何真实目录后恢复。
        /// </summary>
        private void SetFileOpsEnabled(bool enabled)
        {
            newFolderButton.IsEnabled = enabled;
            uploadFileButton.IsEnabled = enabled;
            uploadFolderButton.IsEnabled = enabled;
            downloadButton.IsEnabled = enabled;
            renameButton.IsEnabled = enabled;
            deleteButton.IsEnabled = enabled;
            UpdateClipboardButtons();
        }

        /// <summary>
        /// 工具栏剪切 / 复制 / 粘贴的可用状态：复制与剪切要求选中了可操作的文件条目，
        /// 粘贴要求剪贴板里有本机的内容；应用列表里与传输进行中一律禁用。
        /// </summary>
        private void UpdateClipboardButtons()
        {
            if (copyButton == null || cutButton == null || pasteButton == null) return;

            bool fileMode = !_busy;
            List<DeviceFileEntry> selected = fileMode ? SelectedEntries() : new List<DeviceFileEntry>();
            bool canClip = fileMode && CanClipboardSelection(selected);
            copyButton.IsEnabled = canClip;
            cutButton.IsEnabled = canClip;
            if (propertiesButton != null)
            {
                propertiesButton.IsEnabled = fileMode && (selected.Count > 0 || !_inPackageList);
                propertiesButton.ToolTip = selected.Count > 0
                    ? L.Get("S1338")
                    : L.Get("S1339");
            }

            bool clipboardValid = _clipboardItems != null && _clipboardItems.Count > 0
                && string.Equals(_clipboardSerial, _serial, StringComparison.Ordinal);
            pasteButton.IsEnabled = fileMode && !_inPackageList && !_currentPathInaccessible && clipboardValid;
            pasteButton.ToolTip = _currentPathInaccessible
                ? L.Get("S1216")
                : clipboardValid
                    ? (_clipboardCut ? L.Get("S1276") + " " : L.Get("S1277") + " ") + _clipboardItems.Count
                        + " " + L.Get("S1278") + " " + PasteTargetFolder() + "（Ctrl+V）"
                    : L.Get("S0058");

            string copyTip = L.Get("S0057");
            string cutTip = L.Get("S0056");
            if (_inPackageList)
            {
                if (selected.Count > 1)
                {
                    copyTip = L.Get("S1340");
                    cutTip = L.Get("S1341");
                }
                else if (selected.Count == 1 && !selected[0].CanOpen)
                {
                    copyTip = L.Get("S1342");
                    cutTip = L.Get("S1343");
                }
            }
            copyButton.ToolTip = copyTip;
            cutButton.ToolTip = cutTip;
        }

        /// <summary>
        /// 选中项能否放入设备内剪贴板：仅从应用私有目录跳转得到的应用列表受限，
        /// 不管是否 root 都只能单选可访问的应用；通过浏览目录进入的任意真实路径，
        /// 包括 root 下的 /data/data 与包目录，均不受限。
        /// </summary>
        private bool CanClipboardSelection(List<DeviceFileEntry> selected)
        {
            if (selected == null || selected.Count == 0) return false;
            if (_inPackageList)
            {
                return selected.Count == 1
                    && selected[0].Package != null
                    && selected[0].CanOpen;
            }
            return !selected.Any(o => o.Package != null);
        }

        private void SetBusyUi(bool busy, string text)
        {
            transferProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            cancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            if (!busy) transferProgressText.Text = string.Empty;
            if (text != null) SetStatus(text);
            UpdateClipboardButtons();
        }

        private void SetStatus(string text)
        {
            if (_closed) return;
            statusText.Text = text;
        }

        /// <summary>在列表下方显示操作结果提示，5 秒后自动隐藏；新的提示覆盖旧的。</summary>
        private void ShowActionTip(string text, bool success)
        {
            if (_closed || string.IsNullOrWhiteSpace(text)) return;

            actionTipText.Text = text;
            // 成功走主题蓝底白字；失败翻成白底深红字，浅色红字压在蓝底上对比太低会发虚
            actionTip.Background = success
                ? (Brush)FindResource("TipToastBackground")
                : Brushes.White;
            actionTipText.Foreground = success
                ? Brushes.White
                : new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C));
            actionTip.Visibility = Visibility.Visible;

            _actionTipTimer.Stop();
            _actionTipTimer.Start();
        }

        /// <summary>状态栏常驻信息：共 N 项，有选中时追加已选数量。</summary>
        private void UpdateCountStatus()
        {
            if (_closed) return;
            int selected = fileList.SelectedItems == null ? 0 : fileList.SelectedItems.Count;

            string text;
            if (_inPackageList && !string.IsNullOrEmpty(_packageStatusBase))
            {
                text = _packageStatusBase;
                if (HasActiveFilter()) text += " " + L.Get("S1344") + " " + _itemCount + " " + L.Get("S0704");
            }
            else
            {
                text = " " + L.Get("S0729") + " " + _filterBaseCount + " " + L.Get("S0704");
                if (HasActiveFilter()) text += L.Get("S1344") + _itemCount + L.Get("S0704");
            }

            if (selected > 0) text += " " + L.Get("S1345") + " " + selected + " " + L.Get("S0704");
            statusText.Text = text;
        }

        private void InvertSelection()
        {
            if (_visibleEntries.Count == 0) return;
            var selected = new HashSet<DeviceFileEntry>(
                fileList.SelectedItems.Cast<DeviceFileEntry>());
            fileList.UnselectAll();
            foreach (DeviceFileEntry entry in _visibleEntries)
            {
                if (!selected.Contains(entry))
                {
                    fileList.SelectedItems.Add(entry);
                }
            }
            UpdateCountStatus();
        }

        private void fileList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_closed) return;
            UpdateCountStatus();
            UpdateClipboardButtons();
        }

        /// <summary>传输过程中频繁刷新状态文本，避免跨线程操作控件。</summary>
        private void UpdateStatus(string text)
        {
            Dispatcher.BeginInvoke(new Action(() => SetStatus(text)));
        }

        private static string ShortName(TransferItem item)
        {
            return ShortName(item.LocalPath);
        }

        private static string ShortName(string path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;
            try
            {
                return Path.GetFileName(path.TrimEnd('\\', '/'));
            }
            catch
            {
                return path;
            }
        }

        /// <summary>一次待传输的条目：上传时本地是源，下载时本地是目标。</summary>
        private sealed class TransferItem
        {
            public bool Upload { get; private set; }
            public string LocalPath { get; private set; }
            public string DevicePath { get; private set; }

            /// <summary>
            /// 这一项要用哪个应用的身份读取；非空表示批量下载应用私有数据，
            /// 传输前会把服务切换到该 run-as 身份。普通传输为 null。
            /// </summary>
            public string RunAsPackage { get; private set; }

            /// <summary>
            /// true 表示让服务自己整目录传输（隐藏内部结构），不走「先扫描再逐文件」的流程。
            /// root 设备批量下载应用数据时用它：目录递归交给 adb pull，避免为每个文件起一个进程。
            /// </summary>
            public bool TreeTransfer { get; private set; }

            public TransferItem(bool upload, string localPath, string devicePath)
                : this(upload, localPath, devicePath, null, false)
            {
            }

            public TransferItem(bool upload, string localPath, string devicePath, string runAsPackage)
                : this(upload, localPath, devicePath, runAsPackage, false)
            {
            }

            public TransferItem(bool upload, string localPath, string devicePath,
                string runAsPackage, bool treeTransfer)
            {
                Upload = upload;
                LocalPath = localPath;
                DevicePath = devicePath;
                RunAsPackage = runAsPackage;
                TreeTransfer = treeTransfer;
            }
        }

        /// <summary>设备内剪贴板里的一个条目，记录复制或剪切时所在的身份。</summary>
        private sealed class ClipboardItem
        {
            public string FullPath { get; set; }
            public string Name { get; set; }
            public bool IsDirectory { get; set; }
            public bool IsLink { get; set; }
            public string LinkTarget { get; set; }
            public string RunAsPackage { get; set; }
        }

        #endregion
    }
}
