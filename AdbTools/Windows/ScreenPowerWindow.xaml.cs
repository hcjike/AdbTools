using AdbTools.Common;
using AdbTools.bean;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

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

        /// <summary>固定旋转角度索引：0=0°，1=90°，2=180°，3=270°。</summary>
        public int UserRotation { get; set; }

        /// <summary>是否开启充电保持常亮（stay_on_while_plugged_in 非 0）。</summary>
        public bool StayOn { get; set; }

        /// <summary>读取这些设置，各值用独立标记，避免某项为空时错位。</summary>
        public static string BuildCommand(string adbPath, string serialArg)
        {
            const string script =
                "echo @@BR; settings get system screen_brightness"
                + "; echo @@BM; settings get system screen_brightness_mode"
                + "; echo @@TO; settings get system screen_off_timeout"
                + "; echo @@AR; settings get system accelerometer_rotation"
                + "; echo @@UR; settings get system user_rotation"
                + "; echo @@SO; settings get global stay_on_while_plugged_in";

            return adbPath + " -s " + serialArg + " shell \"" + script + "\"";
        }

        public static ScreenPowerState Parse(string output)
        {
            ScreenPowerState state = new ScreenPowerState
            {
                Brightness = 128,
                AutoBrightness = false,
                TimeoutMs = 60000,
                AutoRotate = true,
                UserRotation = 0,
                StayOn = false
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

            int rotation;
            if (values.TryGetValue("UR", out string ur) && int.TryParse(ur, out rotation) && rotation >= 0 && rotation <= 3)
            {
                state.UserRotation = rotation;
            }

            string stayOn;
            int stayOnValue;
            state.StayOn = values.TryGetValue("SO", out stayOn)
                && int.TryParse(stayOn.Trim(), out stayOnValue)
                && stayOnValue > 0;

            return state;
        }
    }

    /// <summary>
    /// 屏幕与电源设置窗口：亮度、休眠时间、自动旋转、固定角度、保持常亮、一键息屏与唤醒都在一个窗口内，
    /// 修改立即写入设备。亮度连续调节时只更新界面进度，停止操作满静置间隔后下发一次最终值，滑块松手立即下发。
    /// </summary>
    public partial class ScreenPowerWindow : Window
    {
        /// <summary>亮度连续调节时先在界面更新进度，停止操作后等待这个静置时间再下发最终值（毫秒）。</summary>
        private const int BrightnessDebounceMs = 300;

        private sealed class ScreenCommand
        {
            public string ActionName { get; set; }
            public string CoalesceKey { get; set; }
            public string[] Commands { get; set; }
            public string SuccessText { get; set; }
            public string FailTip { get; set; }
            public bool IgnoreError { get; set; }
            public Action OnSuccess { get; set; }
            public Action OnFailure { get; set; }
        }

        private static readonly Brush ToastErrorBrush = CreateBrush(0xB9, 0x1C, 0x1C);

        private static readonly Dictionary<string, ScreenPowerWindow> openWindows =
            new Dictionary<string, ScreenPowerWindow>();

        private readonly string _adbPath;
        private readonly string _serialArg;

        /// <summary>标题栏设备图标的数据源：设备类型轮廓与 ROOT 角标取自该设备。</summary>
        public Device DeviceBadge { get; set; }
        private readonly string _deviceName;
        private readonly string _deviceKey;
        private readonly DispatcherTimer _brightnessTimer;
        private readonly DispatcherTimer _toastTimer;
        private readonly DispatcherTimer _busyTimer;
        private readonly Queue<ScreenCommand> _queue = new Queue<ScreenCommand>();
        private ScreenPowerState _state;
        private bool _suppressEvents;
        private bool _loaded;
        private bool _running;
        private bool _busySpinnerRunning;
        private bool _closed;
        private string _busyAction;

        /// <summary>强制固定旋转方向开关，默认关闭，只在用户主动勾选时下发给系统。</summary>
        private bool _fixedRotation;
        private int? _pendingBrightness;

        public ScreenPowerWindow(string adbPath, string serialArg, string deviceName,
            ScreenPowerState state, string deviceKey, Device device = null)
        {
            InitializeComponent();

            DeviceBadge = device;
            _adbPath = adbPath ?? string.Empty;
            _serialArg = serialArg ?? "\"\"";
            _deviceName = deviceName;
            _deviceKey = string.IsNullOrEmpty(deviceKey) ? "unknown" : deviceKey;
            _state = state ?? new ScreenPowerState();

            subtitleText.Text = string.IsNullOrWhiteSpace(_deviceName)
                ? _serialArg.Trim('"')
                : _deviceName;

            _brightnessTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(BrightnessDebounceMs)
            };
            _brightnessTimer.Tick += brightnessTimer_Tick;
            _toastTimer = new DispatcherTimer();
            _toastTimer.Tick += toastTimer_Tick;
            _busyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _busyTimer.Tick += busyTimer_Tick;

            // 松开拖动时立即补发最终值，不等节流计时器
            brightnessSlider.AddHandler(Thumb.DragCompletedEvent,
                new DragCompletedEventHandler(brightnessSlider_DragCompleted));

            Closed += (s, e) =>
            {
                _closed = true;
                _brightnessTimer.Stop();
                _toastTimer.Stop();
                _busyTimer.Stop();
            };

            string baseTitle = L.Get("S0470");
            Title = string.IsNullOrEmpty(deviceName) ? baseTitle : baseTitle + " - " + deviceName;
        }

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
            titleText.Text = L.Get("S0470");
            ApplyData(_state);
        }

        /// <summary>把状态填进控件；复用已有窗口时也走这里，重新预填当前值并停止未发出的滑块节流。</summary>
        private void ApplyData(ScreenPowerState state)
        {
            _state = state ?? new ScreenPowerState();
            _brightnessTimer.Stop();
            _pendingBrightness = null;

            _suppressEvents = true;
            try
            {
                // 个别设备的亮度上限大于 255，按当前值放宽，避免滑块被截断
                brightnessSlider.Maximum = Math.Max(255, _state.Brightness);
                brightnessSlider.Value = Math.Max(0, Math.Min(_state.Brightness, brightnessSlider.Maximum));
                autoBrightnessCheck.IsChecked = _state.AutoBrightness;
                SetBrightnessControlsEnabled(!_state.AutoBrightness);
                brightnessValueText.Text = DescribeBrightness(brightnessSlider.Value);

                BuildTimeoutItems(_state.TimeoutMs);
                autoRotateCheck.IsChecked = _state.AutoRotate;
                stayOnCheck.IsChecked = _state.StayOn;
                UpdateRotationButtons();
            }
            finally
            {
                _suppressEvents = false;
            }

            _loaded = true;
        }

        private void UpdateRotationButtons()
        {
            rotation0Button.IsChecked = _state.UserRotation == 0;
            rotation90Button.IsChecked = _state.UserRotation == 1;
            rotation180Button.IsChecked = _state.UserRotation == 2;
            rotation270Button.IsChecked = _state.UserRotation == 3;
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
                return L.Get("S2072");
            }
            if (milliseconds < 60000)
            {
                return (milliseconds / 1000) + " " + L.Get("S0654");
            }
            if (milliseconds < 3600000)
            {
                return (milliseconds / 60000) + " " + L.Get("S1738");
            }
            return (milliseconds / 3600000) + " " + L.Get("S2073");
        }

        private string DescribeBrightness(double value)
        {
            double max = brightnessSlider.Maximum <= 0 ? 255 : brightnessSlider.Maximum;
            int percent = (int)Math.Round(value * 100 / max);
            return percent + "%";
        }

        private string ShellCommand(string script)
        {
            return _adbPath + " -s " + _serialArg + " shell \"" + script + "\"";
        }

        // ---------- 亮度：拖动时节流，松手立即发送最终值 ----------

        /// <summary>自动亮度开启时，滑块与两侧步进按钮一起禁用。</summary>
        private void SetBrightnessControlsEnabled(bool enabled)
        {
            brightnessSlider.IsEnabled = enabled;
            brightnessDownButton.IsEnabled = enabled;
            brightnessUpButton.IsEnabled = enabled;
        }

        private void brightnessDownButton_Click(object sender, RoutedEventArgs e)
        {
            StepBrightness(-1);
        }

        private void brightnessUpButton_Click(object sender, RoutedEventArgs e)
        {
            StepBrightness(1);
        }

        /// <summary>精细调节亮度，步长 1；改动仍走滑块的节流下发逻辑。</summary>
        private void StepBrightness(int delta)
        {
            if (!_loaded || _suppressEvents || autoBrightnessCheck.IsChecked == true)
            {
                return;
            }

            double current = Math.Round(brightnessSlider.Value);
            double target = Math.Max(brightnessSlider.Minimum, Math.Min(brightnessSlider.Maximum, current + delta));
            if (Math.Abs(target - brightnessSlider.Value) < 0.001)
            {
                return;
            }

            brightnessSlider.Value = target;
        }

        private void brightnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (brightnessValueText != null)
            {
                brightnessValueText.Text = DescribeBrightness(e.NewValue);
            }

            if (_suppressEvents || !_loaded || autoBrightnessCheck.IsChecked == true)
            {
                return;
            }

            int value = (int)Math.Round(e.NewValue);
            if (value < 0) value = 0;

            if (value == _state.Brightness)
            {
                // 又调回设备当前值，取消待下发的旧值即可
                _brightnessTimer.Stop();
                _pendingBrightness = null;
                return;
            }

            _pendingBrightness = value;

            // 防抖：连续拖动或连续点击期间只更新时间（和进度显示），
            // 每次变化都重置计时器，停止操作满一个静置间隔后才下发最终值
            _brightnessTimer.Stop();
            _brightnessTimer.Interval = TimeSpan.FromMilliseconds(BrightnessDebounceMs);
            _brightnessTimer.Start();
        }

        private void brightnessTimer_Tick(object sender, EventArgs e)
        {
            _brightnessTimer.Stop();
            FlushPendingBrightness();
        }

        private void brightnessSlider_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            _brightnessTimer.Stop();
            FlushPendingBrightness();
        }

        private void FlushPendingBrightness()
        {
            if (!_pendingBrightness.HasValue)
            {
                return;
            }

            int value = _pendingBrightness.Value;
            _pendingBrightness = null;
            if (value == _state.Brightness)
            {
                return;
            }

            _state.Brightness = value;

            Enqueue(new ScreenCommand
            {
                ActionName = L.Get("S2516"),
                CoalesceKey = "brightness",
                Commands = new[]
                {
                    ShellCommand("settings put system screen_brightness "
                        + value.ToString(CultureInfo.InvariantCulture))
                },
                SuccessText = L.Get("S2517") + " " + DescribeBrightness(value),
                FailTip = L.Get("S2518")
            });
        }

        // ---------- 其它开关与操作：立即下发 ----------

        private void autoBrightnessCheck_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || !_loaded)
            {
                return;
            }

            bool enabled = autoBrightnessCheck.IsChecked == true;
            SetBrightnessControlsEnabled(!enabled);
            if (enabled == _state.AutoBrightness)
            {
                return;
            }

            _state.AutoBrightness = enabled;

            // 切换模式时丢弃尚未下发的滑块调节，避免节流计时器随后把旧值写回去
            _brightnessTimer.Stop();
            _pendingBrightness = null;

            if (!enabled)
            {
                // 自动亮度期间系统会自行改写 screen_brightness，
                // 关闭时把滑块当前值一并写回，让设备亮度回到进度条所设定的数值
                int value = ClampBrightness(brightnessSlider.Value);
                _state.Brightness = value;
                Enqueue(new ScreenCommand
                {
                    ActionName = L.Get("S2519"),
                    CoalesceKey = "autoBrightness",
                    Commands = new[]
                    {
                        ShellCommand("settings put system screen_brightness_mode 0; "
                            + "settings put system screen_brightness "
                            + value.ToString(CultureInfo.InvariantCulture))
                    },
                    SuccessText = L.Get("S2520") + " " + DescribeBrightness(value),
                    FailTip = L.Get("S2518")
                });
                return;
            }

            Enqueue(new ScreenCommand
            {
                ActionName = L.Get("S2521"),
                CoalesceKey = "autoBrightness",
                Commands = new[]
                {
                    ShellCommand("settings put system screen_brightness_mode 1")
                },
                SuccessText = L.Get("S2522"),
                FailTip = L.Get("S2518")
            });
        }

        /// <summary>把滑块数值规整为可下发的亮度整数。</summary>
        private int ClampBrightness(double value)
        {
            int rounded = (int)Math.Round(value);
            int max = (int)Math.Round(brightnessSlider.Maximum);
            if (rounded < 0) return 0;
            return rounded > max ? max : rounded;
        }

        private void timeoutBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressEvents || !_loaded)
            {
                return;
            }

            long timeout;
            if (!TryGetSelectedTimeout(out timeout) || timeout == _state.TimeoutMs)
            {
                return;
            }

            _state.TimeoutMs = timeout;
            Enqueue(new ScreenCommand
            {
                ActionName = L.Get("S2523"),
                CoalesceKey = "timeout",
                Commands = new[]
                {
                    ShellCommand("settings put system screen_off_timeout "
                        + timeout.ToString(CultureInfo.InvariantCulture))
                },
                SuccessText = L.Get("S2524") + " " + DescribeTimeout(timeout),
                FailTip = L.Get("S2518")
            });
        }

        private bool TryGetSelectedTimeout(out long timeout)
        {
            timeout = 0;
            ComboBoxItem selected = timeoutBox.SelectedItem as ComboBoxItem;
            return selected != null && long.TryParse(selected.Tag as string, out timeout);
        }

        private void autoRotateCheck_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || !_loaded)
            {
                return;
            }

            bool enabled = autoRotateCheck.IsChecked == true;
            if (enabled == _state.AutoRotate)
            {
                return;
            }

            _state.AutoRotate = enabled;
            if (enabled)
            {
                // 允许自动旋转时解除此前可能残留的强制固定，并把角度同步回 0，
                // 否则桌面等固定方向界面仍会被按旧角度锁住。
                _state.UserRotation = 0;
                _fixedRotation = false;
                fixedRotationCheck.IsChecked = false;
                UpdateRotationButtons();
                EnqueueFixedRotation(false, true);
            }

            Enqueue(new ScreenCommand
            {
                ActionName = enabled ? L.Get("S2525") : L.Get("S2526"),
                CoalesceKey = "autoRotate",
                Commands = new[]
                {
                    ShellCommand(enabled
                        ? "settings put system user_rotation 0; settings put system accelerometer_rotation 1"
                        : "settings put system accelerometer_rotation 0")
                },
                SuccessText = enabled ? L.Get("S2527") : L.Get("S2528"),
                FailTip = L.Get("S2518")
            });
        }

        private void rotationButton_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || !_loaded)
            {
                return;
            }

            RadioButton button = sender as RadioButton;
            int index;
            if (button == null || !int.TryParse(button.Tag as string, out index) || index < 0 || index > 3)
            {
                return;
            }

            // 即使点的是当前已选中的角度也重新下发一次，确保 settings 里的偏好值落盘。
            _state.UserRotation = index;
            _state.AutoRotate = false;
            if (autoRotateCheck.IsChecked == true)
            {
                autoRotateCheck.IsChecked = false;
            }
            UpdateRotationButtons();

            // 强制固定只在开关打开时下发；开关关闭时顺带解除旧版本可能残留的固定状态。
            EnqueueFixedRotation(_fixedRotation, !_fixedRotation);
            Enqueue(new ScreenCommand
            {
                ActionName = L.Get("S2529"),
                CoalesceKey = "rotation",
                Commands = new[]
                {
                    ShellCommand("settings put system accelerometer_rotation 0; settings put system user_rotation "
                        + index.ToString(CultureInfo.InvariantCulture))
                },
                SuccessText = L.Get("S2530") + " " + (index * 90) + "°",
                FailTip = L.Get("S2518")
            });
        }

        private void fixedRotationCheck_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || !_loaded)
            {
                return;
            }

            bool enabled = fixedRotationCheck.IsChecked == true;
            if (enabled == _fixedRotation)
            {
                return;
            }

            _fixedRotation = enabled;
            if (enabled)
            {
                // 强制固定以 user_rotation 生效为前提：先关闭自动旋转并把当前角度落盘。
                _state.AutoRotate = false;
                autoRotateCheck.IsChecked = false;
                Enqueue(new ScreenCommand
                {
                    ActionName = L.Get("S2529"),
                    CoalesceKey = "rotation",
                    Commands = new[]
                    {
                        ShellCommand("settings put system accelerometer_rotation 0; settings put system user_rotation "
                            + _state.UserRotation.ToString(CultureInfo.InvariantCulture))
                    },
                    SuccessText = L.Get("S2530") + " " + (_state.UserRotation * 90) + "°",
                    FailTip = L.Get("S2518")
                });
            }

            EnqueueFixedRotation(enabled, !enabled, !enabled);
        }

        /// <summary>
        /// 下发 fixed-to-user-rotation 开关：开启后所有窗口按用户旋转角度强制显示，
        /// 关闭时只保留系统旋转偏好锁定；老系统不支持该命令时静默失败，不影响旋转角度写入。
        /// 注意命令里不能带重定向或 ||，cmd.exe 通过标准输入执行时会误解析这些符号。
        /// </summary>
        private void EnqueueFixedRotation(bool enabled, bool ignoreError, bool showSuccess = false)
        {
            Enqueue(new ScreenCommand
            {
                ActionName = enabled ? L.Get("S2531") : L.Get("S2532"),
                CoalesceKey = "fixedRotation",
                Commands = new[]
                {
                    ShellCommand("wm fixed-to-user-rotation " + (enabled ? "enabled" : "disabled"))
                },
                SuccessText = enabled ? L.Get("S2533") : (showSuccess ? L.Get("S2611") : null),
                FailTip = L.Get("S2534"),
                IgnoreError = ignoreError
            });
        }

        private void stayOnCheck_Click(object sender, RoutedEventArgs e)
        {
            if (_suppressEvents || !_loaded)
            {
                return;
            }

            bool enabled = stayOnCheck.IsChecked == true;
            if (enabled == _state.StayOn)
            {
                return;
            }

            _state.StayOn = enabled;
            Enqueue(new ScreenCommand
            {
                ActionName = enabled ? L.Get("S2535") : L.Get("S2536"),
                CoalesceKey = "stayOn",
                Commands = new[]
                {
                    ShellCommand("svc power stayon " + (enabled ? "true" : "false"))
                },
                SuccessText = enabled ? L.Get("S2537") : L.Get("S2538"),
                FailTip = L.Get("S2403")
            });
        }

        private void sleepButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;

            Enqueue(new ScreenCommand
            {
                ActionName = L.Get("S0623"),
                Commands = new[] { ShellCommand("input keyevent 223") },
                SuccessText = L.Get("S2539"),
                FailTip = L.Get("S2403")
            });
        }

        private void wakeButton_Click(object sender, RoutedEventArgs e)
        {
            if (!_loaded) return;

            Enqueue(new ScreenCommand
            {
                ActionName = L.Get("S0625"),
                Commands = new[] { ShellCommand("input keyevent 224") },
                SuccessText = L.Get("S2540"),
                FailTip = L.Get("S2403")
            });
        }

        // ---------- 恢复默认 ----------

        private void resetButton_Click(object sender, RoutedEventArgs e)
        {
            if (!Dialogs.Confirm(L.Get("S2541"),
                L.Get("S0007"), this, L.Get("S0409"), icon: MessageBoxImage.Question))
            {
                return;
            }

            _brightnessTimer.Stop();
            _pendingBrightness = null;
            contentPanel.IsEnabled = false;
            resetButton.IsEnabled = false;
            ShowToast(L.Get("S2015"));

            _fixedRotation = false;
            fixedRotationCheck.IsChecked = false;
            EnqueueFixedRotation(false, true);
            // 所有删除合成一条设备端 shell 脚本：多条命令写进同一个 cmd 标准输入时，
            // 前一条 adb 还在执行就可能吞掉后续行，曾导致恢复默认只执行一部分。
            Enqueue(new ScreenCommand
            {
                ActionName = L.Get("S2016"),
                Commands = new[]
                {
                    ShellCommand("settings delete system screen_brightness; "
                        + "settings delete system screen_brightness_mode; "
                        + "settings delete system screen_off_timeout; "
                        + "settings delete system accelerometer_rotation; "
                        + "settings delete system user_rotation; "
                        + "settings delete global stay_on_while_plugged_in")
                },
                FailTip = L.Get("S2403"),
                OnSuccess = () =>
                {
                    ShowToast(L.Get("S2017"));
                    ReloadStateAfterReset();
                },
                OnFailure = () =>
                {
                    if (!_closed)
                    {
                        contentPanel.IsEnabled = true;
                        resetButton.IsEnabled = true;
                    }
                }
            });
        }

        private void ReloadStateAfterReset()
        {
            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { ScreenPowerState.BuildCommand(_adbPath, _serialArg) },
                result =>
                {
                    if (_closed) return;
                    ApplyData(ScreenPowerState.Parse(result));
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

        private void Enqueue(ScreenCommand command)
        {
            if (command == null || _closed)
            {
                return;
            }

            ScheduleBusy();

            if (!string.IsNullOrEmpty(command.CoalesceKey))
            {
                foreach (ScreenCommand queued in _queue)
                {
                    if (queued.CoalesceKey != command.CoalesceKey)
                    {
                        continue;
                    }

                    // 同类命令还在排队时直接覆盖成最新值，避免慢设备上堆积过期操作
                    queued.ActionName = command.ActionName;
                    queued.Commands = command.Commands;
                    queued.SuccessText = command.SuccessText;
                    queued.FailTip = command.FailTip;
                    queued.IgnoreError = command.IgnoreError;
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
            ScreenCommand item = _queue.Dequeue();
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
                        item.OnFailure();
                    }
                    else if (!item.IgnoreError)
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
            foreach (ScreenCommand queued in _queue)
            {
                if (shown >= 5) break;
                lines.Add("· " + queued.ActionName);
                shown++;
            }
            if (_queue.Count > 5) lines.Add("… +" + (_queue.Count - 5));
            busyIndicator.ToolTip = lines.Count > 0 ? string.Join(Environment.NewLine, lines) : null;
        }

        // ---------- 窗口内轻提示 ----------

        /// <summary>
        /// 与其它窗口统一的窗口内提示：成功为蓝底白字，失败为白底深红字；
        /// 文字自动换行不截断，底部居中浮在按钮区上方，几秒后自动收起。
        /// </summary>
        private void ShowToast(string text, bool error = false, string detail = null)
        {
            if (_closed || toastTip == null || string.IsNullOrWhiteSpace(text))
            {
                return;
            }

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
            _brightnessTimer.Stop();
            _toastTimer.Stop();
            _busyTimer.Stop();
            FlushPendingBrightness();
        }

        private void closeButton_Click(object sender, RoutedEventArgs e)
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

    }
}
