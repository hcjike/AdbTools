using System;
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
        private readonly string _currentValue;
        private readonly ScreenInfo _info;

        /// <summary>设置分辨率 / 设置 DPI：带一个用于预填的当前值。</summary>
        public ScreenSettingWindow(ScreenSettingMode mode, string deviceName, string currentValue)
        {
            InitializeComponent();

            _mode = mode;
            _deviceName = deviceName;
            _currentValue = currentValue;

            Title = mode == ScreenSettingMode.Resolution ? "设置分辨率" : "设置 DPI";
        }

        /// <summary>查看显示信息：只读展示，不提供输入。</summary>
        public ScreenSettingWindow(string deviceName, ScreenInfo info)
        {
            InitializeComponent();

            _mode = ScreenSettingMode.Info;
            _deviceName = deviceName;
            _info = info;

            Title = "显示信息";
        }

        /// <summary>用户确认后的输入结果：分辨率形如 <c>1080x1920</c>，DPI 为纯数字。</summary>
        public string Result { get; private set; }

        private static Brush CreateBrush(byte r, byte g, byte b)
        {
            SolidColorBrush brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            titleText.Text = Title;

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

            ScreenInfo info = _info ?? new ScreenInfo();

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

            DialogResult = true;
            Close();
        }

        private void cancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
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
