using AdbTools.Common;
using AdbTools.bean;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace AdbTools.Windows
{
    /// <summary>基本信息的摘要块：版本、SDK、安装与更新时间这类短值，每块带一组配色。</summary>
    public sealed class AppStatRow
    {
        public string Label { get; set; }
        public string Value { get; set; }

        /// <summary>顶部色条与标签颜色。</summary>
        public Brush Accent { get; set; }

        /// <summary>块底色。</summary>
        public Brush Tint { get; set; }

        /// <summary>块描边。</summary>
        public Brush TintBorder { get; set; }
    }

    /// <summary>基本信息的明细行：路径、标记这类长文本。Monospace 为 true 时用等宽字体显示。</summary>
    public sealed class AppInfoRow
    {
        public string Label { get; set; }
        public string Value { get; set; }
        public bool Monospace { get; set; }
    }

    /// <summary>权限在系统里的授予方式，决定能不能用 pm grant 改。</summary>
    public enum PermissionKind
    {
        /// <summary>运行时权限，可随时授予或撤销。</summary>
        Runtime = 0,

        /// <summary>安装时由系统授予的常驻权限，命令行不可变更。</summary>
        InstallTime = 1,

        /// <summary>由 AppOps 控制的特殊权限，pm grant 无效，用 appops set 开关。</summary>
        AppOps = 2,

        /// <summary>应用声明了但当前没有拿到，多为签名级权限。</summary>
        RequestedOnly = 3
    }

    /// <summary>
    /// 运行时权限的一行。状态徽标与操作按钮的颜色、图标、提示都由 Granted 推导，
    /// 界面只做绑定，切换权限后重新读取列表即可整体刷新。
    /// </summary>
    public sealed class PermissionRow
    {
        private static readonly Geometry GrantIcon =
            Freeze(Geometry.Parse("M9,16.17 L4.83,12 L3.41,13.41 L9,19 L21,7 L19.59,5.59 Z"));

        private static readonly Geometry RevokeIcon =
            Freeze(Geometry.Parse("M18.3,5.71 L16.89,4.29 L12,9.17 L7.11,4.29 L5.7,5.71 "
                + "L10.59,10.59 L5.7,15.48 L7.11,16.89 L12,12 L16.89,16.89 L18.3,15.48 L13.41,10.59 Z"));

        // 授予用实心绿、撤销用实心红，按钮文字为白色；状态徽标用同色系的浅底加深字
        private static readonly Brush GrantActionBackground = Freeze(Color.FromRgb(0x05, 0x96, 0x69));
        private static readonly Brush RevokeActionBackground = Freeze(Color.FromRgb(0xE1, 0x1D, 0x48));

        private static readonly Brush GrantLabelForeground = Freeze(Color.FromRgb(0x06, 0x5F, 0x46));
        private static readonly Brush GrantBadgeBackground = Freeze(Color.FromRgb(0xD1, 0xFA, 0xE5));
        private static readonly Brush GrantBadgeBorder = Freeze(Color.FromRgb(0x6E, 0xE7, 0xB7));

        private static readonly Brush PendingLabelForeground = Freeze(Color.FromRgb(0x47, 0x55, 0x69));
        private static readonly Brush PendingBadgeBackground = Freeze(Color.FromRgb(0xF1, 0xF5, 0xF9));
        private static readonly Brush PendingBadgeBorder = Freeze(Color.FromRgb(0xCB, 0xD5, 0xE1));

        private static readonly Brush GrantedAccent = Freeze(Color.FromRgb(0x10, 0xB9, 0x81));
        private static readonly Brush PendingAccent = Freeze(Color.FromRgb(0xC3, 0xCC, 0xD9));

        // 权限类型标签：紫=运行时可控制，蓝=常驻，琥珀=AppOps 特殊权限，灰=未获得
        private static readonly Brush RuntimeTagForeground = Freeze(Color.FromRgb(0x6D, 0x28, 0xD9));
        private static readonly Brush RuntimeTagBackground = Freeze(Color.FromRgb(0xED, 0xE9, 0xFE));
        private static readonly Brush InstallTagForeground = Freeze(Color.FromRgb(0x03, 0x69, 0xA1));
        private static readonly Brush InstallTagBackground = Freeze(Color.FromRgb(0xE0, 0xF2, 0xFE));
        private static readonly Brush SpecialTagForeground = Freeze(Color.FromRgb(0xB4, 0x53, 0x09));
        private static readonly Brush SpecialTagBackground = Freeze(Color.FromRgb(0xFE, 0xF3, 0xC7));
        private static readonly Brush MissingTagForeground = Freeze(Color.FromRgb(0x64, 0x74, 0x8B));
        private static readonly Brush MissingTagBackground = Freeze(Color.FromRgb(0xF1, 0xF5, 0xF9));

        public string Name { get; set; }
        public bool Granted { get; set; }
        public PermissionKind Kind { get; set; }

        /// <summary>
        /// 运行时权限用 pm grant / pm revoke，特殊权限用 appops set，
        /// 两者都能在窗口里直接切换；常驻权限与未获得权限只做展示。
        /// </summary>
        public bool CanToggle
        {
            get { return Kind == PermissionKind.Runtime || Kind == PermissionKind.AppOps; }
        }

        /// <summary>特殊权限在这里就是 AppOps 的开关名，去掉 android.permission. 前缀即可。</summary>
        public string OpName { get { return ShortName; } }

        public Visibility ActionVisibility
        {
            get { return CanToggle ? Visibility.Visible : Visibility.Collapsed; }
        }

        public string KindText
        {
            get
            {
                switch (Kind)
                {
                    case PermissionKind.Runtime: return "运行时";
                    case PermissionKind.InstallTime: return "常驻";
                    case PermissionKind.AppOps: return "特殊";
                    default: return "未获得";
                }
            }
        }

        public Brush KindForeground
        {
            get
            {
                switch (Kind)
                {
                    case PermissionKind.Runtime: return RuntimeTagForeground;
                    case PermissionKind.InstallTime: return InstallTagForeground;
                    case PermissionKind.AppOps: return SpecialTagForeground;
                    default: return MissingTagForeground;
                }
            }
        }

        public Brush KindBackground
        {
            get
            {
                switch (Kind)
                {
                    case PermissionKind.Runtime: return RuntimeTagBackground;
                    case PermissionKind.InstallTime: return InstallTagBackground;
                    case PermissionKind.AppOps: return SpecialTagBackground;
                    default: return MissingTagBackground;
                }
            }
        }

        public string KindToolTip
        {
            get
            {
                switch (Kind)
                {
                    case PermissionKind.Runtime:
                        return ShortName + " 是运行时权限：应用运行时弹窗向用户申请，"
                            + "可以在这里直接切换";
                    case PermissionKind.InstallTime:
                        return ShortName + " 是常驻权限：安装时由系统随包下发，"
                            + "既不弹窗也不会随使用变化，只做展示";
                    case PermissionKind.AppOps:
                        return ShortName + " 是特殊权限：由系统的 AppOps 开关单独控制，"
                            + "安装时不会下发，也不走运行时弹窗，可以在这里直接开启或关闭";
                    default:
                        return ShortName + " 未获得：应用在清单里声明了它，但系统没有授予。"
                            + "这类权限通常只给签名匹配的系统应用";
                }
            }
        }

        /// <summary>特殊权限的状态由 AppOps 开关决定，叫「开启 / 关闭」比「授予 / 撤销」准确。</summary>
        public string StateText
        {
            get
            {
                if (Kind == PermissionKind.AppOps) return Granted ? "已开启" : "未开启";
                return Granted ? "已授予" : "未授予";
            }
        }

        public string ActionText
        {
            get
            {
                if (Kind == PermissionKind.AppOps) return Granted ? "关闭" : "开启";
                return Granted ? "撤销" : "授予";
            }
        }

        /// <summary>状态徽标只说“已授予 / 未授予”，提示里补上这个状态下能不能动、动了会怎样。</summary>
        public string StateToolTip
        {
            get
            {
                switch (Kind)
                {
                    case PermissionKind.Runtime:
                        return Granted
                            ? ShortName + " 已授予：应用现在可以使用这项能力，点右侧撤销按钮即可收回"
                            : ShortName + " 未授予：应用还没拿到这项能力，"
                                + "点右侧授予按钮可以直接放行，不会弹系统确认框";
                    case PermissionKind.AppOps:
                        return Granted
                            ? ShortName + " 已开启：AppOps 里的开关是 allow，应用当前可以使用对应能力"
                            : ShortName + " 未开启：它由 AppOps 开关控制，点右侧开启可以直接放行，"
                                + "点关闭会把开关写回系统默认";
                    case PermissionKind.InstallTime:
                        return Granted
                            ? ShortName + " 已授予：安装时由系统下发，之后不会随使用变化"
                            : ShortName + " 未授予：安装时系统没有下发。"
                                + "一般是这台设备的系统版本太老不认识它，或它只对特定签名开放";
                    default:
                        return ShortName + " 未获得：只有系统应用或签名匹配的应用能拿到，"
                            + "普通应用声明了也拿不到";
                }
            }
        }

        /// <summary>完整名字太长塞不进列表，放大在提示里，同时说明还能复制。</summary>
        public string NameToolTip
        {
            get { return Name + "\n点右侧复制按钮可复制完整名称，方便查这个权限的用途"; }
        }

        /// <summary>列表里只显示权限短名，完整名字留在提示里，避免长行被截断后认不出来。</summary>
        public string ShortName
        {
            get
            {
                const string prefix = "android.permission.";
                return !string.IsNullOrEmpty(Name) && Name.StartsWith(prefix, StringComparison.Ordinal)
                    ? Name.Substring(prefix.Length)
                    : Name;
            }
        }

        public Brush StateForeground { get { return Granted ? GrantLabelForeground : PendingLabelForeground; } }
        public Brush StateBackground { get { return Granted ? GrantBadgeBackground : PendingBadgeBackground; } }
        public Brush StateBorder { get { return Granted ? GrantBadgeBorder : PendingBadgeBorder; } }
        public Brush StateAccent { get { return Granted ? GrantedAccent : PendingAccent; } }

        public Brush ActionBackground { get { return Granted ? RevokeActionBackground : GrantActionBackground; } }
        public Geometry ActionIcon { get { return Granted ? RevokeIcon : GrantIcon; } }

        public string ActionToolTip
        {
            get
            {
                if (Kind == PermissionKind.AppOps)
                {
                    return Granted
                        ? "关闭 " + ShortName + "：把 AppOps 开关写回 default，通常等同未开启"
                        : "开启 " + ShortName + "：把 AppOps 开关设为 allow，应用无需再去系统设置手动打开";
                }

                return Granted
                    ? "撤销 " + ShortName + "：收回后，应用下次用到时会重新弹窗申请"
                    : "授予 " + ShortName + "：直接放行，不会弹系统确认框";
            }
        }

        private static Geometry Freeze(Geometry geometry)
        {
            geometry.Freeze();
            return geometry;
        }

        private static Brush Freeze(Color color)
        {
            SolidColorBrush brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
    }

    /// <summary>
    /// 应用详情窗口：解析 dumpsys package，展示版本、SDK、安装时间、路径与标记，
    /// 并把运行时权限列出来直接授予或撤销。只读解析，写入仅限 pm grant / pm revoke。
    /// </summary>
    public partial class AppDetailWindow : Window
    {
        private static readonly Dictionary<string, AppDetailWindow> openWindows =
            new Dictionary<string, AppDetailWindow>();

        // 摘要块配色：蓝、紫、琥珀、翠绿，底色是同色系的很浅版本，描边再深一档
        private static readonly Brush[] StatAccents =
        {
            Freeze(0x25, 0x63, 0xEB), Freeze(0x7C, 0x3A, 0xED),
            Freeze(0xD9, 0x77, 0x06), Freeze(0x05, 0x96, 0x69)
        };

        private static readonly Brush[] StatTints =
        {
            Freeze(0xE4, 0xEE, 0xFF), Freeze(0xEC, 0xE3, 0xFE),
            Freeze(0xFC, 0xEE, 0xD6), Freeze(0xDD, 0xF6, 0xE9)
        };

        private static readonly Brush[] StatBorders =
        {
            Freeze(0xAF, 0xC8, 0xF6), Freeze(0xC8, 0xB5, 0xF5),
            Freeze(0xE8, 0xC0, 0x80), Freeze(0x9B, 0xDD, 0xC1)
        };

        /// <summary>摘要块按顺序轮流取色，块数多于颜色数时循环使用。</summary>
        private static void ApplyStatColors(IList<AppStatRow> stats)
        {
            for (int i = 0; i < stats.Count; i++)
            {
                int index = i % StatAccents.Length;
                stats[i].Accent = StatAccents[index];
                stats[i].Tint = StatTints[index];
                stats[i].TintBorder = StatBorders[index];
            }
        }

        /// <summary>
        /// 权限短名：短名与 AppOps 的 op 名一致，pm grant 不认、只能 appops 或系统设置改的那类权限
        /// 都靠它去 appops 列表里比对，不必自己维护权限名单，系统升级新增的也能自动认出来。
        /// </summary>
        private static string StripPermissionPrefix(string name)
        {
            const string prefix = "android.permission.";
            if (string.IsNullOrEmpty(name)) return string.Empty;
            return name.StartsWith(prefix, StringComparison.Ordinal)
                ? name.Substring(prefix.Length)
                : name;
        }

        /// <summary>
        /// 判定一条权限是不是 AppOps 特殊权限。dumpsys package 把特殊权限放在 install permissions 段，
        /// 而且 granted 往往是 false，光看段名会误读成签名级权限。
        /// 判据：安装时没下发，同时 appops 里有同名开关。
        /// 已下发的条目算常驻：普通权限在安装阶段就授予了，显示常驻与事实一致；
        /// 少数特殊权限被用户在设置里打开后 granted 也会变 true，这类仍按常驻展示。
        /// </summary>
        private static PermissionKind ClassifyInstallPermission(string name, bool granted,
            Dictionary<string, string> appOps)
        {
            if (granted || appOps == null) return PermissionKind.InstallTime;

            string op = StripPermissionPrefix(name);
            return op.Length > 0 && appOps.ContainsKey(op)
                ? PermissionKind.AppOps
                : PermissionKind.InstallTime;
        }

        private static Brush Freeze(byte r, byte g, byte b)
        {
            SolidColorBrush brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private readonly string _adbPath;
        private readonly string _serialArg;
        private readonly string _package;
        private readonly string _deviceKey;
        private readonly string _displayName;
        private readonly string _deviceName;
        private readonly ImageSource _icon;
        private readonly Brush _iconBackground;
        private readonly string _initial;

        private List<AppStatRow> _stats = new List<AppStatRow>();
        private List<AppInfoRow> _details = new List<AppInfoRow>();
        private List<PermissionRow> _permissions = new List<PermissionRow>();

        /// <summary>
        /// 已经确认过的 AppOps 特殊权限：部分 ROM 在开关打开后会让 dumpsys 的 granted 变成 true，
        /// 再重新分类就会从「特殊」跳到「常驻」。这里记住首次识别结果，保证开关前后位置不变。
        /// </summary>
        private readonly HashSet<string> _appOpKinds = new HashSet<string>(StringComparer.Ordinal);

        private int _filterKind = -1;
        private int _requestedCount;
        private bool _busy;
        private bool _closed;

        public AppDetailWindow(string adbPath, string serialArg, string deviceName,
            string deviceKey, AppInfo app)
        {
            InitializeComponent();

            // 必须在 SourceInitialized 之前注册，否则拿不到窗口句柄，边缘缩放会失效
            CustomWindowHelper.EnableCustomChrome(this, chromeRoot, chromeContent, titleBar,
                enableResize: true, shadowMargin: 16, cornerRadius: 10);
            CustomWindowHelper.EnableTitleBarDrag(this, titleBar);
            CustomWindowHelper.EnableMinimize(this, windowMinButton);
            CustomWindowHelper.EnableMaximize(this, windowMaxButton, maximizeIcon, restoreIcon);

            _adbPath = adbPath;
            _serialArg = serialArg;
            _package = app == null ? string.Empty : app.PackageName ?? string.Empty;
            _deviceKey = (deviceKey ?? string.Empty) + "|" + _package;
            _displayName = app == null ? null : app.DisplayName;
            _deviceName = deviceName;
            _icon = app == null ? null : app.Icon;
            _iconBackground = app == null ? null : app.IconBackground;
            _initial = app == null ? null : app.Initial;

            Title = string.IsNullOrEmpty(_package) ? "应用详情" : "应用详情 - " + _package;
        }

        public static void ShowSingle(AppDetailWindow window)
        {
            if (window == null) return;

            AppDetailWindow previous;
            if (openWindows.TryGetValue(window._deviceKey, out previous) && previous != null && previous.IsVisible)
            {
                if (previous.WindowState == WindowState.Minimized)
                {
                    previous.WindowState = WindowState.Normal;
                }
                previous.Activate();
                previous.Topmost = true;
                previous.Topmost = false;
                previous.Focus();
                previous.Reload();
                return;
            }

            if (previous != null) openWindows.Remove(window._deviceKey);

            openWindows[window._deviceKey] = window;
            window.Closed += (s, e) =>
            {
                AppDetailWindow current;
                if (openWindows.TryGetValue(window._deviceKey, out current) && ReferenceEquals(current, window))
                {
                    openWindows.Remove(window._deviceKey);
                }
            };

            window.Show();
        }

        public static void CloseOpen()
        {
            if (openWindows.Count == 0) return;

            List<AppDetailWindow> windows = new List<AppDetailWindow>(openWindows.Values);
            openWindows.Clear();
            foreach (AppDetailWindow window in windows)
            {
                try { window.Close(); } catch { }
            }
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            string display = string.IsNullOrEmpty(_displayName) ? _package : _displayName;
            titleText.Text = display;
            // 副标题带上当前设备，多台机器同时开着窗口时不会看串
            subtitleText.Text = string.IsNullOrEmpty(_deviceName)
                ? _package + " · " + _serialArg
                : _package + " · " + _deviceName;

            iconShell.Background = _iconBackground
                ?? new SolidColorBrush(Color.FromRgb(0xD6, 0xE4, 0xFB));

            if (_icon != null)
            {
                iconImage.Source = _icon;
                iconImage.Visibility = Visibility.Visible;
                initialText.Visibility = Visibility.Collapsed;
            }
            else
            {
                // 与列表完全一致的兜底：取不到图标就用首字母色块
                initialText.Text = string.IsNullOrEmpty(_initial)
                    ? (string.IsNullOrEmpty(display) ? "应" : display.Substring(0, 1).ToUpperInvariant())
                    : _initial;
                initialText.Visibility = Visibility.Visible;
                iconImage.Visibility = Visibility.Collapsed;
            }

            Reload();
        }

        private void Reload()
        {
            if (_busy || _package.Length == 0) return;

            _busy = true;
            statusText.Text = "正在读取 dumpsys package…";

            CmdExecutor.ExecuteCommandAndReturnAsync(
                _adbPath + " -s " + _serialArg + " shell \"dumpsys package " + _package + "\"",
                result =>
                {
                    ReadAppOps(result ?? string.Empty);
                },
                err =>
                {
                    _busy = false;
                    statusText.Text = "读取失败";
                    Dialogs.Show("读取应用信息失败。\r\n" + FirstLine(err), "应用详情",
                        MessageBoxImage.Warning, this);
                    return true;
                });
        }

        /// <summary>
        /// dumpsys 之后再取一次 appops，用系统自己的开关列表区分「特殊权限」和「签名级权限」，
        /// 这样不必维护权限名单。读不到就按空集合继续，列表照常显示，只是特殊权限会落到未获得。
        /// </summary>
        private void ReadAppOps(string dump)
        {
            statusText.Text = "正在读取 appops…";

            CmdExecutor.ExecuteCommandAndReturnAsync(
                _adbPath + " -s " + _serialArg + " shell \"cmd appops get " + _package + "\"",
                result =>
                {
                    FinishReload(dump, ParseAppOps(result ?? string.Empty), true);
                },
                err =>
                {
                    FinishReload(dump, new Dictionary<string, string>(StringComparer.Ordinal), false);
                    return true;
                });
        }

        private void FinishReload(string dump, Dictionary<string, string> appOps, bool appOpsLoaded)
        {
            _busy = false;
            ParsePackage(dump, appOps);
            BindData();
            statusText.Text = appOpsLoaded
                ? "已更新 " + DateTime.Now.ToString("HH:mm:ss")
                : "已更新 " + DateTime.Now.ToString("HH:mm:ss") + "，appops 未读到，特殊权限可能显示为常驻";
        }

        /// <summary>
        /// 从 cmd appops get 的输出里取开关名与当前模式。正文行长这样：
        ///   MANAGE_EXTERNAL_STORAGE: mode=default; time=+1d2h
        ///   SCHEDULE_EXACT_ALARM: allow
        /// 首行是 Package com.xxx:，带空格，靠这一点和正文行区分。
        /// 值保留原始模式，allow / foreground 视为当前已开启，其余都算未开启。
        /// </summary>
        private static Dictionary<string, string> ParseAppOps(string output)
        {
            Dictionary<string, string> ops = new Dictionary<string, string>(StringComparer.Ordinal);

            string[] lines = (output ?? string.Empty).Split(new[] { '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries);

            foreach (string raw in lines)
            {
                int colon = raw.IndexOf(':');
                if (colon <= 0) continue;

                string name = raw.Substring(0, colon).Trim();
                if (name.Length == 0) continue;
                // 包名行和缩进说明行都带空格或点，op 名是纯大写下划线
                if (name.IndexOf(' ') >= 0 || name.IndexOf('.') >= 0) continue;

                string mode = raw.Substring(colon + 1).Trim();
                int semicolon = mode.IndexOf(';');
                if (semicolon >= 0) mode = mode.Substring(0, semicolon).Trim();
                if (mode.StartsWith("mode=", StringComparison.OrdinalIgnoreCase))
                {
                    mode = mode.Substring(5).Trim();
                }

                ops[name] = mode.Length == 0 ? "default" : mode.ToLowerInvariant();
            }

            return ops;
        }

        /// <summary>allow 与 foreground 都表示应用当前可以正常使用这项能力。</summary>
        private static bool IsAppOpsAllowed(Dictionary<string, string> appOps, string name)
        {
            string mode;
            if (appOps == null || !appOps.TryGetValue(name, out mode)) return false;

            return string.Equals(mode, "allow", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mode, "foreground", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>把 dumpsys package 的关键行抓出来，取不到的项直接留空而不是显示错误。</summary>
        private void ParsePackage(string output, Dictionary<string, string> appOps)
        {
            List<AppStatRow> stats = new List<AppStatRow>();
            List<AppInfoRow> details = new List<AppInfoRow>();

            // 三段权限分别收：requested 是声明清单，install 是安装时就给的，
            // runtime 是能在运行期改的；合并时以 runtime 优先
            List<string> requested = new List<string>();
            Dictionary<string, bool> installPermissions =
                new Dictionary<string, bool>(StringComparer.Ordinal);
            Dictionary<string, bool> runtimePermissions =
                new Dictionary<string, bool>(StringComparer.Ordinal);

            string versionName = null;
            string versionCode = null;
            string minSdk = null;
            string targetSdk = null;
            string firstInstall = null;
            string lastUpdate = null;
            string codePath = null;
            string dataDir = null;
            string flags = null;
            // dumpsys 里权限按段列出：requested / install / runtime / declared。
            // 只有 runtime 段能用 pm grant / pm revoke
            string section = null;

            string[] lines = (output ?? string.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.None);
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;

                if (line.StartsWith("versionCode=", StringComparison.Ordinal))
                {
                    Match code = Regex.Match(line, @"versionCode=(\d+)");
                    if (code.Success) versionCode = code.Groups[1].Value;

                    Match min = Regex.Match(line, @"minSdk=(\d+)");
                    if (min.Success) minSdk = min.Groups[1].Value;

                    Match target = Regex.Match(line, @"targetSdk=(\d+)");
                    if (target.Success) targetSdk = target.Groups[1].Value;
                    continue;
                }

                if (line.StartsWith("versionName=", StringComparison.Ordinal))
                {
                    versionName = line.Substring("versionName=".Length).Trim();
                    continue;
                }

                if (line.StartsWith("firstInstallTime=", StringComparison.Ordinal))
                {
                    firstInstall = line.Substring("firstInstallTime=".Length).Trim();
                    continue;
                }

                if (line.StartsWith("lastUpdateTime=", StringComparison.Ordinal))
                {
                    lastUpdate = line.Substring("lastUpdateTime=".Length).Trim();
                    continue;
                }

                if (line.StartsWith("codePath=", StringComparison.Ordinal))
                {
                    codePath = line.Substring("codePath=".Length).Trim();
                    continue;
                }

                if (line.StartsWith("dataDir=", StringComparison.Ordinal))
                {
                    dataDir = line.Substring("dataDir=".Length).Trim();
                    continue;
                }

                if (line.StartsWith("pkgFlags=", StringComparison.Ordinal)
                    || line.StartsWith("flags=", StringComparison.Ordinal))
                {
                    if (flags == null)
                    {
                        int start = line.IndexOf('[');
                        int end = line.LastIndexOf(']');
                        flags = start >= 0 && end > start
                            ? line.Substring(start + 1, end - start - 1).Trim()
                            : line;
                    }
                    continue;
                }

                // 段落头：requested / install / runtime / declared permissions，
                // 部分 ROM 会写成 runtime permissions (user 0):，所以用包含匹配而不是等值
                if (line.EndsWith(":", StringComparison.Ordinal)
                    && line.IndexOf("permissions", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    section = line.IndexOf("runtime permissions", StringComparison.OrdinalIgnoreCase) >= 0 ? "runtime"
                        : line.IndexOf("install permissions", StringComparison.OrdinalIgnoreCase) >= 0 ? "install"
                        : line.IndexOf("requested permissions", StringComparison.OrdinalIgnoreCase) >= 0 ? "requested"
                        : line.IndexOf("declared permissions", StringComparison.OrdinalIgnoreCase) >= 0 ? "declared"
                        : "other";
                    continue;
                }

                if (section == null) continue;

                if (section == "requested")
                {
                    string declared = TakePermissionName(line);
                    if (declared != null && !requested.Contains(declared)) requested.Add(declared);
                    continue;
                }

                if (section == "install" || section == "runtime")
                {
                    Match entry = Regex.Match(line, @"^(?<name>[\w.]+):\s+(?<rest>.*)$");
                    if (!entry.Success) continue;

                    string name = entry.Groups["name"].Value;
                    if (name.IndexOf('.') <= 0) continue;

                    Match granted = Regex.Match(entry.Groups["rest"].Value, @"granted=(true|false)");
                    if (!granted.Success) continue;

                    bool state = granted.Groups[1].Value == "true";

                    if (section == "runtime")
                    {
                        runtimePermissions[name] = state;
                    }
                    else if (!runtimePermissions.ContainsKey(name))
                    {
                        // 先记下，合并时 runtime 段出现同名项会覆盖它
                        installPermissions[name] = state;
                    }
                }
            }

            if (versionName != null || versionCode != null)
            {
                stats.Add(new AppStatRow
                {
                    Label = "版本",
                    Value = string.IsNullOrEmpty(versionName) ? (versionCode ?? "未知") : versionName
                        + (string.IsNullOrEmpty(versionCode) ? string.Empty : " (" + versionCode + ")")
                });
            }

            if (minSdk != null || targetSdk != null)
            {
                stats.Add(new AppStatRow
                {
                    Label = "SDK 要求",
                    Value = "目标 " + (targetSdk ?? "?") + " · 最低 " + (minSdk ?? "?")
                });
            }

            // 包标记里出现 DEBUGGABLE 说明 manifest 放开了 debug，run-as 与调试都要靠它
            bool debuggable = flags != null
                && flags.IndexOf("DEBUGGABLE", StringComparison.OrdinalIgnoreCase) >= 0;
            stats.Add(new AppStatRow
            {
                Label = "构建类型",
                Value = flags == null ? "未知" : debuggable ? "DEBUG 可调试" : "正式版"
            });

            if (!string.IsNullOrEmpty(firstInstall))
            {
                stats.Add(new AppStatRow { Label = "首次安装", Value = firstInstall });
            }

            if (!string.IsNullOrEmpty(lastUpdate))
            {
                stats.Add(new AppStatRow { Label = "最近更新", Value = lastUpdate });
            }

            // 设备行放最前，一眼能看出这个窗口对应哪台机器
            string deviceValue = string.IsNullOrEmpty(_deviceName)
                ? _serialArg
                : _deviceName + " · " + _serialArg;
            details.Add(new AppInfoRow { Label = "设备", Value = deviceValue });

            if (!string.IsNullOrEmpty(codePath))
            {
                details.Add(new AppInfoRow { Label = "安装路径", Value = codePath, Monospace = true });
            }

            if (!string.IsNullOrEmpty(dataDir))
            {
                details.Add(new AppInfoRow { Label = "数据目录", Value = dataDir, Monospace = true });
            }

            if (!string.IsNullOrEmpty(flags))
            {
                details.Add(new AppInfoRow { Label = "包标记", Value = flags });
            }

            // 合并四类权限：运行时优先，其次安装时常驻，再到 AppOps 特殊权限，最后是声明了没拿到的
            List<PermissionRow> permissions = new List<PermissionRow>();

            foreach (KeyValuePair<string, bool> pair in runtimePermissions)
            {
                permissions.Add(new PermissionRow
                {
                    Name = pair.Key,
                    Granted = pair.Value,
                    Kind = PermissionKind.Runtime
                });
            }

            foreach (KeyValuePair<string, bool> pair in installPermissions)
            {
                if (runtimePermissions.ContainsKey(pair.Key)) continue;

                // install 段里混着 AppOps 权限，系统没下发的要按 appops 里有没有同名开关再判一次；
                // 这类权限的「已开启」只看 appops 的当前模式，不能只看 granted
                PermissionKind kind = ClassifyInstallPermission(pair.Key, pair.Value, appOps);
                string op = StripPermissionPrefix(pair.Key);

                permissions.Add(new PermissionRow
                {
                    Name = pair.Key,
                    Granted = pair.Value || (kind == PermissionKind.AppOps && IsAppOpsAllowed(appOps, op)),
                    Kind = kind
                });
            }

            foreach (string name in requested)
            {
                if (runtimePermissions.ContainsKey(name) || installPermissions.ContainsKey(name)) continue;

                string op = StripPermissionPrefix(name);
                bool isAppOps = appOps != null && appOps.ContainsKey(op);

                permissions.Add(new PermissionRow
                {
                    Name = name,
                    Granted = isAppOps && IsAppOpsAllowed(appOps, op),
                    Kind = isAppOps ? PermissionKind.AppOps : PermissionKind.RequestedOnly
                });
            }

            // 记住确认过的特殊权限，重新解析时不再因为 granted 变化被归到常驻
            foreach (PermissionRow row in permissions)
            {
                if (_appOpKinds.Contains(row.Name))
                {
                    row.Kind = PermissionKind.AppOps;
                }
                else if (row.Kind == PermissionKind.AppOps)
                {
                    _appOpKinds.Add(row.Name);
                }
                else
                {
                    continue;
                }

                // 特殊权限的状态以 appops 模式为准：部分 ROM 在开关打开后 granted 会一直报 true，
                // 只看 granted 的话关掉开关也不会变回未开启。appops 没读到就沿用 dumpsys 的结果
                string op = StripPermissionPrefix(row.Name);
                if (appOps != null && appOps.ContainsKey(op))
                {
                    row.Granted = IsAppOpsAllowed(appOps, op);
                }
            }

            ApplyStatColors(stats);

            _stats = stats;
            _details = details;
            _requestedCount = requested.Count;

            // 只按分类排序，分类内固定按权限名：授予或撤销不会改变位置，
            // 不会出现改完权限后条目突然跳到列表另一处
            _permissions = permissions
                .OrderBy(p => (int)p.Kind)
                .ThenBy(p => p.Name, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>从 requested 段的行里取权限名，行尾可能带 restricted / minSdk 之类的说明。</summary>
        private static string TakePermissionName(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return null;

            int colon = line.IndexOf(':');
            string name = (colon > 0 ? line.Substring(0, colon) : line).Trim();
            name = name.Split(' ', '\t')[0];

            // 段里偶尔混进 uses-feature 的 android.hardware.xxx 和 USB_PERMISSION 这类 action 名，
            // 真权限一定落在 xxx.permission.xxx 命名空间下，其余直接丢掉
            return name.IndexOf(".permission.", StringComparison.OrdinalIgnoreCase) > 0 ? name : null;
        }

        private void BindData()
        {
            statsList.ItemsSource = null;
            statsList.ItemsSource = _stats;

            detailList.ItemsSource = null;
            detailList.ItemsSource = _details;
            detailList.Visibility = _details.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

            int runtimeTotal = _permissions.Count(p => p.Kind == PermissionKind.Runtime);
            int runtimeGranted = _permissions.Count(p => p.Kind == PermissionKind.Runtime && p.Granted);
            int installTotal = _permissions.Count(p => p.Kind == PermissionKind.InstallTime);
            int appOpsTotal = _permissions.Count(p => p.Kind == PermissionKind.AppOps);
            int missingTotal = _permissions.Count(p => p.Kind == PermissionKind.RequestedOnly);

            permissionSummary.Text = _permissions.Count > 0
                ? "运行时 " + runtimeGranted + "/" + runtimeTotal + " · 常驻 " + installTotal
                    + " · 特殊 " + appOpsTotal + " · 未获得 " + missingTotal
                : "0 项";

            ApplyPermissionFilter();

            infoHintText.Text = "来自 dumpsys package";
        }

        /// <summary>
        /// 按分组把权限贴到列表上。筛选只换 ItemsSource，不重新读设备，
        /// 所以切换下拉是瞬时的，已读到的状态不会丢。
        /// </summary>
        private void ApplyPermissionFilter()
        {
            if (permissionList == null) return;

            List<PermissionRow> visible = _filterKind < 0
                ? _permissions
                : _permissions.FindAll(p => (int)p.Kind == _filterKind);

            bool hasVisible = visible.Count > 0;
            permissionList.ItemsSource = null;
            permissionList.ItemsSource = visible;
            permissionList.Visibility = hasVisible ? Visibility.Visible : Visibility.Collapsed;
            permissionEmptyPanel.Visibility = hasVisible ? Visibility.Collapsed : Visibility.Visible;

            if (hasVisible) return;

            // 有权限但被筛掉了，提示换个分组；本来就一条都没有，就是应用没声明
            bool filteredOut = _filterKind >= 0 && _permissions.Count > 0;
            emptyTitleText.Text = filteredOut ? "这个分组下没有权限" : "没有可显示的权限";
            emptyHintText.Text = filteredOut
                ? "换一个分组，或切回全部权限"
                : "该应用未声明权限，或设备系统没有返回权限信息";
        }

        private void PermissionFilter_Changed(object sender,
            System.Windows.Controls.SelectionChangedEventArgs e)
        {
            // IsSelected 写在 XAML 里，事件可能在 InitializeComponent 期间就触发，
            // 用 sender 取控件，避免此时字段还没赋值
            System.Windows.Controls.ComboBox box = sender as System.Windows.Controls.ComboBox;
            System.Windows.Controls.ComboBoxItem item =
                box == null ? null : box.SelectedItem as System.Windows.Controls.ComboBoxItem;
            _filterKind = -1;

            int kind;
            if (item != null && int.TryParse(item.Tag as string, out kind)) _filterKind = kind;

            ApplyPermissionFilter();
        }

        /// <summary>
        /// 复制单条权限的完整名字，方便拿去搜索这个权限到底能做什么。
        /// 列表里显示的是短名，复制的是 android.permission.XXX 全名。
        /// </summary>
        private void CopyPermission_Click(object sender, RoutedEventArgs e)
        {
            System.Windows.Controls.Button button = sender as System.Windows.Controls.Button;
            PermissionRow row = button == null ? null : button.DataContext as PermissionRow;
            if (row == null || string.IsNullOrEmpty(row.Name)) return;

            try
            {
                Clipboard.SetText(row.Name);
                statusText.Text = "已复制 " + row.Name;
            }
            catch
            {
                statusText.Text = "复制失败，剪贴板可能被其它程序占用";
            }
        }

        private void TogglePermission_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;

            System.Windows.Controls.Button button = sender as System.Windows.Controls.Button;
            PermissionRow row = button == null ? null : button.DataContext as PermissionRow;
            if (row == null) return;

            if (row.Kind == PermissionKind.AppOps)
            {
                AppOpsChange(row, !row.Granted);
                return;
            }

            // 常驻权限与未获得权限不在命令行可改范围，按钮本身也不显示，这里再兜一层
            if (row.Kind != PermissionKind.Runtime)
            {
                statusText.Text = row.Kind == PermissionKind.InstallTime
                    ? "常驻权限由系统在安装时下发，这里改不了"
                    : "应用声明了但系统没有授予这个权限，这里改不了";
                return;
            }

            PermissionChange(row, !row.Granted, 1);
        }

        /// <summary>
        /// 切换特殊权限：appops set &lt;包名&gt; &lt;开关名&gt; allow 打开；
        /// 关闭时写回 default，让系统按默认策略处理。appops 只接受开关名，不接受完整权限名。
        /// </summary>
        private void AppOpsChange(PermissionRow row, bool allow)
        {
            if (string.IsNullOrWhiteSpace(row.OpName)) return;

            string command = "appops set " + _package + " " + row.OpName
                + (allow ? " allow" : " default");

            _busy = true;
            permissionList.IsEnabled = false;
            statusText.Text = "正在" + (allow ? "开启 " : "关闭 ") + row.ShortName + "…";

            CmdExecutor.ExecuteCommandAndReturnAsync(
                _adbPath + " -s " + _serialArg + " shell \"" + command + "\"",
                result =>
                {
                    string text = (result ?? string.Empty).Trim();

                    if (IsAppOpsFailure(text))
                    {
                        _busy = false;
                        permissionList.IsEnabled = true;
                        statusText.Text = "操作未生效";
                        Dialogs.Show("设备没有接受这次修改：\r\n" + text
                            + "\r\n\r\n部分系统版本对个别开关的写入方式不同，"
                            + "可以在设备上的系统设置里手动调整。", "应用详情",
                            MessageBoxImage.Warning, this);
                        return;
                    }

                    _busy = false;
                    permissionList.IsEnabled = true;
                    statusText.Text = (allow ? "已开启 " : "已关闭 ") + row.ShortName;
                    Reload();
                },
                err =>
                {
                    _busy = false;
                    permissionList.IsEnabled = true;
                    statusText.Text = "操作未生效";
                    Dialogs.Show("设备没有接受这次修改：\r\n" + (err ?? string.Empty).Trim(),
                        "应用详情", MessageBoxImage.Warning, this);
                    return true;
                });
        }

        /// <summary>appops 的失败信息落在 stdout，按关键字识别，其余一律当作成功。</summary>
        private static bool IsAppOpsFailure(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;

            return text.IndexOf("Error", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("Exception", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("Unknown", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// 下发一次 pm grant / pm revoke。设备偶发返回 SecurityException，重试一次基本都能过，
        /// 所以失败后隔一小段时间自动再跑一遍；仍失败再把设备的完整原因交出来，
        /// 而不是只截到冒号就结束。
        /// </summary>
        private void PermissionChange(PermissionRow row, bool grant, int attempt)
        {
            string command = "pm " + (grant ? "grant" : "revoke") + " " + _package + " " + row.Name;

            _busy = true;
            permissionList.IsEnabled = false;
            statusText.Text = attempt == 1
                ? "正在" + (grant ? "授予 " : "撤销 ") + row.ShortName + "…"
                : "正在重试 " + row.ShortName + "…";

            CmdExecutor.ExecuteCommandAndReturnAsync(
                _adbPath + " -s " + _serialArg + " shell \"" + command + "\"",
                result =>
                {
                    string text = (result ?? string.Empty).Trim();

                    if (IsPermissionFailure(text))
                    {
                        if (attempt < 2 && IsRetryableFailure(text))
                        {
                            RetryPermissionChange(row, grant);
                            return;
                        }

                        _busy = false;
                        permissionList.IsEnabled = true;
                        statusText.Text = "操作未生效";
                        Dialogs.Show(DescribePermissionFailure(text, grant), "应用详情",
                            MessageBoxImage.Warning, this);
                        return;
                    }

                    _busy = false;
                    permissionList.IsEnabled = true;
                    statusText.Text = (grant ? "已授予 " : "已撤销 ") + row.ShortName
                        + (attempt > 1 ? "（重试后成功）" : string.Empty);
                    Reload();
                },
                err =>
                {
                    string text = (err ?? string.Empty).Trim();

                    if (attempt < 2 && IsRetryableFailure(text))
                    {
                        RetryPermissionChange(row, grant);
                        return true;
                    }

                    _busy = false;
                    permissionList.IsEnabled = true;
                    statusText.Text = "操作未生效";
                    Dialogs.Show(DescribePermissionFailure(text, grant), "应用详情",
                        MessageBoxImage.Warning, this);
                    return true;
                });
        }

        /// <summary>重试要等设备把上一次调用收尾，350ms 足够且不会让界面像卡住。</summary>
        private void RetryPermissionChange(PermissionRow row, bool grant)
        {
            DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                if (_closed) return;
                PermissionChange(row, grant, 2);
            };
            timer.Start();
        }

        /// <summary>
        /// 只有「系统暂时没接住」的失败才值得重试。
        /// not a changeable permission type、没声明、权限名不存在这类是确定性失败，重试也不会变。
        /// </summary>
        private static bool IsRetryableFailure(string text)
        {
            if (string.IsNullOrEmpty(text)) return true;

            if (text.IndexOf("not a changeable permission type", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (text.IndexOf("has not requested permission", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (text.IndexOf("Unknown permission", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (text.IndexOf("Cannot grant/revoke", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return true;
        }

        private static bool IsPermissionFailure(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;

            return text.IndexOf("Exception", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("Error", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("Unknown", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("Failure", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>把设备返回的多行异常压成最多三行，保留真正的异常类型与原因。</summary>
        private static string CompactLines(string text, int maxLines)
        {
            if (string.IsNullOrWhiteSpace(text)) return "设备没有返回内容";

            StringBuilder sb = new StringBuilder();
            int used = 0;
            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;

                if (used > 0) sb.AppendLine();
                sb.Append(line);
                used++;
                if (used >= maxLines) break;
            }

            string result = sb.ToString();
            return result.Length > 600 ? result.Substring(0, 600) + "…" : result;
        }

        /// <summary>给常见失败配一句中文解释，原始输出附在后面方便核对。</summary>
        private static string DescribePermissionFailure(string output, bool grant)
        {
            string hint;

            if (output.IndexOf("not a changeable permission type", StringComparison.OrdinalIgnoreCase) >= 0
                || output.IndexOf("Cannot grant/revoke", StringComparison.OrdinalIgnoreCase) >= 0
                || output.IndexOf("Management APIs", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                hint = "这个权限不是运行时权限，多为安装时授予的普通权限或由 appops 控制，"
                    + "命令行无法" + (grant ? "授予。" : "撤销。");
            }
            else if (output.IndexOf("has not requested permission", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                hint = "应用没有在 manifest 里声明这个权限，先确认安装包内容。";
            }
            else if (output.IndexOf("Unknown permission", StringComparison.OrdinalIgnoreCase) >= 0
                || output.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                hint = "设备上不存在这个权限名，可能是系统版本差异。";
            }
            else if (output.IndexOf("Neither user", StringComparison.OrdinalIgnoreCase) >= 0
                || output.IndexOf("SecurityException", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                hint = "设备拒绝了这次调用，常见原因是系统限制，或应用正在安装、更新、被强制停止。"
                    + "已自动重试一次，稍后再点一次通常能成功。";
            }
            else if (grant)
            {
                hint = "系统没有接受这次授予，已自动重试一次；可稍后再点一次，或换 USB 连接重试。";
            }
            else
            {
                hint = "系统没有接受这次撤销，已自动重试一次；可稍后再点一次。";
            }

            return hint + "\r\n\r\n设备返回：\r\n" + CompactLines(output, 3);
        }

        private void Refresh_Click(object sender, RoutedEventArgs e)
        {
            Reload();
        }

        private void Copy_Click(object sender, RoutedEventArgs e)
        {
            if (_stats.Count == 0 && _details.Count == 0)
            {
                statusText.Text = "没有可复制的内容";
                return;
            }

            StringBuilder sb = new StringBuilder();
            sb.AppendLine(string.IsNullOrEmpty(_displayName) ? _package : _displayName + " (" + _package + ")");
            foreach (AppStatRow row in _stats)
            {
                sb.AppendLine(row.Label + "：" + row.Value);
            }
            foreach (AppInfoRow row in _details)
            {
                sb.AppendLine(row.Label + "：" + row.Value);
            }

            if (_permissions.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("运行时权限：");
                foreach (PermissionRow row in _permissions)
                {
                    sb.AppendLine((row.Granted ? "[已授予] " : "[未授予] ") + row.Name);
                }
            }

            try
            {
                Clipboard.SetText(sb.ToString());
                statusText.Text = "已复制到剪贴板";
            }
            catch
            {
                statusText.Text = "复制失败，剪贴板可能被其它程序占用";
            }
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "未知错误";
            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return lines.Length == 0 ? text.Trim() : lines[0].Trim();
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
                return;
            }

            if (e.Key == Key.F5)
            {
                e.Handled = true;
                Reload();
            }
        }

        private void closeButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            _closed = true;

            AppDetailWindow current;
            if (openWindows.TryGetValue(_deviceKey, out current) && ReferenceEquals(current, this))
            {
                openWindows.Remove(_deviceKey);
            }
        }
    }
}
