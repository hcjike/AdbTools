using AdbTools.Common;
using AdbTools.bean;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace AdbTools.Windows
{
    /// <summary>一条端口转发记录（正向或反向）。</summary>
    public sealed class PortForwardEntry
    {
        private static readonly Brush ForwardBrush = CreateBrush(0x1D, 0x4E, 0xD8);
        private static readonly Brush ReverseBrush = CreateBrush(0x7C, 0x3A, 0xED);
        private static readonly Brush SourceChipBrush = CreateBrush(0xEF, 0xF6, 0xFF);
        private static readonly Brush TargetChipBrush = CreateBrush(0xEC, 0xFD, 0xF5);
        private static readonly Brush SourceTextBrush = CreateBrush(0x1D, 0x4E, 0xD8);
        private static readonly Brush TargetTextBrush = CreateBrush(0x04, 0x78, 0x57);

        /// <summary>true 为反向（adb reverse，设备端口 → 电脑端口）。</summary>
        public bool IsReverse { get; set; }

        /// <summary>电脑端，形如 tcp:8080。</summary>
        public string HostSide { get; set; }

        /// <summary>设备端，形如 tcp:9000 或 localabstract:name。</summary>
        public string DeviceSide { get; set; }

        /// <summary>删除时使用的键：正向用电脑端，反向用设备端。</summary>
        public string RemoveKey { get; set; }

        /// <summary>访问方向：连接从哪一侧进入，最终转到哪一侧的服务。</summary>
        public string DirectionText
        {
            get { return IsReverse ? "设备访问电脑" : "电脑访问设备"; }
        }

        /// <summary>访问方向箭头：正向左到右，反向右到左；建立连接后通信本身是双向的。</summary>
        public string FlowArrow
        {
            get { return IsReverse ? "←" : "→"; }
        }

        /// <summary>两端角色：监听入口由 adb 占用，目标服务是已经启动的应用。</summary>
        public string HostRoleText
        {
            get { return IsReverse ? "电脑端 · 目标服务" : "电脑端 · 访问入口"; }
        }

        public string DeviceRoleText
        {
            get { return IsReverse ? "设备端 · 访问入口" : "设备端 · 目标服务"; }
        }

        public Brush HostChipBackground { get { return IsReverse ? TargetChipBrush : SourceChipBrush; } }
        public Brush DeviceChipBackground { get { return IsReverse ? SourceChipBrush : TargetChipBrush; } }
        public Brush HostChipForeground { get { return IsReverse ? TargetTextBrush : SourceTextBrush; } }
        public Brush DeviceChipForeground { get { return IsReverse ? SourceTextBrush : TargetTextBrush; } }

        public Brush BadgeBackground
        {
            get { return IsReverse ? ReverseBrush : ForwardBrush; }
        }

        private static Brush CreateBrush(byte r, byte g, byte b)
        {
            SolidColorBrush brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }

    /// <summary>
    /// 端口转发面板：查看 / 添加 / 删除 adb forward 与 adb reverse 规则。
    /// 独立非模态窗口，同一台设备只保留一个。
    /// </summary>
    public partial class PortForwardWindow : Window
    {
        private static readonly Brush OkBrush = CreateBrush(0x05, 0x96, 0x69);
        private static readonly Brush ErrorBrush = CreateBrush(0xDC, 0x26, 0x26);
        private static readonly Brush NormalBrush = CreateBrush(0x6B, 0x72, 0x80);

        /// <summary>设备端类型 tcp 的标记值（下拉项的 Tag）</summary>
        private const string ModeTcp = "tcp";

        private readonly string _adbPath;
        private readonly string _serial;
        private readonly string _deviceName;
        private readonly string _deviceKey;
        private readonly ObservableCollection<PortForwardEntry> _entries = new ObservableCollection<PortForwardEntry>();
        private bool _busy;

        /// <summary>标题栏设备图标的数据源：设备类型轮廓与 ROOT 角标取自该设备。</summary>
        public Device DeviceBadge { get; set; }

        private static readonly Dictionary<string, PortForwardWindow> openWindows =
            new Dictionary<string, PortForwardWindow>();

        public PortForwardWindow(string adbPath, string serial, string deviceName, string deviceKey, Device device = null)
        {
            InitializeComponent();

            DeviceBadge = device;
            _adbPath = adbPath;
            _serial = serial;
            _deviceName = deviceName;
            _deviceKey = string.IsNullOrEmpty(deviceKey) ? serial : deviceKey;

            string name = string.IsNullOrWhiteSpace(deviceName) ? serial : deviceName;
            subtitleText.Text = name;
            Title = "端口转发 - " + name;

            forwardList.ItemsSource = _entries;

            directionBox.Items.Add(new ComboBoxItem { Content = "正向 forward：电脑访问入口 → 设备目标服务", Tag = false });
            directionBox.Items.Add(new ComboBoxItem { Content = "反向 reverse：设备访问入口 → 电脑目标服务", Tag = true });
            BuildDeviceModes();
            directionBox.SelectedIndex = 0;
            UpdateFormatHint();
        }

        public static void ShowSingle(PortForwardWindow window)
        {
            if (window == null) return;

            string key = window._deviceKey ?? "unknown";

            PortForwardWindow previous;
            if (openWindows.TryGetValue(key, out previous) && previous != null && previous.IsVisible)
            {
                BringToFront(previous);
                previous.LoadAsync();
                return;
            }

            if (previous != null) openWindows.Remove(key);

            openWindows[key] = window;
            window.Closed += (s, e) =>
            {
                PortForwardWindow current;
                if (openWindows.TryGetValue(key, out current) && ReferenceEquals(current, window))
                {
                    openWindows.Remove(key);
                }
            };

            window.Show();
        }

        private static void BringToFront(Window window)
        {
            if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
            window.Activate();
            window.Topmost = true;
            window.Topmost = false;
            window.Focus();
        }

        /// <summary>关闭所有已打开的端口转发窗口（主界面退出时调用）。</summary>
        public static void CloseOpen()
        {
            if (openWindows.Count == 0) return;

            List<PortForwardWindow> windows = new List<PortForwardWindow>(openWindows.Values);
            openWindows.Clear();

            foreach (PortForwardWindow window in windows)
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
            LoadAsync();
        }

        /// <summary>拼出带设备参数的 adb 命令。</summary>
        private string Command(string tail)
        {
            return _adbPath + " -s " + Globals.QuoteSerial(_serial) + " " + tail;
        }

        /// <summary>
        /// 读取转发列表：先取 forward，再取 reverse，两次串行避免输出混在一起分不清方向。
        /// </summary>
        private void LoadAsync()
        {
            if (_busy) return;
            _busy = true;
            refreshButton.IsEnabled = false;
            SetStatus("正在读取转发列表…", NormalBrush);

            CmdExecutor.ExecuteCommandAndReturnAsync(Command("forward --list"),
                forwardResult =>
                {
                    List<PortForwardEntry> entries = Parse(forwardResult, false);

                    CmdExecutor.ExecuteCommandAndReturnAsync(Command("reverse --list"),
                        reverseResult =>
                        {
                            entries.AddRange(Parse(reverseResult, true));
                            _busy = false;
                            refreshButton.IsEnabled = true;

                            Render(entries);
                            SetStatus(entries.Count == 0 ? "暂无端口转发" : "共 " + entries.Count + " 条转发", NormalBrush);
                        },
                        err =>
                        {
                            // 老设备不一定支持 reverse --list，已读到的 forward 仍然展示
                            _busy = false;
                            refreshButton.IsEnabled = true;
                            Render(entries);
                            SetStatus("读取反向转发失败：" + FirstLine(err), ErrorBrush);
                            return true;
                        });
                },
                err =>
                {
                    _busy = false;
                    refreshButton.IsEnabled = true;
                    SetStatus("读取转发列表失败：" + FirstLine(err), ErrorBrush);
                    return true;
                });
        }

        private void Render(List<PortForwardEntry> entries)
        {
            _entries.Clear();
            foreach (PortForwardEntry entry in entries)
            {
                _entries.Add(entry);
            }

            emptyHint.Visibility = _entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            clearAllButton.IsEnabled = _entries.Count > 0;
            listCountText.Text = _entries.Count + " 条";
        }

        /// <summary>
        /// 解析 --list 的输出：形如「serial tcp:8080 tcp:9000」。
        /// 序列号可能含空格（mDNS 连接名），因此取最后两段作为两端参数。
        /// </summary>
        private static List<PortForwardEntry> Parse(string output, bool isReverse)
        {
            List<PortForwardEntry> entries = new List<PortForwardEntry>();
            if (string.IsNullOrWhiteSpace(output)) return entries;

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = raw.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;

                string first = parts[parts.Length - 2];
                string second = parts[parts.Length - 1];
                if (!first.Contains(":") || !second.Contains(":")) continue;

                entries.Add(new PortForwardEntry
                {
                    IsReverse = isReverse,
                    // 反向列表里先出现的是设备端，正向先出现的是电脑端
                    HostSide = isReverse ? second : first,
                    DeviceSide = isReverse ? first : second,
                    RemoveKey = first
                });
            }
            return entries;
        }

        private void Direction_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (deviceModeBox == null) return;

            bool isReverse = IsReverseSelected();

            // 反向只支持 tcp：类型锁定在第一项并禁用下拉，避免选到设备端不接受的类型
            if (isReverse)
            {
                deviceModeBox.SelectedIndex = 0;
            }
            deviceModeBox.IsEnabled = !isReverse;
            deviceModeBox.ToolTip = isReverse
                ? "反向转发只支持 tcp: 端口"
                : "设备端类型：展开后把鼠标停在选项上可以看每种类型的说明";

            UpdateDeviceInputMode();
        }

        /// <summary>设备端类型候选项：tcp 端口，或 adb 支持的 local* / dev 变体。</summary>
        private void BuildDeviceModes()
        {
            // 只显示前缀，右侧输入框填值，避免下拉被长文案撑爆；
            // 每项的含义放进悬停提示，底部说明只留基础用法
            deviceModeBox.Items.Add(new ComboBoxItem
            {
                Content = "tcp:",
                Tag = ModeTcp,
                ToolTip = "最常用：右侧填设备上服务监听的端口号（1 ~ 65535），例如 9000。\r\n"
                    + "对应 adb forward tcp:8080 tcp:9000。"
            });
            deviceModeBox.Items.Add(new ComboBoxItem
            {
                Content = "localabstract:",
                Tag = "localabstract",
                ToolTip = "应用内的抽象 Unix 套接字：右侧填名称，例如某个 App 自己监听的 socket 名。\r\n"
                    + "不含路径，也不需要写前缀。"
            });
            deviceModeBox.Items.Add(new ComboBoxItem
            {
                Content = "localreserved:",
                Tag = "localreserved",
                ToolTip = "保留的 Unix 套接字名称，主要在系统组件调试里用到：右侧填名称。\r\n"
                    + "不确定时优先用 tcp: 或 localabstract:。"
            });
            deviceModeBox.Items.Add(new ComboBoxItem
            {
                Content = "localfilesystem:",
                Tag = "localfilesystem",
                ToolTip = "文件系统里的 Unix 套接字：右侧填套接字名称（不是完整路径）。\r\n"
                    + "常见于 /dev/socket 下由系统创建的服务。"
            });
            deviceModeBox.Items.Add(new ComboBoxItem
            {
                Content = "dev:",
                Tag = "dev",
                ToolTip = "直接指定设备节点路径：右侧填 /dev/ 下的路径，例如 /dev/socket/xxx。\r\n"
                    + "较少使用，需要确认设备上确实存在该节点。"
            });
            deviceModeBox.SelectedIndex = 0;
        }

        private void DeviceMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateDeviceInputMode();
        }

        private string SelectedDeviceMode()
        {
            ComboBoxItem item = deviceModeBox.SelectedItem as ComboBoxItem;
            return item == null ? ModeTcp : (item.Tag as string) ?? ModeTcp;
        }

        private bool IsTcpMode()
        {
            return string.Equals(SelectedDeviceMode(), ModeTcp, StringComparison.Ordinal);
        }

        /// <summary>
        /// 设备端输入限制跟着类型走：tcp（含反向）只收数字、最多 5 位；
        /// local* / dev 允许名称与路径。切回 tcp 时清掉非数字的旧内容。
        /// </summary>
        private void UpdateDeviceInputMode()
        {
            if (deviceTargetInput == null) return;

            bool tcp = IsReverseSelected() || IsTcpMode();
            deviceTargetInput.MaxLength = tcp ? 5 : 64;
            deviceTargetInput.ToolTip = tcp
                ? "只填端口号（1 ~ 65535），不用写 tcp: 前缀"
                : "填名称或路径，不用写前缀；类型由左侧下拉决定";

            if (tcp)
            {
                string text = (deviceTargetInput.Text ?? string.Empty).Trim();
                if (text.Length > 0 && !IsAllDigits(text))
                {
                    deviceTargetInput.Clear();
                }
            }

            // 收起状态下悬停下拉也能看到「当前类型」的说明，不用先展开
            ComboBoxItem selectedItem = deviceModeBox.SelectedItem as ComboBoxItem;
            if (!IsReverseSelected() && selectedItem != null && selectedItem.ToolTip != null)
            {
                deviceModeBox.ToolTip = selectedItem.ToolTip;
            }

            UpdateFormatHint();
        }

        private void UpdateFormatHint()
        {
            if (formatHint == null) return;

            bool isReverse = IsReverseSelected();
            hostPortLabel.Text = isReverse ? "电脑端目标端口" : "电脑端监听端口";
            deviceTargetLabel.Text = isReverse ? "设备端监听端口" : "设备端目标端口";
            formatHint.Text = isReverse
                ? "设备端填空闲端口（adb 在设备上监听），电脑端填已启动服务的端口。\r\n"
                  + "访问方向：设备 9000 → 电脑 8080；adb reverse tcp:9000 tcp:8080\r\n"
                  + "设备端填已占用端口会报 Address already in use。"
                : "电脑端填空闲端口（adb 在电脑上监听），设备端填已启动服务的端口。\r\n"
                  + "访问方向：电脑 8080 → 设备 9000；adb forward tcp:8080 tcp:9000";
        }

        private bool IsReverseSelected()
        {
            ComboBoxItem item = directionBox.SelectedItem as ComboBoxItem;
            return item != null && item.Tag is bool flag && flag;
        }

        private void addButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;

            int hostPort;
            bool hostOk = FormField.Check(hostPortInput,
                int.TryParse((hostPortInput.Text ?? string.Empty).Trim(), out hostPort) && hostPort > 0 && hostPort <= 65535,
                "端口必须是 1 ~ 65535 之间的整数");

            string deviceValue = (deviceTargetInput.Text ?? string.Empty).Trim();
            bool isReverse = IsReverseSelected();
            string mode = isReverse ? ModeTcp : SelectedDeviceMode();
            bool deviceOk;
            string deviceSpec;

            if (string.Equals(mode, ModeTcp, StringComparison.Ordinal))
            {
                int devicePort;
                deviceOk = IsAllDigits(deviceValue)
                    && int.TryParse(deviceValue, out devicePort)
                    && devicePort > 0 && devicePort <= 65535;
                deviceSpec = "tcp:" + deviceValue;
                FormField.Check(deviceTargetInput, deviceOk, "端口必须是 1 ~ 65535 之间的整数");
            }
            else
            {
                // local* / dev 只填名称或路径，前缀由下拉拼上去
                deviceOk = deviceValue.Length > 0 && deviceValue.IndexOf(':') < 0;
                deviceSpec = mode + ":" + deviceValue;
                FormField.Check(deviceTargetInput, deviceOk, "名称或路径不能为空，也不要带 “:” 前缀");
            }

            if (!hostOk || !deviceOk)
            {
                FocusFirstError(hostOk, deviceOk);
                return;
            }

            string command = isReverse
                ? Command("reverse " + deviceSpec + " tcp:" + hostPort)
                : Command("forward tcp:" + hostPort + " " + deviceSpec);

            _busy = true;
            addButton.IsEnabled = false;
            SetStatus("正在添加转发…", NormalBrush);

            CmdExecutor.ExecuteCommandAndReturnAsync(command,
                result =>
                {
                    _busy = false;
                    addButton.IsEnabled = true;

                    if (result.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0
                        || result.IndexOf("cannot", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        SetStatus("添加失败：" + FirstLine(result), ErrorBrush);
                        return;
                    }

                    SetStatus("已添加转发", OkBrush);
                    LoadAsync();
                },
                err =>
                {
                    _busy = false;
                    addButton.IsEnabled = true;
                    SetStatus("添加失败：" + FirstLine(err), ErrorBrush);
                    return true;
                });
        }

        private void FocusFirstError(bool hostOk, bool deviceOk)
        {
            TextBox first = !hostOk ? hostPortInput : deviceTargetInput;
            first.Focus();
            first.SelectAll();
        }

        /// <summary>是否全部是数字（端口输入用，空串不算）。</summary>
        private static bool IsAllDigits(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;

            foreach (char c in text)
            {
                if (!char.IsDigit(c)) return false;
            }
            return true;
        }

        /// <summary>设备端输入：tcp 模式（含反向）只收数字，local* / dev 允许名称与路径。</summary>
        private void deviceTarget_PreviewTextInput(object sender, TextCompositionEventArgs e)
        {
            if ((IsReverseSelected() || IsTcpMode()) && !IsAllDigits(e.Text))
            {
                e.Handled = true;
            }
        }

        /// <summary>粘贴也拦一道，避免绕过 PreviewTextInput 把非数字塞进来。</summary>
        private void PortInput_Pasting(object sender, DataObjectPastingEventArgs e)
        {
            if (!IsDigitsOnlyPaste(e))
            {
                e.CancelCommand();
            }
        }

        private void DeviceTarget_Pasting(object sender, DataObjectPastingEventArgs e)
        {
            if ((IsReverseSelected() || IsTcpMode()) && !IsDigitsOnlyPaste(e))
            {
                e.CancelCommand();
            }
        }

        private static bool IsDigitsOnlyPaste(DataObjectPastingEventArgs e)
        {
            if (!e.DataObject.GetDataPresent(typeof(string)))
            {
                return false;
            }

            string text = e.DataObject.GetData(typeof(string)) as string;
            return IsAllDigits((text ?? string.Empty).Trim());
        }

        private void RemoveEntry_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;

            Button button = sender as Button;
            PortForwardEntry entry = button == null ? null : button.Tag as PortForwardEntry;
            if (entry == null) return;

            RemoveAsync(entry);
        }

        private void RemoveAsync(PortForwardEntry entry)
        {
            _busy = true;
            clearAllButton.IsEnabled = false;
            SetStatus("正在删除转发…", NormalBrush);

            string command = Command((entry.IsReverse ? "reverse --remove " : "forward --remove ") + entry.RemoveKey);
            CmdExecutor.ExecuteCommandAndReturnAsync(command,
                result =>
                {
                    _busy = false;
                    clearAllButton.IsEnabled = true;

                    if (result.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0
                        || result.IndexOf("cannot", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        SetStatus("删除失败：" + FirstLine(result), ErrorBrush);
                        return;
                    }

                    SetStatus("已删除转发", OkBrush);
                    LoadAsync();
                },
                err =>
                {
                    _busy = false;
                    clearAllButton.IsEnabled = true;
                    SetStatus("删除失败：" + FirstLine(err), ErrorBrush);
                    return true;
                });
        }

        private void clearAllButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || _entries.Count == 0) return;

            if (!Dialogs.Confirm("确定要删除该设备的全部 " + _entries.Count + " 条端口转发吗？",
                "提示", this, "全部清除", icon: MessageBoxImage.Warning))
            {
                return;
            }

            List<string> list = new List<string>();
            foreach (PortForwardEntry entry in _entries)
            {
                list.Add(Command((entry.IsReverse ? "reverse --remove " : "forward --remove ") + entry.RemoveKey));
            }

            _busy = true;
            clearAllButton.IsEnabled = false;
            SetStatus("正在删除全部转发…", NormalBrush);

            CmdExecutor.ExecuteCommandAndReturnAsync(list.ToArray(),
                result =>
                {
                    _busy = false;
                    SetStatus("已清除全部转发", OkBrush);
                    LoadAsync();
                },
                err =>
                {
                    _busy = false;
                    clearAllButton.IsEnabled = true;
                    SetStatus("清除失败：" + FirstLine(err), ErrorBrush);
                    return true;
                });
        }

        private void refreshButton_Click(object sender, RoutedEventArgs e)
        {
            LoadAsync();
        }

        private void SetStatus(string text, Brush brush)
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

        private void portInput_PreviewTextInput(object sender, TextCompositionEventArgs e)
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

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;

            try { DragMove(); }
            catch { }
        }

        private void closeButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape) return;

            e.Handled = true;
            Close();
        }
    }
}
