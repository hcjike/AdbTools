using AdbTools.Common;
using AdbTools.bean;
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace AdbTools.Windows
{
    /// <summary>编辑结果：分辨率形如 <c>1080x1920</c>，DPI 为纯数字。</summary>
    public sealed class ScreenSettingResult
    {
        public string Size { get; set; }

        public string Density { get; set; }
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
    /// 屏幕参数窗口：同一窗口里查看当前物理值 / 覆盖值，并直接修改分辨率与 DPI。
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

        private readonly string _deviceName;

        /// <summary>窗口所属设备标识：同一设备只允许一个窗口，不同设备互不影响。</summary>
        private readonly string _deviceKey;

        /// <summary>当前显示参数：用于提示区展示与输入框预填。</summary>
        private ScreenInfo _info;

        /// <summary>用显示参数预填输入框，并展示当前值与物理值。</summary>
        public ScreenSettingWindow(string deviceName, ScreenInfo info, string deviceKey, Device device = null)
        {
            InitializeComponent();

            DeviceBadge = device;
            _deviceName = deviceName;
            _deviceKey = deviceKey;
            _info = info ?? new ScreenInfo();

            subtitleText.Text = _deviceName ?? string.Empty;

            Title = string.IsNullOrEmpty(deviceName) ? L.Get("S0464") : L.Get("S0940") + " " + deviceName;
        }

        /// <summary>用户确认后的编辑结果：分辨率与 DPI 都带上，未改动由调用方比较后跳过。</summary>
        /// <summary>标题栏设备图标的数据源：设备类型轮廓与 ROOT 角标取自该设备。</summary>
        public Device DeviceBadge { get; set; }

        public ScreenSettingResult Result { get; private set; }

        /// <summary>
        /// 用户点「确定」时触发，参数为编辑结果。
        /// 窗口以非模态 Show 打开，不能用 DialogResult，结果通过这个事件交给调用方。
        /// </summary>
        public event Action<ScreenSettingResult> Confirmed;

        /// <summary>
        /// 用户点「恢复默认」时触发：与菜单里的「恢复默认显示」等价，
        /// 由调用方删除分辨率与 DPI 两项覆盖值。
        /// </summary>
        public event Action ResetRequested;

        /// <summary>
        /// 当前打开的窗口，按设备分别登记：同一台设备最多一个窗口，不同设备互不影响。
        /// </summary>
        private static readonly Dictionary<string, ScreenSettingWindow> openWindows =
            new Dictionary<string, ScreenSettingWindow>();

        /// <summary>去重键：设备标识相同即视为同一台设备。</summary>
        private static string BuildWindowKey(string deviceKey)
        {
            return string.IsNullOrEmpty(deviceKey) ? "unknown" : deviceKey;
        }

        /// <summary>
        /// 以非模态方式打开：不设 Owner，主窗口可以同时操作。
        /// 同一设备只保留一个窗口（重复点菜单时刷新旧窗口），不同设备可以并存；
        /// 多个窗口同时存在时自动错开位置。
        /// </summary>
        public static void ShowSingle(ScreenSettingWindow window)
        {
            if (window == null)
            {
                return;
            }

            string key = BuildWindowKey(window._deviceKey);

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
        /// 复用已有窗口时把新数据搬过来并重新预填。
        /// 这样不必关掉重建，窗口位置与用户手感都保持不变。
        /// </summary>
        private void ApplyData(ScreenSettingWindow source)
        {
            if (source == null)
            {
                return;
            }

            _info = source._info ?? new ScreenInfo();
            ShowEditor();
        }

        /// <summary>按设备查找已打开的显示设置窗口，没有则返回 null。</summary>
        public static ScreenSettingWindow FindOpen(string deviceKey)
        {
            ScreenSettingWindow window;
            if (!openWindows.TryGetValue(BuildWindowKey(deviceKey), out window))
            {
                return null;
            }
            return window != null && window.IsVisible ? window : null;
        }

        /// <summary>设置或恢复默认成功后，用最新参数重新预填已打开的窗口。</summary>
        public void UpdateInfo(ScreenInfo info)
        {
            if (info == null)
            {
                return;
            }

            _info = info;
            ShowEditor();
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
            // 可见标题只显示用途：设备名已在提示区展示，标题里再拼一次会被截断
            titleText.Text = L.Get("S0464");

            // 范围提示写在输入项标题后面，数字与校验共用同一组常量
            string sizeRange = "  " + MinSize + "~" + MaxSize;
            string densityRange = "  " + MinDensity + "~" + MaxDensity;
            widthRangeRun.Text = sizeRange;
            heightRangeRun.Text = sizeRange;
            densityRangeRun.Text = densityRange;

            ShowEditor();
        }

        /// <summary>
        /// 预填当前生效值并展示提示：设备名单独一行，物理值在前、当前值在后各占一行便于对比，
        /// 两条注意事项合在一行，不被拆成一句一行。
        /// 范围提示不在这里重复，已写在各个输入项标题后。
        /// </summary>
        private void ShowEditor()
        {
            hintText.Inlines.Clear();

            AppendHint(L.Get("S0941") + " ");
            AppendHint(DescribeSize(_info.PhysicalSize), true);
            AppendHint(" · ");
            AppendHint(DescribeDensity(_info.PhysicalDensity), true);
            AppendHintLineBreak();

            AppendHint(L.Get("S0942") + " ");
            AppendHint(DescribeSize(_info.CurrentSize), true);
            AppendHint(" · ");
            AppendHint(DescribeDensity(_info.CurrentDensity), true);
            AppendHintLineBreak();

            AppendHint(L.Get("S0943"));

            FillResolution(_info.CurrentSize);
            densityInput.Text = _info.CurrentDensity ?? string.Empty;

            // 从宽度开始改：分辨率是最常调的一项
            widthInput.Focus();
            widthInput.SelectAll();
        }

        private static string DescribeSize(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return L.Get("S0944");
            }

            string[] parts = value.Split(new[] { 'x', 'X' });
            return parts.Length == 2 ? parts[0].Trim() + " × " + parts[1].Trim() : value;
        }

        private static string DescribeDensity(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? L.Get("S0944") : value + " dpi";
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
            widthInput.Text = string.Empty;
            heightInput.Text = string.Empty;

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
            int width;
            int height;
            int density;

            // 三个字段分别校验：不通过的自己描红并挂一行说明，这里不能短路，否则后一个不会提示
            bool sizeOk = FormField.Check(widthInput, TryParseRange(widthInput.Text, MinSize, MaxSize, out width),
                L.Get("S2542") + " " + MinSize + " ~ " + MaxSize + " " + L.Get("S2543"));
            bool heightOk = FormField.Check(heightInput, TryParseRange(heightInput.Text, MinSize, MaxSize, out height),
                L.Get("S2544") + " " + MinSize + " ~ " + MaxSize + " " + L.Get("S2543"));
            bool densityOk = FormField.Check(densityInput, TryParseRange(densityInput.Text, MinDensity, MaxDensity, out density),
                L.Get("S2545") + " " + MinDensity + " ~ " + MaxDensity + " " + L.Get("S2543"));

            if (!sizeOk || !heightOk || !densityOk)
            {
                // 焦点落到第一个出错的位置，方便直接改
                TextBox first = !sizeOk ? widthInput : !heightOk ? heightInput : densityInput;
                first.Focus();
                first.SelectAll();
                return;
            }

            Result = new ScreenSettingResult
            {
                Size = width + "x" + height,
                Density = density.ToString()
            };

            // 非模态窗口不能设置 DialogResult，结果交给调用方的订阅者
            Action<ScreenSettingResult> handler = Confirmed;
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

        /// <summary>
        /// 恢复默认：与菜单里的「恢复默认显示」同一套动作，先本窗确认，再交给调用方下发命令。
        /// 命令执行完当前值会变，窗口直接关闭，避免留在界面上显示旧数据。
        /// </summary>
        private void resetButton_Click(object sender, RoutedEventArgs e)
        {
            if (!Dialogs.Confirm(L.Get("S2546"),
                L.Get("S0007"), this, L.Get("S0409"), icon: MessageBoxImage.Question))
            {
                return;
            }

            Action handler = ResetRequested;
            if (handler != null)
            {
                handler();
            }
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
