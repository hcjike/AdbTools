using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

using AdbTools;
using AdbTools.bean;
using AdbTools.Common;

namespace AdbTools.Windows
{
    /// <summary>
    /// 命令台：把一条随手写的 adb 命令连同输出放在同一个窗口里，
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
        private static readonly Brush BadgeShellBackground = CreateBrush(0xDB, 0xEA, 0xFE);
        private static readonly Brush BadgeShellForeground = CreateBrush(0x1D, 0x4E, 0xD8);
        private static readonly Brush BadgeAdbBackground = CreateBrush(0xED, 0xE0, 0xFE);
        private static readonly Brush BadgeAdbForeground = CreateBrush(0x6D, 0x28, 0xD9);
        private static readonly Brush BadgeRawBackground = CreateBrush(0xE2, 0xE8, 0xF0);
        private static readonly Brush BadgeRawForeground = CreateBrush(0x33, 0x41, 0x55);
        private static readonly Brush PresetTextBrush = CreateBrush(0x11, 0x18, 0x27);
        private static readonly Brush PresetHoverBrush = CreateBrush(0xE9, 0xEF, 0xF6);
        private static readonly Brush PresetHintBrush = CreateBrush(0x6B, 0x72, 0x80);

        // 分组区分用色：内置中性灰蓝、自定义蓝，一级图标块与二级标题彩条共用
        private static readonly Brush PresetSectionBrush = CreateBrush(0x33, 0x41, 0x55);
        private static readonly Brush PresetSectionAccent = CreateBrush(0x64, 0x74, 0x8B);
        private static readonly Brush PresetCustomBrush = CreateBrush(0x1D, 0x4E, 0xD8);
        private static readonly Brush PresetCustomAccent = CreateBrush(0x1D, 0x6F, 0xE8);
        private static readonly Brush PresetCustomRowBrush = CreateBrush(0xEA, 0xF1, 0xFF);
        private static readonly Brush PresetCustomRowHoverBrush = CreateBrush(0xDB, 0xE8, 0xFE);
        private static readonly Brush PresetSectionTileBrush = CreateBrush(0xE2, 0xE8, 0xF0);
        private static readonly Brush PresetCustomTileBrush = CreateBrush(0xDB, 0xEA, 0xFE);

        /// <summary>默认输出色：普通指令输出与 logcat 的 Info 级别都用它（偏亮的绿色）。</summary>
        private static readonly Brush OutputSuccessBrush = CreateBrush(0x4A, 0xDE, 0x80);

        /// <summary>中性提示（截断说明这类元信息）用的浅灰，不参与日志级别着色。</summary>
        private static readonly Brush OutputTextBrush = CreateBrush(0xE5, 0xE7, 0xEB);

        /// <summary>错误输出：偏柔和的红色，长时间盯屏不刺眼；Fatal / Assert 级别同色。</summary>
        private static readonly Brush OutputErrorBrush = CreateBrush(0xF8, 0x71, 0x71);

        /// <summary>警告级别（W）：琥珀黄，比错误柔和，又能一眼从普通输出里挑出来。</summary>
        private static readonly Brush OutputWarnBrush = CreateBrush(0xFB, 0xBF, 0x24);

        /// <summary>调试级别（D）：偏亮的蓝色。</summary>
        private static readonly Brush OutputDebugBrush = CreateBrush(0x60, 0xA5, 0xFA);

        /// <summary>冗余级别（V）：暗灰，弱化刷屏的细节日志。</summary>
        private static readonly Brush OutputVerboseBrush = CreateBrush(0x9C, 0xA3, 0xAF);

        /// <summary>logcat -v threadtime（日期 时间 pid tid 级别）与 -v time（日期 时间 级别/标签）。</summary>
        private static readonly Regex LogTimestampPattern = new Regex(
            @"^\s*(?:\d{2}-\d{2}|\d{4}-\d{2}-\d{2})\s+\d{2}:\d{2}:\d{2}[.,]\d{3,6}\s+(?:\d+\s+\d+\s+)?([VDIWEFA])(?:\s|/)",
            RegexOptions.Compiled);

        /// <summary>logcat -v brief / tag：级别/标签(pid): 内容。</summary>
        private static readonly Regex LogBriefPattern = new Regex(
            @"^\s*([VDIWEFA])/\S+?\s*(?:\(\s*\d+\s*\))?:",
            RegexOptions.Compiled);

        /// <summary>输出上限：超出后从头部丢弃，避免 logcat 这类命令把界面拖慢。</summary>
        private const int MaxOutputChars = 400 * 1024;

        /// <summary>显示行数上限：控制文档里的 Inline 数量，dumpsys 这类海量输出不会拖死界面。</summary>
        private const int MaxOutputLines = 4000;

        /// <summary>自动滚动到末尾的节流间隔，避免每行都触发一次滚动排版。</summary>
        private const int ScrollThrottleMs = 100;

        /// <summary>文档宽度重算的节流间隔，避免每遇到一行更长的文本就重排整个文档。</summary>
        private const int WidthThrottleMs = 200;

        /// <summary>输出渲染定时器的间隔：按帧推进，避免 UI 线程被连续回调占满。</summary>
        private const int RenderIntervalMs = 60;

        /// <summary>每帧最多渲染的行数，保证输入事件能及时插入。</summary>
        private const int MaxLinesPerFrame = 300;

        /// <summary>每帧最多渲染的字符数，避免超长行一次占满 UI 线程。</summary>
        private const int MaxCharsPerFrame = 64 * 1024;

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

        /// <summary>常用命令的负载：名称、命令文本与它需要的执行方式。</summary>
        private sealed class PresetData
        {
            public string Name { get; set; }
            public string Command { get; set; }
            public CommandMode Mode { get; set; }
            public string BadgeText { get; set; }
            public string Tip { get; set; }
            public Brush BadgeBackground { get; set; }
            public Brush BadgeForeground { get; set; }

            /// <summary>
            /// 参数说明：命令里用 &lt;占位&gt; 标出必填位置时，这里写明要改成什么。
            /// 为空表示命令拿来就能跑，菜单里不显示第二行。
            /// </summary>
            public string Hint { get; set; }

            /// <summary>true 表示用户自建、存在全局配置里，可以修改与删除。</summary>
            public bool IsCustom { get; set; }
        }

        /// <summary>
        /// 设备下拉的候选项：选中态只显示 Label（超宽省略），
        /// 展开列表由 ItemTemplate 负责完整换行显示。
        /// </summary>
        private sealed class DeviceChoice
        {
            public string Label { get; set; }
            public string Serial { get; set; }

            public override string ToString()
            {
                return Label;
            }
        }

        private readonly string _adbPath;
        private readonly string _serial;
        private readonly string _deviceName;
        private readonly string _windowKey;
        private readonly List<string> _history = new List<string>();
        private readonly List<DeviceChoice> _deviceChoices = new List<DeviceChoice>();

        /// <summary>系统内置常用命令，固定不变。</summary>
        private readonly List<PresetData> _presets = new List<PresetData>();

        /// <summary>用户自定义命令，增删改后立即写回全局配置。</summary>
        private readonly List<PresetData> _customPresets = new List<PresetData>();

        /// <summary>弹层正在编辑的自定义命令；null 表示新建。</summary>
        private PresetData _editingPreset;

        /// <summary>常用命令的分组：一级菜单点开哪一组，就只滚动那一组的列表。</summary>
        private enum PresetGroup
        {
            Builtin,
            Custom
        }

        /// <summary>二级列表当前停留的分组，编辑取消后回到这里。</summary>
        private PresetGroup _currentGroup = PresetGroup.Builtin;

        /// <summary>编辑器是从二级列表打开的：取消时回列表，而不是回一级菜单。</summary>
        private bool _editorFromGroup;

        private int _historyIndex = -1;
        private bool _busy;

        /// <summary>正在执行命令的取消源，停止按钮与关闭窗口时触发。</summary>
        private CancellationTokenSource _cancelSource;

        /// <summary>用户是否点了停止：用于把取消结果与真正的执行失败区分开。</summary>
        private bool _stopRequested;

        /// <summary>按下常用命令按钮时弹层是否已展开：StaysOpen=false 会先自动关闭，点击需据此判断是收起还是重新打开。</summary>
        private bool _presetOpenOnPress;

        /// <summary>窗口初始化期间为 true：此时下拉框赋默认值不应写回配置。</summary>
        private bool _loadingSettings = true;

        /// <summary>纯文本镜像：复制、超长截断与行数统计都以它为准，界面颜色不影响内容。</summary>
        private readonly StringBuilder _plainOutput = new StringBuilder();

        /// <summary>流式输出按行着色，未收到换行的半截内容先留在这里。</summary>
        private readonly StringBuilder _lineBuffer = new StringBuilder();

        private Paragraph _outputParagraph;

        /// <summary>当前最长的一行，用来把文档宽度收紧到刚好容纳，避免永远显示横向滚动条。</summary>
        private string _longestLine = string.Empty;

        /// <summary>当前显示的行数，用于按行数裁剪。</summary>
        private int _displayLineCount;

        /// <summary>是否出现了更长的行，需要重算文档宽度。</summary>
        private bool _longestLineDirty;

        /// <summary>上次滚动到末尾与重算宽度的时间，用于节流。</summary>
        private int _lastScrollTick;
        private int _lastWidthTick;

        /// <summary>后台推来的原始输出，由渲染定时器按帧消费。</summary>
        private readonly StringBuilder _pendingOutput = new StringBuilder();

        /// <summary>渲染定时器：分帧把缓冲渲染到文档，避免 UI 线程长时间被占满。</summary>
        private DispatcherTimer _renderTimer;

        /// <summary>命令是否已结束、等待缓冲渲染完后收尾。</summary>
        private bool _pendingFinish;
        private string _pendingFinishError;

        /// <summary>窗口已关闭：后台回调不应再启动渲染或操作界面。</summary>
        private bool _windowClosed;

        private readonly Stopwatch _stopwatch = new Stopwatch();

        private static readonly Dictionary<string, CommandWindow> openWindows =
            new Dictionary<string, CommandWindow>();

        /// <summary>标题栏设备图标的数据源：设备类型轮廓与 ROOT 角标取自该设备。</summary>
        public Device DeviceBadge { get; set; }

        public CommandWindow(string adbPath, string serial, string deviceName,
            IList<Device> devices = null, Device device = null)
        {
            InitializeComponent();

            DeviceBadge = device;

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
            _deviceName = string.IsNullOrWhiteSpace(deviceName) ? _serial : deviceName;
            _windowKey = _serial;

            subtitleText.Text = _deviceName;
            Title = L.Get("S0874") + " " + _deviceName;

            // 弹层是 StaysOpen=false，点按钮本身会先触发关闭，这里先记住按下前的状态
            presetButton.PreviewMouseLeftButtonDown += (s, e) =>
                _presetOpenOnPress = presetPopup != null && presetPopup.IsOpen;

            modeBox.SelectedIndex = (int)CommandMode.Shell;
            BuildDeviceList(devices);
            BuildPresets();
            LoadCustomPresets();
            BuildPresetRoot();
            LoadTimeoutSelection();
            LoadHistory();

            // 初始化完成后才允许超时下拉把选择写回配置，避免打开窗口就产生一次写入
            _loadingSettings = false;
            UpdateStatus(L.Get("S0875"), NormalBrush);

            Closed += (s, e) =>
            {
                _windowClosed = true;
                CancelRunning();
                StopRenderTimer();
            };
        }

        /// <summary>同一台设备只保留一个命令台窗口，重复打开带到前台。</summary>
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

        /// <summary>主界面退出时关闭所有已打开的命令台窗口。</summary>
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
            AddPreset(L.Get("S0876"), "dumpsys activity activities | grep mResumedActivity", CommandMode.Shell);
            AddPreset(L.Get("S0877"), "dumpsys window | grep mCurrentFocus", CommandMode.Shell);
            AddPreset(L.Get("S0878"), "wm size; wm density", CommandMode.Shell);
            AddPreset(L.Get("S0879"), "dumpsys battery", CommandMode.Shell);
            AddPreset(L.Get("S0880"), "ip -f inet addr show", CommandMode.Shell);
            AddPreset(L.Get("S0881"), "df -h", CommandMode.Shell);
            AddPreset(L.Get("S0882"), "logcat -d -t 100", CommandMode.Shell);
            AddPreset(L.Get("S0254"), "pm list packages -3", CommandMode.Shell);
            AddPreset(L.Get("S0883"), "cat /proc/cpuinfo | head -n 30", CommandMode.Shell);
            AddPreset(L.Get("S0884"), "cat /proc/uptime", CommandMode.Shell);
            AddPreset(L.Get("S0885"), "ime list -s", CommandMode.Shell);
            AddPreset(L.Get("S0886"), "dumpsys activity top -a | head -n 40", CommandMode.Shell);

            // 需要用户填内容的位置统一用 "<占位说明>"，并在菜单里提示要改成什么，
            // 免得照着示例直接执行、把文件装错或推错目录
            AddPreset(L.Get("S0887"), L.Get("S0888"), CommandMode.Adb,
                L.Get("S2569"));
            AddPreset(L.Get("S0889"), L.Get("S0890"), CommandMode.Adb,
                L.Get("S0891"));
            AddPreset(L.Get("S0892"), L.Get("S0893"), CommandMode.Adb,
                L.Get("S0894"));
            AddPreset(L.Get("S0895"), L.Get("S0896"), CommandMode.Adb,
                L.Get("S0897"));
            AddPreset(L.Get("S0477"), "reboot", CommandMode.Adb);

            // 全局命令不针对某台设备，用纯 adb 方式只补 adb 路径，避免多设备时被硬加 -s
            AddPreset(L.Get("S0898"), "devices -l", CommandMode.Raw);
            AddPreset(L.Get("S0899"), "version", CommandMode.Raw);
            AddPreset(L.Get("S0900"), L.Get("S0901"), CommandMode.Raw,
                L.Get("S0902"));
            AddPreset(L.Get("S0199"), "kill-server" + Environment.NewLine + "start-server", CommandMode.Raw);
        }

        /// <summary>
        /// 每条常用命令带一个小徽标标明执行方式：shell、adb 设备、纯 adb。
        /// 后两者都用 adb 命令，区别在于是否自动补 -s 指定设备。
        /// </summary>
        private void AddPreset(string name, string command, CommandMode mode, string hint = null)
        {
            PresetData preset = new PresetData
            {
                Name = name,
                Command = command,
                Mode = mode,
                Hint = hint
            };
            ApplyPresetBadge(preset);
            _presets.Add(preset);
        }

        /// <summary>按执行方式补齐徽标文案与配色，内置与自定义命令共用。</summary>
        private static void ApplyPresetBadge(PresetData preset)
        {
            switch (preset.Mode)
            {
                case CommandMode.Adb:
                    preset.BadgeText = L.Get("S0903");
                    preset.Tip = L.Get("S0904");
                    preset.BadgeBackground = BadgeAdbBackground;
                    preset.BadgeForeground = BadgeAdbForeground;
                    break;
                case CommandMode.Raw:
                    preset.BadgeText = L.Get("S0905");
                    preset.Tip = L.Get("S0906");
                    preset.BadgeBackground = BadgeRawBackground;
                    preset.BadgeForeground = BadgeRawForeground;
                    break;
                default:
                    preset.BadgeText = "shell";
                    preset.Tip = L.Get("S0907");
                    preset.BadgeBackground = BadgeShellBackground;
                    preset.BadgeForeground = BadgeShellForeground;
                    break;
            }
        }

        /// <summary>从全局配置读回自定义命令；单条损坏只跳过那一条。</summary>
        private void LoadCustomPresets()
        {
            _customPresets.Clear();

            foreach (CommandPresetStore.Entry entry in CommandPresetStore.Load())
            {
                _customPresets.Add(CreateCustomPreset(entry.Name, entry.Command, ParseMode(entry.Mode)));
            }
        }

        private static PresetData CreateCustomPreset(string name, string command, CommandMode mode)
        {
            PresetData preset = new PresetData
            {
                Name = ResolvePresetName(name, command),
                Command = command ?? string.Empty,
                Mode = mode,
                IsCustom = true
            };
            ApplyPresetBadge(preset);
            return preset;
        }

        /// <summary>名称留空时用命令首行代替，过长就截断，菜单里不至于被省略号盖住。</summary>
        private static string ResolvePresetName(string name, string command)
        {
            string value = (name ?? string.Empty).Trim();
            if (value.Length == 0) value = FirstLine(command);
            return value.Length > 20 ? value.Substring(0, 20) : value;
        }

        /// <summary>方式在配置里以 shell / adb / raw 字符串保存，读回时转成枚举。</summary>
        private static CommandMode ParseMode(string value)
        {
            if (string.Equals(value, "adb", StringComparison.OrdinalIgnoreCase)) return CommandMode.Adb;
            if (string.Equals(value, "raw", StringComparison.OrdinalIgnoreCase)) return CommandMode.Raw;
            return CommandMode.Shell;
        }

        private static string ModeKey(CommandMode mode)
        {
            switch (mode)
            {
                case CommandMode.Adb: return "adb";
                case CommandMode.Raw: return "raw";
                default: return "shell";
            }
        }

        /// <summary>
        /// 把自定义指令整体写回全局配置。写失败时 <see cref="Globals.AppSettings"/> 已经把原因写进全局日志，
        /// 这里返回 false，交给界面提示用户。
        /// </summary>
        private bool SaveCustomPresets()
        {
            List<CommandPresetStore.Entry> entries = new List<CommandPresetStore.Entry>();
            foreach (PresetData preset in _customPresets)
            {
                entries.Add(new CommandPresetStore.Entry
                {
                    Name = preset.Name,
                    Mode = ModeKey(preset.Mode),
                    Command = preset.Command
                });
            }

            return CommandPresetStore.Save(entries);
        }

        /// <summary>
        /// 配置写盘失败的统一提示：状态栏标红 + 全局提示框，与程序其它配置错误的反馈方式一致。
        /// 具体原因已由配置层写入全局日志（logs\AppList-*.log）。
        /// </summary>
        private void ShowCommandConfigError(string summary)
        {
            UpdateStatus(summary + L.Get("S1908"), ErrorBrush);
            Dialogs.Show(summary + L.Get("S1909")
                    + L.Get("S1910"),
                L.Get("S1911"), MessageBoxImage.Warning, this);
        }

        /// <summary>
        /// 一级菜单：两个分组入口，带各自条数与一句说明。
        /// 内置有二十多条，平铺会让自定义沉到列表底部，分组后点一次就能直达。
        /// </summary>
        private void BuildPresetRoot()
        {
            if (presetRootPanel == null) return;

            presetRootPanel.Children.Clear();
            presetRootPanel.Children.Add(CreatePresetRootRow(
                L.Get("S1912"), _presets.Count +  " " + L.Get("S2570"),
                false, () => ShowPresetGroup(PresetGroup.Builtin)));
            presetRootPanel.Children.Add(CreatePresetRootRow(
                L.Get("S1913"), (_customPresets.Count > 0 ? _customPresets.Count + " " + L.Get("S0939") : L.Get("S1914"))
                    + " " + L.Get("S1915"),
                true, () => ShowPresetGroup(PresetGroup.Custom)));
        }

        /// <summary>
        /// 一级菜单的一行：左侧圆角图标块 + 加粗标题/说明，右侧箭头。
        /// 内置用冷灰图标、自定义用蓝色图标，配色与二级标题的彩条保持一致。
        /// </summary>
        private Border CreatePresetRootRow(string title, string subtitle, bool isCustom, Action enter)
        {
            Grid layout = new Grid();
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Border tile = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(8),
                VerticalAlignment = VerticalAlignment.Center,
                Background = isCustom ? PresetCustomTileBrush : PresetSectionTileBrush
            };
            tile.Child = new Path
            {
                Data = (Geometry)FindResource(isCustom ? "IconPencil" : "IconCode"),
                Stroke = isCustom ? PresetCustomBrush : PresetSectionBrush,
                StrokeThickness = 1.6,
                Stretch = Stretch.Uniform,
                Width = 15,
                Height = 15,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            layout.Children.Add(tile);

            StackPanel texts = new StackPanel
            {
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            texts.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = isCustom ? PresetCustomBrush : PresetSectionBrush
            });
            texts.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 10.5,
                Foreground = PresetHintBrush,
                Margin = new Thickness(0, 2, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(texts, 1);
            layout.Children.Add(texts);

            Path arrow = new Path
            {
                Data = Geometry.Parse("M2,2 L6,6 L2,10"),
                Stroke = PresetHintBrush,
                StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 2, 0)
            };
            Grid.SetColumn(arrow, 2);
            layout.Children.Add(arrow);

            Border row = new Border
            {
                Background = Brushes.Transparent,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 8, 8, 8),
                Margin = new Thickness(0, 2, 0, 2),
                Cursor = Cursors.Hand,
                Child = layout
            };
            Brush hover = isCustom ? PresetCustomRowHoverBrush : PresetHoverBrush;
            row.MouseEnter += (s, e) => row.Background = hover;
            row.MouseLeave += (s, e) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += (s, e) => enter();
            return row;
        }

        private void ShowPresetRoot()
        {
            BuildPresetRoot();

            presetGroupView.Visibility = Visibility.Collapsed;
            presetEditorView.Visibility = Visibility.Collapsed;
            presetRootView.Visibility = Visibility.Visible;
        }

        /// <summary>二级菜单：只列一个分组；自定义分组额外露出新建入口。</summary>
        private void ShowPresetGroup(PresetGroup group)
        {
            _currentGroup = group;
            bool isCustom = group == PresetGroup.Custom;

            presetGroupTitle.Text = isCustom ? L.Get("S1913") : L.Get("S1912");
            presetGroupTitle.Foreground = isCustom ? PresetCustomBrush : PresetSectionBrush;
            if (presetGroupAccent != null)
            {
                presetGroupAccent.Background = isCustom ? PresetCustomAccent : PresetSectionAccent;
            }
            presetGroupAddButton.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;

            presetPanel.Children.Clear();
            List<PresetData> items = isCustom ? _customPresets : _presets;
            if (items.Count == 0)
            {
                presetPanel.Children.Add(new TextBlock
                {
                    Text = L.Get("S1916"),
                    FontSize = 11.5,
                    Foreground = PresetHintBrush,
                    Margin = new Thickness(12, 10, 10, 10)
                });
            }
            else
            {
                foreach (PresetData preset in items)
                {
                    presetPanel.Children.Add(CreatePresetRow(preset));
                }
            }

            presetRootView.Visibility = Visibility.Collapsed;
            presetEditorView.Visibility = Visibility.Collapsed;
            presetGroupView.Visibility = Visibility.Visible;
        }

        private void PresetBack_Click(object sender, RoutedEventArgs e)
        {
            ShowPresetRoot();
        }

        private Border CreatePresetRow(PresetData preset)
        {
            Grid layout = new Grid();
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            if (preset.IsCustom)
            {
                // 给修改 / 删除留一列，鼠标移上去才显示，平时不抢视线
                layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            }

            // 名称一行；命令里带 <占位> 的再补一行说明要改成什么
            StackPanel texts = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center
            };
            texts.Children.Add(new TextBlock
            {
                Text = preset.Name,
                FontSize = 12.5,
                Foreground = PresetTextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            if (!string.IsNullOrWhiteSpace(preset.Hint))
            {
                texts.Children.Add(new TextBlock
                {
                    Text = preset.Hint,
                    FontSize = 10.5,
                    Foreground = PresetHintBrush,
                    Margin = new Thickness(0, 2, 0, 0),
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }
            layout.Children.Add(texts);

            Border badge = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Background = preset.BadgeBackground
            };
            badge.Child = new TextBlock
            {
                Text = preset.BadgeText,
                FontSize = 10.5,
                Foreground = preset.BadgeForeground
            };
            Grid.SetColumn(badge, 1);
            layout.Children.Add(badge);

            // 自定义行常驻浅蓝底，内置行透明：即使不看分组标题也能分辨
            Brush rowBrush = preset.IsCustom ? PresetCustomRowBrush : Brushes.Transparent;
            Brush rowHoverBrush = preset.IsCustom ? PresetCustomRowHoverBrush : PresetHoverBrush;

            Border row = new Border
            {
                Background = rowBrush,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 6, 9, 6),
                Margin = new Thickness(8, 1, 8, 1),
                Cursor = Cursors.Hand,
                Child = layout,
                ToolTip = preset.Name + "：" + preset.Command + "\r\n"
                    + (string.IsNullOrWhiteSpace(preset.Hint) ? preset.Tip : preset.Hint + "\r\n" + preset.Tip)
            };

            if (preset.IsCustom)
            {
                // Hidden 而不是 Collapsed：保留右侧宽度，悬停显形时名称列不会跟着跳动
                StackPanel actions = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0),
                    Visibility = Visibility.Hidden
                };
                actions.Children.Add(CreatePresetActionButton("IconPencil", L.Get("S1917"),
                    () => ShowPresetEditor(preset)));
                actions.Children.Add(CreatePresetActionButton("IconTrash", L.Get("S1918"),
                    () => DeleteCustomPreset(preset)));
                Grid.SetColumn(actions, 2);
                layout.Children.Add(actions);

                // 悬停才显形：菜单整体保持干净，需要时一眼能找到改动入口
                row.MouseEnter += (s, e) => actions.Visibility = Visibility.Visible;
                row.MouseLeave += (s, e) => actions.Visibility = Visibility.Hidden;
            }

            row.MouseEnter += (s, e) => row.Background = rowHoverBrush;
            row.MouseLeave += (s, e) => row.Background = rowBrush;
            row.MouseLeftButtonUp += (s, e) =>
            {
                if (IsInsideButton(e.OriginalSource)) return;
                ApplyPreset(preset);
            };
            return row;
        }

        private Button CreatePresetActionButton(string iconKey, string tip, Action action)
        {
            Path icon = new Path
            {
                Style = (Style)FindResource("MenuIconInlinePath"),
                Data = (Geometry)FindResource(iconKey),
                VerticalAlignment = VerticalAlignment.Center
            };

            Button button = new Button
            {
                Style = (Style)FindResource("PresetIconButtonStyle"),
                Content = icon,
                ToolTip = tip
            };
            button.Click += (s, e) =>
            {
                e.Handled = true;
                action();
            };
            return button;
        }

        /// <summary>行本身可点击，右侧的小图标按钮不能顺带触发「填入命令」。</summary>
        private static bool IsInsideButton(object source)
        {
            DependencyObject current = source as DependencyObject;
            while (current != null)
            {
                if (current is ButtonBase) return true;

                // 只有可视化元素才能往上取父级，Run 这类内容元素直接结束
                Visual visual = current as Visual;
                current = visual == null ? null : VisualTreeHelper.GetParent(visual);
            }
            return false;
        }

        private void PresetButton_Click(object sender, RoutedEventArgs e)
        {
            if (presetPopup == null) return;

            bool wasOpen = _presetOpenOnPress;
            _presetOpenOnPress = false;

            if (wasOpen)
            {
                presetPopup.IsOpen = false;
                return;
            }

            // 每次展开都回到一级菜单，不残留上次的分组与编辑状态
            _editingPreset = null;
            ShowPresetRoot();
            presetPopup.IsOpen = true;
        }

        /// <summary>选中一条常用命令：先切执行方式，再把命令填进输入框，不自动执行。</summary>
        private void ApplyPreset(PresetData preset)
        {
            if (preset == null) return;

            presetPopup.IsOpen = false;

            // 先切方式：设备 shell 与 adb 命令才会用到设备下拉框
            modeBox.SelectedIndex = (int)preset.Mode;

            string command = preset.Command;
            inputBox.Text = command;
            inputBox.Focus();

            // 只有带参数说明的内置命令才认 <占位>，避免误中自定义命令里的重定向符号
            int start = string.IsNullOrWhiteSpace(preset.Hint) ? -1 : command.IndexOf('<');
            int end = start < 0 ? -1 : command.IndexOf('>', start + 1);
            if (start >= 0 && end > start)
            {
                inputBox.Select(start, end - start + 1);
            }
            else
            {
                inputBox.CaretIndex = command.Length;
            }
        }

        private void PresetAdd_Click(object sender, RoutedEventArgs e)
        {
            ShowPresetEditor(null);
        }

        private void PresetCancel_Click(object sender, RoutedEventArgs e)
        {
            ClosePresetEditor();
        }

        /// <summary>在弹层里切换成编辑视图：<paramref name="preset"/> 为空表示新建。</summary>
        private void ShowPresetEditor(PresetData preset)
        {
            _editingPreset = preset;

            presetEditorTitle.Text = preset == null ? L.Get("S0335") : L.Get("S1919");
            presetNameBox.Text = preset == null ? string.Empty : preset.Name;
            presetCommandBox.Text = preset == null ? string.Empty : preset.Command;

            CommandMode mode = preset == null ? CurrentMode() : preset.Mode;
            presetModeBox.SelectedIndex = (int)mode;

            // 记住从哪一层进来：取消时回二级列表，还是回一级菜单
            _editorFromGroup = presetGroupView != null
                && presetGroupView.Visibility == Visibility.Visible;

            presetRootView.Visibility = Visibility.Collapsed;
            presetGroupView.Visibility = Visibility.Collapsed;
            presetEditorView.Visibility = Visibility.Visible;
            presetNameBox.Focus();
        }

        /// <summary>关闭编辑器并回到进入前的那一层，不打断原来的浏览位置。</summary>
        private void ClosePresetEditor()
        {
            _editingPreset = null;

            if (_editorFromGroup)
            {
                ShowPresetGroup(_currentGroup);
            }
            else
            {
                ShowPresetRoot();
            }
        }

        private void PresetSave_Click(object sender, RoutedEventArgs e)
        {
            string command = (presetCommandBox.Text ?? string.Empty).TrimEnd('\r', '\n');
            if (command.Trim().Length == 0)
            {
                UpdateStatus(L.Get("S1920"), ErrorBrush);
                presetCommandBox.Focus();
                return;
            }

            string name = ResolvePresetName(presetNameBox.Text, command);

            ComboBoxItem modeItem = presetModeBox.SelectedItem as ComboBoxItem;
            CommandMode mode = ParseMode(modeItem == null ? null : modeItem.Tag as string);

            PresetData target = _editingPreset;
            if (target == null)
            {
                _customPresets.Add(CreateCustomPreset(name, command, mode));
            }
            else
            {
                target.Name = name;
                target.Command = command;
                target.Mode = mode;
                ApplyPresetBadge(target);
            }

            bool saved = SaveCustomPresets();
            _editingPreset = null;

            // 保存后停在自定义分组，方便确认新条目的名称与方式
            ShowPresetGroup(PresetGroup.Custom);
            if (saved)
            {
                UpdateStatus(L.Get("S1921") + name + L.Get("S2592"), OkBrush);
            }
            else
            {
                ShowCommandConfigError(L.Get("S1922") + name + L.Get("S1923"));
            }
        }

        private void DeleteCustomPreset(PresetData preset)
        {
            if (preset == null) return;

            if (!Dialogs.Confirm(L.Get("S1924") + preset.Name + L.Get("S1925"), L.Get("S1926"), this,
                L.Get("S0119"), danger: true, icon: MessageBoxImage.Warning))
            {
                return;
            }

            _customPresets.Remove(preset);
            bool saved = SaveCustomPresets();
            ShowPresetGroup(PresetGroup.Custom);

            if (saved)
            {
                UpdateStatus(L.Get("S1927") + preset.Name + L.Get("S2592"), NormalBrush);
            }
            else
            {
                ShowCommandConfigError(L.Get("S1922") + preset.Name + L.Get("S1928"));
            }
        }

        /// <summary>
        /// 设备下拉框：常驻第一行，默认选中打开窗口时的当前设备。
        /// 列表来自主界面的刷新结果，窗口打开期间新接入的设备需要重开窗口才会出现。
        /// </summary>
        private void BuildDeviceList(IList<Device> devices)
        {
            _deviceChoices.Clear();

            List<Device> candidates = new List<Device>();
            if (devices != null)
            {
                foreach (Device device in devices)
                {
                    if (device == null || string.IsNullOrWhiteSpace(device.DeviceMark)) continue;
                    if (candidates.Any(d => string.Equals(d.DeviceMark, device.DeviceMark,
                        StringComparison.OrdinalIgnoreCase))) continue;
                    candidates.Add(device);
                }
            }

            if (_serial.Length > 0 && !candidates.Any(d => string.Equals(d.DeviceMark, _serial,
                StringComparison.OrdinalIgnoreCase)))
            {
                candidates.Insert(0, new Device { DeviceMark = _serial, DeviceInfo = _deviceName, ShowDeviceName = _deviceName });
            }

            foreach (Device device in candidates)
            {
                // ShowDeviceName 里已经带连接标识时不再重复拼一次，避免设备名被撑长后只能看到省略号
                string label = string.IsNullOrWhiteSpace(device.ShowDeviceName)
                    ? device.DeviceMark
                    : device.ShowDeviceName;
                if (label.IndexOf(device.DeviceMark, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    label = label + " · " + device.DeviceMark;
                }

                _deviceChoices.Add(new DeviceChoice { Label = label, Serial = device.DeviceMark });
            }

            deviceBox.ItemsSource = _deviceChoices;
            DeviceChoice selected = _deviceChoices.FirstOrDefault(c => string.Equals(c.Serial, _serial,
                StringComparison.OrdinalIgnoreCase));
            deviceBox.SelectedItem = selected ?? _deviceChoices.FirstOrDefault();
            ApplyDeviceAvailability(CurrentMode());
        }

        /// <summary>
        /// 设备下拉的可操作状态：设备 shell 与 adb 命令会用它补 -s。
        /// 纯 adb 指令把标签与下拉一起淡化，并在悬停里说明原因，避免"看着能选其实没用"。
        /// </summary>
        private void ApplyDeviceAvailability(CommandMode mode)
        {
            if (deviceBox == null) return;

            // 设备 shell 与 adb 命令都会自动补 -s，只有纯 adb 指令按用户原文执行
            bool enabled = mode != CommandMode.Raw;
            deviceBox.IsEnabled = enabled;
            deviceBox.ToolTip = enabled
                ? L.Get("S1929")
                : L.Get("S1930");

            if (deviceLabel != null) deviceLabel.Opacity = enabled ? 1 : 0.45;
            deviceBox.Opacity = enabled ? 1 : 0.7;
        }

        private void Mode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            CommandMode mode = CurrentMode();
            ApplyDeviceAvailability(mode);

            if (_busy) return;

            switch (mode)
            {
                case CommandMode.Adb:
                    UpdateStatus(L.Get("S1931"), NormalBrush);
                    break;
                case CommandMode.Raw:
                    UpdateStatus(L.Get("S1932"), NormalBrush);
                    break;
                default:
                    UpdateStatus(L.Get("S1933"), NormalBrush);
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
            // 常用命令弹层展开时 Esc 只收起弹层，不关窗口
            if (e.Key == Key.Escape && presetPopup != null && presetPopup.IsOpen)
            {
                presetPopup.IsOpen = false;
                e.Handled = true;
                return;
            }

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
                UpdateStatus(L.Get("S1934"), ErrorBrush);
                inputBox.Focus();
                return;
            }

            _busy = true;
            _stopRequested = false;
            _pendingFinish = false;
            _pendingFinishError = null;
            runButton.IsEnabled = false;
            stopButton.IsEnabled = true;
            ResetOutput();
            _stopwatch.Restart();
            StartRenderTimer();

            _cancelSource = new CancellationTokenSource();
            CancellationToken token = _cancelSource.Token;

            CommandMode mode = CurrentMode();
            string[] fullCommands = new string[commands.Count];
            for (int i = 0; i < commands.Count; i++)
            {
                fullCommands[i] = BuildCommand(commands[i], mode);
                AddHistory(commands[i]);
            }

            UpdateStatus(mode == CommandMode.Shell
                ? L.Get("S1935")
                : L.Get("S1936"), NormalBrush);

            CmdExecutor.ExecuteCommandStreamingAsync(
                fullCommands,
                AppendOutput,
                result => OnRunFinished(null),
                err =>
                {
                    OnRunFinished(err);
                    return true;
                },
                SelectedTimeoutSeconds(),
                token);
        }

        /// <summary>停止当前命令：取消后台执行，进程树由 CmdExecutor 结束。</summary>
        private void Stop_Click(object sender, RoutedEventArgs e)
        {
            if (!_busy) return;

            _stopRequested = true;
            stopButton.IsEnabled = false;
            UpdateStatus(L.Get("S1937"), NormalBrush);

            CancellationTokenSource source = _cancelSource;
            if (source != null)
            {
                try { source.Cancel(); } catch { }
            }
        }

        /// <summary>窗口关闭时取消仍在执行的命令，避免后台线程继续往已关闭的窗口推输出。</summary>
        private void CancelRunning()
        {
            if (!_busy) return;

            _stopRequested = true;
            CancellationTokenSource source = _cancelSource;
            if (source != null)
            {
                try { source.Cancel(); } catch { }
            }
        }

        /// <summary>与 modeBox 下拉顺序对应的执行方式。</summary>
        private CommandMode CurrentMode()
        {
            int index = modeBox.SelectedIndex;
            if (index == (int)CommandMode.Adb) return CommandMode.Adb;
            if (index == (int)CommandMode.Raw) return CommandMode.Raw;
            return CommandMode.Shell;
        }

        /// <summary>设备 shell 与 adb 命令共用选中的设备；没有选择时退回打开窗口时的当前设备。</summary>
        private string SelectedSerialArg()
        {
            DeviceChoice choice = deviceBox.SelectedItem as DeviceChoice;
            string serial = choice == null ? null : choice.Serial;
            return Globals.QuoteSerial(string.IsNullOrWhiteSpace(serial) ? _serial : serial);
        }

        /// <summary>
        /// 三种拼装方式：
        /// 设备 shell 自动加 -s（选中设备）与 shell，并对管道、重定向整体加引号；
        /// adb 命令自动补 -s 与设备，但命令本身、引号和参数全部由用户写；
        /// 纯 adb 指令只补 adb 路径，-s 等参数也由用户自己写。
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
            return _adbPath + " -s " + SelectedSerialArg() + " shell " + tail;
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

        /// <summary>超时是全局配置：打开窗口时按配置选中对应档位，配置非法就回到 60 秒。</summary>
        private void LoadTimeoutSelection()
        {
            string target = Globals.AppSettings.COMMAND_TIMEOUT_SECONDS.ToString();

            foreach (object entry in timeoutBox.Items)
            {
                ComboBoxItem item = entry as ComboBoxItem;
                if (item != null && string.Equals(item.Tag as string, target, StringComparison.Ordinal))
                {
                    timeoutBox.SelectedItem = item;
                    return;
                }
            }

            timeoutBox.SelectedIndex = 2;
        }

        /// <summary>下拉改动后立刻写回全局配置，下次打开（包括其它设备的窗口）都沿用。</summary>
        private void Timeout_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingSettings || timeoutBox == null) return;

            Globals.AppSettings.COMMAND_TIMEOUT_SECONDS = SelectedTimeoutSeconds();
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
            _pendingOutput.Clear();
            _lineBuffer.Clear();
            _longestLine = string.Empty;
            _displayLineCount = 0;
            _longestLineDirty = false;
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
        /// 流式回调只把原始输出放进缓冲，真正的解析、着色与渲染交给渲染定时器按帧完成，
        /// 避免后台推送快于 UI 渲染时把消息队列和 UI 线程一起拖死。
        /// </summary>
        private void AppendOutput(string chunk)
        {
            if (string.IsNullOrEmpty(chunk)) return;

            _pendingOutput.Append(chunk);

            // 极端情况下渲染长期落后，限制缓冲体积，丢弃最旧的部分
            const int maxPending = 4 * 1024 * 1024;
            if (_pendingOutput.Length > maxPending)
            {
                _pendingOutput.Remove(0, _pendingOutput.Length - maxPending / 2);
            }
        }

        /// <summary>命令执行结束（成功或失败）时只登记结果，由渲染定时器在缓冲清空后收尾。</summary>
        private void OnRunFinished(string error)
        {
            if (_windowClosed) return;

            _pendingFinish = true;
            _pendingFinishError = error;
            StartRenderTimer();
        }

        private void StartRenderTimer()
        {
            if (_renderTimer == null)
            {
                _renderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(RenderIntervalMs) };
                _renderTimer.Tick += RenderTimer_Tick;
            }
            if (!_renderTimer.IsEnabled) _renderTimer.Start();
        }

        private void StopRenderTimer()
        {
            if (_renderTimer != null) _renderTimer.Stop();
        }

        private void RenderTimer_Tick(object sender, EventArgs e)
        {
            RenderPendingLines();

            if (!_pendingFinish) return;
            if (_pendingOutput.Length > 0) return;
            // 还有完整行没渲染完，下一帧继续
            if (IndexOfNewline(_lineBuffer) >= 0) return;

            string error = _pendingFinishError;
            _pendingFinish = false;
            _pendingFinishError = null;
            StopRenderTimer();
            FinishRun(error);
        }

        /// <summary>每帧从缓冲里取有限的行渲染到文档，让输入事件有机会插入。</summary>
        private void RenderPendingLines()
        {
            if (_pendingOutput.Length > 0)
            {
                _lineBuffer.Append(_pendingOutput.ToString());
                _pendingOutput.Clear();
            }

            int length = _lineBuffer.Length;
            if (length == 0) return;

            int linesRendered = 0;
            int charsRendered = 0;
            int consumed = 0;

            while (consumed < length && linesRendered < MaxLinesPerFrame && charsRendered < MaxCharsPerFrame)
            {
                int newline = -1;
                for (int i = consumed; i < length; i++)
                {
                    if (_lineBuffer[i] == '\n')
                    {
                        newline = i;
                        break;
                    }
                }
                if (newline < 0) break;

                int lineLength = newline - consumed;
                string line = _lineBuffer.ToString(consumed, lineLength);
                if (line.EndsWith("\r", StringComparison.Ordinal))
                {
                    line = line.Substring(0, line.Length - 1);
                }
                line = StripAnsiControl(line);

                AppendLine(line, BrushForLine(line));
                charsRendered += lineLength + 1;
                linesRendered++;
                consumed = newline + 1;
            }

            // 长时间没有换行的超长尾部单独成行，避免一直攒在缓冲里
            if (consumed < length && linesRendered < MaxLinesPerFrame)
            {
                int tailLength = length - consumed;
                if (tailLength > 4096)
                {
                    string partial = StripAnsiControl(_lineBuffer.ToString(consumed, tailLength));
                    AppendLine(partial, BrushForLine(partial));
                    consumed = length;
                    linesRendered++;
                }
            }

            if (consumed > 0)
            {
                _lineBuffer.Remove(0, consumed);
            }

            if (linesRendered > 0)
            {
                FinishOutputBatch();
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

        /// <summary>
        /// 剥离终端控制序列：设备上的 top 等交互式命令会输出 ESC[ 开头的 CSI 序列
        /// 与 ESC] 开头的 OSC 序列，纯文本控件不解析它们，直接显示就是乱码。
        /// </summary>
        private static string StripAnsiControl(string line)
        {
            if (string.IsNullOrEmpty(line) || line.IndexOf('\u001b') < 0) return line;

            StringBuilder builder = new StringBuilder(line.Length);
            int i = 0;
            while (i < line.Length)
            {
                char c = line[i];
                if (c != '\u001b')
                {
                    builder.Append(c);
                    i++;
                    continue;
                }

                i++;
                if (i >= line.Length) break;

                char next = line[i];
                if (next == '[')
                {
                    // CSI：参数与中间字节之后，遇到 0x40-0x7E 的结束字节为止
                    i++;
                    while (i < line.Length)
                    {
                        char ch = line[i];
                        i++;
                        if (ch >= '\u0040' && ch <= '\u007e') break;
                    }
                }
                else if (next == ']')
                {
                    // OSC：以 BEL 或 ESC \ 结束
                    i++;
                    while (i < line.Length)
                    {
                        char ch = line[i];
                        if (ch == '\u0007')
                        {
                            i++;
                            break;
                        }
                        if (ch == '\u001b' && i + 1 < line.Length && line[i + 1] == '\\')
                        {
                            i += 2;
                            break;
                        }
                        i++;
                    }
                }
                else if (next == '(' || next == ')' || next == '*' || next == '+' || next == '#')
                {
                    // 字符集选择这类三字节序列
                    i += 2;
                }
                else
                {
                    // 其余两字节 ESC 序列
                    i++;
                }
            }

            return builder.ToString();
        }

        /// <summary>
        /// 单行配色：识别到 logcat 级别的行才按级别上色（V 灰、D 蓝、I 绿、W 黄、E/F/A 红）；
        /// 普通指令的输出仍用默认绿色，只在命中 adb 失败特征时标红。
        /// </summary>
        private static Brush BrushForLine(string line)
        {
            switch (LogLevelOf(line))
            {
                case 'V': return OutputVerboseBrush;
                case 'D': return OutputDebugBrush;
                case 'W': return OutputWarnBrush;
                case 'E':
                case 'F':
                case 'A': return OutputErrorBrush;
                case 'I': return OutputSuccessBrush;
                default: return LooksLikeErrorLine(line) ? OutputErrorBrush : OutputSuccessBrush;
            }
        }

        /// <summary>取 logcat 行的日志级别字母；不是日志行返回 '\0'。</summary>
        private static char LogLevelOf(string line)
        {
            if (string.IsNullOrEmpty(line)) return '\0';

            Match match = LogTimestampPattern.Match(line);
            if (!match.Success) match = LogBriefPattern.Match(line);
            if (!match.Success) return '\0';

            return char.ToUpperInvariant(match.Groups[1].Value[0]);
        }

        private void AppendLine(string text, Brush foreground)
        {
            if (_outputParagraph == null) return;

            _outputParagraph.Inlines.Add(new Run(text) { Foreground = foreground });
            _outputParagraph.Inlines.Add(new LineBreak());

            if (text.Length > _longestLine.Length)
            {
                _longestLine = text;
                _longestLineDirty = true;
            }

            _plainOutput.AppendLine(text);
            _displayLineCount++;
        }

        /// <summary>
        /// 一个 chunk 的所有行都追加完之后统一收尾：裁剪、更新宽度、滚动。
        /// 逐行做这些会反复触发布局，海量输出时会拖死 UI。
        /// </summary>
        private void FinishOutputBatch()
        {
            TrimOutputIfNeeded();

            int now = Environment.TickCount;
            if (_longestLineDirty && unchecked(now - _lastWidthTick) >= WidthThrottleMs)
            {
                _longestLineDirty = false;
                _lastWidthTick = now;
                UpdatePageWidth();
            }

            if (unchecked(now - _lastScrollTick) >= ScrollThrottleMs)
            {
                _lastScrollTick = now;
                outputBox.ScrollToEnd();
            }
        }

        /// <summary>把还没等到换行的尾巴也显示出来，结束时调用。</summary>
        private void FlushPendingLine()
        {
            if (_lineBuffer.Length == 0) return;

            string partial = StripAnsiControl(_lineBuffer.ToString());
            _lineBuffer.Clear();
            AppendLine(partial, BrushForLine(partial));
        }

        /// <summary>错误回调给的整段 stderr 逐行标红，首行带 [错误] 前缀。</summary>
        private void AppendErrorBlock(string error)
        {
            string[] lines = (error ?? string.Empty).Split(new[] { '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries);

            bool first = true;
            foreach (string raw in lines)
            {
                string line = StripAnsiControl(raw.Trim());
                if (line.Length == 0) continue;

                AppendLine((first ? L.Get("S1938") + " " : string.Empty) + line, OutputErrorBrush);
                first = false;
            }

            if (first)
            {
                AppendLine(L.Get("S1939"), OutputErrorBrush);
            }
        }

        /// <summary>
        /// 超过行数或字符上限后从头部成批丢弃并重建文档。
        /// 一次丢掉一半左右，避免每来一行就重建一次文档。
        /// </summary>
        private void TrimOutputIfNeeded()
        {
            bool tooManyLines = _displayLineCount > MaxOutputLines;
            bool tooManyChars = _plainOutput.Length > MaxOutputChars;
            if (!tooManyLines && !tooManyChars) return;

            int keepLines = MaxOutputLines / 2;
            string text;
            if (tooManyChars)
            {
                int keepChars = MaxOutputChars * 3 / 4;
                text = _plainOutput.ToString(_plainOutput.Length - keepChars, keepChars);
                int newline = text.IndexOf('\n');
                if (newline >= 0) text = text.Substring(newline + 1);
            }
            else
            {
                text = _plainOutput.ToString();
            }

            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int start = lines.Length > keepLines ? lines.Length - keepLines : 0;

            // 清空文档与镜像，保留 _lineBuffer 里尚未凑成整行的尾部
            _plainOutput.Clear();
            _longestLine = string.Empty;
            _displayLineCount = 0;
            if (_outputParagraph != null) _outputParagraph.Inlines.Clear();

            string notice = L.Get("S1940");
            _outputParagraph.Inlines.Add(new Run(notice) { Foreground = OutputTextBrush });
            _outputParagraph.Inlines.Add(new LineBreak());
            _plainOutput.AppendLine(notice);
            _displayLineCount = 1;

            for (int i = start; i < lines.Length; i++)
            {
                string line = lines[i];
                // 重建时按日志级别重新着色，别把之前标红 / 标黄的行统一刷成默认色
                _outputParagraph.Inlines.Add(new Run(line) { Foreground = BrushForLine(line) });
                _outputParagraph.Inlines.Add(new LineBreak());
                _plainOutput.AppendLine(line);
                _displayLineCount++;

                if (line.Length > _longestLine.Length) _longestLine = line;
            }

            _longestLineDirty = false;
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

            // 收尾时强制刷新宽度与滚动，避免被节流吞掉最后一次更新
            _longestLineDirty = false;
            UpdatePageWidth();
            outputBox.ScrollToEnd();

            _stopwatch.Stop();
            _busy = false;
            runButton.IsEnabled = true;
            stopButton.IsEnabled = false;

            CancellationTokenSource source = _cancelSource;
            _cancelSource = null;
            if (source != null)
            {
                try { source.Dispose(); } catch { }
            }

            bool stopped = _stopRequested;
            _stopRequested = false;

            elapsedText.Text = L.Get("S1737") + " " + _stopwatch.Elapsed.TotalSeconds.ToString("0.0") + " " + L.Get("S0654");

            if (stopped)
            {
                UpdateStatus(L.Get("S1941"), NormalBrush);
            }
            else if (string.IsNullOrWhiteSpace(error))
            {
                UpdateStatus(L.Get("S1942"), OkBrush);
            }
            else
            {
                AppendErrorBlock(error);
                UpdateStatus(L.Get("S1943") + FirstLine(error), ErrorBrush);
            }
        }

        private void ClearOutput_Click(object sender, RoutedEventArgs e)
        {
            ResetOutput();
            elapsedText.Text = string.Empty;
            UpdateStatus(L.Get("S1944"), NormalBrush);
        }

        private void CopyOutput_Click(object sender, RoutedEventArgs e)
        {
            string text = _plainOutput.ToString();
            if (string.IsNullOrEmpty(text))
            {
                UpdateStatus(L.Get("S1945"), ErrorBrush);
                return;
            }

            try
            {
                Clipboard.SetText(text);
                UpdateStatus(L.Get("S1946") + text.Length + " " + L.Get("S1947"), OkBrush);
            }
            catch (Exception ex)
            {
                UpdateStatus(L.Get("S1462") + ex.Message, ErrorBrush);
            }
        }

        private void UpdateStatus(string text, Brush brush)
        {
            statusText.Text = text ?? string.Empty;
            statusText.Foreground = brush ?? NormalBrush;
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return L.Get("S0916");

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
