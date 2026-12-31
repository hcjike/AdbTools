using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

using Microsoft.Win32;

using AdbTools;
using AdbTools.bean;
using AdbTools.Common;
using AdbTools.FileBrowser;

namespace AdbTools.Windows
{
    /// <summary>
    /// 日志应用下拉框的一行：包名、应用名与图标。
    /// 应用名和图标先读本地缓存，未缓存的再交给后台解析器补全后就地刷新。
    /// </summary>
    public sealed class ProcessAppItem : INotifyPropertyChanged
    {
        private string _displayName;
        private string _subtitle;
        private ImageSource _icon;

        public ProcessAppItem(string package, string displayName, string subtitle, bool isAll)
        {
            Package = package ?? string.Empty;
            _displayName = displayName ?? string.Empty;
            _subtitle = subtitle ?? string.Empty;
            IsAll = isAll;
        }

        public string Package { get; private set; }
        public bool IsAll { get; private set; }

        public string DisplayName
        {
            get { return _displayName; }
            set
            {
                if (string.Equals(_displayName, value, StringComparison.Ordinal)) return;
                _displayName = value;
                OnPropertyChanged("DisplayName");
            }
        }

        public string Subtitle
        {
            get { return _subtitle; }
            set
            {
                if (string.Equals(_subtitle, value, StringComparison.Ordinal)) return;
                _subtitle = value;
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

        public void ApplyLabel(string label)
        {
            if (string.IsNullOrEmpty(label)) return;
            DisplayName = label;
            Subtitle = Package;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private void OnPropertyChanged(string name)
        {
            PropertyChangedEventHandler handler = PropertyChanged;
            if (handler != null) handler(this, new PropertyChangedEventArgs(name));
        }
    }

    /// <summary>日志行：文本 + 按级别着色的前景色 + UTF-8 字节数，用于循环缓冲裁剪。</summary>
    public sealed class LogLine
    {
        public LogLine(string text, Brush foreground)
        {
            Text = text;
            Foreground = foreground;
            ByteCount = Encoding.UTF8.GetByteCount(text ?? string.Empty);
        }

        public string Text { get; }
        public Brush Foreground { get; }
        public int ByteCount { get; }
    }

    /// <summary>
    /// 独立的设备日志窗口：流式读取 logcat，支持缓冲区切换、级别与关键字过滤、
    /// 暂停/继续、清空、导出当前显示的行。
    /// </summary>
    public partial class DeviceLogWindow : Window
    {
        /// <summary>显示缓冲的行数硬上限，避免短行日志把 FlowDocument 撑到不可接受。</summary>
        private const int MaxVisibleLines = 5000;
        private const int MaxRawLines = 20000;
        private const int MaxPendingLines = 5000;
        private const int FlushBatchSize = 120;
        private const int InitialTailLines = 200;

        // 与 Android Studio logcat 对齐的级别配色（Holo 体系）
        private static readonly Brush VerboseBrush = Frozen("#FFA8A8A8");   // V 灰
        private static readonly Brush DebugBrush = Frozen("#FF33B5E5");     // D 蓝
        private static readonly Brush InfoBrush = Frozen("#FF99CC00");      // I 绿
        private static readonly Brush WarningBrush = Frozen("#FFFFBB33");   // W 橙
        private static readonly Brush ErrorBrush = Frozen("#FFFF4444");     // E 红
        private static readonly Brush AssertBrush = Frozen("#FFAA66CC");    // F/A 紫

        private static readonly Brush RunningBrush = Frozen("#FF34C38F");
        private static readonly Brush PausedBrush = Frozen("#FFF0B45A");

        private readonly string _adbPath;
        private readonly string _serial;
        private readonly string _deviceKey;

        private readonly List<LogLine> _visible = new List<LogLine>();
        private readonly List<string> _raw = new List<string>();
        private readonly List<LogLine> _pending = new List<LogLine>();
        private long _visibleBytes;
        private long _maxBufferBytes = 512L * 1024;
        private int _longestLineBytes;
        private double _noWrapPageWidth;
        private bool _suppressLogBufferEvent;
        private readonly object _rawLock = new object();
        private readonly object _pendingLock = new object();
        private readonly object _processLock = new object();

        private Process _process;
        private Thread _reader;
        private volatile bool _closing;
        private bool _paused;
        private string _buffer = "main";
        private volatile int _minLevel;
        private volatile string _keyword = string.Empty;

        /// <summary>过滤框当前是否按正则解释；读取线程会用到，所以是 volatile。</summary>
        private volatile bool _useRegex;

        /// <summary>关键字拆出来的词；非正则模式下全部命中才显示一行。</summary>
        private volatile string[] _filterTerms = new string[0];

        /// <summary>正则模式下的编译结果；表达式无效时为 null，等同于不过滤。</summary>
        private volatile Regex _filterRegex;

        private volatile bool _tailDisabled;

        /// <summary>设备 logcat 不认 --uid 时置位，之后改用 pid 过滤。</summary>
        private volatile bool _uidDisabled;

        /// <summary>设备 logcat 不认 --pid 时置位，之后一律退回全部进程。</summary>
        private volatile bool _pidDisabled;
        private bool _suppressAutoWrapEvent;
        private int _streamGeneration;

        /// <summary>「全部进程」这一项的文案：选中它等同于不按进程过滤。</summary>
        private static string AllProcessesText => L.Get("S2208");

        /// <summary>按应用进程过滤时使用的 pid，0 表示不按 pid 过滤。</summary>
        private volatile int _pidFilter;

        /// <summary>
        /// 按 UID 过滤时使用的 uid，0 表示不用。
        /// 首选它是因为 UID 由安装时分配、不随进程重启变化，应用没在运行也能收到它之后启动的日志。
        /// </summary>
        private volatile int _uidFilter;

        /// <summary>当前过滤的包名，用于「重连」时重新解析 pid（进程重启后 pid 会变）。</summary>
        private string _processPackage;

        /// <summary>包名列表回填期间抑制组合框事件，避免清空重填时反复重启日志流。</summary>
        private bool _suppressProcessEvent;
        private bool _loadingPackages;

        /// <summary>全部候选（第一项是「全部进程」）；输入时按关键字从这份原始列表筛下拉项。</summary>
        private readonly List<ProcessAppItem> _allProcessItems = new List<ProcessAppItem>();

        /// <summary>包名 → 候选项，后台解析完成后按包名回填应用名与图标。</summary>
        private readonly Dictionary<string, ProcessAppItem> _processItemsByPackage =
            new Dictionary<string, ProcessAppItem>(StringComparer.Ordinal);

        /// <summary>后台补齐未缓存应用信息的解析器；关闭窗口时停止。</summary>
        private AppLabelResolver _labelResolver;

        /// <summary>下拉框的过滤视图：只改可见项，不动原始列表，也不重建输入框。</summary>
        private ListCollectionView _processView;

        /// <summary>当前用于筛选的输入关键字（空表示全部）。</summary>
        private string _processFilter = string.Empty;

        /// <summary>状态栏临时提示（复制成功等），到期后自动恢复常规状态。</summary>
        private string _flashMessage;
        private DateTime _flashUntil;

        private DispatcherTimer _flushTimer;
        private DispatcherTimer _filterTimer;

        /// <summary>窗口内轻提示的自动隐藏计时器。</summary>
        private DispatcherTimer _toastTimer;

        /// <summary>标题栏设备图标的数据源：设备类型轮廓与 ROOT 角标取自该设备。</summary>
        public Device DeviceBadge { get; set; }

        public DeviceLogWindow(string adbPath, string serial, string deviceName, string deviceKey = null,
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

            _adbPath = adbPath;
            _serial = serial;
            _deviceKey = AppDeviceKey.Normalize(
                string.IsNullOrEmpty(deviceKey) ? serial : deviceKey);
            Title = string.IsNullOrEmpty(deviceName) ? L.Get("S0425") : L.Get("S2209") + " " + deviceName;
            deviceText.Text = !string.IsNullOrWhiteSpace(DeviceBadge == null ? null : DeviceBadge.ShowDeviceName)
                ? DeviceBadge.ShowDeviceName
                : deviceName ?? string.Empty;

            logDocument.PagePadding = new Thickness(0);
            logDocument.Blocks.Clear();

            // 自动换行：按全局配置初始化，切换时立即保存
            bool wrap = Globals.AppSettings.LOG_WRAP_LINES;
            _suppressAutoWrapEvent = true;
            autoWrapBox.IsChecked = wrap;
            _suppressAutoWrapEvent = false;
            ApplyWrap(wrap);

            InitBuffers();
            InitLogBufferBox();
            InitLevels();
            InitProcessBox();

            _flushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _flushTimer.Tick += (s, e) => FlushPending();

            _filterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _filterTimer.Tick += (s, e) =>
            {
                _filterTimer.Stop();
                _keyword = filterBox.Text.Trim();
                UpdateFilterMatcher(true);
                RebuildView();
            };

            _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _toastTimer.Tick += (s, e) =>
            {
                _toastTimer.Stop();
                toastTip.Visibility = Visibility.Collapsed;
            };
        }

        /// <summary>窗口内轻提示：底部居中浮一层，5 秒后自动收起，新提示直接覆盖旧的。</summary>
        private void ShowToast(string text)
        {
            if (_closing || string.IsNullOrWhiteSpace(text)) return;

            toastTipText.Text = text;
            toastTip.Visibility = Visibility.Visible;

            _toastTimer.Stop();
            _toastTimer.Start();
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            _flushTimer.Start();
            StartStream();
            LoadPackages();

            // 打开时不预设焦点：WPF 会自动聚焦第一个可聚焦元素（这里是过滤框/应用输入框），
            // 用 Input 优先级等这一步做完再清掉，之后点哪儿才聚焦到哪儿
            Dispatcher.BeginInvoke(new Action(() =>
            {
                FocusManager.SetFocusedElement(this, null);
                Keyboard.ClearFocus();
            }), DispatcherPriority.Input);
        }

        /// <summary>自动换行开关：切换页宽与横向滚动条并持久化。</summary>
        private void AutoWrap_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressAutoWrapEvent) return;

            bool wrap = autoWrapBox.IsChecked == true;
            if (Globals.AppSettings.LOG_WRAP_LINES != wrap)
            {
                Globals.AppSettings.LOG_WRAP_LINES = wrap;
            }
            ApplyWrap(wrap);
        }

        /// <summary>重新开启自动滚动时，用最新缓存重建视图并回到底部。</summary>
        private void AutoScroll_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded || autoScrollBox.IsChecked != true) return;
            RebuildView();
        }

        /// <summary>换行开启时行宽贴合视口、禁用横向滚动条；关闭时按最长行宽度恢复横向滚动。</summary>
        private void ApplyWrap(bool wrap)
        {
            logBox.HorizontalScrollBarVisibility =
                wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
            UpdateDocumentPageWidth(wrap);
        }

        private void UpdateDocumentPageWidth(bool wrap)
        {
            _longestLineBytes = 0;
            _noWrapPageWidth = 0;
            if (wrap)
            {
                // NaN 表示由视口自动决定页宽，天然贴合窗口大小
                logDocument.PageWidth = double.NaN;
                return;
            }

            UpdateNoWrapPageWidth(_visible);
            if (_noWrapPageWidth == 0)
            {
                _noWrapPageWidth = Math.Max(1000, logBox.ViewportWidth);
                logDocument.PageWidth = _noWrapPageWidth;
            }
        }

        /// <summary>
        /// 不换行时把页宽设为当前最长行的实际渲染宽度，横向滚动范围贴合内容；
        /// PageWidth 只接受有限值且上限约 1000000，不能用 double.MaxValue。
        /// </summary>
        private void UpdateNoWrapPageWidth(IEnumerable<LogLine> lines)
        {
            if (autoWrapBox.IsChecked == true) return;

            int bestBytes = _longestLineBytes;
            string bestText = null;
            foreach (LogLine line in lines)
            {
                if (line.ByteCount > bestBytes)
                {
                    bestBytes = line.ByteCount;
                    bestText = line.Text;
                }
            }
            if (bestText == null) return;

            _longestLineBytes = bestBytes;
            double needed = Math.Max(Math.Max(1000, logBox.ViewportWidth),
                MeasureTextWidth(bestText) + 24);
            if (needed > _noWrapPageWidth + 1)
            {
                _noWrapPageWidth = Math.Min(needed, 1000000d);
                logDocument.PageWidth = _noWrapPageWidth;
            }
        }

        private double MeasureTextWidth(string text)
        {
            string sample = text.Length > 4000 ? text.Substring(0, 4000) : text;
            Typeface typeface = new Typeface(logBox.FontFamily, logBox.FontStyle,
                logBox.FontWeight, logBox.FontStretch);
            FormattedText formatted = new FormattedText(sample, CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, typeface, logBox.FontSize, Brushes.Black);
            return formatted.Width;
        }

        private void LogBox_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (autoWrapBox.IsChecked == true) return;

            double needed = Math.Max(1000, logBox.ViewportWidth);
            if (needed > _noWrapPageWidth)
            {
                _noWrapPageWidth = needed;
                logDocument.PageWidth = needed;
            }
        }

        /// <summary>点击日志区或向上滚动时自动停止跟随，避免拖选文本时被新日志冲掉。</summary>
        private void PauseFollowIfNeeded()
        {
            if (autoScrollBox.IsChecked == true) autoScrollBox.IsChecked = false;
        }

        private void LogBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            PauseFollowIfNeeded();
        }

        private void LogBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (e.Delta > 0) PauseFollowIfNeeded();
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            _closing = true;
            Interlocked.Increment(ref _streamGeneration);
            StopProcessAppResolver();
            try { _flushTimer?.Stop(); } catch { }
            try { _filterTimer?.Stop(); } catch { }
            try { _toastTimer?.Stop(); } catch { }
            KillProcessCore();
        }

        /// <summary>初始化日志缓冲大小下拉，默认 512 KB，最大 1 MB。</summary>
        private void InitLogBufferBox()
        {
            _suppressLogBufferEvent = true;
            AddLogBufferItem(256, "256 KB");
            AddLogBufferItem(512, "512 KB");
            AddLogBufferItem(1024, "1 MB");

            int kb = Globals.AppSettings.LOG_BUFFER_SIZE_KB;
            ComboBoxItem selected = null;
            foreach (ComboBoxItem item in logBufferBox.Items)
            {
                if (item.Tag is int size && size == kb)
                {
                    selected = item;
                    break;
                }
            }
            logBufferBox.SelectedItem = selected ?? logBufferBox.Items[1];
            _maxBufferBytes = selected != null ? kb * 1024L : 512L * 1024;
            _suppressLogBufferEvent = false;
        }

        private void AddLogBufferItem(int kb, string text)
        {
            logBufferBox.Items.Add(new ComboBoxItem
            {
                Content = text,
                Tag = kb,
                ToolTip = L.Get("S2623")
            });
        }

        /// <summary>切换日志缓冲大小：持久化配置并立刻按新上限裁剪当前显示。</summary>
        private void LogBuffer_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressLogBufferEvent || !IsLoaded) return;

            ComboBoxItem item = logBufferBox.SelectedItem as ComboBoxItem;
            if (!(item?.Tag is int kb) || !Globals.AppSettings.IsValidLogBufferSizeKb(kb)) return;

            Globals.AppSettings.LOG_BUFFER_SIZE_KB = kb;
            _maxBufferBytes = kb * 1024L;
            TrimVisible();
            UpdateStatus();
        }

        private void InitBuffers()
        {
            AddBuffer("main", L.Get("S2210"));
            AddBuffer("system", L.Get("S2211"));
            AddBuffer("crash", L.Get("S2212"));
            AddBuffer("events", L.Get("S2213"));
            AddBuffer("all", L.Get("S2214"));
            bufferBox.SelectedIndex = 0;
            UpdateBufferTooltip();
        }

        private void AddBuffer(string tag, string text)
        {
            var item = new ComboBoxItem
            {
                Content = text,
                Tag = tag,
                ToolTip = GetBufferTip(tag)
            };
            // 提示文案较长，延长显示时间，避免还没看完就消失
            ToolTipService.SetShowDuration(item, 20000);
            bufferBox.Items.Add(item);
        }

        private void InitLevels()
        {
            AddLevel(0, L.Get("S2215"));
            AddLevel(1, L.Get("S2216"));
            AddLevel(2, L.Get("S2217"));
            AddLevel(3, L.Get("S2218"));
            AddLevel(4, L.Get("S2219"));
            levelBox.SelectedIndex = 0;
            UpdateLevelTooltip();
        }

        private void AddLevel(int level, string text)
        {
            var item = new ComboBoxItem
            {
                Content = text,
                Tag = level,
                ToolTip = GetLevelTip(level)
            };
            ToolTipService.SetShowDuration(item, 20000);
            levelBox.Items.Add(item);
        }

        /// <summary>
        /// 应用过滤框：独立输入框 + 弹出候选列表。
        /// 输入时只筛 popup 里的列表，绝不改动输入框本身，光标和组合输入都不会被打断。
        /// </summary>
        private void InitProcessBox()
        {
            _allProcessItems.Clear();
            _processItemsByPackage.Clear();
            _allProcessItems.Add(new ProcessAppItem(
                AllProcessesText, AllProcessesText, L.Get("S2220"), true));

            _processView = new ListCollectionView(_allProcessItems);
            _processView.Filter = FilterProcessItem;
            processList.ItemsSource = _processView;

            _suppressProcessEvent = true;
            processInput.Text = AllProcessesText;
            _suppressProcessEvent = false;

            processInput.ToolTip = L.Get("S2221");
        }

        /// <summary>视图过滤器：按当前输入的关键字（包含匹配、不区分大小写）筛应用名与包名。</summary>
        private bool FilterProcessItem(object item)
        {
            ProcessAppItem app = item as ProcessAppItem;
            if (app == null)
            {
                return false;
            }

            if (_processFilter.Length == 0)
            {
                return true;
            }

            // 有关键字时把「全部进程」排除掉，避免方向键/回车误选到它，导致“选了又变回全部”
            if (app.IsAll)
            {
                return false;
            }

            return app.Package.IndexOf(_processFilter, StringComparison.OrdinalIgnoreCase) >= 0
                || app.DisplayName.IndexOf(_processFilter, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>输入时只刷新弹出列表，输入框的文字和光标完全由用户自己控制。</summary>
        private void ProcessInput_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_suppressProcessEvent || !IsLoaded)
            {
                return;
            }

            _processFilter = (processInput.Text ?? string.Empty).Trim();
            if (_processFilter == AllProcessesText)
            {
                _processFilter = string.Empty;
            }

            // 改选中项会触发 SelectionChanged，必须在这里挡掉，否则输入一个字就会被当成“选中了某条”
            _suppressProcessEvent = true;
            try
            {
                _processView.Refresh();

                if (_processFilter.Length == 0 || _processView.Count == 0)
                {
                    processList.SelectedIndex = -1;
                    CloseProcessDropDown();
                    return;
                }

                // 不预选：预选后点同一条目不会触发 SelectionChanged，鼠标点击就“没反应”
                processList.SelectedIndex = -1;
                OpenProcessDropDown();
            }
            finally
            {
                _suppressProcessEvent = false;
            }
        }

        /// <summary>候选面板是否展开。</summary>
        private bool IsDropDownOpen
        {
            get { return processDropDown != null && processDropDown.Visibility == Visibility.Visible; }
        }

        /// <summary>把候选面板摆到输入框正下方（覆盖层是窗口内的 Canvas，不走 Popup）。</summary>
        private void OpenProcessDropDown()
        {
            if (_processView == null || _processView.Count == 0)
            {
                return;
            }

            // 卡片自带 1px 描边 + 4px 内边距（左右各一份），补进去内部列表宽度才和输入框对齐
            processDropDown.Width = Math.Max(processInput.ActualWidth, 320) + 10;

            // TranslatePoint 会处理外层 Margin，得到的是 Canvas 坐标系
            Point point = processInput.TranslatePoint(
                new Point(0, processInput.ActualHeight), processOverlay);
            Canvas.SetLeft(processDropDown, point.X);
            Canvas.SetTop(processDropDown, point.Y + 2);

            processDropDown.Visibility = Visibility.Visible;
        }

        private void CloseProcessDropDown()
        {
            if (processDropDown != null)
            {
                processDropDown.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>
        /// 用 PreviewKeyDown 而不是 KeyDown：单行 TextBox 会先吃掉上下键并标记 Handled，
        /// 普通 KeyDown 根本收不到，方向键就切不了候选。
        /// </summary>
        private void ProcessInput_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            switch (e.Key)
            {
                case Key.Escape:
                    if (IsDropDownOpen)
                    {
                        CloseProcessDropDown();
                        e.Handled = true;
                    }

                    return;

                case Key.Down:
                    MoveProcessSelection(1);
                    e.Handled = true;
                    return;

                case Key.Up:
                    MoveProcessSelection(-1);
                    e.Handled = true;
                    return;

                case Key.Enter:
                    e.Handled = true;

                    ProcessAppItem picked = IsDropDownOpen
                        ? processList.SelectedItem as ProcessAppItem
                        : null;

                    // 没手动选过就用第一条匹配项，回车即取最匹配的那个
                    if (picked == null && IsDropDownOpen && _processView != null && _processView.Count > 0)
                    {
                        picked = _processView.GetItemAt(0) as ProcessAppItem;
                    }

                    CloseProcessDropDown();
                    ApplyProcessFilter(picked == null ? processInput.Text : picked.Package);
                    return;
            }
        }

        /// <summary>上下键在候选列表里移动，列表本身不吃焦点，所以只能这样手动挪。</summary>
        private void MoveProcessSelection(int delta)
        {
            if (_processView == null || _processView.Count == 0)
            {
                return;
            }

            _suppressProcessEvent = true;
            try
            {
                if (!IsDropDownOpen)
                {
                    processList.SelectedIndex = 0;
                    OpenProcessDropDown();
                    processList.ScrollIntoView(processList.SelectedItem);
                    return;
                }

                int index = processList.SelectedIndex + delta;
                if (index < 0)
                {
                    index = _processView.Count - 1;
                }
                else if (index >= _processView.Count)
                {
                    index = 0;
                }

                processList.SelectedIndex = index;
                processList.ScrollIntoView(processList.SelectedItem);
            }
            finally
            {
                _suppressProcessEvent = false;
            }
        }

        /// <summary>点输入框就展开候选列表（此时通常是完整列表），方便直接用鼠标浏览。</summary>
        private void ProcessInput_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_processView == null || _processView.Count == 0)
            {
                return;
            }

            // 不设 e.Handled，让点击继续落到文本框，光标定位照常
            OpenProcessDropDown();
        }

        private void ProcessInput_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            // 鼠标停在候选面板上、或焦点落到面板内部时说明用户正在点选，别抢着关掉
            if (IsPointerInProcessDropDown() || IsInsideProcessPanel(e.NewFocus as DependencyObject))
            {
                return;
            }

            CloseProcessDropDown();
            TryApplyTypedPackage();
        }

        /// <summary>窗口失去激活（切到别的程序）时收起候选列表。</summary>
        private void Window_Deactivated(object sender, EventArgs e)
        {
            CloseProcessDropDown();
        }

        /// <summary>鼠标是否正停在候选面板上。</summary>
        private bool IsPointerInProcessDropDown()
        {
            return IsDropDownOpen && processDropDown.IsMouseOver;
        }

        /// <summary>source 是否落在候选面板（含输入框）内部。命中的元素可能不是 Visual（如 Run），两种树都尝试向上找。</summary>
        private bool IsInsideProcessPanel(DependencyObject source)
        {
            DependencyObject node = source;
            while (node != null)
            {
                if (ReferenceEquals(node, processDropDown) || ReferenceEquals(node, processInput))
                {
                    return true;
                }

                DependencyObject parent = null;
                Visual visual = node as Visual;
                if (visual != null)
                {
                    parent = VisualTreeHelper.GetParent(visual);
                }
                if (parent == null)
                {
                    parent = LogicalTreeHelper.GetParent(node);
                }

                node = parent;
            }

            return false;
        }

        /// <summary>
        /// 直接按命中的候选项应用过滤：不依赖 ListBox 的选中语义。
        /// 候选项容器不吃焦点、窗口级 PreviewMouseDown 又可能先把面板收起来，
        /// 只靠 SelectionChanged 会出现「点了没反应」，这里按鼠标命中的那一条算。
        /// </summary>
        private void ProcessDropDown_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left)
            {
                return;
            }

            ListBoxItem container = ItemsControl.ContainerFromElement(processList, e.OriginalSource as DependencyObject) as ListBoxItem;
            ProcessAppItem item = container == null
                ? null
                : (container.Content as ProcessAppItem ?? container.DataContext as ProcessAppItem);

            if (item == null || string.IsNullOrEmpty(item.Package))
            {
                // 点在空白处或滚动条上：交给默认处理，别把面板关掉
                return;
            }

            e.Handled = true;
            PickProcess(item.Package);
        }

        /// <summary>选定某个包名并应用过滤，鼠标点击、选中变化、回车共用。</summary>
        private void PickProcess(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return;
            }

            CloseProcessDropDown();
            processInput.Focus();
            ApplyProcessFilter(name);
        }

        /// <summary>
        /// 选中变化兜底（键盘、程序内改选中都会走到这里）。
        /// 程序内部改选中项时用 _suppressProcessEvent 挡掉，不会误触发。
        /// </summary>
        private void ProcessList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressProcessEvent)
            {
                return;
            }

            ProcessAppItem item = processList.SelectedItem as ProcessAppItem;
            PickProcess(item == null ? null : item.Package);
        }

        /// <summary>点窗口其他地方时收起候选列表（不改输入框内容，避免把选中的值冲掉）。</summary>
        private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (!IsDropDownOpen)
            {
                return;
            }

            // 按点击源判断，别用 IsMouseOver：面板刚展开时该属性还是旧值，
            // 会把「点候选项」当成「点窗口空白」先收起来，点了就没反应
            if (IsInsideProcessPanel(e.OriginalSource as DependencyObject) || processInput.IsMouseOver)
            {
                return;
            }

            CloseProcessDropDown();
        }

        /// <summary>
        /// 失焦时只处理「输入框里已经是完整包名」的情况；半截搜索词原样留着，
        /// 不改过滤条件也不改文字，避免一次失焦就把刚选中的值还原成「全部进程」。
        /// </summary>
        private void TryApplyTypedPackage()
        {
            if (!IsLoaded)
            {
                return;
            }

            string text = (processInput.Text ?? string.Empty).Trim();

            if (text.Length == 0)
            {
                // 输入框清空只是清搜索词，不改动正在生效的过滤条件，也不动文字
                return;
            }

            if (string.Equals(text, AllProcessesText, StringComparison.Ordinal)
                || string.Equals(text, _processPackage, StringComparison.Ordinal))
            {
                return;
            }

            foreach (ProcessAppItem item in _allProcessItems)
            {
                if (string.Equals(item.Package, text, StringComparison.Ordinal))
                {
                    ApplyProcessFilter(item.Package);
                    break;
                }
            }
        }

        /// <summary>程序内部切换输入框内容：文字换成指定值，候选列表恢复成完整列表。</summary>
        private void SetProcessText(string text)
        {
            string value = string.IsNullOrEmpty(text) ? AllProcessesText : text;

            _suppressProcessEvent = true;
            try
            {
                _processFilter = string.Empty;
                _processView.Refresh();
                processInput.Text = value;
            }
            finally
            {
                _suppressProcessEvent = false;
            }

            processList.SelectedIndex = -1;
            CloseProcessDropDown();
        }

        /// <summary>异步读取设备上的包名与 APK 路径，回填到应用下拉框并补齐未缓存的应用信息。</summary>
        private void LoadPackages()
        {
            if (_loadingPackages) return;
            _loadingPackages = true;

            CmdExecutor.ExecuteCommandAndReturnAsync(
                // 过滤统一走 uid/pid，不再依赖 logcat 的 --uid；带 -f 拿 APK 路径供解析应用名与图标
                new[] { _adbPath + " -s " + Globals.QuoteSerial(_serial) + " shell pm list packages -f" },
                result =>
                {
                    _loadingPackages = false;

                    List<string> packages;
                    Dictionary<string, string> apkPaths = ParsePackageList(result, out packages);
                    if (packages.Count == 0) return;
                    packages.Sort(StringComparer.OrdinalIgnoreCase);

                    ImageSource fallbackIcon = FileIcons.GetPackageIcon(true);
                    _allProcessItems.Clear();
                    _processItemsByPackage.Clear();
                    _allProcessItems.Add(new ProcessAppItem(
                        AllProcessesText, AllProcessesText, L.Get("S2220"), true));
                    foreach (string package in packages)
                    {
                        var item = new ProcessAppItem(package, package, L.Get("S1949"), false)
                        {
                            Icon = fallbackIcon
                        };
                        _processItemsByPackage[package] = item;
                        _allProcessItems.Add(item);
                    }

                    // 只回填候选列表，绝不改动输入框里已有的内容：
                    // 包名列表是异步来的，回填时用户可能已经输入并选中过应用了
                    _suppressProcessEvent = true;
                    try
                    {
                        _processView.Refresh();
                    }
                    finally
                    {
                        _suppressProcessEvent = false;
                    }

                    StartProcessAppInfoLoad(packages, apkPaths);
                },
                err =>
                {
                    _loadingPackages = false;
                    return true;
                });
        }

        /// <summary>解析 pm list packages -f 输出，返回 包名 → APK 路径映射与包名列表。</summary>
        private static Dictionary<string, string> ParsePackageList(string result, out List<string> packages)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            packages = new List<string>();
            if (string.IsNullOrEmpty(result)) return map;

            foreach (string raw in result.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (!line.StartsWith("package:", StringComparison.Ordinal)) continue;

                // -f 输出形如 package:/data/app/xx/base.apk=com.foo；不支持 -f 时退化成 package:com.foo
                string body = line.Substring("package:".Length).Trim();
                if (body.Length == 0) continue;

                int separator = body.LastIndexOf('=');
                string path = separator > 0 ? body.Substring(0, separator).Trim() : null;
                string name = separator > 0 ? body.Substring(separator + 1).Trim() : body;
                if (name.Length == 0) continue;

                if (!map.ContainsKey(name))
                {
                    map[name] = path;
                    packages.Add(name);
                }
                else if (map[name] == null && !string.IsNullOrEmpty(path))
                {
                    map[name] = path;
                }
            }
            return map;
        }

        /// <summary>
        /// 后台读取应用信息：先查本地缓存，只把名称或图标仍未缓存的包交给解析器补全。
        /// 已缓存或已有失败标记的字段不会再去设备读取。
        /// </summary>
        private void StartProcessAppInfoLoad(List<string> packages, Dictionary<string, string> apkPaths)
        {
            var thread = new Thread(() =>
            {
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
                catch
                {
                    // 缓存库不可用时保持包名与兜底图标，不阻塞日志查看
                }

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closing) return;
                    if (labels != null)
                    {
                        try { AppLabelStore.TouchDevice(_deviceKey); } catch { }
                    }

                    var pending = new List<AppInfo>();
                    foreach (string package in packages)
                    {
                        ProcessAppItem item;
                        if (!_processItemsByPackage.TryGetValue(package, out item)) continue;

                        string label = null;
                        bool hasLabel = labels != null
                            && labels.TryGetValue(package, out label)
                            && !string.IsNullOrEmpty(label);
                        if (hasLabel) item.ApplyLabel(label);
                        else item.Subtitle = L.Get("S1950");

                        ImageSource icon = null;
                        bool hasIcon = icons != null
                            && icons.TryGetValue(package, out icon)
                            && icon != null;
                        if (hasIcon) item.Icon = icon;

                        if (labels == null || icons == null) continue;

                        bool labelSettled = hasLabel
                            || (resolvedLabels != null && resolvedLabels.Contains(package));
                        bool iconSettled = hasIcon
                            || (failedIcons != null && failedIcons.Contains(package));
                        if (labelSettled && iconSettled) continue;

                        string apkPath = null;
                        if (apkPaths != null) apkPaths.TryGetValue(package, out apkPath);
                        if (string.IsNullOrEmpty(apkPath)) continue;

                        if (!hasLabel) item.Subtitle = L.Get("S1949");
                        pending.Add(new AppInfo { PackageName = package, ApkPath = apkPath });
                    }

                    if (_processFilter.Length > 0) RefreshProcessViewItems();
                    if (pending.Count > 0) StartProcessAppResolver(pending);
                }));
            })
            {
                IsBackground = true,
                Name = "logcat-app-info"
            };
            thread.Start();
        }

        private void StartProcessAppResolver(List<AppInfo> pending)
        {
            StopProcessAppResolver();
            var resolver = new AppLabelResolver(_adbPath, _serial, _deviceKey, Dispatcher,
                message => { }, 3);
            _labelResolver = resolver;

            resolver.ItemResolved += (app, label, version, done, total) =>
            {
                if (_closing) return;
                ProcessAppItem item;
                if (!_processItemsByPackage.TryGetValue(app.PackageName, out item)) return;

                if (!string.IsNullOrEmpty(label)) item.ApplyLabel(label);
                else item.Subtitle = L.Get("S1950");

                if (_processFilter.Length > 0) RefreshProcessViewItems();
            };

            resolver.ItemIconResolved += app =>
            {
                if (_closing) return;
                ProcessAppItem item;
                if (!_processItemsByPackage.TryGetValue(app.PackageName, out item)) return;

                ImageSource icon = AppIconStore.GetIcon(_deviceKey, app.PackageName);
                if (icon != null) item.Icon = icon;
            };

            resolver.Aborted += message =>
            {
                if (_closing) return;
                foreach (ProcessAppItem item in _allProcessItems)
                {
                    if (!item.IsAll && item.Subtitle == "正在读取应用信息…")
                    {
                        item.Subtitle = L.Get("S1950");
                    }
                }
            };

            resolver.Start(pending);
        }

        private void StopProcessAppResolver()
        {
            AppLabelResolver resolver = _labelResolver;
            _labelResolver = null;
            if (resolver == null) return;
            try { resolver.Stop(); } catch { }
        }

        /// <summary>候选列表在工作线程回填后刷新筛选视图；调用方负责临时抑制选中事件。</summary>
        private void RefreshProcessViewItems()
        {
            if (_processView == null) return;
            _suppressProcessEvent = true;
            try
            {
                _processView.Refresh();
            }
            finally
            {
                _suppressProcessEvent = false;
            }
        }

        /// <summary>
        /// 应用进程过滤：解析包名对应的 pid 后重启日志流。
        /// 应用没有运行中的进程时不切换过滤条件，避免日志流变成空白而看不出原因。
        /// </summary>
        private void ApplyProcessFilter(string text)
        {
            string value = (text ?? string.Empty).Trim();
            if (value.Length == 0) value = AllProcessesText;

            if (value == AllProcessesText)
            {
                SetProcessText(AllProcessesText);

                if (_pidFilter == 0 && _uidFilter == 0 && _processPackage == null) return;

                _pidFilter = 0;
                _uidFilter = 0;
                _processPackage = null;
                ClearLocal();
                StartStream();
                return;
            }

            // 先把输入框切到选中值：查 uid/pid 是异步的，这段时间里任何一次失焦都会把旧文字还原回去，
            // 表现就是「选了但马上变成全部进程」
            SetProcessText(value);

            // uid、pid、系统版本一次问完：Android 7.0 以下两个过滤选项都没有，提前拦下比让日志流空跑更清楚
            string script = "echo @@P; pidof " + value
                + "; echo @@U; pm list packages -U " + value
                + "; echo @@S; getprop ro.build.version.sdk";
            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { _adbPath + " -s " + Globals.QuoteSerial(_serial) + " shell \"" + script + "\"" },
                result =>
                {
                    string pidText;
                    string uidText;
                    string sdkText;
                    ParseMarkedValue(result, out pidText, out uidText, out sdkText);

                    int sdk;
                    if (int.TryParse((sdkText ?? string.Empty).Trim(), out sdk) && sdk > 0 && sdk < 24)
                    {
                        _processPackage = null;
                        _pidFilter = 0;
                        _uidFilter = 0;
                        SetProcessText(AllProcessesText);
                        ClearLocal();
                        StartStream();

                        UpdateStatus(L.Get("S2222") + " " + sdk + L.Get("S2223"));
                        return;
                    }

                    int pid = ParseFirstPid(pidText);
                    int uid = ParsePackageUid(uidText, value);

                    // 首选 UID：安装时分配、不随进程重启变化，应用没在运行也能收到它之后启动的日志
                    if (!_uidDisabled && uid > 0)
                    {
                        _processPackage = value;
                        _pidFilter = 0;
                        _uidFilter = uid;
                        SetProcessText(value);

                        ClearLocal();
                        StartStream();
                        UpdateStatus(pid > 0
                            ? L.Get("S2224") + value + L.Get("S2225") + " " + uid + " " + L.Get("S0429")
                            : L.Get("S2224") + value + L.Get("S2226") + uid + L.Get("S2227"));
                        return;
                    }

                    // 其次 PID：UID 被设备否决或查不到时的退路，只对当前这一个进程有效
                    if (!_pidDisabled && pid > 0)
                    {
                        _processPackage = value;
                        _pidFilter = pid;
                        _uidFilter = 0;
                        SetProcessText(value);

                        ClearLocal();
                        StartStream();
                        UpdateStatus(L.Get("S2224") + value + L.Get("S2228") + " " + pid + " " + L.Get("S0429"));
                        return;
                    }

                    // 两条路都断了：要么设备不认这两个选项，要么应用没在运行又查不到 uid
                    _processPackage = null;
                    _pidFilter = 0;
                    _uidFilter = 0;
                    SetProcessText(AllProcessesText);

                    ClearLocal();
                    StartStream();

                    if (_uidDisabled && _pidDisabled)
                    {
                        UpdateStatus(L.Get("S2229"));
                        ShowToast(L.Get("S2230")
                            + L.Get("S2231"));
                    }
                    else
                    {
                        UpdateStatus(L.Get("S2224") + value + L.Get("S2232"));
                    }
                },
                err =>
                {
                    UpdateStatus(L.Get("S2233") + value + L.Get("S2234") + FirstLineOf(err));
                    return true;
                });
        }

        /// <summary>从 pidof 输出里取第一个整数（多个进程时取首个）。</summary>
        private static int ParseFirstPid(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return 0;

            foreach (string raw in output.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int pid;
                if (int.TryParse(raw.Trim(), out pid) && pid > 0) return pid;
            }
            return 0;
        }

        /// <summary>按 @@P / @@U / @@S 标记拆出 pidof、包名与 uid、系统版本三段输出。</summary>
        private static void ParseMarkedValue(string output,
            out string pidText, out string uidText, out string sdkText)
        {
            pidText = string.Empty;
            uidText = string.Empty;
            sdkText = string.Empty;
            if (string.IsNullOrWhiteSpace(output)) return;

            string section = null;
            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;

                if (line.StartsWith("@@", StringComparison.Ordinal))
                {
                    // 命令回显行同时含 shell 与多个标记，跳过
                    if (line.IndexOf("shell", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    section = line.Substring(2).Trim();
                    continue;
                }

                if (section == "P") pidText += line;
                else if (section == "U") uidText += line + "\n";
                else if (section == "S") sdkText += line;
            }
        }

        /// <summary>
        /// 从 pm list packages -U 的输出里取指定包名的 uid，形如 package:com.xxx uid:10123。
        /// 部分设备不认包名过滤参数，会把整份列表吐出来，这里按行精确匹配包名即可兼容。
        /// </summary>
        private static int ParsePackageUid(string output, string package)
        {
            if (string.IsNullOrWhiteSpace(output) || string.IsNullOrEmpty(package)) return 0;

            string prefix = "package:" + package;
            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (!line.StartsWith(prefix, StringComparison.Ordinal)) continue;

                // 包名后面必须紧跟空白，避免 com.foo 命中 com.foobar
                if (line.Length > prefix.Length && !char.IsWhiteSpace(line[prefix.Length])) continue;

                int uidAt = line.IndexOf(" uid:", StringComparison.Ordinal);
                if (uidAt < 0) return 0;

                int uid;
                string tail = line.Substring(uidAt + " uid:".Length).Trim();
                return int.TryParse(tail, out uid) && uid > 0 ? uid : 0;
            }
            return 0;
        }

        private static string FirstLineOf(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return L.Get("S0916");
            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return lines.Length == 0 ? text.Trim() : lines[0].Trim();
        }

        /// <summary>按当前缓冲更新组合框本身的悬停说明。</summary>
        private void UpdateBufferTooltip()
        {
            ComboBoxItem item = bufferBox.SelectedItem as ComboBoxItem;
            bufferBox.ToolTip = GetBufferTip(item?.Tag as string ?? "main");
        }

        /// <summary>按当前级别更新组合框本身的悬停说明。</summary>
        private void UpdateLevelTooltip()
        {
            levelBox.ToolTip = GetLevelTip(_minLevel);
        }

        /// <summary>缓冲项的详细说明，下拉项与选中框共用。</summary>
        private static string GetBufferTip(string tag)
        {
            switch (tag)
            {
                case "system":
                    return L.Get("S2235");
                case "crash":
                    return L.Get("S2236");
                case "events":
                    return L.Get("S2237");
                case "all":
                    return L.Get("S2576");
                default:
                    return L.Get("S2238");
            }
        }

        /// <summary>级别项的详细说明，下拉项与选中框共用。</summary>
        private static string GetLevelTip(int level)
        {
            switch (level)
            {
                case 1:
                    return L.Get("S2239");
                case 2:
                    return L.Get("S2240");
                case 3:
                    return L.Get("S2241");
                case 4:
                    return L.Get("S2242");
                default:
                    return L.Get("S2577");
            }
        }

        private void Buffer_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded) return;

            ComboBoxItem item = bufferBox.SelectedItem as ComboBoxItem;
            string buffer = item?.Tag as string ?? "main";
            UpdateBufferTooltip();
            if (string.Equals(buffer, _buffer, StringComparison.Ordinal)) return;

            _buffer = buffer;
            ClearLocal();
            StartStream();
        }

        private void Level_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded) return;

            ComboBoxItem item = levelBox.SelectedItem as ComboBoxItem;
            _minLevel = item?.Tag is int level ? level : 0;
            UpdateLevelTooltip();
            RebuildView();
        }

        private void Filter_TextChanged(object sender, TextChangedEventArgs e)
        {
            // 构造阶段设置初始关键字时定时器还没建好，直接记录即可
            if (_filterTimer == null)
            {
                _keyword = filterBox.Text.Trim();
                return;
            }

            _filterTimer.Stop();
            _filterTimer.Start();
        }

        private void Regex_Changed(object sender, RoutedEventArgs e)
        {
            _useRegex = regexBox.IsChecked == true;
            UpdateFilterMatcher(true);
            RebuildView();
        }

        /// <summary>
        /// 把过滤条件编译成匹配器：关键字模式拆成词做全部命中，正则模式编译一次复用。
        /// 正则写错时只提示并放行全部日志，不把列表清空，避免看起来像日志丢了。
        /// </summary>
        private void UpdateFilterMatcher(bool notify)
        {
            string raw = _keyword ?? string.Empty;

            if (!_useRegex)
            {
                _filterRegex = null;
                _filterTerms = raw.Split(new[] { ' ', '\t', '\u3000' },
                    StringSplitOptions.RemoveEmptyEntries);
                return;
            }

            _filterTerms = new string[0];
            if (raw.Length == 0)
            {
                _filterRegex = null;
                return;
            }

            try
            {
                _filterRegex = new Regex(raw,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            }
            catch (ArgumentException)
            {
                _filterRegex = null;
                if (notify) Flash(L.Get("S2243"));
            }
        }

        private void Pause_Click(object sender, RoutedEventArgs e)
        {
            _paused = !_paused;
            pauseButton.Content = _paused ? L.Get("S2244") : L.Get("S0436");
            UpdateStatus();
        }

        private void Clear_Click(object sender, RoutedEventArgs e)
        {
            if (!Dialogs.Confirm(
                L.Get("S2245") + _buffer + L.Get("S2246"),
                L.Get("S2247"), this, L.Get("S0236"), danger: true, icon: MessageBoxImage.Warning)) return;

            ClearLocal();
            LogCollector.ClearBuffer(_adbPath, _serial, _buffer);
            UpdateStatus(L.Get("S2248"));
        }

        private void LogBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;

            if (e.Key == Key.C)
            {
                CopyLines(false);
                e.Handled = true;
            }
            else if (e.Key == Key.A)
            {
                logBox.SelectAll();
                e.Handled = true;
            }
        }

        private void CopySelection_Click(object sender, RoutedEventArgs e)
        {
            CopyLines(false);
        }

        private void CopyAll_Click(object sender, RoutedEventArgs e)
        {
            CopyLines(true);
        }

        private void SelectAll_Click(object sender, RoutedEventArgs e)
        {
            logBox.SelectAll();
        }

        /// <summary>
        /// 复制日志：有任意字符或跨行选区时复制选中的纯文本；
        /// 无选区或 all 为 true 时复制当前显示的全部行。
        /// </summary>
        private void CopyLines(bool all)
        {
            string text;
            int count;

            if (!all && !logBox.Selection.IsEmpty)
            {
                text = logBox.Selection.Text;
                count = CountTextLines(text);
            }
            else
            {
                StringBuilder builder = new StringBuilder();
                foreach (LogLine line in _visible)
                {
                    builder.AppendLine(line.Text);
                }
                text = builder.ToString();
                count = _visible.Count;
            }

            if (count == 0 || string.IsNullOrEmpty(text)) return;

            try
            {
                Clipboard.SetText(text);
                Flash(L.Get("S1214") + " " + count + " " + L.Get("S2249"));
            }
            catch (Exception ex)
            {
                Dialogs.Show(L.Get("S1462") + ex.Message, L.Get("S0992"), MessageBoxImage.Error, this);
            }
        }

        private static int CountTextLines(string text)
        {
            int count = 1;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\n') count++;
            }
            if (text.Length > 0 && text[text.Length - 1] == '\n') count--;
            return count;
        }

        /// <summary>在状态栏短暂显示一条提示，2 秒后恢复常规状态。</summary>
        private void Flash(string message)
        {
            _flashMessage = message;
            _flashUntil = DateTime.UtcNow.AddSeconds(2);
            UpdateStatus();
        }

        /// <summary>
        /// 导出当前显示的行到用户指定位置，只写日志正文，不带头部信息，
        /// 方便直接贴给同事或放进缺陷单。
        /// </summary>
        private void Export_Click(object sender, RoutedEventArgs e)
        {
            if (_visible.Count == 0)
            {
                Flash(L.Get("S2250"));
                return;
            }

            SaveFileDialog dialog = new SaveFileDialog
            {
                Title = L.Get("S2251"),
                Filter = L.Get("S2578"),
                DefaultExt = ".log",
                FileName = "logcat-" + _buffer + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")
            };

            if (dialog.ShowDialog(this) != true) return;

            try
            {
                StringBuilder builder = new StringBuilder();
                foreach (LogLine line in _visible)
                {
                    builder.AppendLine(line.Text);
                }

                File.WriteAllText(dialog.FileName, builder.ToString(), new UTF8Encoding(true));
                Flash(L.Get("S2157") + " " + _visible.Count + " " + L.Get("S2252") + " " + Path.GetFileName(dialog.FileName));
            }
            catch (Exception ex)
            {
                Dialogs.Show(L.Get("S2159") + ex.Message, L.Get("S0992"), MessageBoxImage.Error, this);
            }
        }

        private void Restart_Click(object sender, RoutedEventArgs e)
        {
            // 按进程过滤时先重新解析 pid：应用重启后 pid 会变，直接重连会收不到日志
            if (!string.IsNullOrEmpty(_processPackage))
            {
                _pidFilter = 0;
                _uidFilter = 0;
                ApplyProcessFilter(_processPackage);
                return;
            }

            ClearLocal();
            StartStream();
        }

        private void StartStream()
        {
            // 立即作废旧流，避免旧读取线程继续写缓存；真正启动放到后台线程。
            int generation = Interlocked.Increment(ref _streamGeneration);
            ThreadPool.QueueUserWorkItem(_ => StartStreamCore(generation));
        }

        private void StartStreamCore(int generation)
        {
            KillProcessCore();
            if (_closing || generation != _streamGeneration) return;

            bool useTail = !_tailDisabled;
            int pid = _pidDisabled ? 0 : _pidFilter;
            int uid = _uidDisabled ? 0 : _uidFilter;
            string arguments = "-s " + Globals.QuoteSerial(_serial)
                + " logcat -b " + _buffer
                + (uid > 0 ? " --uid=" + uid : string.Empty)
                + (pid > 0 ? " --pid=" + pid : string.Empty)
                + (useTail ? " -T " + InitialTailLines : string.Empty)
                + " -v threadtime";

            var psi = new ProcessStartInfo(_adbPath, arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            Process process = new Process { StartInfo = psi };
            var stderr = new StringBuilder();
            var stderrLock = new object();
            process.ErrorDataReceived += (s, e) =>
            {
                if (string.IsNullOrEmpty(e.Data)) return;
                lock (stderrLock) stderr.AppendLine(e.Data);
                AddLine("[adb] " + e.Data);
            };

            try
            {
                process.Start();
                process.BeginErrorReadLine();
            }
            catch (Exception ex)
            {
                UpdateStatusOnUi(L.Get("S2253") + ex.Message);
                try { process.Dispose(); } catch { }
                return;
            }

            lock (_processLock)
            {
                if (_closing || generation != _streamGeneration)
                {
                    TryTerminateProcess(process);
                    return;
                }
                _process = process;
            }
            UpdateStatusOnUi(L.Get("S2254"));

            _reader = new Thread(() => ReaderLoop(process, generation, useTail, pid, uid, stderr, stderrLock))
            {
                IsBackground = true,
                Name = "device-logcat"
            };
            _reader.Start();
        }

        private void ReaderLoop(Process process, int generation, bool useTail, int pid, int uid,
            StringBuilder stderr, object stderrLock)
        {
            try
            {
                string line;
                while (!_closing && generation == _streamGeneration
                    && (line = process.StandardOutput.ReadLine()) != null)
                {
                    AddLine(line);
                }
            }
            catch
            {
                // 关闭窗口/重连时进程被结束，读取会抛异常，属正常退出
            }

            if (_closing || generation != _streamGeneration) return;

            string errorText;
            lock (stderrLock) errorText = stderr.ToString();

            // 老设备的 logcat 可能没有 --uid / --pid，带上就直接报 Unknown option 退出。
            // 按 UID → PID → 全部的顺序逐级退，别让用户对着一条报错干瞪眼。
            if (IsUnknownLogcatOption(errorText))
            {
                if (uid > 0 && MentionsOption(errorText, "--uid"))
                {
                    _uidDisabled = true;
                    _uidFilter = 0;
                    RetryWithNextChoice(L.Get("S2255"));
                    return;
                }

                if (pid > 0 && MentionsOption(errorText, "--pid"))
                {
                    _pidDisabled = true;
                    _pidFilter = 0;
                    RetryWithNextChoice(L.Get("S2256"));
                    return;
                }
            }

            if (useTail && !_tailDisabled && IsUnknownLogcatOption(errorText))
            {
                _tailDisabled = true;
                UpdateStatusOnUi(L.Get("S2257"));
                StartStream();
                return;
            }

            UpdateStatusOnUi(L.Get("S2258"));
        }

        /// <summary>
        /// 退回全部进程：输入框、缓存一起复位后重开流，否则界面还挂着包名，
        /// 看着像过滤仍然生效，实际收到的却是全部日志。
        /// </summary>
        private void FallBackToAllProcesses(string hint)
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closing) return;
                    SetProcessText(AllProcessesText);
                    ClearLocal();
                    UpdateStatus(hint);
                    StartStream();
                }));
            }
            catch { }
        }

        /// <summary>
        /// 某个过滤选项被设备否决后重来一次：还记着包名就重新解析、走下一级过滤，
        /// 包名已经不在了就直接退到全部进程。
        /// </summary>
        private void RetryWithNextChoice(string hint)
        {
            string package = _processPackage;
            if (string.IsNullOrEmpty(package))
            {
                FallBackToAllProcesses(hint);
                return;
            }

            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closing) return;
                    _pidFilter = 0;
                    _uidFilter = 0;
                    UpdateStatus(hint);
                    ApplyProcessFilter(package);
                }));
            }
            catch { }
        }

        /// <summary>logcat 不认识某个命令行选项时的固定报错：Unknown option / unrecognized option。</summary>
        private static bool IsUnknownLogcatOption(string stderr)
        {
            if (string.IsNullOrEmpty(stderr)) return false;
            return stderr.IndexOf("unrecognized option", StringComparison.OrdinalIgnoreCase) >= 0
                || stderr.IndexOf("unknown option", StringComparison.OrdinalIgnoreCase) >= 0
                || stderr.IndexOf("invalid option", StringComparison.OrdinalIgnoreCase) >= 0
                || stderr.IndexOf("bad option", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>报错里是否点到了某个具体选项，用来判断该退哪一项过滤。</summary>
        private static bool MentionsOption(string stderr, string option)
        {
            return !string.IsNullOrEmpty(stderr)
                && stderr.IndexOf(option, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void KillProcessCore()
        {
            Process process;
            lock (_processLock)
            {
                process = _process;
                _process = null;
            }
            if (process != null) TryTerminateProcess(process);
        }

        private static void TryTerminateProcess(Process process)
        {
            try { if (!process.HasExited) process.Kill(); } catch { }
            try { process.Dispose(); } catch { }
        }

        private void UpdateStatusOnUi(string hint = null)
        {
            if (_closing) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_closing) UpdateStatus(hint);
                }));
            }
            catch { }
        }

        private void AddLine(string line)
        {
            if (string.IsNullOrEmpty(line)) return;

            lock (_rawLock)
            {
                _raw.Add(line);
                if (_raw.Count > MaxRawLines) _raw.RemoveRange(0, _raw.Count - MaxRawLines);
            }

            int level = GetLevel(line);
            if (!Matches(line, level)) return;

            LogLine item = new LogLine(line, BrushForLevel(level, line));
            lock (_pendingLock)
            {
                _pending.Add(item);
                if (_pending.Count > MaxPendingLines)
                    _pending.RemoveRange(0, _pending.Count - MaxPendingLines);
            }
        }

        /// <summary>
        /// 日志匹配：非正则模式下空格分隔的关键字必须全部命中，正则模式下整行匹配一次。
        /// 读取线程每行都会调用，所以只读 volatile 字段，不在这里重新编译正则。
        /// </summary>
        private bool Matches(string line, int level)
        {
            if (level < _minLevel) return false;

            if (_useRegex)
            {
                Regex regex = _filterRegex;
                return regex == null || regex.IsMatch(line);
            }

            string[] terms = _filterTerms;
            for (int i = 0; i < terms.Length; i++)
            {
                if (line.IndexOf(terms[i], StringComparison.OrdinalIgnoreCase) < 0) return false;
            }
            return true;
        }

        private static Brush BrushForLevel(int level, string line)
        {
            if (line.StartsWith("[adb]", StringComparison.Ordinal)) return ErrorBrush;
            // 缓冲区分隔行（--------- beginning of main）用灰色，不抢眼
            if (line.StartsWith("---------", StringComparison.Ordinal)) return VerboseBrush;

            switch (level)
            {
                case 0:
                    return VerboseBrush;
                case 1:
                    return DebugBrush;
                case 3:
                    return WarningBrush;
                case 4:
                    return ErrorBrush;
                case 5:
                    return AssertBrush;
                default:
                    return InfoBrush;
            }
        }

        private static Brush Frozen(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        /// <summary>
        /// 从 threadtime 行中取日志级别：日期 时间 PID TID 级别 ...
        /// 取不到（如 "--------- beginning of main"）时按 I 处理。
        /// </summary>
        private static int GetLevel(string line)
        {
            int token = 0;
            int i = 0;
            while (i < line.Length)
            {
                while (i < line.Length && line[i] == ' ') i++;
                if (i >= line.Length) break;

                int start = i;
                while (i < line.Length && line[i] != ' ') i++;
                token++;

                if (token == 5)
                {
                    switch (char.ToUpperInvariant(line[start]))
                    {
                        case 'V': return 0;
                        case 'D': return 1;
                        case 'I': return 2;
                        case 'W': return 3;
                        case 'E': return 4;
                        case 'F': return 5;
                        case 'A': return 5;
                        default: return 2;
                    }
                }
            }
            // 无级别行（堆栈续行等）按 Info 处理，保证开启级别过滤后仍能看到堆栈内容
            return 2;
        }

        /// <summary>把一批日志追加到文档末尾，并按字节预算与行数上限淘汰最旧的行。</summary>
        private void AppendVisible(IEnumerable<LogLine> lines)
        {
            List<LogLine> batch = lines as List<LogLine> ?? new List<LogLine>(lines);
            if (batch.Count == 0) return;

            // 先扩宽页宽再追加段落，避免新来的长行在关闭换行时被折行
            UpdateNoWrapPageWidth(batch);
            foreach (LogLine line in batch)
            {
                _visible.Add(line);
                _visibleBytes += line.ByteCount;
                logDocument.Blocks.Add(CreateParagraph(line));
            }
            TrimVisible();
        }

        /// <summary>每行一个 Paragraph + Run，复用冻结 Brush 保留按级别着色的多色日志。</summary>
        private static Paragraph CreateParagraph(LogLine line)
        {
            Paragraph paragraph = new Paragraph
            {
                Margin = new Thickness(0),
                KeepTogether = false
            };
            paragraph.Inlines.Add(new Run(line.Text) { Foreground = line.Foreground });
            return paragraph;
        }

        /// <summary>从头部淘汰日志，使显示行数不超过 5000、字节数不超过当前缓冲上限。</summary>
        private void TrimVisible()
        {
            int removeCount = 0;
            long bytes = _visibleBytes;
            int count = _visible.Count;

            while (count - removeCount > 0
                && (count - removeCount > MaxVisibleLines || bytes > _maxBufferBytes))
            {
                bytes -= _visible[removeCount].ByteCount;
                removeCount++;
            }
            if (removeCount == 0) return;

            _visible.RemoveRange(0, removeCount);
            _visibleBytes = Math.Max(0, bytes);

            for (int i = 0; i < removeCount; i++)
            {
                Block first = logDocument.Blocks.FirstBlock;
                if (first == null) break;
                logDocument.Blocks.Remove(first);
            }
        }

        private void FlushPending()
        {
            if (_paused) return;

            bool follow = autoScrollBox.IsChecked == true;
            LogLine[] lines;
            lock (_pendingLock)
            {
                if (_pending.Count == 0) return;

                int take = Math.Min(_pending.Count, FlushBatchSize);
                if (!follow)
                {
                    // 关闭自动滚动后不从顶部裁剪，避免阅读/选中位置漂移；到上限就暂停追加，
                    // 剩余行留在有界的 _pending 中，重新开启跟随时由 RebuildView 一起重建。
                    int room = Math.Max(0, MaxVisibleLines - _visible.Count);
                    long used = _visibleBytes;
                    int allowed = 0;
                    while (allowed < take && allowed < room
                        && used + _pending[allowed].ByteCount <= _maxBufferBytes)
                    {
                        used += _pending[allowed].ByteCount;
                        allowed++;
                    }
                    take = allowed;
                    if (take == 0)
                    {
                        UpdateStatus();
                        return;
                    }
                }

                lines = new LogLine[take];
                _pending.CopyTo(0, lines, 0, take);
                _pending.RemoveRange(0, take);
            }

            AppendVisible(lines);
            UpdateStatus();
            if (follow) ScrollToBottom();
        }

        private void RebuildView()
        {
            lock (_pendingLock) _pending.Clear();

            string[] snapshot;
            lock (_rawLock) snapshot = _raw.ToArray();

            // 从最新往回取，先满足字节预算的行一定是最新的；最多 20000 行原始缓存，扫描代价可控
            var reversed = new List<LogLine>();
            long bytes = 0;
            for (int i = snapshot.Length - 1; i >= 0 && reversed.Count < MaxVisibleLines; i--)
            {
                int level = GetLevel(snapshot[i]);
                if (!Matches(snapshot[i], level)) continue;

                LogLine line = new LogLine(snapshot[i], BrushForLevel(level, snapshot[i]));
                if (reversed.Count > 0 && bytes + line.ByteCount > _maxBufferBytes) break;
                reversed.Add(line);
                bytes += line.ByteCount;
            }
            reversed.Reverse();

            _visible.Clear();
            _visibleBytes = 0;
            _longestLineBytes = 0;
            _noWrapPageWidth = 0;
            logDocument.Blocks.Clear();
            AppendVisible(reversed);

            UpdateStatus();
            ScrollToBottom();
        }

        /// <summary>
        /// 只纵向滚动到底部：ScrollToBottom 不动横向偏移，
        /// 避免长行日志的横向滚动条被拉到最右。
        /// </summary>
        private void ScrollToBottom()
        {
            if (_closing || autoScrollBox.IsChecked != true) return;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_closing || autoScrollBox.IsChecked != true) return;

                logBox.UpdateLayout();
                ScrollViewer viewer = FindScrollViewer(logBox);
                if (viewer != null)
                {
                    viewer.ScrollToBottom();
                }
            }), DispatcherPriority.Background);
        }

        private static ScrollViewer FindScrollViewer(DependencyObject parent)
        {
            if (parent == null) return null;

            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                ScrollViewer viewer = child as ScrollViewer;
                if (viewer != null) return viewer;

                ScrollViewer nested = FindScrollViewer(child);
                if (nested != null) return nested;
            }
            return null;
        }

        private void ClearLocal()
        {
            lock (_rawLock) _raw.Clear();
            lock (_pendingLock) _pending.Clear();
            _visible.Clear();
            _visibleBytes = 0;
            _longestLineBytes = 0;
            _noWrapPageWidth = 0;
            logDocument.Blocks.Clear();
            UpdateStatus();
        }

        private void UpdateStatus(string hint = null)
        {
            int rawCount;
            lock (_rawLock) rawCount = _raw.Count;

            statusDot.Fill = _paused
                ? PausedBrush
                : (hint != null && hint.IndexOf("结束", StringComparison.Ordinal) >= 0
                    ? ErrorBrush
                    : RunningBrush);

            string text = hint ??
                (L.Get("S0426") + " " + _buffer + " " + L.Get("S2259") + " " + rawCount + " " + L.Get("S2260") + " " + _visible.Count + " " + L.Get("S2261"));
            if (hint == null && _uidFilter > 0)
            {
                text += "    UID " + _uidFilter;
            }
            if (hint == null && _pidFilter > 0)
            {
                text += "    PID " + _pidFilter;
            }
            if (hint == null && _paused) text += L.Get("S2262");

            if (hint == null)
            {
                if (_flashMessage != null && DateTime.UtcNow < _flashUntil)
                {
                    text = _flashMessage + "    " + text;
                }
                else
                {
                    _flashMessage = null;
                }
            }

            statusText.Text = text;
        }
    }
}
