using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

using AdbTools.bean;
using AdbTools.Common;

namespace AdbTools.Windows
{
    /// <summary>
    /// 快捷指令：把一条随手写的 adb 命令连同输出放在同一个窗口里，
    /// 省去开外部控制台、再手动拼 -s 与 shell 的步骤。
    /// 三种执行方式覆盖从「只写 shell 命令」到「完整自己写 adb 参数」；
    /// 命令走 <see cref="CmdExecutor"/> 的流式通道，输出边产生边刷新；
    /// 常用命令只是把文本填进输入框，不自动执行，方便先改参数。
    /// </summary>
    public partial class CommandWindow : Window
    {
        private static readonly Brush OkBrush = CreateBrush(0x05, 0x96, 0x69);
        private static readonly Brush ErrorBrush = CreateBrush(0xDC, 0x26, 0x26);
        private static readonly Brush NormalBrush = CreateBrush(0x6B, 0x72, 0x80);
        private static readonly Brush BadgeShellBackground = CreateBrush(0xE8, 0xF1, 0xFE);
        private static readonly Brush BadgeShellForeground = CreateBrush(0x1D, 0x4E, 0xD8);
        private static readonly Brush BadgeAdbBackground = CreateBrush(0xF3, 0xE8, 0xFF);
        private static readonly Brush BadgeAdbForeground = CreateBrush(0x7C, 0x3A, 0xED);
        private static readonly Brush BadgeRawBackground = CreateBrush(0xF1, 0xF5, 0xF9);
        private static readonly Brush BadgeRawForeground = CreateBrush(0x47, 0x55, 0x69);
        private static readonly Brush PresetTextBrush = CreateBrush(0x1F, 0x29, 0x37);

        /// <summary>正确输出：与深色底对比足够的浅灰。</summary>
        private static readonly Brush OutputTextBrush = CreateBrush(0xE5, 0xE7, 0xEB);

        /// <summary>错误输出：偏柔和的红色，长时间盯屏不刺眼。</summary>
        private static readonly Brush OutputErrorBrush = CreateBrush(0xF8, 0x71, 0x71);

        /// <summary>输出上限：超出后从头部丢弃，避免 logcat 这类命令把界面拖慢。</summary>
        private const int MaxOutputChars = 400 * 1024;

        /// <summary>历史记录条数与配置里的分隔符（tab 不会出现在单行命令里）。</summary>
        private const int MaxHistory = 30;
        private const char HistorySeparator = '\t';
        private const string HistoryKey = "COMMAND_HISTORY";

        /// <summary>执行方式，枚举值与 modeBox 的下拉顺序一一对应。</summary>
        private enum CommandMode
        {
            Shell = 0,
            Adb = 1,
            Raw = 2
        }

        /// <summary>常用命令的负载：命令文本与它需要的执行方式。</summary>
        private sealed class PresetData
        {
            public string Command { get; set; }
            public CommandMode Mode { get; set; }
        }

        private readonly string _adbPath;
        private readonly string _serial;
        private readonly string _serialArg;
        private readonly string _deviceName;
        private readonly string _windowKey;
        private readonly List<string> _history = new List<string>();
        private readonly List<Device> _devices = new List<Device>();
        private int _historyIndex = -1;
        private bool _busy;

        /// <summary>纯文本镜像：复制、超长截断与行数统计都以它为准，界面颜色不影响内容。</summary>
        private readonly StringBuilder _plainOutput = new StringBuilder();

        /// <summary>流式输出按行着色，未收到换行的半截内容先留在这里。</summary>
        private readonly StringBuilder _lineBuffer = new StringBuilder();

        private Paragraph _outputParagraph;

        /// <summary>当前最长的一行，用来把文档宽度收紧到刚好容纳，避免永远显示横向滚动条。</summary>
        private string _longestLine = string.Empty;

        private readonly Stopwatch _stopwatch = new Stopwatch();

        private static readonly Dictionary<string, CommandWindow> openWindows =
            new Dictionary<string, CommandWindow>();

        public CommandWindow(string adbPath, string serial, string deviceName,
            IList<Device> devices = null)
        {
            InitializeComponent();

            // 无边框窗口：统一自绘圆角、边缘缩放与最小化 / 最大化，最小尺寸就是默认打开尺寸
            CustomWindowHelper.EnableCustomChrome(this, chromeRoot, chromeContent, titleBar,
                enableResize: true, shadowMargin: 16, cornerRadius: 10);
            CustomWindowHelper.EnableTitleBarDrag(this, titleBar);
            CustomWindowHelper.EnableMinimize(this, windowMinButton);
            CustomWindowHelper.EnableMaximize(this, windowMaxButton, maximizeIcon, restoreIcon);
            CustomWindowHelper.EnableClose(this, windowCloseButton);

            InitOutputDocument();
            _adbPath = adbPath;
            _serial = serial ?? string.Empty;
            _serialArg = Globals.QuoteSerial(_serial);
            _deviceName = string.IsNullOrWhiteSpace(deviceName) ? _serial : deviceName;
            _windowKey = _serial;

            subtitleText.Text = _deviceName + " · " + _serial;
            Title = "快捷指令 - " + _deviceName;

            modeBox.SelectedIndex = (int)CommandMode.Shell;
            BuildDeviceList(devices);
            BuildPresets();
            LoadHistory();
            UpdatePresetHint();
            UpdateStatus("就绪，Ctrl+Enter 执行", NormalBrush);
        }

        /// <summary>同一台设备只保留一个快捷指令窗口，重复打开带到前台。</summary>
        public static void ShowSingle(CommandWindow window)
        {
            if (window == null) return;

            string key = window._windowKey ?? "unknown";

            CommandWindow previous;
            if (openWindows.TryGetValue(key, out previous) && previous != null && previous.IsVisible)
            {
                BringToFront(previous);
                return;
            }

            if (previous != null) openWindows.Remove(key);

            openWindows[key] = window;
            window.Closed += (s, e) =>
            {
                CommandWindow current;
                if (openWindows.TryGetValue(key, out current) && ReferenceEquals(current, window))
                {
                    openWindows.Remove(key);
                }
            };

            window.Show();
        }

        /// <summary>主界面退出时关闭所有已打开的快捷指令窗口。</summary>
        public static void CloseOpen()
        {
            if (openWindows.Count == 0) return;

            List<CommandWindow> windows = new List<CommandWindow>(openWindows.Values);
            openWindows.Clear();
            foreach (CommandWindow window in windows)
            {
                try { window.Close(); } catch { }
            }
        }

        private static void BringToFront(Window window)
        {
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
            window.Topmost = true;
            window.Topmost = false;
            window.Focus();
        }

        /// <summary>
        /// 常用命令：只填输入框不执行，参数类命令可以接着改。
        /// 每条都标注它属于 shell 还是 adb，选中时同时切换执行方式，
        /// 参数与引号处理由执行方式负责。
        /// </summary>
        private void BuildPresets()
        {
            AddPreset("当前界面", "dumpsys activity activities | grep mResumedActivity", CommandMode.Shell);
            AddPreset("当前前台窗口", "dumpsys window | grep mCurrentFocus", CommandMode.Shell);
            AddPreset("屏幕尺寸与密度", "wm size; wm density", CommandMode.Shell);
            AddPreset("电池状态", "dumpsys battery", CommandMode.Shell);
            AddPreset("局域网地址", "ip -f inet addr show", CommandMode.Shell);
            AddPreset("存储占用", "df -h", CommandMode.Shell);
            AddPreset("最近 100 行日志", "logcat -d -t 100", CommandMode.Shell);
            AddPreset("第三方应用", "pm list packages -3", CommandMode.Shell);
            AddPreset("CPU 信息", "cat /proc/cpuinfo | head -n 30", CommandMode.Shell);
            AddPreset("运行时长", "cat /proc/uptime", CommandMode.Shell);
            AddPreset("输入法列表", "ime list -s", CommandMode.Shell);
            AddPreset("Activity 栈顶", "dumpsys activity top -a | head -n 40", CommandMode.Shell);

            AddPreset("安装 APK", "install -r \"D:\\app.apk\"", CommandMode.Adb);
            AddPreset("卸载应用", "uninstall com.example.app", CommandMode.Adb);
            AddPreset("拉取文件", "pull /sdcard/Download/a.txt D:\\temp\\", CommandMode.Adb);
            AddPreset("推送文件", "push D:\\temp\\a.txt /sdcard/Download/", CommandMode.Adb);
            AddPreset("重启设备", "reboot", CommandMode.Adb);

            // 全局命令不针对某台设备，用干净方式只补 adb 路径，避免多设备时被硬加 -s
            AddPreset("查看已连接设备", "devices -l", CommandMode.Raw);
            AddPreset("adb 版本", "version", CommandMode.Raw);
            AddPreset("连接无线设备", "connect 192.168.1.20:5555", CommandMode.Raw);
            AddPreset("重启 adb 服务", "kill-server" + Environment.NewLine + "start-server", CommandMode.Raw);
        }

        /// <summary>
        /// 每条常用命令右侧用一个小徽标标明执行方式：shell、adb 设备、干净 adb。
        /// 后两者都用 adb 命令，区别在于是否自动补 -s 指定设备。
        /// </summary>
        private void AddPreset(string name, string command, CommandMode mode)
        {
            StackPanel content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new TextBlock
            {
                Text = name,
                Foreground = PresetTextBrush,
                VerticalAlignment = VerticalAlignment.Center
            });

            string badgeText;
            string toolTip;
            Brush background;
            Brush foreground;

            switch (mode)
            {
                case CommandMode.Adb:
                    badgeText = "adb 设备";
                    toolTip = "自动补 -s 与选中的设备，命令与参数由你自己写";
                    background = BadgeAdbBackground;
                    foreground = BadgeAdbForeground;
                    break;
                case CommandMode.Raw:
                    badgeText = "干净 adb";
                    toolTip = "只补 adb 路径，-s 等参数全部由你自己写，适合 devices、version 这类全局命令";
                    background = BadgeRawBackground;
                    foreground = BadgeRawForeground;
                    break;
                default:
                    badgeText = "shell";
                    toolTip = "自动补 -s 与 shell，直接写设备上的命令";
                    background = BadgeShellBackground;
                    foreground = BadgeShellForeground;
                    break;
            }

            Border badge = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = background
            };
            badge.Child = new TextBlock
            {
                Text = badgeText,
                FontSize = 10.5,
                Foreground = foreground
            };
            content.Children.Add(badge);

            presetBox.Items.Add(new ComboBoxItem
            {
                Content = content,
                Tag = new PresetData { Command = command, Mode = mode },
                ToolTip = toolTip
            });
        }

        private void Preset_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ComboBoxItem item = presetBox.SelectedItem as ComboBoxItem;
            PresetData data = item == null ? null : item.Tag as PresetData;
            if (data == null) return;

            // 先切方式：ADB 命令需要显示设备下拉框，默认选中当前设备
            modeBox.SelectedIndex = (int)data.Mode;

            inputBox.Text = data.Command;
            inputBox.CaretIndex = data.Command.Length;
            inputBox.Focus();

            // 取消选中，方便再次选同一条命令；空选中时用提示文字补位，避免看起来是空下拉框
            presetBox.SelectedIndex = -1;
            UpdatePresetHint();
        }

        private void UpdatePresetHint()
        {
            if (presetHint == null) return;

            presetHint.Visibility = presetBox.SelectedIndex < 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        /// <summary>
        /// 设备下拉框：只在 ADB 命令方式出现，默认选中打开窗口时的当前设备。
        /// 列表来自主界面的刷新结果，窗口打开期间新接入的设备需要重开窗口才会出现。
        /// </summary>
        private void BuildDeviceList(IList<Device> devices)
        {
            _devices.Clear();
            if (devices != null)
            {
                foreach (Device device in devices)
                {
                    if (device == null || string.IsNullOrWhiteSpace(device.DeviceMark)) continue;
                    if (_devices.Any(d => string.Equals(d.DeviceMark, device.DeviceMark,
                        StringComparison.OrdinalIgnoreCase))) continue;
                    _devices.Add(device);
                }
            }

            if (_serial.Length > 0 && !_devices.Any(d => string.Equals(d.DeviceMark, _serial,
                StringComparison.OrdinalIgnoreCase)))
            {
                _devices.Insert(0, new Device { DeviceMark = _serial, DeviceInfo = _deviceName });
            }

            bool selected = false;
            foreach (Device device in _devices)
            {
                string label = string.IsNullOrWhiteSpace(device.ShowDeviceName)
                    ? device.DeviceMark
                    : device.ShowDeviceName + " · " + device.DeviceMark;

                ComboBoxItem item = new ComboBoxItem
                {
                    Content = label,
                    Tag = device.DeviceMark,
                    ToolTip = device.DeviceMark
                };
                deviceBox.Items.Add(item);

                if (!selected && string.Equals(device.DeviceMark, _serial,
                    StringComparison.OrdinalIgnoreCase))
                {
                    item.IsSelected = true;
                    selected = true;
                }
            }

            if (!selected && deviceBox.Items.Count > 0)
            {
                ((ComboBoxItem)deviceBox.Items[0]).IsSelected = true;
            }
        }

        private void Mode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (deviceRow == null) return;

            CommandMode mode = CurrentMode();
            deviceRow.Visibility = mode == CommandMode.Adb ? Visibility.Visible : Visibility.Collapsed;

            if (_busy) return;

            switch (mode)
            {
                case CommandMode.Adb:
                    UpdateStatus("ADB 命令：自动补 -s 指定设备，命令本身自己写", NormalBrush);
                    break;
                case CommandMode.Raw:
                    UpdateStatus("干净的 adb 指令：只补 adb 路径，-s 等参数全部自己写", NormalBrush);
                    break;
                default:
                    UpdateStatus("设备 shell：自动补 -s 与 shell", NormalBrush);
                    break;
            }
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            inputBox.Focus();
            UpdatePageWidth();
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                e.Handled = true;
                Run_Click(this, null);
                return;
            }

            // 多行输入里 ↑ / ↓ 要留给光标，历史改用 Alt+↑ / Alt+↓
            if ((Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt && !_busy)
            {
                if (e.Key == Key.Up)
                {
                    NavigateHistory(-1);
                    e.Handled = true;
                }
                else if (e.Key == Key.Down)
                {
                    NavigateHistory(1);
                    e.Handled = true;
                }
                return;
            }

            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        }

        /// <summary>↑ / ↓ 在历史里前后翻；最新一条在最前，index -1 表示当前输入。</summary>
        private void NavigateHistory(int delta)
        {
            if (_history.Count == 0) return;

            int target = _historyIndex + delta;
            if (target < -1) target = -1;
            if (target >= _history.Count) target = _history.Count - 1;
            _historyIndex = target;

            string text = _historyIndex < 0 ? string.Empty : _history[_historyIndex];
            inputBox.Text = text;
            inputBox.CaretIndex = text.Length;
        }

        private void Run_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;

            List<string> commands = new List<string>();
            foreach (string raw in (inputBox.Text ?? string.Empty).Split(new[] { '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                commands.Add(line);
            }

            if (commands.Count == 0)
            {
                UpdateStatus("请输入要执行的命令", ErrorBrush);
                inputBox.Focus();
                return;
            }

            _busy = true;
            runButton.IsEnabled = false;
            ResetOutput();
            _stopwatch.Restart();

            CommandMode mode = CurrentMode();
            string[] fullCommands = new string[commands.Count];
            for (int i = 0; i < commands.Count; i++)
            {
                fullCommands[i] = BuildCommand(commands[i], mode);
                AddHistory(commands[i]);
            }

            UpdateStatus(mode == CommandMode.Shell
                ? "正在设备上执行命令…"
                : "正在执行 adb 命令…", NormalBrush);

            CmdExecutor.ExecuteCommandStreamingAsync(
                fullCommands,
                AppendOutput,
                result => FinishRun(null),
                err =>
                {
                    FinishRun(err);
                    return true;
                },
                SelectedTimeoutSeconds());
        }

        /// <summary>与 modeBox 下拉顺序对应的执行方式。</summary>
        private CommandMode CurrentMode()
        {
            int index = modeBox.SelectedIndex;
            if (index == (int)CommandMode.Adb) return CommandMode.Adb;
            if (index == (int)CommandMode.Raw) return CommandMode.Raw;
            return CommandMode.Shell;
        }

        /// <summary>ADB 命令方式选中的设备；没有选择时退回打开窗口时的当前设备。</summary>
        private string SelectedSerialArg()
        {
            ComboBoxItem item = deviceBox.SelectedItem as ComboBoxItem;
            string serial = item == null ? null : item.Tag as string;
            return Globals.QuoteSerial(string.IsNullOrWhiteSpace(serial) ? _serial : serial);
        }

        /// <summary>
        /// 三种拼装方式：
        /// 设备 shell 自动加 -s 与 shell，并对管道、重定向整体加引号；
        /// ADB 命令自动补 -s 与设备，但命令本身、引号和参数全部由用户写；
        /// 干净的 adb 指令只补 adb 路径，-s 等参数也由用户自己写。
        /// 后两种允许直接粘贴带 adb 前缀的完整命令，避免变成 adb adb devices。
        /// </summary>
        private string BuildCommand(string line, CommandMode mode)
        {
            if (mode == CommandMode.Raw)
            {
                string payload = StripAdbPrefix(line);
                return payload.Length == 0 ? _adbPath : _adbPath + " " + payload;
            }

            if (mode == CommandMode.Adb)
            {
                string body = StripAdbPrefix(line);
                if (body.Length == 0) return _adbPath;

                return NeedsSerial(body)
                    ? _adbPath + " -s " + SelectedSerialArg() + " " + body
                    : _adbPath + " " + body;
            }

            string tail = line;
            if (tail.IndexOf('"') < 0 && tail.IndexOfAny(new[] { '|', '>', '<', '&' }) >= 0)
            {
                tail = "\"" + tail + "\"";
            }
            return _adbPath + " -s " + _serialArg + " shell " + tail;
        }

        /// <summary>
        /// 去掉用户粘贴的 adb 前缀，只留下子命令与参数。支持 adb、adb.exe、
        /// 完整路径以及带引号的完整路径，避免生成 adb adb devices。
        /// </summary>
        private string StripAdbPrefix(string line)
        {
            string trimmed = (line ?? string.Empty).Trim();
            if (trimmed.Length == 0) return trimmed;

            string quotedPath = "\"" + _adbPath + "\" ";
            if (trimmed.StartsWith(quotedPath, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed.Substring(quotedPath.Length).TrimStart();
            }

            if (trimmed.StartsWith(_adbPath + " ", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed.Substring(_adbPath.Length).TrimStart();
            }

            if (string.Equals(trimmed, _adbPath, StringComparison.OrdinalIgnoreCase)) return string.Empty;

            foreach (string prefix in new[] { "adb.exe ", "adb " })
            {
                if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                return trimmed.Substring(prefix.Length).TrimStart();
            }

            if (string.Equals(trimmed, "adb", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "adb.exe", StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            return trimmed;
        }

        /// <summary>
        /// 这条 adb 命令要不要自动补 -s。devices、version 这类全局命令不接受 -s，
        /// 用户自己写了 -s / -d / -e 时也保持原样，不再叠加。
        /// </summary>
        private static bool NeedsSerial(string body)
        {
            string token = FirstToken(body);
            if (token.Length == 0) return false;
            if (token.StartsWith("-", StringComparison.Ordinal)) return false;

            return !GlobalAdbCommands.Contains(token);
        }

        /// <summary>取第一个空白分隔的词，用于判断子命令。</summary>
        private static string FirstToken(string text)
        {
            string trimmed = (text ?? string.Empty).Trim();
            if (trimmed.Length == 0) return string.Empty;

            int space = trimmed.IndexOfAny(new[] { ' ', '\t' });
            return space < 0 ? trimmed : trimmed.Substring(0, space);
        }

        private static readonly HashSet<string> GlobalAdbCommands = new HashSet<string>(
            new[]
            {
                "devices", "version", "connect", "disconnect", "pair", "mdns",
                "keygen", "kill-server", "start-server", "reconnect", "help", "usb"
            },
            StringComparer.OrdinalIgnoreCase);

        private int SelectedTimeoutSeconds()
        {
            ComboBoxItem item = timeoutBox.SelectedItem as ComboBoxItem;
            int seconds;
            return item != null && int.TryParse(item.Tag as string, out seconds) && seconds > 0
                ? seconds
                : 60;
        }

        /// <summary>
        /// 输出文档：单段落 + 多个 Run，便于按行着色；PageWidth 放宽，
        /// 近似保持原来 TextBox 的不自动换行与横向滚动。
        /// </summary>
        private void InitOutputDocument()
        {
            FlowDocument document = new FlowDocument
            {
                PageWidth = 600,
                PagePadding = new Thickness(0),
                FontFamily = outputBox.FontFamily,
                FontSize = outputBox.FontSize
            };
            _outputParagraph = new Paragraph { Margin = new Thickness(0) };
            document.Blocks.Add(_outputParagraph);
            outputBox.Document = document;
        }

        private void ResetOutput()
        {
            _plainOutput.Clear();
            _lineBuffer.Clear();
            _longestLine = string.Empty;
            if (_outputParagraph != null) _outputParagraph.Inlines.Clear();
            UpdatePageWidth();
        }

        private void OutputBox_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdatePageWidth();
        }

        /// <summary>
        /// 文档宽度取「可视区域」与「最长一行的实际像素宽」中较大的那个：
        /// 短行时没有横向滚动条，出现长行才放宽文档并显示滚动条，近似原来的不换行显示。
        /// </summary>
        private void UpdatePageWidth()
        {
            if (outputBox == null || outputBox.Document == null) return;

            double viewport = outputBox.ViewportWidth;
            if (double.IsNaN(viewport) || viewport <= 0)
            {
                viewport = Math.Max(0, outputBox.ActualWidth - 28);
            }

            double needed = 0;
            if (!string.IsNullOrEmpty(_longestLine))
            {
                Typeface typeface = new Typeface(outputBox.FontFamily, outputBox.FontStyle,
                    outputBox.FontWeight, outputBox.FontStretch);
                FormattedText measured = new FormattedText(_longestLine, CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight, typeface, outputBox.FontSize, Brushes.White, 1.0);
                needed = measured.WidthIncludingTrailingWhitespace + 16;
            }

            double width = Math.Max(Math.Max(viewport, needed), 120);
            if (double.IsNaN(outputBox.Document.PageWidth)
                || Math.Abs(outputBox.Document.PageWidth - width) > 0.5)
            {
                outputBox.Document.PageWidth = width;
            }
        }

        /// <summary>
        /// 流式输出按行着色：正确结果用浅灰，匹配到错误特征的行用红色。
        /// 流式回调不保证整行，未收到换行的内容先留在缓冲里，凑满一行再上屏。
        /// </summary>
        private void AppendOutput(string chunk)
        {
            if (string.IsNullOrEmpty(chunk)) return;

            _lineBuffer.Append(chunk);

            int newline;
            while ((newline = IndexOfNewline(_lineBuffer)) >= 0)
            {
                string line = _lineBuffer.ToString(0, newline);
                _lineBuffer.Remove(0, newline + 1);
                if (line.EndsWith("\r", StringComparison.Ordinal))
                {
                    line = line.Substring(0, line.Length - 1);
                }

                AppendLine(line, LooksLikeErrorLine(line));
            }

            // 长时间没有换行的输出（例如进度条）不能一直攒在内存里
            if (_lineBuffer.Length > 4096)
            {
                string partial = _lineBuffer.ToString();
                _lineBuffer.Clear();
                AppendLine(partial, LooksLikeErrorLine(partial));
            }
        }

        private static int IndexOfNewline(StringBuilder builder)
        {
            for (int i = 0; i < builder.Length; i++)
            {
                if (builder[i] == '\n') return i;
            }
            return -1;
        }

        private void AppendLine(string text, bool isError)
        {
            if (_outputParagraph == null) return;

            _outputParagraph.Inlines.Add(new Run(text)
            {
                Foreground = isError ? OutputErrorBrush : OutputTextBrush
            });
            _outputParagraph.Inlines.Add(new LineBreak());

            if (text.Length > _longestLine.Length)
            {
                _longestLine = text;
                UpdatePageWidth();
            }

            _plainOutput.AppendLine(text);
            TrimOutput();
            outputBox.ScrollToEnd();
        }

        /// <summary>把还没等到换行的尾巴也显示出来，结束时调用。</summary>
        private void FlushPendingLine()
        {
            if (_lineBuffer.Length == 0) return;

            string partial = _lineBuffer.ToString();
            _lineBuffer.Clear();
            AppendLine(partial, LooksLikeErrorLine(partial));
        }

        /// <summary>错误回调给的整段 stderr 逐行标红，首行带 [错误] 前缀。</summary>
        private void AppendErrorBlock(string error)
        {
            string[] lines = (error ?? string.Empty).Split(new[] { '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries);

            bool first = true;
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;

                AppendLine((first ? "[错误] " : string.Empty) + line, true);
                first = false;
            }

            if (first)
            {
                AppendLine("[错误] 命令执行失败", true);
            }
        }

        /// <summary>超过上限后保留尾部四分之三并重置文档，颜色只在截断这一次丢失。</summary>
        private void TrimOutput()
        {
            if (_plainOutput.Length <= MaxOutputChars) return;

            int keep = MaxOutputChars * 3 / 4;
            string tail = _plainOutput.ToString(_plainOutput.Length - keep, keep);
            int newline = tail.IndexOf('\n');
            if (newline >= 0) tail = tail.Substring(newline + 1);

            ResetOutput();

            const string notice = "…（输出过多，前半段已丢弃）";
            _outputParagraph.Inlines.Add(new Run(notice) { Foreground = OutputTextBrush });
            _outputParagraph.Inlines.Add(new LineBreak());
            _plainOutput.AppendLine(notice);

            foreach (string line in tail.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                _outputParagraph.Inlines.Add(new Run(line) { Foreground = OutputTextBrush });
                _outputParagraph.Inlines.Add(new LineBreak());
                _plainOutput.AppendLine(line);

                if (line.Length > _longestLine.Length) _longestLine = line;
            }

            UpdatePageWidth();
        }

        /// <summary>
        /// 错误行判断：只认常见的失败特征，避免把配置项里的 error 字样也标红。
        /// adb 的失败多半落在 Error:、failed to、Failure、Exception、Permission denied 这几种写法上。
        /// </summary>
        private static bool LooksLikeErrorLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return false;

            string text = line.TrimStart();
            if (text.StartsWith("error", StringComparison.OrdinalIgnoreCase)
                && (text.Length == 5 || !char.IsLetterOrDigit(text[5])))
            {
                return true;
            }

            return text.IndexOf("Error:", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("Exception", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("failed", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("Failure", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("Permission denied", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("No such file", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void FinishRun(string error)
        {
            FlushPendingLine();

            _stopwatch.Stop();
            _busy = false;
            runButton.IsEnabled = true;
            elapsedText.Text = "用时 " + _stopwatch.Elapsed.TotalSeconds.ToString("0.0") + " 秒";

            if (string.IsNullOrWhiteSpace(error))
            {
                UpdateStatus("执行完成", OkBrush);
            }
            else
            {
                AppendErrorBlock(error);
                UpdateStatus("执行失败：" + FirstLine(error), ErrorBrush);
            }
        }

        private void ClearOutput_Click(object sender, RoutedEventArgs e)
        {
            ResetOutput();
            elapsedText.Text = string.Empty;
            UpdateStatus("已清空输出", NormalBrush);
        }

        private void CopyOutput_Click(object sender, RoutedEventArgs e)
        {
            string text = _plainOutput.ToString();
            if (string.IsNullOrEmpty(text))
            {
                UpdateStatus("当前没有可复制的输出", ErrorBrush);
                return;
            }

            try
            {
                Clipboard.SetText(text);
                UpdateStatus("已复制输出（" + text.Length + " 字符）", OkBrush);
            }
            catch (Exception ex)
            {
                UpdateStatus("复制失败：" + ex.Message, ErrorBrush);
            }
        }

        private void UpdateStatus(string text, Brush brush)
        {
            statusText.Text = text ?? string.Empty;
            statusText.Foreground = brush ?? NormalBrush;
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "未知错误";

            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length > 0) return line.Length > 200 ? line.Substring(0, 200) : line;
            }
            return text.Trim();
        }

        #region 历史记录

        private void LoadHistory()
        {
            string stored = Globals.AppSettings.GetKeyValue(HistoryKey);
            if (string.IsNullOrWhiteSpace(stored)) return;

            foreach (string entry in stored.Split(HistorySeparator))
            {
                string command = (entry ?? string.Empty).Trim();
                if (command.Length == 0) continue;
                if (_history.Contains(command)) continue;
                _history.Add(command);
                if (_history.Count >= MaxHistory) break;
            }
        }

        /// <summary>最新执行的命令排在最前，重复项上移；整体写回配置，下次打开仍在。</summary>
        private void AddHistory(string command)
        {
            command = (command ?? string.Empty).Trim();
            if (command.Length == 0) return;

            _history.Remove(command);
            _history.Insert(0, command);
            if (_history.Count > MaxHistory) _history.RemoveRange(MaxHistory, _history.Count - MaxHistory);
            _historyIndex = -1;

            StringBuilder builder = new StringBuilder();
            foreach (string entry in _history)
            {
                if (builder.Length > 0) builder.Append(HistorySeparator);
                // tab 是分隔符，命令里的 tab 换成空格
                builder.Append(entry.Replace('\t', ' '));
            }

            Globals.AppSettings.UpdateAppConfig(HistoryKey, builder.ToString());
        }

        #endregion

        private static Brush CreateBrush(byte r, byte g, byte b)
        {
            SolidColorBrush brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }
}
