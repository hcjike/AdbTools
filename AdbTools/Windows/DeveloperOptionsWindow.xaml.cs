using AdbTools;
using AdbTools.bean;
using AdbTools.Common;
using AdbTools.FileBrowser;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace AdbTools.Windows
{
    /// <summary>设备当前的开发者选项相关设置，全部来自 settings get、getprop 与少量命令输出。</summary>
    public sealed class DeveloperOptionsState
    {
        public const double DefaultScale = 1.0;

        /// <summary>夜间模式的三种取值，与 cmd uimode night 的参数一致。</summary>
        public const string NightAuto = "auto";
        public const string NightNo = "no";
        public const string NightYes = "yes";

        /// <summary>logcat 缓冲区大小读不到时的默认值，与多数设备的出厂设置一致。</summary>
        public const string DefaultLogBufferSize = "256K";

        public double WindowAnimationScale { get; set; }
        public double TransitionAnimationScale { get; set; }
        public double AnimatorDurationScale { get; set; }
        public bool ShowTouches { get; set; }
        public bool PointerLocation { get; set; }
        public bool AlwaysFinishActivities { get; set; }
        public bool ShowLayoutBounds { get; set; }
        public bool ForceRtl { get; set; }
        public string NightMode { get; set; }
        public string DebugApp { get; set; }
        public bool WaitForDebugger { get; set; }
        public string MockLocationApp { get; set; }
        public bool VerifyUsbInstalls { get; set; }
        public string LogBufferSize { get; set; }

        /// <summary>读取这些设置，各值用独立标记，避免某项为空时错位；不支持的命令吞掉错误输出，走兼容取值。</summary>
        public static string BuildCommand(string adbPath, string serialArg)
        {
            const string script =
                "echo @@WA; settings get global window_animation_scale"
                + "; echo @@TA; settings get global transition_animation_scale"
                + "; echo @@AD; settings get global animator_duration_scale"
                + "; echo @@ST; settings get system show_touches"
                + "; echo @@PL; settings get system pointer_location"
                + "; echo @@AF; settings get global always_finish_activities"
                + "; echo @@LB; settings get global debug.layout"
                + "; echo @@LP; getprop debug.layout"
                + "; echo @@FR; settings get global debug.force_rtl"
                + "; echo @@FP; getprop debug.force_rtl"
                + "; echo @@NM; cmd uimode night 2>/dev/null"
                + "; echo @@UN; settings get secure ui_night_mode"
                + "; echo @@DA; settings get global debug_app"
                + "; echo @@WD; settings get global wait_for_debugger"
                + "; echo @@MS; settings get secure mock_location"
                + "; echo @@MA; appops query-op android:mock_location allow 2>/dev/null"
                + "; echo @@UV; settings get global verifier_verify_adb_installs"
                + "; echo @@LG; logcat -g";

            return adbPath + " -s " + serialArg + " shell \"" + script + "\"";
        }

        public static DeveloperOptionsState Parse(string output)
        {
            var state = new DeveloperOptionsState
            {
                WindowAnimationScale = DefaultScale,
                TransitionAnimationScale = DefaultScale,
                AnimatorDurationScale = DefaultScale,
                ShowTouches = false,
                PointerLocation = false,
                AlwaysFinishActivities = false,
                ShowLayoutBounds = false,
                ForceRtl = false,
                NightMode = NightAuto,
                DebugApp = string.Empty,
                WaitForDebugger = false,
                MockLocationApp = string.Empty,
                VerifyUsbInstalls = true,
                LogBufferSize = DefaultLogBufferSize
            };

            if (string.IsNullOrWhiteSpace(output)) return state;

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            string section = null;

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;

                if (line.StartsWith("@@", StringComparison.Ordinal))
                {
                    if (line.IndexOf("shell", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    section = line.Substring(2).Trim();
                    continue;
                }

                if (section == null) continue;

                string existing;
                values[section] = values.TryGetValue(section, out existing)
                    ? existing + "\n" + line
                    : line;
            }

            state.WindowAnimationScale = ReadScale(values, "WA");
            state.TransitionAnimationScale = ReadScale(values, "TA");
            state.AnimatorDurationScale = ReadScale(values, "AD");
            state.ShowTouches = ReadFlag(values, "ST");
            state.PointerLocation = ReadFlag(values, "PL");
            state.AlwaysFinishActivities = ReadFlag(values, "AF");
            state.ShowLayoutBounds = ReadSwitch(values, "LB", "LP");
            state.ForceRtl = ReadSwitch(values, "FR", "FP");
            state.NightMode = ReadNightMode(values, "NM", "UN");
            state.DebugApp = ReadPackage(values, "DA");
            state.WaitForDebugger = ReadFlag(values, "WD");
            state.MockLocationApp = ReadMockLocation(values, "MA", "MS");
            state.VerifyUsbInstalls = ReadUsbVerification(values, "UV");
            string logOutput;
            if (values.TryGetValue("LG", out logOutput)) state.LogBufferSize = ParseLogBufferSize(logOutput);
            return state;
        }

        /// <summary>取某个标记下的第一行；多行输出只看第一行，没有内容时返回 null。</summary>
        private static string FirstValue(Dictionary<string, string> values, string key)
        {
            string raw;
            if (!values.TryGetValue(key, out raw) || string.IsNullOrEmpty(raw)) return null;

            int newline = raw.IndexOf('\n');
            string first = (newline >= 0 ? raw.Substring(0, newline) : raw).Trim();
            return first.Length == 0 ? null : first;
        }

        private static double ReadScale(Dictionary<string, string> values, string key)
        {
            string raw = FirstValue(values, key);
            if (raw == null) return DefaultScale;

            double value;
            if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                || double.IsNaN(value) || double.IsInfinity(value) || value < 0 || value > 100)
            {
                return DefaultScale;
            }
            return value;
        }

        private static bool ReadFlag(Dictionary<string, string> values, string key)
        {
            string text = FirstValue(values, key);
            if (text == null) return false;

            return text == "1" || string.Equals(text, "true", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>设置项只认 0/1 或 true/false，缺失时退回同名系统属性；用于强制 RTL 与显示布局边界。</summary>
        private static bool ReadSwitch(Dictionary<string, string> values, string settingKey, string propertyKey)
        {
            string raw = FirstValue(values, settingKey);
            if (raw == "1") return true;
            if (raw == "0") return false;
            if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase)) return false;

            string property = FirstValue(values, propertyKey);
            return property == "1" || string.Equals(property, "true", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 夜间模式优先取 cmd uimode night 的输出，老系统没有该子命令时退回 secure ui_night_mode，
        /// 其中 0 为自动、1 为关闭、2 为开启。
        /// </summary>
        private static string ReadNightMode(Dictionary<string, string> values, string commandKey, string settingKey)
        {
            string raw;
            if (values.TryGetValue(commandKey, out raw) && !string.IsNullOrEmpty(raw))
            {
                foreach (string line in raw.Split('\n'))
                {
                    string text = line.Trim();
                    if (text.IndexOf("night", StringComparison.OrdinalIgnoreCase) < 0) continue;

                    foreach (string token in text.Split(
                        new[] { ' ', '\t', ':', '(', ')', '.', ',' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string lower = token.ToLowerInvariant();
                        if (lower == NightAuto || lower == NightNo || lower == NightYes) return lower;
                    }
                }
            }

            string value = FirstValue(values, settingKey);
            if (value == "1") return NightNo;
            if (value == "2") return NightYes;
            return NightAuto;
        }

        private static string ReadPackage(Dictionary<string, string> values, string key)
        {
            string raw = FirstValue(values, key);
            if (raw == null || raw == "null") return string.Empty;
            return raw;
        }

        /// <summary>通过 USB 验证应用：没写过覆盖值时系统默认开启，只有显式为 0 才算关闭。</summary>
        private static bool ReadUsbVerification(Dictionary<string, string> values, string key)
        {
            string raw = FirstValue(values, key);
            if (raw == "0" || string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        /// <summary>
        /// 模拟位置应用优先取 secure mock_location，缺失时从 appops query-op 的输出里取包名。
        /// 只接受整行包名，忽略 "No operations." 这类提示文本。
        /// </summary>
        private static string ReadMockLocation(Dictionary<string, string> values, string queryKey, string settingKey)
        {
            string setting = FirstValue(values, settingKey);
            if (setting != null && IsPackageName(setting)) return setting;

            string raw;
            if (values.TryGetValue(queryKey, out raw) && !string.IsNullOrEmpty(raw))
            {
                foreach (string line in raw.Split('\n'))
                {
                    string text = line.Trim();
                    int separator = text.IndexOf(':');
                    if (separator >= 0) text = text.Substring(0, separator).Trim();
                    if (IsPackageName(text)) return text;
                }
            }

            return string.Empty;
        }

        private static bool IsPackageName(string value)
        {
            if (string.IsNullOrEmpty(value) || !char.IsLetter(value[0])) return false;

            bool hasDot = false;
            char last = '\0';
            foreach (char c in value)
            {
                if (c == '.')
                {
                    hasDot = true;
                    last = c;
                    continue;
                }
                if (!char.IsLetterOrDigit(c) && c != '_') return false;
                last = c;
            }
            return hasDot && (char.IsLetterOrDigit(last) || last == '_');
        }

        /// <summary>
        /// 从 logcat -g 的输出里取主缓冲的大小：行形如
        /// "main: ring buffer is 256 KiB (206 KiB consumed), max entry is 5120 B"，单位统一换算成字节后归一成 K/M。
        /// </summary>
        public static string ParseLogBufferSize(string output)
        {
            if (string.IsNullOrEmpty(output)) return DefaultLogBufferSize;

            foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int index = line.IndexOf("ring buffer is", StringComparison.OrdinalIgnoreCase);
                if (index < 0) continue;

                string rest = line.Substring(index + "ring buffer is".Length).Trim();
                string[] parts = rest.Split(new[] { ' ', '\t', ',' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;

                long bytes;
                if (!TryParseLogSize(parts[0], parts[1], out bytes)) continue;
                return FormatLogBufferSize(bytes);
            }

            return DefaultLogBufferSize;
        }

        private static bool TryParseLogSize(string numberText, string unit, out long bytes)
        {
            bytes = 0;

            long value;
            if (!long.TryParse(numberText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
                || value <= 0)
            {
                return false;
            }

            string text = (unit ?? string.Empty).Trim().TrimEnd('.', ')').ToLowerInvariant();
            long multiplier;
            if (text == "kib" || text == "kb" || text == "k") multiplier = 1024;
            else if (text == "mib" || text == "mb" || text == "m") multiplier = 1024 * 1024;
            else if (text == "gib" || text == "gb" || text == "g") multiplier = 1024L * 1024 * 1024;
            else if (text == "b" || text == "bytes") multiplier = 1;
            else return false;

            bytes = value * multiplier;
            return true;
        }

        private static string FormatLogBufferSize(long bytes)
        {
            const long KiB = 1024;
            const long MiB = KiB * 1024;

            if (bytes >= MiB && bytes % MiB == 0) return (bytes / MiB) + "M";
            if (bytes >= KiB && bytes % KiB == 0) return (bytes / KiB) + "K";
            return bytes.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// 应用选择列表的一行：包名、显示名、副标题与图标，和日志窗口、文件管理的应用列表同一套样式。
    /// 名称与图标先读缓存，未缓存的由解析器后台补全后就地刷新。
    /// </summary>
    public sealed class DeveloperAppItem : INotifyPropertyChanged
    {
        private string _displayName;
        private string _subtitle;
        private ImageSource _icon;

        public DeveloperAppItem(string package, string displayName, string subtitle, bool isNone)
        {
            Package = package ?? string.Empty;
            _displayName = displayName ?? string.Empty;
            _subtitle = subtitle ?? string.Empty;
            IsNone = isNone;
        }

        public string Package { get; private set; }
        public bool IsNone { get; private set; }

        public string DisplayName
        {
            get { return _displayName; }
            set
            {
                if (string.Equals(_displayName, value, StringComparison.Ordinal)) return;
                _displayName = value;
                Raise("DisplayName");
            }
        }

        public string Subtitle
        {
            get { return _subtitle; }
            set
            {
                if (string.Equals(_subtitle, value, StringComparison.Ordinal)) return;
                _subtitle = value;
                Raise("Subtitle");
            }
        }

        public ImageSource Icon
        {
            get { return _icon; }
            set
            {
                if (ReferenceEquals(_icon, value)) return;
                _icon = value;
                Raise("Icon");
            }
        }

        /// <summary>写入解析出的应用名，副标题同时换成包名。</summary>
        public void ApplyLabel(string label)
        {
            if (string.IsNullOrEmpty(label)) return;
            DisplayName = label.Trim();
            Subtitle = Package;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private void Raise(string name)
        {
            PropertyChangedEventHandler handler = PropertyChanged;
            if (handler != null) handler(this, new PropertyChangedEventArgs(name));
        }
    }

    /// <summary>
    /// 开发者选项快捷面板：动画缩放、显示与调试开关、强制 RTL、夜间模式、布局边界、
    /// 调试应用与等待调试器、模拟位置应用、日志与安装辅助集中在一个窗口内，修改立即写入设备。
    /// 逐项写入按同类合并，避免慢设备上堆积过期操作。
    /// </summary>
    public partial class DeveloperOptionsWindow : Window
    {
        private sealed class DeveloperCommand
        {
            public string ActionName { get; set; }
            public string CoalesceKey { get; set; }
            public string[] Commands { get; set; }
            public string SuccessText { get; set; }
            public Action OnSuccess { get; set; }
            public Action<string> OnFailure { get; set; }
        }

        private const double ScaleEpsilon = 0.001;

        /// <summary>应用选择列表的默认最大高度，与 XAML 中的 MaxHeight 保持一致。</summary>
        private const double PickerListMaxHeight = 280;

        private static readonly double[] ScalePresets = { 0, 0.5, 1, 1.5, 2, 5, 10 };

        /// <summary>日志缓冲区大小预设，与系统开发者选项里的档位一致。</summary>
        private static readonly string[] LogBufferSizePresets = { "64K", "256K", "1M", "4M", "16M", "64M" };

        private static readonly Brush ToastErrorBrush = CreateBrush(0xB9, 0x1C, 0x1C);

        private static readonly Dictionary<string, DeveloperOptionsWindow> openWindows =
            new Dictionary<string, DeveloperOptionsWindow>();

        private readonly string _adbPath;
        private readonly string _serialArg;
        private readonly string _serial;
        private readonly string _deviceName;
        private readonly string _deviceKey;
        private readonly DispatcherTimer _toastTimer;
        private readonly DispatcherTimer _busyTimer;
        private readonly Queue<DeveloperCommand> _queue = new Queue<DeveloperCommand>();
        private DeveloperOptionsState _state;
        private List<string> _packages;
        private readonly List<DeveloperAppItem> _appItems = new List<DeveloperAppItem>();
        private readonly Dictionary<string, DeveloperAppItem> _appItemsByPackage =
            new Dictionary<string, DeveloperAppItem>(StringComparer.Ordinal);
        private AppLabelResolver _labelResolver;
        private bool _packagesLoaded;
        private bool _packagesLoading;
        private bool _pickerOpen;
        private bool _pickerForMockLocation;
        private string _pickerKeyword;
        private bool _suppressEvents;
        private bool _loaded;
        private bool _running;
        private bool _busySpinnerRunning;
        private bool _closed;
        private string _busyAction;

        /// <summary>标题栏设备图标的数据源：设备类型轮廓与 ROOT 角标取自该设备。</summary>
        public Device DeviceBadge { get; set; }

        public DeveloperOptionsWindow(string adbPath, string serialArg, string deviceName,
            DeveloperOptionsState state, string deviceKey, Device device = null)
        {
            InitializeComponent();

            DeviceBadge = device;
            _adbPath = adbPath ?? string.Empty;
            _serialArg = serialArg ?? "\"\"";
            _serial = _serialArg.Trim().Trim('"');
            _deviceName = deviceName;
            _deviceKey = AppDeviceKey.Normalize(
                string.IsNullOrEmpty(deviceKey) ? _serial : deviceKey);
            _state = state ?? new DeveloperOptionsState();

            _toastTimer = new DispatcherTimer();
            _toastTimer.Tick += toastTimer_Tick;
            _busyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _busyTimer.Tick += busyTimer_Tick;

            Closed += (s, e) =>
            {
                _closed = true;
                StopAppResolver();
                _toastTimer.Stop();
                _busyTimer.Stop();
                CloseAppPicker();
            };

            // 面板是 Popup，不在窗口视觉树内：点窗口外时窗口失活，但点面板内部也可能触发失活，
            // 所以延迟一帧确认鼠标和焦点都不在面板里才收起
            Deactivated += (s, e) =>
            {
                if (!_pickerOpen) return;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_pickerOpen) return;
                    if (pickerCard.IsMouseOver || pickerPopup.IsKeyboardFocusWithin) return;
                    CloseAppPicker();
                }), DispatcherPriority.Input);
            };

            string baseTitle = L.Get("S0351");
            Title = string.IsNullOrEmpty(deviceName) ? baseTitle : baseTitle + " - " + deviceName;
        }

        public static void ShowSingle(DeveloperOptionsWindow window)
        {
            if (window == null) return;

            DeveloperOptionsWindow previous;
            if (openWindows.TryGetValue(window._deviceKey, out previous) && previous != null && previous.IsVisible)
            {
                BringToFront(previous);

                // 有命令在排队时界面已经反映最新选择，不再用刚读到的旧状态覆盖
                if (!previous._running && previous._queue.Count == 0)
                {
                    previous.ApplyData(window._state);
                }
                return;
            }

            if (previous != null)
            {
                openWindows.Remove(window._deviceKey);
            }

            openWindows[window._deviceKey] = window;
            window.Closed += (s, e) =>
            {
                DeveloperOptionsWindow current;
                if (openWindows.TryGetValue(window._deviceKey, out current) && ReferenceEquals(current, window))
                {
                    openWindows.Remove(window._deviceKey);
                }
            };

            window.Show();
        }

        private static void BringToFront(Window window)
        {
            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }

            window.Activate();
            window.Topmost = true;
            window.Topmost = false;
            window.Focus();
        }

        /// <summary>关闭所有已打开的窗口（主界面退出时调用）。</summary>
        public static void CloseOpen()
        {
            if (openWindows.Count == 0) return;

            List<DeveloperOptionsWindow> windows = new List<DeveloperOptionsWindow>(openWindows.Values);
            openWindows.Clear();

            foreach (DeveloperOptionsWindow window in windows)
            {
                try { window.Close(); } catch { }
            }
        }

        private static Brush CreateBrush(byte r, byte g, byte b)
        {
            SolidColorBrush brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            titleText.Text = L.Get("S0351");
            FitContentHeight();
            ApplyData(_state);
            LoadPackages();
        }

        /// <summary>
        /// 按当前工作区限制滚动区高度：小屏或高缩放下窗口总高不超出屏幕，内容改为滚动查看，
        /// 避免底部按钮或卡片被屏幕下沿裁掉。
        /// </summary>
        private void FitContentHeight()
        {
            if (contentScroll == null) return;

            // 标题栏、提示区、底部按钮区与内外边距的固定高度估算
            const double chromeHeight = 250;
            double available = SystemParameters.WorkArea.Height - chromeHeight;
            if (double.IsNaN(available) || available < 180) available = 180;
            contentScroll.MaxHeight = Math.Min(560, available);
        }

        /// <summary>把状态填进控件；复用已有窗口时也走这里，重新预填当前值。</summary>
        private void ApplyData(DeveloperOptionsState state)
        {
            _state = state ?? new DeveloperOptionsState();

            _suppressEvents = true;
            try
            {
                BuildScaleItems(windowScaleBox, _state.WindowAnimationScale);
                BuildScaleItems(transitionScaleBox, _state.TransitionAnimationScale);
                BuildScaleItems(animatorScaleBox, _state.AnimatorDurationScale);
                showTouchesCheck.IsChecked = _state.ShowTouches;
                pointerLocationCheck.IsChecked = _state.PointerLocation;
                alwaysFinishCheck.IsChecked = _state.AlwaysFinishActivities;
                showLayoutBoundsCheck.IsChecked = _state.ShowLayoutBounds;
                forceRtlCheck.IsChecked = _state.ForceRtl;
                ApplyNightMode(_state.NightMode);
                waitForDebuggerCheck.IsChecked = _state.WaitForDebugger;
                verifyUsbInstallsCheck.IsChecked = _state.VerifyUsbInstalls;
                UpdateLogBufferSizeItems(logBufferSizeBox, _state.LogBufferSize);
                UpdateAppFields();
                UpdateDerivedControls();
                UpdateTitleDeviceText();
            }
            finally
            {
                _suppressEvents = false;
            }

            _loaded = true;
        }

        /// <summary>跟随当前状态更新依赖项：没有调试应用时等待调试器不可勾选。</summary>
        private void UpdateDerivedControls()
        {
            bool previous = _suppressEvents;
            _suppressEvents = true;
            try
            {
                bool hasDebugApp = !string.IsNullOrEmpty(_state.DebugApp);
                waitForDebuggerCheck.IsEnabled = hasDebugApp;
                if (!hasDebugApp)
                {
                    _state.WaitForDebugger = false;
                    waitForDebuggerCheck.IsChecked = false;
                }
            }
            finally
            {
                _suppressEvents = previous;
            }
        }

        private void RefreshScaleControls()
        {
            _suppressEvents = true;
            try
            {
                BuildScaleItems(windowScaleBox, _state.WindowAnimationScale);
                BuildScaleItems(transitionScaleBox, _state.TransitionAnimationScale);
                BuildScaleItems(animatorScaleBox, _state.AnimatorDurationScale);
            }
            finally
            {
                _suppressEvents = false;
            }
        }

        /// <summary>标题栏第二行显示当前设备名；设备名为空时退回序列号。</summary>
        private void UpdateTitleDeviceText()
        {
            if (titleDeviceText == null) return;

            if (!string.IsNullOrWhiteSpace(_deviceName))
            {
                titleDeviceText.Text = _deviceName;
            }
            else if (!string.IsNullOrWhiteSpace(_serial))
            {
                titleDeviceText.Text = _serial;
            }
            else
            {
                titleDeviceText.Text = L.Get("S1729");
            }
        }

        // ---------- 应用列表：调试应用与模拟位置共用 ----------

        private void StopAppResolver()
        {
            AppLabelResolver resolver = _labelResolver;
            _labelResolver = null;
            if (resolver == null) return;
            try { resolver.Stop(); } catch { }
        }

        /// <summary>
        /// 异步读取设备上的已安装包名与 APK 路径，建立应用列表，供调试应用与模拟位置应用两个选择面板使用。
        /// 列表样式与日志窗口、文件管理的应用列表一致：图标徽标、应用名与包名两行。
        /// </summary>
        private void LoadPackages()
        {
            if (_packagesLoaded || _packagesLoading) return;
            _packagesLoading = true;

            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { _adbPath + " -s " + _serialArg + " shell pm list packages -f" },
                result =>
                {
                    _packagesLoading = false;
                    if (_closed) return;

                    List<string> packages;
                    Dictionary<string, string> apkPaths = ParsePackageList(result, out packages);
                    if (packages.Count == 0)
                    {
                        ShowToast(L.Get("S1948"), true);
                        return;
                    }

                    packages.Sort(StringComparer.OrdinalIgnoreCase);
                    ImageSource fallbackIcon = FileIcons.GetPackageIcon(true);
                    _packages = packages;
                    _appItems.Clear();
                    _appItemsByPackage.Clear();
                    _appItems.Add(new DeveloperAppItem(string.Empty, L.Get("S0388"), L.Get("S0389"), true));
                    foreach (string package in packages)
                    {
                        var item = new DeveloperAppItem(package, package, L.Get("S1949"), false)
                        {
                            Icon = fallbackIcon
                        };
                        _appItemsByPackage[package] = item;
                        _appItems.Add(item);
                    }
                    _packagesLoaded = true;

                    // 设备回读的模拟位置应用可能已卸载或只是 appops 残留，
                    // 不在已安装列表里时按未设置显示，切换时也不用再撤销
                    if (!string.IsNullOrEmpty(_state.MockLocationApp)
                        && !_appItemsByPackage.ContainsKey(_state.MockLocationApp))
                    {
                        _state.MockLocationApp = string.Empty;
                    }

                    UpdateAppFields();
                    if (_pickerOpen)
                    {
                        RefreshPickerList(true);
                        ShowPickerAt(_pickerForMockLocation ? (FrameworkElement)mockLocationField : debugAppField);
                    }
                    StartAppInfoLoad(packages, apkPaths);
                },
                err =>
                {
                    _packagesLoading = false;
                    if (_closed) return true;

                    ShowToast(L.Get("S0872") + FirstLine(err), true, err);
                    return true;
                });
        }

        /// <summary>解析 pm list packages -f 输出，返回 包名 → APK 路径映射与包名列表。</summary>
        private static Dictionary<string, string> ParsePackageList(string output, out List<string> packages)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            packages = new List<string>();
            if (string.IsNullOrEmpty(output)) return map;

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (!line.StartsWith("package:", StringComparison.Ordinal)) continue;

                string body = line.Substring("package:".Length).Trim();
                if (body.Length == 0) continue;

                int separator = body.LastIndexOf('=');
                string path = separator > 0 ? body.Substring(0, separator).Trim() : null;
                string name = separator > 0 ? body.Substring(separator + 1).Trim() : body;
                if (name.Length == 0) continue;

                string existing;
                if (!map.TryGetValue(name, out existing))
                {
                    map[name] = path;
                    packages.Add(name);
                }
                else if (existing == null && !string.IsNullOrEmpty(path))
                {
                    map[name] = path;
                }
            }
            return map;
        }

        /// <summary>后台读缓存并补齐未解析的应用名与图标，只把仍然缺失的包交给解析器。</summary>
        private void StartAppInfoLoad(List<string> packages, Dictionary<string, string> apkPaths)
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
                    // 缓存库不可用时保持包名与兜底图标，不影响应用选择
                }

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed) return;
                    if (labels != null)
                    {
                        try { AppLabelStore.TouchDevice(_deviceKey); } catch { }
                    }

                    var pending = new List<AppInfo>();
                    foreach (string package in packages)
                    {
                        DeveloperAppItem item;
                        if (!_appItemsByPackage.TryGetValue(package, out item)) continue;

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

                    UpdateAppFields();
                    if (_pickerOpen) RefreshPickerList();
                    if (pending.Count > 0) StartAppResolver(pending);
                }));
            })
            {
                IsBackground = true,
                Name = "developer-app-info"
            };
            thread.Start();
        }

        private void StartAppResolver(List<AppInfo> pending)
        {
            StopAppResolver();
            var resolver = new AppLabelResolver(_adbPath, _serialArg, _deviceKey, Dispatcher, message => { }, 3);
            _labelResolver = resolver;

            resolver.ItemResolved += (app, label, version, done, total) =>
            {
                if (_closed) return;
                DeveloperAppItem item;
                if (!_appItemsByPackage.TryGetValue(app.PackageName, out item)) return;

                if (!string.IsNullOrEmpty(label)) item.ApplyLabel(label);
                else item.Subtitle = L.Get("S1950");

                UpdateAppFields();
                if (_pickerOpen) RefreshPickerList();
            };

            resolver.ItemIconResolved += app =>
            {
                if (_closed) return;
                DeveloperAppItem item;
                if (!_appItemsByPackage.TryGetValue(app.PackageName, out item)) return;

                ImageSource icon = AppIconStore.GetIcon(_deviceKey, app.PackageName);
                if (icon == null) return;
                item.Icon = icon;
                UpdateAppFields();
                if (_pickerOpen) RefreshPickerList();
            };

            resolver.Aborted += message =>
            {
                if (_closed) return;
                foreach (DeveloperAppItem item in _appItems)
                {
                    if (!item.IsNone && item.Subtitle == "正在读取应用信息…")
                    {
                        item.Subtitle = L.Get("S1950");
                    }
                }
                UpdateAppFields();
                if (_pickerOpen) RefreshPickerList();
            };

            resolver.Start(pending);
        }

        // ---------- 应用选择面板：入口是两行字段，面板内可搜索并复用日志窗口的列表样式 ----------

        private void debugAppField_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            OpenAppPicker(false);
        }

        private void mockLocationField_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            OpenAppPicker(true);
        }

        private void OpenAppPicker(bool mockLocation)
        {
            if (_pickerOpen && _pickerForMockLocation == mockLocation)
            {
                CloseAppPicker();
                return;
            }

            if (!_packagesLoaded) LoadPackages();

            _pickerForMockLocation = mockLocation;
            _pickerOpen = true;
            pickerTitleText.Text = mockLocation ? L.Get("S1951") : L.Get("S1952");
            pickerSearchBox.Text = string.Empty;
            RefreshPickerList(true);
            ShowPickerAt(mockLocation ? (FrameworkElement)mockLocationField : debugAppField);
            // 面板在 Popup 里，等展开布局完成后再把输入焦点给搜索框
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_pickerOpen) pickerSearchBox.Focus();
            }), DispatcherPriority.Input);
        }

        private void CloseAppPicker()
        {
            if (!_pickerOpen) return;
            _pickerOpen = false;
            if (pickerPopup.IsOpen) pickerPopup.IsOpen = false;
        }

        /// <summary>面板关闭时同步状态，避免下次点击字段误判为“再点一次关闭”。</summary>
        private void pickerPopup_Closed(object sender, EventArgs e)
        {
            _pickerOpen = false;
        }

        /// <summary>面板打开时，点击窗口内其它位置即收起；点当前字段只收起不重新展开。</summary>
        private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (!_pickerOpen) return;

            DependencyObject source = e.OriginalSource as DependencyObject;
            // 面板内容不在窗口视觉树内，正常不会走到这里；兜底防止面板内点击被误判为外部点击
            if (IsDescendantOf(source, pickerCard)) return;

            bool onDebugField = IsDescendantOf(source, debugAppField);
            bool onMockField = IsDescendantOf(source, mockLocationField);
            bool onCurrentField = onDebugField && !_pickerForMockLocation
                || onMockField && _pickerForMockLocation;

            CloseAppPicker();
            if (onCurrentField)
            {
                // 点的是当前展开面板对应的字段：本次点击只负责收起，不再触发重新展开
                e.Handled = true;
            }
        }

        private static bool IsDescendantOf(DependencyObject source, DependencyObject ancestor)
        {
            while (source != null)
            {
                if (ReferenceEquals(source, ancestor)) return true;
                DependencyObject parent = source is Visual || source is System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(source)
                    : LogicalTreeHelper.GetParent(source);
                if (parent == null) parent = LogicalTreeHelper.GetParent(source);
                source = parent;
            }
            return false;
        }

        /// <summary>把面板贴到字段下方；面板由 Popup 承载，可超出窗口，仅按屏幕工作区夹取位置。</summary>
        private void ShowPickerAt(FrameworkElement anchor)
        {
            if (anchor == null || !_pickerOpen) return;

            pickerList.MaxHeight = PickerListMaxHeight;
            pickerPopup.PlacementTarget = anchor;
            if (!pickerPopup.IsOpen) pickerPopup.IsOpen = true;
            pickerCard.UpdateLayout();

            double width = pickerCard.ActualWidth > 0 ? pickerCard.ActualWidth : pickerCard.DesiredSize.Width;
            double height = pickerCard.ActualHeight > 0 ? pickerCard.ActualHeight : pickerCard.DesiredSize.Height;

            // Popup 的绝对定位使用屏幕坐标（DIP），PointToScreen 返回的是物理像素，需要按 DPI 换算
            Point screenPoint = anchor.PointToScreen(new Point(0, anchor.ActualHeight + 6));
            PresentationSource source = PresentationSource.FromVisual(this);
            Matrix transform = source != null && source.CompositionTarget != null
                ? source.CompositionTarget.TransformFromDevice
                : Matrix.Identity;
            if (!transform.IsIdentity) screenPoint = transform.Transform(screenPoint);

            Rect work = SystemParameters.WorkArea;
            double left = screenPoint.X;
            if (left + width > work.Right - 8) left = work.Right - width - 8;
            if (left < work.Left + 8) left = work.Left + 8;

            double top = screenPoint.Y;
            if (top + height > work.Bottom - 8)
            {
                double above = screenPoint.Y - anchor.ActualHeight - 12 - height;
                if (above >= work.Top + 8) top = above;
            }

            pickerPopup.HorizontalOffset = left;
            pickerPopup.VerticalOffset = top;
        }

        private void pickerCloseButton_Click(object sender, RoutedEventArgs e)
        {
            CloseAppPicker();
        }

        private void pickerSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            RefreshPickerList();
        }

        private void pickerSearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseAppPicker();
                return;
            }
            if (e.Key != Key.Enter) return;

            IEnumerable<DeveloperAppItem> visible = pickerList.ItemsSource as IEnumerable<DeveloperAppItem>;
            if (visible == null) return;

            DeveloperAppItem first = null;
            foreach (DeveloperAppItem item in visible)
            {
                first = item;
                break;
            }
            if (first == null) return;

            e.Handled = true;
            PickApp(first.Package);
        }

        private void pickerList_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            DependencyObject source = e.OriginalSource as DependencyObject;
            while (source != null && !(source is ListBoxItem))
            {
                source = VisualTreeHelper.GetParent(source);
            }

            ListBoxItem container = source as ListBoxItem;
            DeveloperAppItem item = container == null
                ? null
                : (container.DataContext as DeveloperAppItem ?? container.Content as DeveloperAppItem);
            if (item == null) return;

            e.Handled = true;
            PickApp(item.Package);
        }

        private void PickApp(string package)
        {
            bool forMock = _pickerForMockLocation;
            CloseAppPicker();
            if (forMock) SelectMockLocationApp(package ?? string.Empty);
            else SelectDebugApp(package ?? string.Empty);
        }

        /// <summary>
        /// 刷新应用选择面板。列表按包名顺序建立，搜索词变化或重新打开时才重建；
        /// 应用名与图标回填只更新条目属性，避免面板滚动位置跳动。
        /// </summary>
        private void RefreshPickerList(bool rebuild = false)
        {
            if (pickerList == null) return;
            if (!_packagesLoaded)
            {
                pickerList.ItemsSource = null;
                return;
            }

            string keyword = (pickerSearchBox.Text ?? string.Empty).Trim();
            List<DeveloperAppItem> visible = pickerList.ItemsSource as List<DeveloperAppItem>;
            bool rebuilt = false;
            if (rebuild || !string.Equals(keyword, _pickerKeyword, StringComparison.Ordinal))
            {
                rebuilt = true;
                _pickerKeyword = keyword;
                visible = new List<DeveloperAppItem>();
                foreach (DeveloperAppItem item in _appItems)
                {
                    if (item.IsNone)
                    {
                        if (keyword.Length == 0) visible.Add(item);
                        continue;
                    }

                    if (keyword.Length == 0
                        || item.Package.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0
                        || item.DisplayName.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        visible.Add(item);
                    }
                }

                pickerList.ItemsSource = visible;
            }

            if (visible == null) return;

            string current = (_pickerForMockLocation ? _state.MockLocationApp : _state.DebugApp) ?? string.Empty;
            DeveloperAppItem selected = null;
            foreach (DeveloperAppItem item in visible)
            {
                if (!string.Equals(item.Package, current, StringComparison.OrdinalIgnoreCase)) continue;
                selected = item;
                break;
            }
            if (!Equals(pickerList.SelectedItem, selected)) pickerList.SelectedItem = selected;
            if (rebuilt && selected != null) pickerList.ScrollIntoView(selected);
        }

        private void UpdateAppFields()
        {
            ApplyAppField(debugAppFieldIcon, debugAppFieldNone, debugAppFieldName, debugAppFieldSubtitle,
                _state.DebugApp);
            ApplyAppField(mockLocationFieldIcon, mockLocationFieldNone, mockLocationFieldName,
                mockLocationFieldSubtitle, _state.MockLocationApp);
        }

        private void ApplyAppField(Image icon, Path noneIcon, TextBlock nameText, TextBlock subtitleText,
            string package)
        {
            string key = package ?? string.Empty;
            if (key.Length == 0)
            {
                if (icon != null) icon.Source = null;
                if (noneIcon != null) noneIcon.Visibility = Visibility.Visible;
                if (nameText != null) nameText.Text = L.Get("S0388");
                if (subtitleText != null) subtitleText.Text = L.Get("S0389");
                return;
            }

            if (noneIcon != null) noneIcon.Visibility = Visibility.Collapsed;

            DeveloperAppItem item;
            if (_appItemsByPackage.TryGetValue(key, out item))
            {
                if (icon != null) icon.Source = item.Icon;
                if (nameText != null) nameText.Text = item.DisplayName;
                if (subtitleText != null) subtitleText.Text = item.Subtitle;
                return;
            }

            if (icon != null) icon.Source = null;
            if (nameText != null) nameText.Text = key;
            if (subtitleText != null)
            {
                subtitleText.Text = _packagesLoaded ? L.Get("S1953") : L.Get("S0309");
            }
        }

        private string DescribePackage(string package)
        {
            if (string.IsNullOrEmpty(package)) return L.Get("S0388");

            DeveloperAppItem item;
            if (_appItemsByPackage.TryGetValue(package, out item)
                && !string.IsNullOrEmpty(item.DisplayName)
                && !string.Equals(item.DisplayName, package, StringComparison.Ordinal))
            {
                return item.DisplayName + " (" + package + ")";
            }
            return package;
        }

        /// <summary>把夜间模式三档图标按钮勾到当前值；调用方需已抑制事件。</summary>
        private void ApplyNightMode(string mode)
        {
            string target = mode == DeveloperOptionsState.NightNo ? DeveloperOptionsState.NightNo
                : mode == DeveloperOptionsState.NightYes ? DeveloperOptionsState.NightYes
                : DeveloperOptionsState.NightAuto;
            nightAutoOption.IsChecked = target == DeveloperOptionsState.NightAuto;
            nightNoOption.IsChecked = target == DeveloperOptionsState.NightNo;
            nightYesOption.IsChecked = target == DeveloperOptionsState.NightYes;
        }

        /// <summary>日志缓冲区大小下拉项；当前值不在预设里时补一条，避免下拉框显示空白。</summary>
        private static void UpdateLogBufferSizeItems(ComboBox box, string current)
        {
            if (box == null) return;

            string target = string.IsNullOrEmpty(current)
                ? DeveloperOptionsState.DefaultLogBufferSize
                : current.Trim();
            box.Items.Clear();

            bool matched = false;
            foreach (string option in LogBufferSizePresets)
            {
                box.Items.Add(new ComboBoxItem { Content = option, Tag = option });
                if (string.Equals(option, target, StringComparison.OrdinalIgnoreCase)) matched = true;
            }
            if (!matched)
            {
                box.Items.Add(new ComboBoxItem { Content = target, Tag = target });
            }

            foreach (object entry in box.Items)
            {
                ComboBoxItem item = (ComboBoxItem)entry;
                if (!string.Equals(item.Tag as string, target, StringComparison.OrdinalIgnoreCase)) continue;
                box.SelectedItem = item;
                break;
            }
            if (box.SelectedItem == null && box.Items.Count > 0)
            {
                box.SelectedIndex = 0;
            }
        }

        private static string SelectedTag(ComboBox box)
        {
            ComboBoxItem item = box == null ? null : box.SelectedItem as ComboBoxItem;
            return item == null ? null : item.Tag as string;
        }

        private static string SelectedPackage(ComboBox box)
        {
            string tag = SelectedTag(box);
            return tag ?? string.Empty;
        }

        /// <summary>动画缩放下拉项；当前值不在预设里时补一条，避免下拉框显示空白。</summary>
        private static void BuildScaleItems(ComboBox box, double current)
        {
            box.Items.Clear();

            bool matched = false;
            foreach (double option in ScalePresets)
            {
                box.Items.Add(new ComboBoxItem
                {
                    Content = DescribeScale(option),
                    Tag = FormatScale(option)
                });
                if (Math.Abs(option - current) < ScaleEpsilon) matched = true;
            }

            if (!matched)
            {
                box.Items.Add(new ComboBoxItem
                {
                    Content = DescribeScale(current),
                    Tag = FormatScale(current)
                });
            }

            string currentText = FormatScale(current);
            foreach (object entry in box.Items)
            {
                ComboBoxItem item = entry as ComboBoxItem;
                if (item != null && (string)item.Tag == currentText)
                {
                    box.SelectedItem = item;
                    break;
                }
            }

            if (box.SelectedItem == null && box.Items.Count > 0)
            {
                box.SelectedIndex = 0;
            }
        }

        private static string FormatScale(double value)
        {
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static string DescribeScale(double value)
        {
            if (value < ScaleEpsilon) return L.Get("S1954");
            if (Math.Abs(value - 1) < ScaleEpsilon) return L.Get("S1955");
            return FormatScale(value) + "x";
        }

        private static bool TryGetScale(ComboBox box, out double value)
        {
            value = 1;
            ComboBoxItem item = box == null ? null : box.SelectedItem as ComboBoxItem;
            if (item == null) return false;

            string text = item.Tag as string;
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                && value >= 0;
        }

        private string ShellCommand(string script)
        {
            return _adbPath + " -s " + _serialArg + " shell \"" + script + "\"";
        }

        // ---------- 动画缩放 ----------

        private void windowScaleBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded || _suppressEvents) return;

            double value;
            if (!TryGetScale(windowScaleBox, out value)
                || Math.Abs(value - _state.WindowAnimationScale) < ScaleEpsilon) return;

            _state.WindowAnimationScale = value;
            EnqueueSetting("scale:window_animation_scale", L.Get("S1956"),
                "global window_animation_scale", FormatScale(value),
                L.Get("S1957") + " " + DescribeScale(value));
        }

        private void transitionScaleBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded || _suppressEvents) return;

            double value;
            if (!TryGetScale(transitionScaleBox, out value)
                || Math.Abs(value - _state.TransitionAnimationScale) < ScaleEpsilon) return;

            _state.TransitionAnimationScale = value;
            EnqueueSetting("scale:transition_animation_scale", L.Get("S1958"),
                "global transition_animation_scale", FormatScale(value),
                L.Get("S1959") + " " + DescribeScale(value));
        }

        private void animatorScaleBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded || _suppressEvents) return;

            double value;
            if (!TryGetScale(animatorScaleBox, out value)
                || Math.Abs(value - _state.AnimatorDurationScale) < ScaleEpsilon) return;

            _state.AnimatorDurationScale = value;
            EnqueueSetting("scale:animator_duration_scale", L.Get("S1960"),
                "global animator_duration_scale", FormatScale(value),
                L.Get("S1961") + " " + DescribeScale(value));
        }

        private void disableAnimationsButton_Click(object sender, RoutedEventArgs e)
        {
            ApplyScalePreset(0, 0, 0, L.Get("S1962"));
        }

        private void defaultAnimationsButton_Click(object sender, RoutedEventArgs e)
        {
            ApplyScalePreset(1, 1, 1, L.Get("S1963"));
        }

        private void ApplyScalePreset(double window, double transition, double animator, string successText)
        {
            if (!_loaded) return;

            _state.WindowAnimationScale = window;
            _state.TransitionAnimationScale = transition;
            _state.AnimatorDurationScale = animator;
            RefreshScaleControls();

            string script = "settings put global window_animation_scale " + FormatScale(window)
                + "; settings put global transition_animation_scale " + FormatScale(transition)
                + "; settings put global animator_duration_scale " + FormatScale(animator);
            Enqueue(new DeveloperCommand
            {
                ActionName = L.Get("S1964"),
                CoalesceKey = "scale:all",
                Commands = new[] { ShellCommand(script) },
                SuccessText = successText
            });
        }

        // ---------- 显示与调试开关 ----------

        private void showTouchesCheck_Click(object sender, RoutedEventArgs e)
        {
            if (!_loaded || _suppressEvents) return;

            bool enabled = showTouchesCheck.IsChecked == true;
            if (enabled == _state.ShowTouches) return;

            _state.ShowTouches = enabled;
            EnqueueSetting("toggle:show_touches",
                enabled ? L.Get("S1965") : L.Get("S1966"),
                "system show_touches", enabled ? "1" : "0",
                enabled ? L.Get("S1967") : L.Get("S1968"));
        }

        private void pointerLocationCheck_Click(object sender, RoutedEventArgs e)
        {
            if (!_loaded || _suppressEvents) return;

            bool enabled = pointerLocationCheck.IsChecked == true;
            if (enabled == _state.PointerLocation) return;

            _state.PointerLocation = enabled;
            EnqueueSetting("toggle:pointer_location",
                enabled ? L.Get("S1969") : L.Get("S1970"),
                "system pointer_location", enabled ? "1" : "0",
                enabled ? L.Get("S1971") : L.Get("S1972"));
        }

        private void alwaysFinishCheck_Click(object sender, RoutedEventArgs e)
        {
            if (!_loaded || _suppressEvents) return;

            bool enabled = alwaysFinishCheck.IsChecked == true;
            if (enabled == _state.AlwaysFinishActivities) return;

            _state.AlwaysFinishActivities = enabled;
            EnqueueSetting("toggle:always_finish_activities",
                enabled ? L.Get("S1973") : L.Get("S1974"),
                "global always_finish_activities", enabled ? "1" : "0",
                enabled ? L.Get("S1975") : L.Get("S1976"));
        }

        // ---------- 显示布局边界、强制 RTL 与夜间模式 ----------

        private void showLayoutBoundsCheck_Click(object sender, RoutedEventArgs e)
        {
            if (!_loaded || _suppressEvents) return;

            bool enabled = showLayoutBoundsCheck.IsChecked == true;
            if (enabled == _state.ShowLayoutBounds) return;

            _state.ShowLayoutBounds = enabled;
            string value = enabled ? "1" : "0";
            Enqueue(new DeveloperCommand
            {
                ActionName = enabled ? L.Get("S1977") : L.Get("S1978"),
                CoalesceKey = "toggle:layout_bounds",
                Commands = new[]
                {
                    ShellCommand("settings put global debug.layout " + value
                        + "; setprop debug.layout " + (enabled ? "true" : "false"))
                },
                SuccessText = enabled ? L.Get("S1979") : L.Get("S1980")
            });
        }

        private void forceRtlCheck_Click(object sender, RoutedEventArgs e)
        {
            if (!_loaded || _suppressEvents) return;

            bool enabled = forceRtlCheck.IsChecked == true;
            if (enabled == _state.ForceRtl) return;

            _state.ForceRtl = enabled;
            string value = enabled ? "1" : "0";
            Enqueue(new DeveloperCommand
            {
                ActionName = enabled ? L.Get("S1981") : L.Get("S1982"),
                CoalesceKey = "toggle:force_rtl",
                Commands = new[]
                {
                    ShellCommand("settings put global debug.force_rtl " + value
                        + "; setprop debug.force_rtl " + value)
                },
                // 写入后回读，设备没接受时把勾选状态翻回去并提示，避免看不出是否生效
                OnSuccess = () => VerifyForceRtl(enabled),
                OnFailure = err =>
                {
                    if (_closed) return;
                    _state.ForceRtl = !enabled;
                    SetForceRtlChecked(!enabled);
                    ShowToast(L.Get("S1983") + FirstLine(err), true, err);
                }
            });
        }

        private void SetForceRtlChecked(bool enabled)
        {
            bool previous = _suppressEvents;
            _suppressEvents = true;
            try
            {
                forceRtlCheck.IsChecked = enabled;
            }
            finally
            {
                _suppressEvents = previous;
            }
        }

        /// <summary>回读强制 RTL 的设置项与同名属性，任一为真即视为已开启。</summary>
        private void VerifyForceRtl(bool expected)
        {
            if (_closed) return;

            string script = "echo @@FR; settings get global debug.force_rtl; echo @@FP; getprop debug.force_rtl";
            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { ShellCommand(script) },
                result =>
                {
                    if (_closed) return;

                    bool actual = ParseForceRtl(result);
                    if (actual == expected)
                    {
                        ShowToast(expected ? L.Get("S1984") : L.Get("S1985"));
                        return;
                    }

                    _state.ForceRtl = actual;
                    SetForceRtlChecked(actual);
                    ShowToast(L.Get("S1986") + (actual ? L.Get("S0856") : L.Get("S0023")), true);
                },
                err =>
                {
                    if (_closed) return true;
                    ShowToast(L.Get("S1987") + FirstLine(err), true, err);
                    return true;
                });
        }

        private static bool ParseForceRtl(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return false;

            string section = null;
            bool settingsOn = false;
            bool propertyOn = false;
            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.StartsWith("@@", StringComparison.Ordinal))
                {
                    section = line.Substring(2).Trim();
                    continue;
                }

                bool on = line == "1" || string.Equals(line, "true", StringComparison.OrdinalIgnoreCase);
                if (section == "FR") settingsOn = on;
                else if (section == "FP") propertyOn = on;
            }
            return settingsOn || propertyOn;
        }

        private void nightModeOption_Checked(object sender, RoutedEventArgs e)
        {
            if (!_loaded || _suppressEvents) return;

            FrameworkElement option = sender as FrameworkElement;
            string mode = option == null ? null : option.Tag as string;
            if (mode == null || string.Equals(mode, _state.NightMode, StringComparison.Ordinal)) return;

            _state.NightMode = mode;
            string number = mode == DeveloperOptionsState.NightYes ? "2"
                : mode == DeveloperOptionsState.NightNo ? "1" : "0";
            string success = mode == DeveloperOptionsState.NightYes ? L.Get("S1988")
                : mode == DeveloperOptionsState.NightNo ? L.Get("S1989") : L.Get("S1990");
            Enqueue(new DeveloperCommand
            {
                ActionName = L.Get("S1991"),
                CoalesceKey = "setting:night_mode",
                Commands = new[]
                {
                    // cmd uimode 是 Android 10 起的方式，老系统没有时靠后面的 secure 覆盖值生效
                    ShellCommand("cmd uimode night " + mode + " 2>/dev/null; "
                        + "settings put secure ui_night_mode " + number)
                },
                SuccessText = success
            });
        }

        // ---------- 调试应用与等待调试器 ----------

        private void SelectDebugApp(string package)
        {
            string target = package ?? string.Empty;
            if (string.Equals(target, _state.DebugApp ?? string.Empty, StringComparison.Ordinal)) return;

            _state.DebugApp = target;
            UpdateDerivedControls();
            UpdateAppFields();
            ApplyDebugApp();
        }

        private void waitForDebuggerCheck_Click(object sender, RoutedEventArgs e)
        {
            if (!_loaded || _suppressEvents) return;

            if (string.IsNullOrEmpty(_state.DebugApp))
            {
                UpdateDerivedControls();
                ShowToast(L.Get("S1992"));
                return;
            }

            bool enabled = waitForDebuggerCheck.IsChecked == true;
            if (enabled == _state.WaitForDebugger) return;

            _state.WaitForDebugger = enabled;
            ApplyDebugApp();
        }

        private void ApplyDebugApp()
        {
            string package = _state.DebugApp ?? string.Empty;
            if (package.Length == 0)
            {
                Enqueue(new DeveloperCommand
                {
                    ActionName = L.Get("S1993"),
                    CoalesceKey = "debug:app",
                    Commands = new[]
                    {
                        ShellCommand("am clear-debug-app; settings delete global debug_app; "
                            + "settings delete global wait_for_debugger")
                    },
                    SuccessText = L.Get("S1994")
                });
                return;
            }

            bool wait = _state.WaitForDebugger;
            Enqueue(new DeveloperCommand
            {
                ActionName = L.Get("S1995"),
                CoalesceKey = "debug:app",
                Commands = new[]
                {
                    ShellCommand("am set-debug-app " + (wait ? "-w " : "") + package)
                },
                SuccessText = wait
                    ? L.Get("S1996") + DescribePackage(package) + L.Get("S1997")
                    : L.Get("S1996") + DescribePackage(package)
            });
        }

        // ---------- 模拟位置应用 ----------

        private void SelectMockLocationApp(string package)
        {
            string target = package ?? string.Empty;
            string previous = _state.MockLocationApp ?? string.Empty;
            if (string.Equals(target, previous, StringComparison.Ordinal)) return;

            _state.MockLocationApp = target;
            UpdateAppFields();

            List<string> steps = new List<string>();
            if (previous.Length > 0 && (!_packagesLoaded || _appItemsByPackage.ContainsKey(previous)))
            {
                // 上一个应用可能已被卸载，撤销失败不应让本次选择报错
                steps.Add("appops set " + previous + " android:mock_location default 2>/dev/null");
            }
            if (target.Length > 0)
            {
                steps.Add("appops set " + target + " android:mock_location allow");
                steps.Add("settings put secure mock_location " + target);
            }
            else
            {
                steps.Add("settings delete secure mock_location");
            }
            if (steps.Count == 0) return;

            Enqueue(new DeveloperCommand
            {
                ActionName = target.Length > 0 ? L.Get("S1998") : L.Get("S1999"),
                CoalesceKey = "setting:mock_location",
                Commands = new[] { ShellCommand(string.Join("; ", steps)) },
                SuccessText = target.Length > 0
                    ? L.Get("S2000") + DescribePackage(target)
                    : L.Get("S2001")
            });
        }

        // ---------- 日志与安装辅助 ----------

        private void clearLogBufferButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;

            Enqueue(new DeveloperCommand
            {
                ActionName = L.Get("S0402"),
                CoalesceKey = "action:clear_log",
                Commands = new[] { ShellCommand("logcat -c") },
                SuccessText = L.Get("S2002")
            });
        }

        private void openRealtimeLogButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_serial))
            {
                ShowToast(L.Get("S2003"), true);
                return;
            }

            try
            {
                new DeviceLogWindow(_adbPath, _serial, _deviceName, _deviceKey, DeviceBadge).Show();
            }
            catch (Exception ex)
            {
                ShowToast(L.Get("S2004") + FirstLine(ex.Message), true, ex.Message);
            }
        }

        private void logBufferSizeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_loaded || _suppressEvents) return;

            string size = SelectedTag(logBufferSizeBox);
            if (string.IsNullOrEmpty(size)
                || string.Equals(size, _state.LogBufferSize, StringComparison.OrdinalIgnoreCase)) return;

            string previousSize = _state.LogBufferSize ?? DeveloperOptionsState.DefaultLogBufferSize;
            _state.LogBufferSize = size;
            Enqueue(new DeveloperCommand
            {
                ActionName = L.Get("S2005"),
                CoalesceKey = "setting:log_buffer_size",
                Commands = new[] { ShellCommand("logcat -G " + size) },
                OnSuccess = () => VerifyLogBufferSize(size),
                OnFailure = err =>
                {
                    if (_closed) return;
                    _state.LogBufferSize = previousSize;
                    RestoreLogBufferSizeSelection();
                    ShowToast(L.Get("S2006") + FirstLine(err), true, err);
                }
            });
        }

        private void RestoreLogBufferSizeSelection()
        {
            bool previous = _suppressEvents;
            _suppressEvents = true;
            try
            {
                UpdateLogBufferSizeItems(logBufferSizeBox, _state.LogBufferSize);
            }
            finally
            {
                _suppressEvents = previous;
            }
        }

        /// <summary>写入后回读 logcat -g，设备没接受时把下拉框拨回去并提示实际值。</summary>
        private void VerifyLogBufferSize(string expected)
        {
            if (_closed) return;

            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { ShellCommand("logcat -g") },
                result =>
                {
                    if (_closed) return;

                    string actual = DeveloperOptionsState.ParseLogBufferSize(result);
                    if (string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                    {
                        ShowToast(L.Get("S2007") + " " + expected);
                        return;
                    }

                    _state.LogBufferSize = actual;
                    RestoreLogBufferSizeSelection();
                    ShowToast(L.Get("S2008") + " " + actual, true);
                },
                err =>
                {
                    if (_closed) return true;
                    ShowToast(L.Get("S2009") + FirstLine(err), true, err);
                    return true;
                });
        }

        private void verifyUsbInstallsCheck_Click(object sender, RoutedEventArgs e)
        {
            if (!_loaded || _suppressEvents) return;

            bool enabled = verifyUsbInstallsCheck.IsChecked == true;
            if (enabled == _state.VerifyUsbInstalls) return;

            _state.VerifyUsbInstalls = enabled;
            Enqueue(new DeveloperCommand
            {
                ActionName = enabled ? L.Get("S2010") : L.Get("S2011"),
                CoalesceKey = "toggle:verify_usb_installs",
                Commands = new[]
                {
                    ShellCommand("settings put global verifier_verify_adb_installs " + (enabled ? "1" : "0"))
                },
                SuccessText = enabled ? L.Get("S2012") : L.Get("S2013")
            });
        }

        private void EnqueueSetting(string coalesceKey, string actionName, string namespaceAndKey,
            string value, string successText)
        {
            Enqueue(new DeveloperCommand
            {
                ActionName = actionName,
                CoalesceKey = coalesceKey,
                Commands = new[] { ShellCommand("settings put " + namespaceAndKey + " " + value) },
                SuccessText = successText
            });
        }

        // ---------- 恢复默认 ----------

        private void resetButton_Click(object sender, RoutedEventArgs e)
        {
            if (!Dialogs.Confirm(L.Get("S2014"),
                L.Get("S0007"), this, L.Get("S0409"), icon: MessageBoxImage.Question))
            {
                return;
            }

            contentPanel.IsEnabled = false;
            resetButton.IsEnabled = false;
            ShowToast(L.Get("S2015"));

            string script = "settings delete global window_animation_scale; "
                + "settings delete global transition_animation_scale; "
                + "settings delete global animator_duration_scale; "
                + "settings delete system show_touches; "
                + "settings delete system pointer_location; "
                + "settings delete global always_finish_activities; "
                + "settings delete global debug.layout; setprop debug.layout false; "
                + "settings delete global debug.force_rtl; setprop debug.force_rtl 0; "
                + "cmd uimode night auto 2>/dev/null; settings delete secure ui_night_mode; "
                + "am clear-debug-app; settings delete global debug_app; "
                + "settings delete global wait_for_debugger; "
                + "settings delete global verifier_verify_adb_installs; "
                + "settings delete secure mock_location; "
                + "logcat -G " + DeveloperOptionsState.DefaultLogBufferSize + " 2>/dev/null";
            if (!string.IsNullOrEmpty(_state.MockLocationApp))
            {
                script += "; appops set " + _state.MockLocationApp + " android:mock_location default 2>/dev/null";
            }

            Enqueue(new DeveloperCommand
            {
                ActionName = L.Get("S2016"),
                CoalesceKey = "reset",
                Commands = new[] { ShellCommand(script) },
                OnSuccess = () =>
                {
                    ShowToast(L.Get("S2017"));
                    ReloadStateAfterReset();
                },
                OnFailure = err =>
                {
                    if (_closed) return;
                    contentPanel.IsEnabled = true;
                    resetButton.IsEnabled = true;
                    ShowToast(L.Get("S2018") + FirstLine(err), true, err);
                }
            });
        }

        private void ReloadStateAfterReset()
        {
            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { DeveloperOptionsState.BuildCommand(_adbPath, _serialArg) },
                result =>
                {
                    if (_closed) return;
                    ApplyData(DeveloperOptionsState.Parse(result));
                    contentPanel.IsEnabled = true;
                    resetButton.IsEnabled = true;
                    ShowToast(L.Get("S2019"));
                },
                err =>
                {
                    if (_closed) return true;
                    contentPanel.IsEnabled = true;
                    resetButton.IsEnabled = true;
                    ShowToast(L.Get("S2020") + FirstLine(err), true, err);
                    return true;
                });
        }

        // ---------- 命令队列：顺序执行，合并尚未开始的同类命令 ----------

        private void Enqueue(DeveloperCommand command)
        {
            if (command == null || _closed) return;

            ScheduleBusy();

            if (!string.IsNullOrEmpty(command.CoalesceKey))
            {
                foreach (DeveloperCommand queued in _queue)
                {
                    if (queued.CoalesceKey != command.CoalesceKey) continue;

                    queued.ActionName = command.ActionName;
                    queued.Commands = command.Commands;
                    queued.SuccessText = command.SuccessText;
                    queued.OnSuccess = command.OnSuccess;
                    queued.OnFailure = command.OnFailure;
                    if (busyIndicator.Visibility == Visibility.Visible) UpdateBusyTooltip();
                    return;
                }
            }

            _queue.Enqueue(command);
            if (busyIndicator.Visibility == Visibility.Visible) UpdateBusyTooltip();
            if (!_running)
            {
                RunNextCommand();
            }
        }

        private void RunNextCommand()
        {
            if (_queue.Count == 0)
            {
                _running = false;
                HideBusy();
                return;
            }

            _running = true;
            DeveloperCommand item = _queue.Dequeue();
            _busyAction = item.ActionName;
            if (busyIndicator.Visibility == Visibility.Visible)
            {
                UpdateBusy(true);
            }

            CmdExecutor.ExecuteCommandAndReturnAsync(item.Commands,
                result =>
                {
                    if (item.OnSuccess != null)
                    {
                        item.OnSuccess();
                    }
                    else
                    {
                        ShowToast(item.SuccessText);
                    }
                    RunNextCommand();
                },
                err =>
                {
                    if (item.OnFailure != null)
                    {
                        item.OnFailure(err);
                    }
                    else
                    {
                        ShowToast(item.ActionName + L.Get("S1196") + FirstLine(err), true, err);
                    }
                    RunNextCommand();
                    return true;
                });
        }

        // ---------- 命令执行中提示：慢命令或弱网下延迟出现，避免本地命令闪一下 ----------

        private void ScheduleBusy()
        {
            if (_closed || busyIndicator == null || busyIndicator.Visibility == Visibility.Visible) return;
            if (!_busyTimer.IsEnabled) _busyTimer.Start();
        }

        private void busyTimer_Tick(object sender, EventArgs e)
        {
            _busyTimer.Stop();
            if (_closed || !_running) return;
            UpdateBusy(true);
        }

        private void HideBusy()
        {
            _busyTimer.Stop();
            if (!_closed) UpdateBusy(false);
        }

        private void UpdateBusy(bool visible)
        {
            busyIndicator.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            UpdateBusyTooltip();

            // 不可见时停掉动画，避免空转占用渲染线程
            RotateTransform rotation = busySpinnerArc.RenderTransform as RotateTransform;
            if (visible && !_busySpinnerRunning)
            {
                if (rotation != null)
                {
                    rotation.BeginAnimation(RotateTransform.AngleProperty,
                        new DoubleAnimation(0, 360, new Duration(TimeSpan.FromSeconds(0.9)))
                        {
                            RepeatBehavior = RepeatBehavior.Forever
                        });
                }
                _busySpinnerRunning = true;
            }
            else if (!visible && _busySpinnerRunning)
            {
                if (rotation != null) rotation.BeginAnimation(RotateTransform.AngleProperty, null);
                _busySpinnerRunning = false;
            }
        }

        private void UpdateBusyTooltip()
        {
            if (busyIndicator.Visibility != Visibility.Visible)
            {
                busyIndicator.ToolTip = null;
                return;
            }

            List<string> lines = new List<string>();
            if (!string.IsNullOrEmpty(_busyAction)) lines.Add(_busyAction);
            int shown = 0;
            foreach (DeveloperCommand queued in _queue)
            {
                if (shown >= 5) break;
                lines.Add("· " + queued.ActionName);
                shown++;
            }
            if (_queue.Count > 5) lines.Add("… +" + (_queue.Count - 5));
            busyIndicator.ToolTip = lines.Count > 0 ? string.Join(Environment.NewLine, lines) : null;
        }

        // ---------- 窗口内轻提示 ----------

        private void ShowToast(string text, bool error = false, string detail = null)
        {
            if (_closed || toastTip == null || string.IsNullOrWhiteSpace(text)) return;

            toastTipText.Text = text;
            toastTip.Background = error
                ? Brushes.White
                : (Brush)FindResource("TipToastBackground");
            toastTipText.Foreground = error ? ToastErrorBrush : Brushes.White;
            toastTip.ToolTip = detail;
            toastTip.Visibility = Visibility.Visible;

            _toastTimer.Stop();
            _toastTimer.Interval = error ? TimeSpan.FromSeconds(6) : TimeSpan.FromSeconds(3);
            _toastTimer.Start();
        }

        private void toastTimer_Tick(object sender, EventArgs e)
        {
            _toastTimer.Stop();
            if (_closed || toastTip == null) return;
            toastTip.Visibility = Visibility.Collapsed;
            toastTip.ToolTip = null;
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return L.Get("S0916");

            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length > 0)
                {
                    return line.Length > 200 ? line.Substring(0, 200) : line;
                }
            }
            return text.Trim();
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            _toastTimer.Stop();
            _busyTimer.Stop();
        }

        private void closeButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;

            try
            {
                DragMove();
            }
            catch
            {
                // 鼠标已经松开时 DragMove 会抛异常，忽略
            }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape) return;

            e.Handled = true;
            if (_pickerOpen)
            {
                CloseAppPicker();
                return;
            }
            Close();
        }

    }
}
