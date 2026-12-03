using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace AdbTools.Windows
{
    /// <summary>窗口用途：分辨率（宽 + 高）、DPI（单个数值）或只读的显示信息展示。</summary>
    public enum ScreenSettingMode
    {
        Resolution,
        Density,
        Info
    }

    /// <summary>设备当前显示参数（wm size / wm density 的解析结果）。</summary>
    public sealed class ScreenInfo
    {
        public string PhysicalSize { get; set; }

        public string OverrideSize { get; set; }

        public string PhysicalDensity { get; set; }

        public string OverrideDensity { get; set; }

        /// <summary>当前生效的分辨率：有覆盖值取覆盖值，否则取物理值。</summary>
        public string CurrentSize
        {
            get { return string.IsNullOrEmpty(OverrideSize) ? PhysicalSize : OverrideSize; }
        }

        /// <summary>当前生效的 DPI：有覆盖值取覆盖值，否则取物理值。</summary>
        public string CurrentDensity
        {
            get { return string.IsNullOrEmpty(OverrideDensity) ? PhysicalDensity : OverrideDensity; }
        }
    }

    /// <summary>
    /// 屏幕参数窗口：设置分辨率、设置 DPI、查看显示信息三种用途共用同一个窗口与视觉效果。
    /// 只负责取值与校验，实际下发 adb 命令由调用方处理。
    /// </summary>
    public partial class ScreenSettingWindow : Window
    {
        /// <summary>分辨率宽高范围（像素）。</summary>
        private const int MinSize = 320;
        private const int MaxSize = 4096;

        /// <summary>DPI 范围，覆盖 120～640 常见档位，避免填出无法操作的界面。</summary>
        private const int MinDensity = 120;
        private const int MaxDensity = 640;

        private static readonly Brush HintBrush = CreateBrush(0x1F, 0x29, 0x37);
        private static readonly Brush HighlightBrush = CreateBrush(0x1D, 0x4E, 0xD8);

        private readonly ScreenSettingMode _mode;
        private readonly string _deviceName;

        /// <summary>用于预填的当前值；复用已有窗口时会更新为新读到的值。</summary>
        private string _currentValue;

        /// <summary>窗口所属设备标识：同一设备同一用途只允许一个窗口，不同设备互不影响。</summary>
        private readonly string _deviceKey;

        private ScreenInfo _info;

        /// <summary>设置分辨率 / 设置 DPI：带一个用于预填的当前值。</summary>
        public ScreenSettingWindow(ScreenSettingMode mode, string deviceName, string currentValue, string deviceKey)
        {
            InitializeComponent();

            _mode = mode;
            _deviceName = deviceName;
            _currentValue = currentValue;
            _deviceKey = deviceKey;

            string baseTitle = mode == ScreenSettingMode.Resolution ? "设置分辨率" : "设置 DPI";
            Title = string.IsNullOrEmpty(deviceName) ? baseTitle : baseTitle + " - " + deviceName;
        }

        /// <summary>查看显示信息：只读展示，不提供输入。</summary>
        public ScreenSettingWindow(string deviceName, ScreenInfo info, string deviceKey)
        {
            InitializeComponent();

            _mode = ScreenSettingMode.Info;
            _deviceName = deviceName;
            _info = info;
            _deviceKey = deviceKey;

            Title = string.IsNullOrEmpty(deviceName) ? "显示信息" : "显示信息 - " + deviceName;
        }

        /// <summary>用户确认后的输入结果：分辨率形如 <c>1080x1920</c>，DPI 为纯数字。</summary>
        public string Result { get; private set; }

        /// <summary>
        /// 用户点「确定」时触发，参数为输入结果。
        /// 窗口以非模态 Show 打开，不能用 DialogResult，结果通过这个事件交给调用方。
        /// </summary>
        public event Action<string> Confirmed;

        /// <summary>
        /// 当前打开的窗口，按「设备 + 用途」分别登记：
        /// 同一台设备的同一用途最多一个，不同设备、不同用途之间互不影响。
        /// </summary>
        private static readonly Dictionary<string, ScreenSettingWindow> openWindows =
            new Dictionary<string, ScreenSettingWindow>();

        /// <summary>去重键：设备标识 + 用途，两者都相同才算同一个窗口。</summary>
        private static string BuildWindowKey(string deviceKey, ScreenSettingMode mode)
        {
            string device = string.IsNullOrEmpty(deviceKey) ? "unknown" : deviceKey;
            return device + "|" + (int)mode;
        }

        /// <summary>
        /// 以非模态方式打开：不设 Owner，主窗口可以同时操作。
        /// 同一设备的同一用途只保留一个窗口（重复点菜单时替换旧的），
        /// 不同设备、不同用途可以并存；多个窗口同时存在时自动错开位置。
        /// </summary>
        public static void ShowSingle(ScreenSettingWindow window)
        {
            if (window == null)
            {
                return;
            }

            string key = BuildWindowKey(window._deviceKey, window._mode);

            // 已经开着同一个窗口：把最新数据交给它并置顶，不关掉重建
            // （重建会重置位置、闪一下，手感像是新开了一个）
            ScreenSettingWindow previous;
            if (openWindows.TryGetValue(key, out previous) && previous != null && previous.IsVisible)
            {
                BringToFront(previous);
                previous.ApplyData(window);
                return;
            }

            int offset = openWindows.Count * 28;

            if (previous != null)
            {
                openWindows.Remove(key);
            }

            openWindows[key] = window;
            window.Closed += (s, e) =>
            {
                ScreenSettingWindow current;
                if (openWindows.TryGetValue(key, out current) && ReferenceEquals(current, window))
                {
                    openWindows.Remove(key);
                }
            };

            window.Show();

            // 已经开着的窗口错开一点，能一眼看出是好几个窗口
            if (offset > 0)
            {
                Rect work = SystemParameters.WorkArea;
                window.Left = Math.Max(work.Left, Math.Min(window.Left + offset, work.Right - window.ActualWidth));
                window.Top = Math.Max(work.Top, Math.Min(window.Top + offset, work.Bottom - window.ActualHeight));
            }
        }

        /// <summary>把已有窗口带到前台（与配对窗口的处理方式一致）。</summary>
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

        /// <summary>
        /// 复用已有窗口时把新数据搬过来：设置类重新预填当前值，信息类重新渲染正文。
        /// 这样不必关掉重建，窗口位置与用户手感都保持不变。
        /// </summary>
        private void ApplyData(ScreenSettingWindow source)
        {
            if (source == null)
            {
                return;
            }

            switch (_mode)
            {
                case ScreenSettingMode.Resolution:
                    _currentValue = source._currentValue;
                    ShowResolution();
                    break;
                case ScreenSettingMode.Density:
                    _currentValue = source._currentValue;
                    ShowDensity();
                    break;
                default:
                    _info = source._info;
                    RenderInfo(_info ?? new ScreenInfo());
                    break;
            }
        }

        /// <summary>按设备查找已打开的「查看显示信息」窗口，没有则返回 null。</summary>
        public static ScreenSettingWindow FindOpenInfo(string deviceKey)
        {
            ScreenSettingWindow window;
            if (!openWindows.TryGetValue(BuildWindowKey(deviceKey, ScreenSettingMode.Info), out window))
            {
                return null;
            }
            return window != null && window.IsVisible ? window : null;
        }

        /// <summary>刷新已打开的信息窗口（设置分辨率/DPI 成功后调用，让它显示最新值）。</summary>
        public void UpdateInfo(ScreenInfo info)
        {
            if (_mode != ScreenSettingMode.Info || info == null)
            {
                return;
            }

            _info = info;
            RenderInfo(info);
        }

        /// <summary>关闭所有已打开的窗口（主界面退出时调用，避免留下独立窗口）。</summary>
        public static void CloseOpen()
        {
            if (openWindows.Count == 0)
            {
                return;
            }

            List<ScreenSettingWindow> windows = new List<ScreenSettingWindow>(openWindows.Values);
            openWindows.Clear();

            foreach (ScreenSettingWindow window in windows)
            {
                try
                {
                    window.Close();
                }
                catch
                {
                    // 窗口已关闭或正在关闭，忽略
                }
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
            // 可见标题只显示用途：设备信息已在窗口内容里展示，标题里再拼一次会被截断
            titleText.Text = _mode == ScreenSettingMode.Resolution ? "设置分辨率"
                : _mode == ScreenSettingMode.Density ? "设置 DPI" : "显示信息";

            switch (_mode)
            {
                case ScreenSettingMode.Resolution:
                    ShowResolution();
                    break;
                case ScreenSettingMode.Density:
                    ShowDensity();
                    break;
                default:
                    ShowInfo();
                    break;
            }
        }

        private void ShowResolution()
        {
            densityPanel.Visibility = Visibility.Collapsed;
            resolutionPanel.Visibility = Visibility.Visible;

            hintText.Inlines.Clear();
            AppendHint("输入宽度和高度，范围 ");
            AppendHint(MinSize + " ~ " + MaxSize, true);
            AppendHint(" 像素。");
            AppendHintLineBreak();
            AppendHint(string.IsNullOrWhiteSpace(_deviceName) ? "设备" : _deviceName, true);
            AppendHint(" 当前：");
            AppendHint(Describe(_currentValue), true);
            AppendHint("。");
            AppendHintLineBreak();
            AppendHint("重启设备后仍然生效。");

            FillResolution(_currentValue);
            widthInput.Focus();
            widthInput.SelectAll();
        }

        private void ShowDensity()
        {
            resolutionPanel.Visibility = Visibility.Collapsed;
            densityPanel.Visibility = Visibility.Visible;

            hintText.Inlines.Clear();
            AppendHint("输入 DPI，范围 ");
            AppendHint(MinDensity + " ~ " + MaxDensity, true);
            AppendHint("。");
            AppendHintLineBreak();
            AppendHint(string.IsNullOrWhiteSpace(_deviceName) ? "设备" : _deviceName, true);
            AppendHint(" 当前：");
            AppendHint(Describe(_currentValue), true);
            AppendHint("。");
            AppendHintLineBreak();
            AppendHint("修改后系统界面会重启，屏幕会短暂闪烁。");

            densityInput.Text = _currentValue ?? string.Empty;
            densityInput.Focus();
            densityInput.SelectAll();
        }

        private void ShowInfo()
        {
            resolutionPanel.Visibility = Visibility.Collapsed;
            densityPanel.Visibility = Visibility.Collapsed;

            // 只读展示：去掉确定按钮，只留关闭
            okButton.Visibility = Visibility.Collapsed;
            cancelButton.Content = "关闭";

            // 没有输入区时，卡片自身的下边距会和容器下边距叠加，导致上下不对称
            hintBorder.Margin = new Thickness(0);

            RenderInfo(_info ?? new ScreenInfo());
        }

        /// <summary>渲染信息正文；设置成功后刷新时复用同一段逻辑。</summary>
        private void RenderInfo(ScreenInfo info)
        {
            hintText.Inlines.Clear();

            AppendHint("设备：");
            AppendHint(string.IsNullOrWhiteSpace(_deviceName) ? "未知" : _deviceName, true);
            AppendHintLineBreak();

            AppendHint("物理分辨率：");
            AppendHint(DescribeSize(info.PhysicalSize), true);
            AppendHintLineBreak();

            AppendHint("当前分辨率：");
            AppendHint(DescribeSize(info.CurrentSize), true);
            if (!string.IsNullOrEmpty(info.OverrideSize))
            {
                AppendHint("（已覆盖）");
            }
            AppendHintLineBreak();

            AppendHint("物理密度：");
            AppendHint(DescribeDensity(info.PhysicalDensity), true);
            AppendHintLineBreak();

            AppendHint("当前密度：");
            AppendHint(DescribeDensity(info.CurrentDensity), true);
            if (!string.IsNullOrEmpty(info.OverrideDensity))
            {
                AppendHint("（已覆盖）");
            }
        }

        private static string Describe(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? "未知" : value;
        }

        private static string DescribeSize(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "未知";
            }

            string[] parts = value.Split(new[] { 'x', 'X' });
            return parts.Length == 2 ? parts[0].Trim() + " × " + parts[1].Trim() : value;
        }

        private static string DescribeDensity(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? "未知" : value + " dpi";
        }

        /// <summary>提示区追加一段文字：普通内容灰色，关键值用蓝色加粗。</summary>
        private void AppendHint(string text, bool highlight = false)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            hintText.Inlines.Add(new Run(text)
            {
                Foreground = highlight ? HighlightBrush : HintBrush,
                FontWeight = highlight ? FontWeights.SemiBold : FontWeights.Normal
            });
        }

        private void AppendHintLineBreak()
        {
            hintText.Inlines.Add(new LineBreak());
        }

        /// <summary>把 “720x1560” 拆到两个输入框，方便在现有值上微调。</summary>
        private void FillResolution(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            string[] parts = value.Split(new[] { 'x', 'X' });
            if (parts.Length != 2)
            {
                return;
            }

            widthInput.Text = parts[0].Trim();
            heightInput.Text = parts[1].Trim();
        }

        /// <summary>无边框窗口的自绘标题栏：按住空白处拖动窗口。</summary>
        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed)
            {
                return;
            }

            try
            {
                DragMove();
            }
            catch
            {
                // 鼠标已经松开时 DragMove 会抛异常，忽略即可
            }
        }

        private void okButton_Click(object sender, RoutedEventArgs e)
        {
            if (_mode == ScreenSettingMode.Resolution)
            {
                int width;
                if (!TryParseRange(widthInput.Text, MinSize, MaxSize, out width))
                {
                    ShowError("宽度必须是 " + MinSize + " ~ " + MaxSize + " 之间的整数。");
                    widthInput.Focus();
                    return;
                }

                int height;
                if (!TryParseRange(heightInput.Text, MinSize, MaxSize, out height))
                {
                    ShowError("高度必须是 " + MinSize + " ~ " + MaxSize + " 之间的整数。");
                    heightInput.Focus();
                    return;
                }

                Result = width + "x" + height;
            }
            else
            {
                int density;
                if (!TryParseRange(densityInput.Text, MinDensity, MaxDensity, out density))
                {
                    ShowError("DPI 必须是 " + MinDensity + " ~ " + MaxDensity + " 之间的整数。");
                    densityInput.Focus();
                    return;
                }

                Result = density.ToString();
            }

            // 非模态窗口不能设置 DialogResult，结果交给调用方的订阅者
            Action<string> handler = Confirmed;
            if (handler != null)
            {
                handler(Result);
            }
            Close();
        }

        private void cancelButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        /// <summary>标题栏关闭按钮：与「取消」等价。</summary>
        private void closeButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        /// <summary>无边框窗口没有系统按钮：Esc 关闭窗口。</summary>
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        }

        private static bool TryParseRange(string text, int min, int max, out int value)
        {
            value = 0;
            if (!int.TryParse((text ?? string.Empty).Trim(), out value))
            {
                return false;
            }
            return value >= min && value <= max;
        }

        private void input_TextChanged(object sender, TextChangedEventArgs e)
        {
            HideError();
        }

        private void ShowError(string text)
        {
            errorText.Text = text;
            errorText.Visibility = Visibility.Visible;
        }

        private void HideError()
        {
            if (errorText == null)
            {
                return;
            }
            errorText.Text = string.Empty;
            errorText.Visibility = Visibility.Collapsed;
        }

        /// <summary>只接受数字，避免出现 “10a80” 这类无效输入。</summary>
        private void numberInput_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            foreach (char c in e.Text)
            {
                if (!char.IsDigit(c))
                {
                    e.Handled = true;
                    return;
                }
            }
        }

        /// <summary>粘贴同样只放行纯数字内容。</summary>
        private void numberInput_Pasting(object sender, DataObjectPastingEventArgs e)
        {
            if (!e.DataObject.GetDataPresent(DataFormats.Text))
            {
                e.CancelCommand();
                return;
            }

            string text = e.DataObject.GetData(DataFormats.Text) as string;
            if (string.IsNullOrEmpty(text))
            {
                e.CancelCommand();
                return;
            }

            foreach (char c in text)
            {
                if (!char.IsDigit(c))
                {
                    e.CancelCommand();
                    return;
                }
            }
        }
    }
}
