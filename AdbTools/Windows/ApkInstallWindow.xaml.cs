using AdbTools.AppManagement;
using AdbTools.bean;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Hardcodet.Wpf.TaskbarNotification;

using AdbTools;
using AdbTools.Common;

namespace AdbTools.Windows
{
    /// <summary>
    /// APK 批量安装列表：先异步解析应用信息，用户勾选后逐项安装，最后在本窗口显示整体结果。
    /// </summary>
    public partial class ApkInstallWindow : Window
    {
        private const int ParseConcurrency = 4;
        private const int MaxFileCount = Globals.DropLimits.MaxFileCount;
        private const int MaxApkItems = Globals.DropLimits.MaxApkCount;

        private static readonly Brush SuccessSummaryBrush = new SolidColorBrush(Color.FromRgb(0x04, 0x78, 0x57));
        private static readonly Brush FailureSummaryBrush = new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C));
        private static readonly Brush SkipSummaryBrush = new SolidColorBrush(Color.FromRgb(0xEA, 0x58, 0x0C));
        private static readonly Brush PartialSummaryBrush = new SolidColorBrush(Color.FromRgb(0xC2, 0x41, 0x0C));
        private static readonly Brush MutedSummaryBrush = new SolidColorBrush(Color.FromRgb(0x4B, 0x55, 0x63));

        private readonly ObservableCollection<ApkInstallItem> _items = new ObservableCollection<ApkInstallItem>();
        private readonly ICollectionView _view;
        private readonly Device _device;
        private readonly string _adbPath;

        /// <summary>分发安装时用来取当前已连接设备；为空表示不支持分发。</summary>
        private readonly Func<IEnumerable<Device>> _deviceProvider;
        /// <summary>用户勾选的分发目标，按设备标识（优先硬件序列号）保存。</summary>
        private readonly HashSet<string> _distributionTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _distributionTargetNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private List<Device> _distributionCandidates = new List<Device>();
        private int _deviceSdk;
        private readonly SemaphoreSlim _parseSemaphore = new SemaphoreSlim(ParseConcurrency);

        private readonly List<string> _installSuccesses = new List<string>();
        private readonly List<string> _installFailures = new List<string>();
        private readonly List<string> _installPartialFailures = new List<string>();
        private ApkInstallItem[] _installItems;
        private List<Device> _installDevices;
        private int _installIndex;
        private DateTime _installStartedAt;
        private string _installArgs;

        /// <summary>单个应用在本轮所有设备上的安装进度。</summary>
        private sealed class AppInstallAttempt
        {
            public ApkInstallItem Item;
            public IList<Device> Devices;
            public int DeviceIndex;
            public int SuccessCount;
            public readonly List<ApkInstallDeviceResult> Results = new List<ApkInstallDeviceResult>();
            public readonly List<string> Failures = new List<string>();
        }

        private volatile bool _closed;
        private bool _parsingDone;
        private bool _busy;
        private bool _finished;
        private bool _syncingSelection;
        private int _lastSuccessCount;
        private int _lastFailCount;
        private int _lastPartialFailCount;
        private int _lastSkipCount;
        private int _lastDeviceCount = 1;
        private int _pendingParses;
        private InstallErrorWindow _errorWindow;

        /// <summary>已添加的 APK 全路径（不区分大小写），用于按钮添加与拖放去重。</summary>
        private readonly HashSet<string> _knownPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _dragFileValid;
        private string _truncatedHint;

        /// <summary>拖放提示的兜底巡检：DragLeave 漏发时把遮罩收掉。</summary>
        private readonly DragHintWatchdog _dropHintWatch;

        /// <summary>上一次分析过的拖入内容；同一次拖拽内的重复 DragEnter 直接复用。</summary>
        private string _lastDropKey;
        private bool _lastDropValid;
        private string _lastDropHint;

        /// <summary>标题栏设备图标的数据源：设备类型轮廓与 ROOT 角标取自该设备。</summary>
        public Device DeviceBadge { get; private set; }

        public ApkInstallWindow(IEnumerable<string> paths, Device device, string adbPath,
            Func<IEnumerable<Device>> deviceProvider = null)
        {
            InitializeComponent();

            DeviceBadge = device;

            // 无边框窗口：标题栏可拖动，右侧关闭走正常关闭流程
            CustomWindowHelper.EnableTitleBarDrag(this, titleBar);
            CustomWindowHelper.EnableClose(this, windowCloseButton);

            _dropHintWatch = new DragHintWatchdog(this,
                () => dropHintBorder.Visibility == Visibility.Visible, ResetDropHint);

            _device = device;
            _adbPath = adbPath;
            _deviceProvider = deviceProvider;

            // 没有设备来源时不提供分发选项，避免出现无效开关
            if (deviceProvider == null) distributionButton.Visibility = Visibility.Collapsed;
            UpdateDistributionButton();
            _deviceSdk = device == null ? 0 : device.SdkVersion;
            deviceText.Text = device == null ? string.Empty : device.ShowDeviceName;

            // 界面标题与任务栏标题保持同一名称
            Title = device == null || string.IsNullOrEmpty(device.ShowDeviceName)
                ? L.Get("S0201") + " "
                : L.Get("S0839") + device.ShowDeviceName;
            UpdateDeviceSdkChip();
            AddPaths(paths);

            _view = CollectionViewSource.GetDefaultView(_items);
            apkList.ItemsSource = _view;
            SyncListSelectionFromModel();

            UpdateSummary();
            UpdateButtons();
        }

        public Device DeviceInfo { get { return _device; } }

        /// <summary>安装过程中用户是否请求停止。</summary>
        public bool CancelRequested { get; private set; }

        public void UpdateInstallState(ApkInstallItem item, ApkInstallState state, string error = null)
        {
            if (_closed || item == null) return;

            Action apply = () =>
            {
                item.InstallState = state;
                item.ErrorText = error;
            };

            if (Dispatcher.CheckAccess()) apply();
            else Dispatcher.BeginInvoke(apply);
        }

        public void MarkRemainingSkipped(string reason)
        {
            if (_closed) return;

            foreach (ApkInstallItem item in _items.Where(i => i.IsSelected && i.InstallState == ApkInstallState.Pending))
            {
                item.InstallState = ApkInstallState.Skipped;
                item.ErrorText = reason;
                item.SetDeviceResults(new[]
                {
                    new ApkInstallDeviceResult { DeviceName = L.Get("S0710"), StatusText = L.Get("S0016"), Message = reason }
                });
            }
        }

        public void Finish(int success, int fail, int skipped, int partialFail)
        {
            if (_closed) return;

            _busy = false;
            _finished = true;

            _lastSuccessCount = success;
            _lastFailCount = fail;
            _lastPartialFailCount = partialFail;
            _lastSkipCount = skipped;

            // 全设备成功的项排除出选择；失败/部分失败/跳过项仍保留选中便于重试。
            foreach (ApkInstallItem item in _items)
            {
                if (item.InstallState == ApkInstallState.Success) item.IsSelected = false;
                // SDK 不兼容项始终保持不可选
                item.SelectionEnabled = !item.SdkIncompatible;
            }
            SyncListSelectionFromModel();
            UpdateSummary();
            UpdateButtons();
        }

        private void StartParsing(IEnumerable<ApkInstallItem> newItems)
        {
            ApkInstallItem[] array = newItems.ToArray();
            if (array.Length == 0)
            {
                MarkParseDone();
                return;
            }

            Interlocked.Add(ref _pendingParses, array.Length);
            foreach (ApkInstallItem item in array)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    _parseSemaphore.Wait();
                    try
                    {
                        if (_closed) return;

                        // 拆分安装包（.apks / .xapk / .apkm）先解包：用 base APK 读取信息，全部 APK 留给 install-multiple
                        string parsePath = item.FilePath;
                        if (SplitPackage.IsSplitPackage(item.FilePath))
                        {
                            try
                            {
                                SplitPackage.Extracted extracted = SplitPackage.Extract(item.FilePath);
                                item.SplitApkPaths = extracted.ApkPaths;
                                item.SplitDirectory = extracted.Directory;
                                parsePath = extracted.BaseApkPath;
                            }
                            catch (Exception)
                            {
                                // 解包失败时保留文件名兜底，安装阶段会给出明确原因
                                item.SplitApkPaths = null;
                            }
                        }

                        string label;
                        string packageName;
                        int minSdkVersion;
                        string versionName;
                        bool debuggable;
                        bool testOnly;
                        ApkInfoReader.Read(parsePath, out label, out packageName, out minSdkVersion,
                            out versionName, out debuggable, out testOnly);

                        // 图标只读到内存，不做缓存、不落盘；失败时保持占位图
                        ImageSource icon = ApkIconMemoryReader.Read(parsePath);

                        if (!_closed)
                        {
                            Dispatcher.BeginInvoke(new Action(() => ApplyParsed(
                                item, label, packageName, minSdkVersion, versionName, debuggable, testOnly, icon)));
                        }
                    }
                    catch (Exception)
                    {
                        // 单个 APK 解析失败不影响其它项，保持文件名兜底
                    }
                    finally
                    {
                        _parseSemaphore.Release();
                        if (Interlocked.Decrement(ref _pendingParses) == 0 && !_closed)
                        {
                            Dispatcher.BeginInvoke(new Action(MarkParseDone));
                        }
                    }
                });
            }
        }

        private void ApplyParsed(ApkInstallItem item, string label, string packageName,
            int minSdkVersion, string versionName, bool debuggable, bool testOnly, ImageSource icon)
        {
            if (_closed) return;

            if (!string.IsNullOrWhiteSpace(label)) item.Label = label.Trim();
            item.PackageName = string.IsNullOrWhiteSpace(packageName) ? null : packageName.Trim();
            item.MinSdkVersion = minSdkVersion;
            item.VersionName = string.IsNullOrWhiteSpace(versionName) ? null : versionName.Trim();
            item.IsDebug = debuggable;
            item.IsTestOnly = testOnly;
            item.Icon = icon;
            item.ParseState = string.IsNullOrWhiteSpace(packageName) ? L.Get("S0840") : L.Get("S0237");

            // SDK 要求高于设备：标记不兼容、给出原因，并禁止勾选
            if (_deviceSdk > 0 && minSdkVersion > _deviceSdk)
            {
                item.SdkErrorText = L.Get("S0841") + " " + minSdkVersion
                    + L.Get("S0842") + " " + _deviceSdk + L.Get("S0843");
                item.SdkIncompatible = true;
                item.IsSelected = false;
                item.SelectionEnabled = false;
                item.InstallState = ApkInstallState.Unselected;
                if (apkList.SelectedItems.Contains(item)) apkList.SelectedItems.Remove(item);
            }
        }

        /// <summary>刷新设备行的 SDK 徽标；未读到 SDK 时隐藏。</summary>
        private void UpdateDeviceSdkChip()
        {
            deviceSdkChip.Visibility = _deviceSdk > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_deviceSdk > 0)
            {
                deviceSdkText.Text = "SDK " + _deviceSdk;
            }
        }

        private void MarkParseDone()
        {
            if (_closed) return;

            _parsingDone = true;
            UpdateSummary();
            UpdateButtons();
        }

        /// <summary>按全路径去重后添加 APK；返回实际新增数量。</summary>
        private int AddPaths(IEnumerable<string> paths)
        {
            if (paths == null) return 0;

            List<ApkInstallItem> added = new List<ApkInstallItem>();
            _truncatedHint = null;
            foreach (string path in paths.Where(p => !string.IsNullOrWhiteSpace(p)))
            {
                // 真正的开销在解析 APK（两次打开 zip、读资源表、解码图标），单独限制条目数
                if (_items.Count >= MaxApkItems)
                {
                    _truncatedHint = L.Get("S1702") + " " + MaxApkItems + " " + L.Get("S1703");
                    break;
                }
                if (!_knownPaths.Add(path)) continue;

                ApkInstallItem item = new ApkInstallItem(path, FormatSize(path));
                item.PropertyChanged += Item_PropertyChanged;
                _items.Add(item);
                added.Add(item);
            }

            if (added.Count == 0)
            {
                if (_truncatedHint != null) UpdateSummary();
                return 0;
            }

            // 新增项也要解析，解析完成前暂时禁用开始安装；退出安装结束态
            _finished = false;
            _parsingDone = false;
            // 把数据模型的默认选中同步到列表，显示选中边框
            // 构造函数阶段 ItemsSource 尚未绑定，留到构造末尾统一同步
            if (apkList.ItemsSource != null)
            {
                _syncingSelection = true;
                foreach (ApkInstallItem item in added.Where(i => i.IsSelected))
                {
                    if (!apkList.SelectedItems.Contains(item)) apkList.SelectedItems.Add(item);
                }
                _syncingSelection = false;
            }
            UpdateSummary();
            UpdateButtons();
            StartParsing(added);
            return added.Count;
        }

        private int SelectedCount
        {
            get { return _items.Count(i => i.IsSelected); }
        }

        private void Item_PropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (_closed) return;

            // 仅在首次安装前跟随勾选刷新状态；安装完成后再改勾选，保留原有成功/失败/跳过结果。
            if (e.PropertyName == nameof(ApkInstallItem.IsSelected) && !_busy && !_finished)
            {
                ApkInstallItem item = sender as ApkInstallItem;
                if (item != null)
                {
                    // 兜底：不兼容项永远不允许被选中
                    if (item.IsSelected && item.SdkIncompatible)
                    {
                        item.IsSelected = false;
                        return;
                    }
                    item.InstallState = item.IsSelected
                        ? ApkInstallState.Pending
                        : ApkInstallState.Unselected;
                    if (item.IsSelected)
                    {
                        item.ErrorText = null;
                        item.SetDeviceResults(null);
                    }
                }
            }

            if (e.PropertyName == nameof(ApkInstallItem.IsSelected)
                || e.PropertyName == nameof(ApkInstallItem.InstallState)
                || e.PropertyName == nameof(ApkInstallItem.HasError))
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    UpdateSummary();
                    UpdateButtons();
                }));
            }
        }

        /// <summary>列表为空时显示引导提示，隐藏列表本身。</summary>
        private void UpdateEmptyHint()
        {
            bool empty = _items.Count == 0;
            emptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            apkList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        }

        private void UpdateSummary()
        {
            UpdateEmptyHint();

            summaryText.Inlines.Clear();
            summaryText.Inlines.Add(new Run(L.Get("S0729") + " " + _items.Count + " " + L.Get("S1704") + " " + SelectedCount + " " + L.Get("S0704"))
            {
                Foreground = MutedSummaryBrush
            });
            if (!string.IsNullOrEmpty(_truncatedHint))
            {
                summaryText.Inlines.Add(new Run(" · " + _truncatedHint) { Foreground = SkipSummaryBrush });
            }

            // 结果栏仅安装完成后显示
            if (_finished)
            {
                resultBar.Visibility = Visibility.Visible;
                resultText.Inlines.Clear();
                resultText.Inlines.Add(new Run(L.Get("S1705") + " ") { Foreground = MutedSummaryBrush });
                AddResultRun(L.Get("S0202") + _lastSuccessCount, SuccessSummaryBrush);
                resultText.Inlines.Add(new Run("，") { Foreground = MutedSummaryBrush });
                if (_lastFailCount > 0) AddResultLink(L.Get("S0203") + " " + _lastFailCount, FailureSummaryBrush);
                else AddResultRun(L.Get("S0203") + _lastFailCount, FailureSummaryBrush);
                resultText.Inlines.Add(new Run("，") { Foreground = MutedSummaryBrush });
                if (_lastPartialFailCount > 0) AddResultLink(L.Get("S0204") + " " + _lastPartialFailCount, PartialSummaryBrush);
                else AddResultRun(L.Get("S0204") + _lastPartialFailCount, PartialSummaryBrush);
                resultText.Inlines.Add(new Run("，") { Foreground = MutedSummaryBrush });
                AddResultRun(L.Get("S0016") + " " + _lastSkipCount, SkipSummaryBrush);
            }
            else
            {
                resultBar.Visibility = Visibility.Collapsed;
            }

        }

        private void AddResultRun(string text, Brush brush)
        {
            resultText.Inlines.Add(new Run(text)
            {
                Foreground = brush,
                FontWeight = FontWeights.SemiBold
            });
        }

        private void AddResultLink(string text, Brush brush)
        {
            var link = new Hyperlink(new Run(text))
            {
                Foreground = brush,
                FontWeight = FontWeights.SemiBold,
                TextDecorations = null
            };
            link.Click += FailureCount_Click;
            resultText.Inlines.Add(link);
        }

        private void FailureCount_Click(object sender, RoutedEventArgs e)
        {
            ShowFailureDetails();
        }

        private void UpdateButtons()
        {
            bool editable = !_busy;
            int selectableCount = _items.Count(i => !i.SdkIncompatible);
            bool allSelected = selectableCount > 0 && SelectedCount == selectableCount;
            selectAllCheck.IsEnabled = editable;
            selectAllCheck.IsChecked = SelectedCount == 0 ? false : (allSelected ? true : (bool?)null);
            addButton.IsEnabled = editable;
            removeButton.IsEnabled = editable && SelectedCount > 0;
            // 安装选项在安装期间锁定，避免中途改变本批次的安装方式
            overwriteCheck.IsEnabled = editable;
            grantCheck.IsEnabled = editable;
            downgradeCheck.IsEnabled = editable;
            testOnlyCheck.IsEnabled = editable;
            distributionButton.IsEnabled = editable;
            if (_busy && distributionPopup.IsOpen) distributionPopup.IsOpen = false;
            startButton.Content = _finished ? L.Get("S1706") : L.Get("S0215");
            startButton.IsEnabled = editable && _parsingDone && SelectedCount > 0;
            cancelButton.Content = _finished ? L.Get("S0023") : L.Get("S0009");
        }

        private void ApkItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // 安装中锁定选择：普通单击、Ctrl / Shift 单击都不能改变列表高亮
            if (_busy)
            {
                e.Handled = true;
                return;
            }

            // 普通单击行不改变选择；只有复选框或 Ctrl / Shift 组合键才交给子元素处理
            if (Keyboard.Modifiers != ModifierKeys.None) return;
            if (FindAncestor<CheckBox>(e.OriginalSource as DependencyObject) != null) return;

            e.Handled = true;
        }

        private static T FindAncestor<T>(DependencyObject element) where T : DependencyObject
        {
            while (element != null)
            {
                if (element is T match) return match;

                // Run 等文本内容元素不是 Visual，不能用 VisualTreeHelper 往上找
                element = element is Visual
                    ? VisualTreeHelper.GetParent(element)
                    : LogicalTreeHelper.GetParent(element);
            }
            return null;
        }

        private void ApkList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingSelection) return;

            // 兜底：即使有快捷键绕过 Preview 事件，也立刻把高亮恢复成已锁定选择
            if (_busy)
            {
                SyncListSelectionFromModel();
                return;
            }

            _syncingSelection = true;
            foreach (ApkInstallItem item in e.RemovedItems.OfType<ApkInstallItem>())
            {
                item.IsSelected = false;
            }
            foreach (ApkInstallItem item in e.AddedItems.OfType<ApkInstallItem>())
            {
                item.IsSelected = true;
            }
            _syncingSelection = false;

            UpdateSummary();
            UpdateButtons();
        }

        private void ItemCheckBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            CheckBox box = sender as CheckBox;
            if (box == null || !box.IsEnabled) return;

            // 复选框点击不交给列表处理，避免普通单击变成多选
            e.Handled = true;
            box.IsChecked = !box.IsChecked;

            ApkInstallItem item = box.DataContext as ApkInstallItem;
            if (item == null) return;

            _syncingSelection = true;
            if (item.IsSelected)
            {
                if (!apkList.SelectedItems.Contains(item)) apkList.SelectedItems.Add(item);
            }
            else if (apkList.SelectedItems.Contains(item))
            {
                apkList.SelectedItems.Remove(item);
            }
            _syncingSelection = false;

            UpdateSummary();
            UpdateButtons();
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            // 分发面板打开时 Esc 只收起面板，不关闭安装窗口
            if (e.Key == Key.Escape && distributionPopup != null && distributionPopup.IsOpen)
            {
                distributionPopup.IsOpen = false;
                e.Handled = true;
                return;
            }

            if (_busy)
            {
                // 安装期间仍允许 Esc 停止，其余按键只拦截会改变列表选择的
                if (e.Key == Key.Escape)
                {
                    Cancel_Click(sender, e);
                    e.Handled = true;
                    return;
                }
                if (IsSelectionKey(e.Key)) e.Handled = true;
                return;
            }

            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Delete)
            {
                if (removeButton.IsEnabled) RemoveButton_Click(sender, e);
                e.Handled = true;
                return;
            }

            // 焦点在按钮上时交给按钮自身的 Enter 处理，避免重复触发安装
            if (e.Key == Key.Enter && !(Keyboard.FocusedElement is Button))
            {
                if (startButton.IsEnabled) Start_Click(sender, e);
                e.Handled = true;
                return;
            }

            if (e.Key != Key.A || Keyboard.Modifiers != ModifierKeys.Control) return;

            foreach (ApkInstallItem item in _view)
            {
                if (!item.SdkIncompatible) item.IsSelected = true;
            }
            SyncListSelectionFromModel();
            UpdateSummary();
            UpdateButtons();
            e.Handled = true;
        }

        private static bool IsSelectionKey(Key key)
        {
            switch (key)
            {
                case Key.A:
                case Key.Space:
                case Key.Up:
                case Key.Down:
                case Key.Left:
                case Key.Right:
                case Key.Home:
                case Key.End:
                case Key.PageUp:
                case Key.PageDown:
                    return true;
                default:
                    return false;
            }
        }

        private void SyncListSelectionFromModel()
        {
            _syncingSelection = true;
            apkList.SelectedItems.Clear();
            foreach (ApkInstallItem item in _view)
            {
                if (item.IsSelected) apkList.SelectedItems.Add(item);
            }
            _syncingSelection = false;
        }

        private void RemoveButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;

            List<ApkInstallItem> toRemove = _items.Where(i => i.IsSelected).ToList();
            if (toRemove.Count == 0)
            {
                Dialogs.Show(L.Get("S1707"), L.Get("S0007"), MessageBoxImage.Information, this);
                return;
            }

            if (!Dialogs.Confirm(
                L.Get("S1708") + " " + toRemove.Count + " " + L.Get("S1709"),
                L.Get("S1240"), this, L.Get("S1317"), icon: MessageBoxImage.Question)) return;

            foreach (ApkInstallItem item in toRemove)
            {
                item.PropertyChanged -= Item_PropertyChanged;
                _knownPaths.Remove(item.FilePath);
                _items.Remove(item);
                if (apkList.SelectedItems.Contains(item)) apkList.SelectedItems.Remove(item);

                // 拆分安装包的解包目录随项移除一起清理，不必等窗口关闭
                if (!string.IsNullOrEmpty(item.SplitDirectory))
                {
                    SplitPackage.Cleanup(item.SplitDirectory);
                    item.SplitDirectory = null;
                }
                item.SplitApkPaths = null;
            }

            UpdateSummary();
            UpdateButtons();
        }

        private void AddButton_Click(object sender, RoutedEventArgs e)
        {
            ShowAddApkDialog();
        }

        private void ShowAddApkDialog()
        {
            if (_busy) return;

            if (_items.Count >= MaxApkItems)
            {
                Dialogs.Show(L.Get("S1710") + MaxApkItems + " " + L.Get("S1711"), L.Get("S0007"),
                    MessageBoxImage.Information, this);
                return;
            }

            OpenFileDialog dialog = new OpenFileDialog
            {
                Filter = L.Get("S1712"),
                FilterIndex = 1,
                Multiselect = true,
                RestoreDirectory = true
            };

            if (dialog.ShowDialog() != true) return;

            int added = AddPaths(dialog.FileNames);
            if (added == 0 && string.IsNullOrEmpty(_truncatedHint))
            {
                int count = dialog.FileNames.Count(p => !string.IsNullOrWhiteSpace(p)
                    && ApkDropHelper.IsApkFile(p) && _knownPaths.Contains(p));
                Dialogs.Show(L.Get("S1713") + " " + count + " " + L.Get("S1714"), L.Get("S0007"),
                    MessageBoxImage.Information, this);
            }
        }

        private void ApkList_DragEnter(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;

            string[] files = (string[])e.Data.GetData(DataFormats.FileDrop);

            // DragEnter 在列表项之间移动时也会反复触发，同一批文件只分析一次
            string key = ApkDropHelper.BuildCacheKey(files);
            if (key != _lastDropKey)
            {
                var result = ApkDropHelper.Analyze(
                    files, MaxFileCount, _knownPaths, _items.Count, MaxApkItems, _busy, L.Get("S1715"), null);
                _lastDropKey = key;
                _lastDropValid = result.Valid;
                _lastDropHint = result.HintText;
            }

            _dragFileValid = _lastDropValid;
            dropHintText.Text = _lastDropHint;
            // 可用时主题蓝底白字；不可用时翻成白底深红字，蓝底上的浅色红字对比太低会发虚
            dropHintBorder.Background = _dragFileValid
                ? (Brush)FindResource("TipToastBackground")
                : Brushes.White;
            dropHintText.Foreground = _dragFileValid
                ? Brushes.White
                : new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C));
            e.Effects = _dragFileValid ? DragDropEffects.Copy : DragDropEffects.None;
            dropOverlay.Visibility = Visibility.Visible;
            dropHintBorder.Visibility = Visibility.Visible;
            _dropHintWatch.Start();
            e.Handled = true;
        }

        private void ApkList_DragLeave(object sender, DragEventArgs e)
        {
            ResetDropHint();
            e.Handled = true;
        }

        private void ApkList_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = _dragFileValid ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void ApkList_Drop(object sender, DragEventArgs e)
        {
            // 先保存有效性，ResetDropHint 会清除该标志
            bool valid = _dragFileValid && e.Data.GetDataPresent(DataFormats.FileDrop);
            ResetDropHint();
            if (!valid)
            {
                e.Handled = true;
                return;
            }

            string[] files = (string[])e.Data.GetData(DataFormats.FileDrop);
            bool dropExceeded;
            AddPaths(ApkDropHelper.CollectApkFiles(files, MaxFileCount, out dropExceeded));
            e.Handled = true;
        }

        private void ResetDropHint()
        {
            _dropHintWatch.Stop();
            dropOverlay.Visibility = Visibility.Collapsed;
            dropHintBorder.Visibility = Visibility.Collapsed;
            dropHintText.Text = string.Empty;
            _dragFileValid = false;
            _lastDropKey = null;     // 下一次拖入重新分析，列表内容可能已经变化
        }

        /// <summary>设备身份：优先硬件序列号（USB / 无线同一台手机相同），取不到时退回连接标识。</summary>
        private static string DeviceIdentity(Device device)
        {
            if (device == null || string.IsNullOrWhiteSpace(device.DeviceMark)) return null;
            if (AppDeviceKey.IsUsable(device.HardwareKey))
            {
                return "hw:" + AppDeviceKey.Normalize(device.HardwareKey);
            }
            return "mark:" + device.DeviceMark.Trim();
        }

        private static string DeviceDisplayName(Device device)
        {
            if (device == null) return string.Empty;
            string name = device.ShowDeviceName;
            if (string.IsNullOrWhiteSpace(name)) name = device.DeviceInfo;
            if (string.IsNullOrWhiteSpace(name)) name = device.DeviceMark;
            if (string.IsNullOrWhiteSpace(device.ConnectWay)) return name;
            return name.IndexOf(device.ConnectWay, StringComparison.OrdinalIgnoreCase) >= 0
                ? name
                : name + " · " + device.ConnectWay;
        }

        /// <summary>
        /// 取可分发设备：排除主设备（按身份而不是连接标识），同一台手机去重时保留 USB 连接。
        /// </summary>
        private List<Device> GetDistributionCandidates()
        {
            if (_deviceProvider == null) return new List<Device>();

            string primary = DeviceIdentity(_device);
            var unique = new Dictionary<string, Device>(StringComparer.OrdinalIgnoreCase);
            foreach (Device device in _deviceProvider())
            {
                if (device == null || string.IsNullOrWhiteSpace(device.DeviceMark)) continue;

                string key = DeviceIdentity(device);
                if (key == null) continue;
                if (primary != null && string.Equals(key, primary, StringComparison.OrdinalIgnoreCase)) continue;

                Device existing;
                if (!unique.TryGetValue(key, out existing) || (existing.IsWifiConnect && !device.IsWifiConnect))
                {
                    unique[key] = device;
                }
            }

            return unique.Values
                .OrderBy(d => d.IsWifiConnect ? 1 : 0)
                .ThenBy(d => DeviceDisplayName(d), StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private void UpdateDistributionButton()
        {
            if (distributionButton == null || distributionButtonText == null) return;

            int count = _distributionTargets.Count;
            distributionButtonText.Text = L.Get("S1716") + " " + count + "）";
            if (distributionCountText != null) distributionCountText.Text = L.Get("S1291") + count;
            if (count == 0)
            {
                distributionButton.ToolTip = L.Get("S1717");
                return;
            }

            List<string> names = new List<string>();
            foreach (string key in _distributionTargets)
            {
                string name;
                names.Add(_distributionTargetNames.TryGetValue(key, out name) ? name : key);
            }
            names.Sort(StringComparer.OrdinalIgnoreCase);
            distributionButton.ToolTip = L.Get("S1291") + " " + count + " " + L.Get("S1718") + string.Join("、", names)
                + L.Get("S1719");
        }

        private void DistributionButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || distributionPopup == null) return;
            if (distributionPopup.IsOpen)
            {
                distributionPopup.IsOpen = false;
                return;
            }

            _distributionCandidates = GetDistributionCandidates();
            distributionList.Items.Clear();
            Style itemStyle = FindResource("DistributionCheckBoxStyle") as Style;

            if (_device != null && !string.IsNullOrWhiteSpace(_device.DeviceMark))
            {
                distributionList.Items.Add(new CheckBox
                {
                    Content = DeviceDisplayName(_device) + L.Get("S1720"),
                    IsChecked = false,
                    IsEnabled = false,
                    Focusable = false,
                    Style = itemStyle,
                    Margin = new Thickness(0, 1, 0, 1)
                });
            }

            if (_distributionCandidates.Count == 0)
            {
                distributionList.Items.Add(new TextBlock
                {
                    Text = L.Get("S1721"),
                    FontSize = 12.5,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x5F, 0x6B, 0x7C)),
                    Margin = new Thickness(12, 10, 12, 10)
                });
            }
            else
            {
                foreach (Device device in _distributionCandidates)
                {
                    string key = DeviceIdentity(device);
                    _distributionTargetNames[key] = DeviceDisplayName(device);

                    CheckBox box = new CheckBox
                    {
                        Content = DeviceDisplayName(device),
                        Tag = key,
                        IsChecked = _distributionTargets.Contains(key),
                        Focusable = false,
                        Style = itemStyle,
                        Margin = new Thickness(0, 1, 0, 1)
                    };
                    box.Checked += DistributionTarget_Checked;
                    box.Unchecked += DistributionTarget_Unchecked;
                    distributionList.Items.Add(box);
                }
            }

            distributionPopup.IsOpen = true;
        }

        private void DistributionTarget_Checked(object sender, RoutedEventArgs e)
        {
            CheckBox box = sender as CheckBox;
            if (box == null) return;

            string key = box.Tag as string;
            if (string.IsNullOrEmpty(key)) return;

            _distributionTargets.Add(key);
            Device device = _distributionCandidates.FirstOrDefault(
                d => string.Equals(DeviceIdentity(d), key, StringComparison.OrdinalIgnoreCase));
            if (device != null) _distributionTargetNames[key] = DeviceDisplayName(device);
            UpdateDistributionButton();
        }

        private void DistributionTarget_Unchecked(object sender, RoutedEventArgs e)
        {
            CheckBox box = sender as CheckBox;
            if (box == null) return;

            string key = box.Tag as string;
            if (string.IsNullOrEmpty(key)) return;

            _distributionTargets.Remove(key);
            UpdateDistributionButton();
        }

        private void DistributionSelectAll_Click(object sender, RoutedEventArgs e)
        {
            foreach (CheckBox box in distributionList.Items.OfType<CheckBox>())
            {
                if (box.IsEnabled && box.Tag is string) box.IsChecked = true;
            }
        }

        private void DistributionClear_Click(object sender, RoutedEventArgs e)
        {
            _distributionTargets.Clear();
            foreach (CheckBox box in distributionList.Items.OfType<CheckBox>())
            {
                box.IsChecked = false;
            }
            UpdateDistributionButton();
        }

        private void DistributionDone_Click(object sender, RoutedEventArgs e)
        {
            distributionPopup.IsOpen = false;
        }

        private void SelectAll_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;

            int selectableCount = _items.Count(i => !i.SdkIncompatible);
            bool select = SelectedCount < selectableCount;
            foreach (ApkInstallItem item in _view)
            {
                if (!item.SdkIncompatible) item.IsSelected = select;
            }
            SyncListSelectionFromModel();
            UpdateSummary();
            UpdateButtons();
        }

        private void Start_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || !_parsingDone) return;

            ApkInstallItem[] selected = _items.Where(i => i.IsSelected).ToArray();
            if (selected.Length == 0) return;

            // 设备信息异步解析，窗口打开时可能还没拿到 SDK，开始安装前补查一次
            if (_deviceSdk <= 0 && _device != null)
            {
                string command = _adbPath + " -s " + Globals.QuoteSerial(_device.DeviceMark)
                    + " shell getprop ro.build.version.sdk";
                CmdExecutor.ExecuteCommandAndReturnAsync(new[] { command }, result =>
                {
                    if (_closed) return;
                    int sdk = MainWindow.ParseSdkVersion(result);
                    if (sdk > 0)
                    {
                        _deviceSdk = sdk;
                        _device.SdkVersion = sdk;
                        UpdateDeviceSdkChip();
                    }
                    StartInstallChecked(selected);
                }, err => { if (!_closed) StartInstallChecked(selected); return true; }, 15);
                summaryText.Text = L.Get("S1722");
                return;
            }

            StartInstallChecked(selected);
        }

        /// <summary>按设备 SDK 过滤不兼容的 APK，提示原因后只安装满足最低要求的项。</summary>
        private void StartInstallChecked(ApkInstallItem[] selected)
        {
            if (_closed || _busy) return;

            // 再次执行时重置本轮状态，避免沿用上一次的成功/失败结果
            _finished = false;
            _lastSuccessCount = 0;
            _lastFailCount = 0;
            _lastPartialFailCount = 0;
            _lastSkipCount = 0;

            foreach (ApkInstallItem item in _items)
            {
                item.ErrorText = null;
                item.SetDeviceResults(null);
                item.InstallState = item.IsSelected
                    ? ApkInstallState.Pending
                    : ApkInstallState.Unselected;
            }

            // 兜底：设备 SDK 是开始安装时才补查到的，此时再标记不兼容
            List<ApkInstallItem> incompatible = _deviceSdk > 0
                ? selected.Where(i => i.MinSdkVersion > _deviceSdk && !i.SdkIncompatible).ToList()
                : new List<ApkInstallItem>();
            List<string> incompatibleReasons = new List<string>();
            foreach (ApkInstallItem item in incompatible)
            {
                item.SdkErrorText = L.Get("S0841") + " " + item.MinSdkVersion
                    + L.Get("S0842") + " " + _deviceSdk + L.Get("S0843");
                item.SdkIncompatible = true;
                item.IsSelected = false;
                item.ErrorText = item.SdkErrorText;
                item.SetDeviceResults(new[]
                {
                    new ApkInstallDeviceResult
                    {
                        DeviceName = L.Get("S0706"), StatusText = L.Get("S0203"), Message = item.SdkErrorText
                    }
                });
                item.InstallState = ApkInstallState.Failed;
                incompatibleReasons.Add(DescribeApp(item) + "：" + item.SdkErrorText);
            }

            // 安装开始后锁定勾选状态，避免安装结果和用户选择错位
            foreach (ApkInstallItem item in _items) item.SelectionEnabled = false;

            _busy = true;
            CancelRequested = false;
            _installDevices = BuildInstallDevices();
            summaryText.Text = L.Get("S1723") + " " + (selected.Length - incompatible.Count) + " " + L.Get("S1724") + " "
                + _installDevices.Count + " " + L.Get("S1725");
            UpdateButtons();

            if (incompatible.Count > 0)
            {
                Dialogs.Show(
                    L.Get("S1726")
                    + string.Join("\r\n", incompatibleReasons),
                    L.Get("S1727"), MessageBoxImage.Warning, this);
            }

            BeginInstall(selected.Except(incompatible).ToArray(), incompatibleReasons);
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                CancelRequested = true;
                summaryText.Text = L.Get("S1728");
                return;
            }
            Close();
        }

        private void BeginInstall(ApkInstallItem[] selected, IEnumerable<string> preFailures = null)
        {
            _installItems = selected;
            _installIndex = 0;
            _installSuccesses.Clear();
            _installFailures.Clear();
            _installPartialFailures.Clear();
            if (preFailures != null) _installFailures.AddRange(preFailures);

            // 安装方式在本批开始时锁定，所有设备使用相同参数
            _installArgs = (overwriteCheck.IsChecked == true ? " -r" : string.Empty)
                + (grantCheck.IsChecked == true ? " -g" : string.Empty)
                + (downgradeCheck.IsChecked == true ? " -d" : string.Empty)
                + (testOnlyCheck.IsChecked == true ? " -t" : string.Empty);
            _installStartedAt = DateTime.Now;
            InstallNext();
        }

        /// <summary>本轮目标设备：主设备 + 用户勾选的分发设备，分发设备已按硬件去重并排除主设备。</summary>
        private List<Device> BuildInstallDevices()
        {
            var devices = new List<Device>();
            if (_device != null && !string.IsNullOrWhiteSpace(_device.DeviceMark)) devices.Add(_device);

            if (_distributionTargets.Count > 0 && _deviceProvider != null)
            {
                devices.AddRange(GetDistributionCandidates()
                    .Where(d => _distributionTargets.Contains(DeviceIdentity(d))));
            }

            if (devices.Count == 0) devices.Add(null);
            return devices;
        }

        private static string InstallDeviceName(Device device)
        {
            if (device == null) return L.Get("S0706");
            return string.IsNullOrWhiteSpace(device.ShowDeviceName)
                ? (string.IsNullOrWhiteSpace(device.DeviceMark) ? L.Get("S1729") : device.DeviceMark)
                : device.ShowDeviceName;
        }

        /// <summary>串行安装下一个勾选项；CmdExecutor 回调在 UI 线程，天然保证顺序。</summary>
        private void InstallNext()
        {
            if (_closed) return;

            if (CancelRequested)
            {
                MarkRemainingSkipped(L.Get("S1050"));
                FinishInstall();
                return;
            }

            if (_installItems == null || _installIndex >= _installItems.Length)
            {
                FinishInstall();
                return;
            }

            ApkInstallItem item = _installItems[_installIndex++];
            item.InstallState = ApkInstallState.Installing;
            item.ErrorText = null;
            item.SetDeviceResults(null);
            item.ResultDetails = L.Get("S1730");
            // 滚动到当前安装项，便于用户看到进度
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_closed) apkList.ScrollIntoView(item);
            }));

            var attempt = new AppInstallAttempt
            {
                Item = item,
                Devices = _installDevices ?? BuildInstallDevices()
            };
            InstallNextDevice(attempt);
        }

        /// <summary>逐个设备尝试安装同一个应用：某台失败也继续下一台。</summary>
        private void InstallNextDevice(AppInstallAttempt attempt)
        {
            if (_closed || attempt == null) return;

            if (CancelRequested)
            {
                attempt.Item.InstallState = ApkInstallState.Skipped;
                attempt.Item.ErrorText = L.Get("S1050");
                attempt.Item.SetDeviceResults(new[]
                {
                    new ApkInstallDeviceResult
                    {
                        DeviceName = L.Get("S0710"), StatusText = L.Get("S0016"), Message = L.Get("S1731")
                    }
                });
                MarkRemainingSkipped(L.Get("S1050"));
                FinishInstall();
                return;
            }

            if (attempt.DeviceIndex >= attempt.Devices.Count)
            {
                FinalizeAppAttempt(attempt);
                return;
            }

            Device device = attempt.Devices[attempt.DeviceIndex++];
            string deviceName = InstallDeviceName(device);
            ApkInstallItem item = attempt.Item;
            string original = item.FilePath;
            bool isSplit = item.SplitApkPaths != null && item.SplitApkPaths.Length > 0;
            string installPath = null;
            string[] installPaths;

            try
            {
                if (SplitPackage.IsSplitPackage(original))
                {
                    if (!isSplit)
                    {
                        throw new InvalidOperationException("拆分安装包解包失败，请确认文件完整后重新添加");
                    }
                    installPaths = item.SplitApkPaths;
                }
                else
                {
                    installPath = PrepareInstallFile(original);
                    installPaths = new[] { installPath };
                }
            }
            catch (Exception ex)
            {
                string reason = Globals.DescribeInstallError(ex.Message);
                RecordDeviceFailure(attempt, deviceName, reason);
                InstallLog.Write("安装失败：{0} / {1}：{2}", deviceName, DescribeApp(item), reason);
                InstallNextDevice(attempt);
                return;
            }

            string serialArg = device == null ? null : device.SerialArg;
            string verb = isSplit ? "install-multiple" : "install";
            string fileArgs = string.Join(" ", installPaths.Select(path => "\"" + path + "\""));
            string command = _adbPath
                + (string.IsNullOrEmpty(serialArg) ? string.Empty : " -s " + serialArg)
                + " " + verb + _installArgs + " " + fileArgs;

            var progress = new List<ApkInstallDeviceResult>(attempt.Results)
            {
                new ApkInstallDeviceResult { DeviceName = deviceName, StatusText = L.Get("S0205") }
            };
            item.SetDeviceResults(progress);

            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { command },
                result =>
                {
                    DeleteTempInstallFile(installPath, original);

                    if (Globals.ContainsAny(result, "Success"))
                    {
                        attempt.SuccessCount++;
                        attempt.Results.Add(new ApkInstallDeviceResult
                        {
                            DeviceName = deviceName, StatusText = L.Get("S0202")
                        });
                        InstallLog.Write("安装成功：{0} / {1}", deviceName, DescribeApp(item));
                    }
                    else
                    {
                        string reason = Globals.DescribeInstallError(result);
                        RecordDeviceFailure(attempt, deviceName, reason);
                        InstallLog.Write("安装失败：{0} / {1}：{2}", deviceName, DescribeApp(item), reason);
                    }

                    item.SetDeviceResults(attempt.Results);
                    InstallNextDevice(attempt);
                },
                err =>
                {
                    DeleteTempInstallFile(installPath, original);

                    string reason = Globals.DescribeInstallError(err);
                    RecordDeviceFailure(attempt, deviceName, reason);
                    InstallLog.Write("安装失败：{0} / {1}：{2}", deviceName, DescribeApp(item), err);

                    item.SetDeviceResults(attempt.Results);
                    InstallNextDevice(attempt);
                    return true;
                }, 600);
        }

        private static void RecordDeviceFailure(AppInstallAttempt attempt, string deviceName, string reason)
        {
            attempt.Failures.Add(deviceName + "：" + reason);
            attempt.Results.Add(new ApkInstallDeviceResult
            {
                DeviceName = deviceName, StatusText = L.Get("S0203"), Message = reason
            });
        }

        /// <summary>所有设备都尝试完成后才落地应用级状态与勾选效果。</summary>
        private void FinalizeAppAttempt(AppInstallAttempt attempt)
        {
            ApkInstallItem item = attempt.Item;
            string displayName = DescribeApp(item);

            item.SetDeviceResults(attempt.Results);
            if (attempt.SuccessCount == attempt.Devices.Count)
            {
                item.InstallState = ApkInstallState.Success;
                item.ErrorText = null;
                _installSuccesses.Add(displayName);
            }
            else if (attempt.SuccessCount > 0)
            {
                item.InstallState = ApkInstallState.PartiallyFailed;
                item.ErrorText = string.Join("\r\n", attempt.Failures);
                _installPartialFailures.Add(displayName + "（" + attempt.SuccessCount + "/"
                    + attempt.Devices.Count + " " + L.Get("S1732"));
            }
            else
            {
                item.InstallState = ApkInstallState.Failed;
                item.ErrorText = string.Join("\r\n", attempt.Failures);
                _installFailures.Add(displayName + "：" + string.Join("；", attempt.Failures));
            }

            InstallLog.Write("安装结束：{0}，成功 {1}/{2} 台", displayName,
                attempt.SuccessCount, attempt.Devices.Count);

            // 全设备成功才自动取消勾选；失败/部分失败保留勾选，便于重试
            if (item.InstallState == ApkInstallState.Success) item.IsSelected = false;
            InstallNext();
        }

        private string DeviceName
        {
            get { return _device == null ? null : _device.ShowDeviceName; }
        }

        private void FinishInstall()
        {
            int success = _installSuccesses.Count;
            int fail = _installFailures.Count;
            int partial = _installPartialFailures.Count;
            int skipped = _items.Count(i => i.InstallState == ApkInstallState.Skipped
                || i.InstallState == ApkInstallState.Unselected);

            _lastDeviceCount = _installDevices == null ? 1 : _installDevices.Count;
            Finish(success, fail, skipped, partial);
            ReportInstallSummary();
            _installItems = null;
            _installDevices = null;
        }

        /// <summary>统计输出里某关键字出现的次数（adb 每个任务输出一行 Success 或 Failure）。</summary>
        private static int CountOccurrences(string text, string keyword)
        {
            if (string.IsNullOrEmpty(text)) return 0;

            int count = 0;
            int index = 0;
            while ((index = text.IndexOf(keyword, index, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                count++;
                index += keyword.Length;
            }
            return count;
        }

        private void ReportInstallSummary()
        {
            int ok = _installSuccesses.Count;
            int bad = _installFailures.Count;
            int partial = _installPartialFailures.Count;
            if (ok == 0 && bad == 0 && partial == 0) return;

            App.NotifyResult(
                BuildInstallSummary(_installSuccesses, _installFailures, _installPartialFailures,
                    DeviceName, _lastDeviceCount, _installStartedAt),
                "install",
                bad > 0 || partial > 0 ? BalloonIcon.Warning : BalloonIcon.Info,
                Globals.AppSettings.NOTIFY_INSTALL_RESULT,
                this);

            _installSuccesses.Clear();
            _installFailures.Clear();
            _installPartialFailures.Clear();
        }

        private void ShowFailureDetails()
        {
            if (_busy || _closed) return;

            ApkInstallItem[] failures = _items.Where(i =>
                (i.InstallState == ApkInstallState.Failed || i.InstallState == ApkInstallState.PartiallyFailed)
                && i.HasError).ToArray();
            if (failures.Length == 0) return;

            if (_errorWindow == null || !_errorWindow.IsLoaded)
            {
                string detailTitle = _lastDeviceCount > 1
                    ? L.Get("S1733") + " " + _lastDeviceCount + " " + L.Get("S1734")
                    : L.Get("S0910") + (string.IsNullOrWhiteSpace(DeviceName) ? string.Empty : " - " + DeviceName);
                _errorWindow = new InstallErrorWindow(failures, detailTitle);
                _errorWindow.Closed += ErrorWindow_Closed;
                _errorWindow.Show();
            }
            else
            {
                _errorWindow.Activate();
            }
        }

        private void ErrorWindow_Closed(object sender, EventArgs e)
        {
            _errorWindow = null;
        }

        private static string BuildInstallSummary(IList<string> successes, IList<string> failures,
            IList<string> partialFailures, string deviceName, int deviceCount, DateTime startedAt)
        {
            int ok = successes.Count;
            int bad = failures.Count;
            int partial = partialFailures.Count;

            var summary = new StringBuilder();
            summary.Append(L.Get("S1735") + " ").Append(ok).Append(" " + L.Get("S1148"));
            if (bad > 0) summary.Append(L.Get("S1194")).Append(bad).Append(L.Get("S1148"));
            if (partial > 0) summary.Append(L.Get("S1736")).Append(partial).Append(L.Get("S1148"));

            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(deviceName)) parts.Add(L.Get("S0320") + " " + deviceName);
            if (deviceCount > 1) parts.Add(L.Get("S0729") + " " + deviceCount + " " + L.DeviceUnit(deviceCount));
            if (startedAt != default(DateTime))
            {
                double seconds = (DateTime.Now - startedAt).TotalSeconds;
                parts.Add(seconds < 60
                    ? L.Get("S1737") + " " + Math.Max(1, (int)Math.Round(seconds)) + " " + L.Get("S0654")
                    : L.Get("S1737") + (seconds / 60).ToString("0.0") + L.Get("S1738"));
            }
            if (parts.Count > 0) summary.Append("\r\n").Append(string.Join(" · ", parts.ToArray()));

            const int MaxItems = 4;
            int problemCount = bad + partial;
            int problemQuota = problemCount > 0 ? Math.Min(problemCount, 3) : 0;
            int successQuota = problemCount > 0 ? (ok > 0 ? Math.Max(1, MaxItems - problemQuota) : 0) : MaxItems;

            int shown = 0;
            foreach (string entry in successes.Take(successQuota))
            {
                summary.Append("\r\n✔ ").Append(entry);
                shown++;
            }
            foreach (string entry in failures.Take(Math.Min(bad, problemQuota)))
            {
                summary.Append("\r\n✘ ").Append(entry);
                shown++;
            }
            foreach (string entry in partialFailures.Take(Math.Min(partial, Math.Max(0, problemQuota - Math.Min(bad, problemQuota)))))
            {
                summary.Append("\r\n! ").Append(entry);
                shown++;
            }
            if (ok + problemCount > shown)
            {
                summary.Append(L.Get("S1739") + " ").Append(ok + problemCount - shown).Append(" " + L.Get("S1740"));
            }
            return summary.ToString();
        }

        private static string DescribeApp(ApkInstallItem item)
        {
            return string.IsNullOrWhiteSpace(item.PackageName)
                ? item.DisplayName
                : item.DisplayName + "（" + item.PackageName + "）";
        }

        private static string PrepareInstallFile(string apkPath)
        {
            if (apkPath.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)) return apkPath;

            string target = Globals.GetCacheFilePath("install-" + Guid.NewGuid().ToString("N") + ".apk");
            File.Copy(apkPath, target, true);
            return target;
        }

        private static void DeleteTempInstallFile(string installPath, string originalPath)
        {
            // 拆分安装包没有单份临时 APK，installPath 为空
            if (string.IsNullOrEmpty(installPath)) return;
            if (string.Equals(installPath, originalPath, StringComparison.OrdinalIgnoreCase)) return;

            string cacheRoot = Globals.CacheDirectory.TrimEnd(Path.DirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (!installPath.StartsWith(cacheRoot, StringComparison.OrdinalIgnoreCase)) return;

            try
            {
                File.Delete(installPath);
            }
            catch (Exception)
            {
                // 被占用时留给启动时的缓存清理
            }
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            _closed = true;
            if (_busy) CancelRequested = true;

            try
            {
                if (_errorWindow != null && _errorWindow.IsLoaded) _errorWindow.Close();
            }
            catch { }
            _errorWindow = null;

            // 拆分包的解包目录随窗口关闭一起清理，失败留给启动时的缓存清理
            foreach (ApkInstallItem item in _items)
            {
                if (!string.IsNullOrEmpty(item.SplitDirectory))
                {
                    SplitPackage.Cleanup(item.SplitDirectory);
                    item.SplitDirectory = null;
                }
            }
        }

        private static string FormatSize(string path)
        {
            try
            {
                long size = new FileInfo(path).Length;
                if (size >= 1024L * 1024 * 1024)
                {
                    return (size / 1024.0 / 1024 / 1024).ToString("0.0") + " GB";
                }
                if (size >= 1024 * 1024)
                {
                    return (size / 1024.0 / 1024).ToString("0.0") + " MB";
                }
                return Math.Max(1, size / 1024) + " KB";
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }
    }
}
