using AdbTools.Common;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace AdbTools.Windows
{
    /// <summary>设备当前的屏幕与电源相关设置（均来自设备端的 settings / wm）。</summary>
    public sealed class ScreenPowerState
    {
        public const long NeverTimeout = 2147483647L;

        /// <summary>当前亮度原始值（多数设备 0～255）。</summary>
        public int Brightness { get; set; }

        /// <summary>是否自动亮度。</summary>
        public bool AutoBrightness { get; set; }

        /// <summary>休眠超时（毫秒），int.MaxValue 表示永不熄屏。</summary>
        public long TimeoutMs { get; set; }

        /// <summary>是否允许自动旋转。</summary>
        public bool AutoRotate { get; set; }

        /// <summary>读取三项设置，各值用独立标记，避免某项为空时错位。</summary>
        public static string BuildCommand(string adbPath, string serialArg)
        {
            const string script =
                "echo @@BR; settings get system screen_brightness"
                + "; echo @@BM; settings get system screen_brightness_mode"
                + "; echo @@TO; settings get system screen_off_timeout"
                + "; echo @@AR; settings get system accelerometer_rotation";

            return adbPath + " -s " + serialArg + " shell \"" + script + "\"";
        }

        public static ScreenPowerState Parse(string output)
        {
            ScreenPowerState state = new ScreenPowerState
            {
                Brightness = 128,
                AutoBrightness = false,
                TimeoutMs = 60000,
                AutoRotate = true
            };

            if (string.IsNullOrWhiteSpace(output))
            {
                return state;
            }

            Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.Ordinal);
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

                if (section != null)
                {
                    values[section] = line;
                }
            }

            int brightness;
            if (values.TryGetValue("BR", out string br) && int.TryParse(br, out brightness) && brightness >= 0)
            {
                state.Brightness = brightness;
            }

            string mode;
            state.AutoBrightness = values.TryGetValue("BM", out mode) && mode.Trim() == "1";

            long timeout;
            if (values.TryGetValue("TO", out string to) && long.TryParse(to, out timeout) && timeout > 0)
            {
                state.TimeoutMs = timeout;
            }

            string rotate;
            state.AutoRotate = !values.TryGetValue("AR", out rotate) || rotate.Trim() != "0";
            return state;
        }
    }

    /// <summary>用户确认后的修改结果：由调用方比较当前值，只下发真正改动过的项。</summary>
    public sealed class ScreenPowerResult
    {
        public int Brightness { get; set; }

        public bool AutoBrightness { get; set; }

        public long TimeoutMs { get; set; }

        public bool AutoRotate { get; set; }
    }

    /// <summary>
    /// 屏幕与电源设置窗口：亮度、休眠时间、自动旋转三项同窗编辑，只负责取值与校验，
    /// 实际下发由调用方完成。与分辨率 / DPI 的「显示设置」窗口互补。
    /// </summary>
    public partial class ScreenPowerWindow : Window
    {
        private static readonly Brush HintBrush = CreateBrush(0x1F, 0x29, 0x37);
        private static readonly Brush HighlightBrush = CreateBrush(0x1D, 0x4E, 0xD8);

        private static readonly Dictionary<string, ScreenPowerWindow> openWindows =
            new Dictionary<string, ScreenPowerWindow>();

        private readonly string _deviceName;
        private readonly string _deviceKey;
        private ScreenPowerState _state;

        public ScreenPowerWindow(string deviceName, ScreenPowerState state, string deviceKey)
        {
            InitializeComponent();

            _deviceName = deviceName;
            _deviceKey = string.IsNullOrEmpty(deviceKey) ? "unknown" : deviceKey;
            _state = state ?? new ScreenPowerState();

            string baseTitle = "屏幕与电源";
            Title = string.IsNullOrEmpty(deviceName) ? baseTitle : baseTitle + " - " + deviceName;
        }

        /// <summary>用户点「确定」时给出修改结果。</summary>
        public event Action<ScreenPowerResult> Confirmed;

        /// <summary>用户点「恢复默认」时触发：由调用方删除这三项的系统覆盖值。</summary>
        public event Action ResetRequested;

        public static void ShowSingle(ScreenPowerWindow window)
        {
            if (window == null)
            {
                return;
            }

            ScreenPowerWindow previous;
            if (openWindows.TryGetValue(window._deviceKey, out previous) && previous != null && previous.IsVisible)
            {
                BringToFront(previous);
                previous.ApplyData(window._state);
                return;
            }

            if (previous != null)
            {
                openWindows.Remove(window._deviceKey);
            }

            openWindows[window._deviceKey] = window;
            window.Closed += (s, e) =>
            {
                ScreenPowerWindow current;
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
            if (openWindows.Count == 0)
            {
                return;
            }

            List<ScreenPowerWindow> windows = new List<ScreenPowerWindow>(openWindows.Values);
            openWindows.Clear();

            foreach (ScreenPowerWindow window in windows)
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
            titleText.Text = "屏幕与电源";
            ApplyData(_state);
        }

        /// <summary>把状态填进控件；复用已有窗口时也走这里，重新预填当前值。</summary>
        private void ApplyData(ScreenPowerState state)
        {
            _state = state ?? new ScreenPowerState();

            // 个别设备的亮度上限大于 255，按当前值放宽，避免滑块被截断
            brightnessSlider.Maximum = Math.Max(255, _state.Brightness);
            brightnessSlider.Value = Math.Max(0, Math.Min(_state.Brightness, brightnessSlider.Maximum));
            autoBrightnessCheck.IsChecked = _state.AutoBrightness;
            brightnessSlider.IsEnabled = !_state.AutoBrightness;
            brightnessValueText.Text = DescribeBrightness(brightnessSlider.Value);

            BuildTimeoutItems(_state.TimeoutMs);
            autoRotateCheck.IsChecked = _state.AutoRotate;

            hintText.Inlines.Clear();
            AppendHint("当前设备：");
            AppendHint(string.IsNullOrWhiteSpace(_deviceName) ? "未知" : _deviceName, true);
            AppendHintLineBreak();
            AppendHint("这三项写入设备的系统设置，重启后仍然生效；「恢复默认」会删除覆盖值。");
        }

        /// <summary>休眠时间候选项；当前值不在列表里时补一条，避免下拉框显示空白。</summary>
        private void BuildTimeoutItems(long currentMs)
        {
            timeoutBox.Items.Clear();

            long[] options =
            {
                15000, 30000, 60000, 120000, 300000, 600000, 1800000, ScreenPowerState.NeverTimeout
            };

            bool matched = false;
            foreach (long option in options)
            {
                ComboBoxItem item = new ComboBoxItem
                {
                    Content = DescribeTimeout(option),
                    Tag = option.ToString(CultureInfo.InvariantCulture)
                };
                timeoutBox.Items.Add(item);
                if (option == currentMs) matched = true;
            }

            if (!matched)
            {
                timeoutBox.Items.Add(new ComboBoxItem
                {
                    Content = DescribeTimeout(currentMs),
                    Tag = currentMs.ToString(CultureInfo.InvariantCulture)
                });
            }

            foreach (object entry in timeoutBox.Items)
            {
                ComboBoxItem item = entry as ComboBoxItem;
                if (item != null && (string)item.Tag == currentMs.ToString(CultureInfo.InvariantCulture))
                {
                    timeoutBox.SelectedItem = item;
                    break;
                }
            }

            if (timeoutBox.SelectedItem == null && timeoutBox.Items.Count > 0)
            {
                timeoutBox.SelectedIndex = 0;
            }
        }

        private static string DescribeTimeout(long milliseconds)
        {
            if (milliseconds >= ScreenPowerState.NeverTimeout)
            {
                return "永不熄屏";
            }
            if (milliseconds < 60000)
            {
                return (milliseconds / 1000) + " 秒";
            }
            if (milliseconds < 3600000)
            {
                return (milliseconds / 60000) + " 分钟";
            }
            return (milliseconds / 3600000) + " 小时";
        }

        private string DescribeBrightness(double value)
        {
            double max = brightnessSlider.Maximum <= 0 ? 255 : brightnessSlider.Maximum;
            int percent = (int)Math.Round(value * 100 / max);
            return percent + "%";
        }

        private void brightnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (brightnessValueText == null) return;
            brightnessValueText.Text = DescribeBrightness(e.NewValue);
        }

        private void autoBrightnessCheck_Click(object sender, RoutedEventArgs e)
        {
            brightnessSlider.IsEnabled = autoBrightnessCheck.IsChecked != true;
        }

        private void okButton_Click(object sender, RoutedEventArgs e)
        {
            long timeout = _state.TimeoutMs;
            ComboBoxItem selected = timeoutBox.SelectedItem as ComboBoxItem;
            long parsed;
            if (selected != null && long.TryParse(selected.Tag as string, out parsed))
            {
                timeout = parsed;
            }

            ScreenPowerResult result = new ScreenPowerResult
            {
                Brightness = (int)Math.Round(brightnessSlider.Value),
                AutoBrightness = autoBrightnessCheck.IsChecked == true,
                TimeoutMs = timeout,
                AutoRotate = autoRotateCheck.IsChecked == true
            };

            Action<ScreenPowerResult> handler = Confirmed;
            if (handler != null)
            {
                handler(result);
            }
            Close();
        }

        private void resetButton_Click(object sender, RoutedEventArgs e)
        {
            if (!Dialogs.Confirm("确定要恢复屏幕与电源的默认设置吗？三项覆盖值都会被删除。",
                "提示", this, "恢复默认", icon: MessageBoxImage.Question))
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

        private void cancelButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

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
                // 鼠标已经松开时 DragMove 会抛异常，忽略
            }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        }

        private void AppendHint(string text, bool highlight = false)
        {
            if (string.IsNullOrEmpty(text)) return;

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
    }
}
