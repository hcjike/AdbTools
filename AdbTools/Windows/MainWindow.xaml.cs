using AdbTools.AccessInterface;
using AdbTools.bean;
using AdbTools.FileBrowser;
using AdbTools.RemoteControl;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Hardcodet.Wpf.TaskbarNotification;

using AdbTools;
using AdbTools.Common;
using AdbTools.Localization;

namespace AdbTools.Windows
{
    /// <summary>
    /// MainWindow.xaml 的交互逻辑
    /// </summary>
    public partial class MainWindow : Window
    {
        public static RoutedCommand CommandF5 = new RoutedCommand();
        public static RoutedCommand CommandF6 = new RoutedCommand();
        public static RoutedCommand CommandF8 = new RoutedCommand();

        public static string adbPath = "";
        private ObservableCollection<string> deviceAddressHistory;
        private ObservableCollection<Device> deviceAddressList;

        /// <summary>定时刷新设备列表的计时器（间隔为0时不运行）</summary>
        private DispatcherTimer refreshTimer;

        /// <summary>当前定时刷新间隔（秒），0表示关闭</summary>
        private int refreshIntervalSeconds;

        /// <summary>是否有刷新命令正在执行，避免定时刷新与手动刷新叠加</summary>
        private bool refreshRunning;

        /// <summary>刷新执行期间又收到手动刷新请求：本次结束后补跑一次，避免丢失刷新。</summary>
        private bool refreshPending;

        /// <summary>设备列表刷新在后台操作面板里的互斥键。</summary>
        private const string RefreshLockKey = "devices";

        /// <summary>wm 设置类操作的同类互斥键前缀：同设备同类互斥，与抓日志等只读命令可并行。</summary>
        private const string WmLockPrefix = "wm:";

        /// <summary>日志抓取的同类互斥键前缀：崩溃日志与诊断包共用，避免同秒写到同一个文件。</summary>
        private const string LogLockPrefix = "log:";

        /// <summary>截屏的同类互斥键前缀：避免同一设备连续点击时并发执行多次 screencap。</summary>
        private const string ScreenCaptureLockPrefix = "screencap:";

        /// <summary>定时刷新选项的延迟收起计时器（避免鼠标经过间隙时误收起）</summary>
        private DispatcherTimer hideIntervalTimer;

        /// <summary>关于菜单中二级、三级菜单卡片（开源仓库 / 版本信息 / 更新源）的延迟收起计时器</summary>
        private DispatcherTimer hideAboutMenuTimer;

        /// <summary>
        /// 展开三级「更新源」卡片时的光标位置，按主窗口坐标记录。
        /// 弹层变宽后 WPF 会重新摆放它，光标不动也会产生离开事件，只有光标真的移开才允许自动收起。
        /// </summary>
        private Point updateSourceOpenPoint;

        /// <summary>是否正在后台下载更新（避免重复触发下载）</summary>
        private bool updateDownloading;

        /// <summary>是否正在请求发布信息（避免连点重复发起检查更新）</summary>
        private bool updateChecking;

        /// <summary>更新包下载进度（百分比）</summary>
        private int updateDownloadPercent;

        /// <summary>已打开的应用列表窗口（按设备标识索引，同一设备只允许一个实例）</summary>
        private readonly Dictionary<string, AppListWindow> appListWindows = new Dictionary<string, AppListWindow>();

        /// <summary>设备列表是否已完成首次刷新：首次刷新只建立基线，不弹“设备已连接”通知。</summary>
        private bool deviceListInitialized;

        /// <summary>
        /// 已确认在线的设备基线：设备标识 → 设备名。上下线通知只和这份基线比，
        /// 而不是和界面上一次的列表比，避免设备瞬时掉线又恢复时把同一台设备当成重新上线。
        /// </summary>
        private readonly Dictionary<string, string> confirmedDevices =
            new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>上下线复核是否已排队：多次刷新发现变化时只保留一次复核。</summary>
        private bool deviceVerifyScheduled;

        /// <summary>后台首轮刷新是否已发出：静默启动与首次显示窗口共用同一轮，避免重复。</summary>
        private bool backgroundWorkStarted;

        public MainWindow()
        {
            InitializeComponent();

            // 无边框窗口：顶部菜单栏兼作标题栏，空白处可拖动窗口
            CustomWindowHelper.EnableTitleBarDrag(this, menuHeader);
            CustomWindowHelper.EnableMinimize(this, windowMinButton);
            CustomWindowHelper.EnableClose(this, windowCloseButton);

            dragHintWatch = new DragHintWatchdog(this, () => dragOverlayGrid != null, HideDragOverlay);

            // 列表项的 DragLeave 会置 Handled，这里用 handledEventsToo 兜底：指针真的离开列表时收掉所有蒙层
            deviceList.AddHandler(DragDrop.DragLeaveEvent, new DragEventHandler(deviceList_DragLeave), true);

            deviceAddressHistory = new ObservableCollection<string>();
            deviceAddressList = new ObservableCollection<Device>();

            // 创建 CommandBinding 并绑定到处理程序
            CommandBinding commandF5Binding = new CommandBinding(
                CommandF5,
                CommandF5_Executed,
                CommandF5_CanExecute);

            CommandBinding commandF6Binding = new CommandBinding(
                CommandF6,
                CommandF6_Executed,
                CommandF6_CanExecute);

            CommandBinding commandF8Binding = new CommandBinding(
                CommandF8,
                CommandF8_Executed,
                CommandF8_CanExecute);


            this.CommandBindings.Add(commandF5Binding);
            this.CommandBindings.Add(commandF6Binding);
            this.CommandBindings.Add(commandF8Binding);

            // 表头状态位是后台操作的观察者：操作清单变化时刷新显示
            OperationHub.Changed += OperationHub_Changed;

            // 数据绑定与配置恢复不依赖窗口显示：放构造末尾，
            // 静默启动（从不 Show）时这些状态同样已就绪
            InitializeWindowState();
        }

        private void CommandF5_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            Timer_Tick(null, null);
        }

        private void CommandF5_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = true; // 始终可以执行
        }

        private void CommandF6_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            discoverDevice_Click(null, null);
        }

        private void CommandF6_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = true; // 始终可以执行：窗口已打开时重复按会带到前台并重新扫描
        }

        private void CommandF8_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            pairDevice_Click(null, null);
        }

        private void CommandF8_CanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = true; // 始终可以执行
        }

        private void refreshDeviceAddressHistory()
        {
            deviceAddressHistory.Clear();
            foreach (string address in Globals.AppSettings.DEVICE_ADDRESS_HISTORY)
            {
                deviceAddressHistory.Add(address);
            }
        }

        /// <summary>
        /// 数据绑定与配置恢复：完全不依赖窗口已经显示，
        /// 放在构造末尾执行，静默启动（从不 Show）时这些状态同样已经就绪。
        /// </summary>
        private void InitializeWindowState()
        {
            this.Title = $"{this.Title} V{App.Version}";
            // 关于 → 版本信息：当前版本直接显示在菜单里
            currentVersionText.Text = L.Get("S0920") + App.Version;
            // 更新源是全局配置，启动时先把对号同步到上次的选择
            UpdateUpdateSourceUi();

            // adb 路径与工具集校验已在 App 启动阶段完成（见 App.InitializeRuntimeResources），
            // 这里只沿用结果，避免同一项检查分散在多处
            adbPath = $"\"{App.AdbExecutablePath}\"";

            deviceAddress.Text = Globals.AppSettings.LAST_DEVICE_ADDRESS;
            deviceAddress.ItemsSource = deviceAddressHistory;
            refreshDeviceAddressHistory();

            deviceList.ItemsSource = deviceAddressList;
            UpdateDeviceCountText();

            // 右下角状态位常驻：初始化时先同步一次空闲态
            RefreshOperationStatus();

            // 定时刷新计时器：恢复上次设置的间隔（配置缺失或非法时默认关闭）
            refreshTimer = new DispatcherTimer();
            refreshTimer.Tick += AutoRefresh_Tick;

            // 选项卡片的延迟收起计时器
            hideIntervalTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            hideIntervalTimer.Tick += hideIntervalTimer_Tick;

            // 关于菜单中二级菜单卡片的延迟收起计时器
            hideAboutMenuTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            hideAboutMenuTimer.Tick += hideAboutMenuTimer_Tick;

            // 表头状态位详情弹窗的延迟收起计时器
            operationPopupHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
            operationPopupHideTimer.Tick += operationPopupHideTimer_Tick;

            refreshIntervalSeconds = Globals.AppSettings.REFRESH_INTERVAL;
            if (!IsValidRefreshInterval(refreshIntervalSeconds))
            {
                refreshIntervalSeconds = 0;
            }
            ApplyRefreshInterval(false);
            Topmost = Globals.AppSettings.WINDOW_TOPMOST;
            UpdateTopmostUi();

            // 静默启动与“直接退出”互斥：启动时也校正一次，
            // 避免配置被手工改过时出现“静默启动却点 × 就退出”的不一致
            UpdateExitModeUi();
        }

        /// <summary>
        /// 后台启动首轮设备刷新。由 App 在启动流程里调用一次：
        /// 正常启动时窗口已显示，静默启动时窗口从不显示，但刷新同样要跑。
        /// 加过标记，避免之后首次从托盘唤出窗口（Loaded 再触发）时重复刷新。
        /// </summary>
        internal void StartBackgroundWork()
        {
            if (backgroundWorkStarted) return;
            backgroundWorkStarted = true;

            Timer_Tick(null, null);
            StartAppCacheCleanup();
        }

        /// <summary>启动时清理过期应用缓存的互斥键</summary>
        private const string AppCacheCleanupLockKey = "app-cache-cleanup";

        /// <summary>
        /// 启动时在后台清理过期的应用数据库缓存：删除超过保留期限未使用的设备应用记录，
        /// 再清掉因此失去关联的图标并压缩数据库。任务登记到主界面后台状态位。
        /// </summary>
        private void StartAppCacheCleanup()
        {
            int days = Globals.AppSettings.APP_CACHE_RETENTION_DAYS;
            OperationScope operation = OperationHub.Begin(L.Get("S0921"),
                L.Get("S0922") + " " + days + " " + L.Get("S0923"), null, AppCacheCleanupLockKey);
            if (operation == null) return;

            Task.Run(() =>
            {
                AppCacheCleanupResult result = null;
                string error = null;
                try
                {
                    result = AppLabelStore.CleanupExpired(days);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (error != null)
                    {
                        AppLog.Write("启动清理应用缓存失败：{0}", error);
                        operation.Fail(L.Get("S0921"), L.Get("S0924"), error);
                        return;
                    }

                    if (result != null && result.Total > 0)
                    {
                        operation.Succeed(L.Get("S0925"));
                    }
                    else
                    {
                        operation.Succeed();
                    }
                }));
            });
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            // 开机静默启动：开机瞬间不联网检查更新，也不在后台弹更新提示；
            // 等用户从托盘唤起窗口后，仍可通过「关于 → 检查更新」手动检查
            if (!App.StartSilent)
            {
                RequestJson.UpdateCheck(this, updateVersion);
            }

            StartBackgroundWork();

            // 调试入口：命令行带 --remote=<序列号> 时直接打开远程控制窗口
            foreach (string arg in Environment.GetCommandLineArgs())
            {
                const string remoteFlag = "--remote=";
                if (arg.StartsWith(remoteFlag, StringComparison.OrdinalIgnoreCase))
                {
                    OpenRemoteControl(arg.Substring(remoteFlag.Length));
                    break;
                }
            }
        }


        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);

            // 第二个实例通过消息唤出已隐藏的主窗口。静默启动时窗口由 EnsureHandle
            // 创建、从未显示，PresentationSource.FromVisual 在这条路径上可能返回 null，
            // 因此优先按 HWND 直接取 HwndSource，保证消息钩子一定装上。
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            HwndSource source = hwnd != IntPtr.Zero ? HwndSource.FromHwnd(hwnd) : null;
            if (source == null)
            {
                source = PresentationSource.FromVisual(this) as HwndSource;
            }
            if (source != null)
            {
                source.AddHook(WndProc);
            }
        }

        /// <summary>处理第二个实例发来的“显示主窗口”广播消息。</summary>
        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            int showMessage = App.ShowMainWindowMessage;
            if (showMessage != 0 && msg == showMessage)
            {
                App.ShowMainWindow();
                handled = true;
            }
            return IntPtr.Zero;
        }

        /// <summary>
        /// 关闭主界面：默认收起到系统托盘继续后台运行（首次给一次气泡提示）；
        /// 设置里关掉“最小化到托盘”后才走退出确认。真正退出统一走托盘菜单。
        /// </summary>
        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (App.ExitRequested) return;

            if (Globals.AppSettings.CLOSE_TO_TRAY)
            {
                e.Cancel = true;
                Hide();

                if (!Globals.AppSettings.TRAY_TIP_SHOWN)
                {
                    Globals.AppSettings.TRAY_TIP_SHOWN = true;
                    App.Notify(L.Get("S2287"));
                }
                return;
            }

            if (!Dialogs.Confirm(
                L.Get("S2288"),
                L.Get("S2289"), this, L.Get("S0825"), icon: MessageBoxImage.Question))
            {
                e.Cancel = true;
            }
        }

        /// <summary>
        /// 主窗口真正关闭后的收尾：应用用的是 OnExplicitShutdown，
        /// 关掉窗口不会自动结束进程，所以在“直接退出程序”模式下要显式走统一退出流程，
        /// 否则关掉窗口后进程和托盘图标还留着，看起来像“关不掉”。
        /// </summary>
        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);

            OperationHub.Changed -= OperationHub_Changed;

            if (!App.ExitRequested && !Globals.AppSettings.CLOSE_TO_TRAY)
            {
                App.ExitApplication();
            }
        }

        private void Window_Unloaded(object sender, RoutedEventArgs e)
        {
            refreshTimer?.Stop();

            // 屏幕参数窗口不依附主窗口，主界面退出时一并关闭
            ScreenSettingWindow.CloseOpen();
            ScreenPowerWindow.CloseOpen();
            DeveloperOptionsWindow.CloseOpen();
            FileSearchWindow.CloseOpen();
            AppDetailWindow.CloseOpen();
            DeviceInfoWindow.CloseOpen();
            PortForwardWindow.CloseOpen();
            CommandWindow.CloseOpen();
            AdbStatusWindow.CloseOpen();

            // 关闭所有远程控制窗口（按序列号登记），释放 adb 取流与解码资源
            RemoteControlWindow.CloseAll();

            // 文件浏览窗口一并关闭（进行中的传输会在窗口关闭时取消）
            FileBrowserWindow.CloseAll();

            // 应用列表是独立窗口，主界面退出时一并关闭，避免后台解析继续跑
            foreach (var window in appListWindows.Values.ToList())
            {
                try { window.Close(); } catch { }
            }
            appListWindows.Clear();
        }

        private void Timer_Tick(object sender, EventArgs e)
        {
            RefreshDevices(true);
        }

        /// <summary>定时刷新触发（静默刷新，不占用表头状态位）</summary>
        private void AutoRefresh_Tick(object sender, EventArgs e)
        {
            RefreshDevices(false);
        }

        /// <summary>
        /// 执行一次设备列表刷新；上一次刷新未结束时跳过，避免命令堆积
        /// </summary>
        /// <param name="showAnimation">
        /// 是否在表头状态位展示本次刷新（定时刷新不展示，避免每个周期闪一下）。
        /// 为 true 时若撞上正在执行的刷新，会记一次补跑，避免“连接成功但列表没变”。
        /// </param>
        private void RefreshDevices(bool showAnimation)
        {
            if (refreshRunning)
            {
                if (showAnimation)
                {
                    refreshPending = true;
                }
                return;
            }
            refreshRunning = true;
            refreshPending = false;

            OperationScope operation = showAnimation
                ? OperationHub.Begin(L.Get("S2290"), L.Get("S2291"), null, RefreshLockKey)
                : null;

            // 带 -l 取 product/model 字段：设备一出现就能显示型号，不必等 getprop 返回
            CmdExecutor.ExecuteCommandAndReturnAsync($"{adbPath} devices -l", content =>
            {
                RefreshDeviceList(content);
                FinishRefresh(operation);
            }, err =>
            {
                if (operation != null)
                {
                    operation.Fail(L.Get("S2292"), "adb devices -l", FirstLine(err), err);
                }
                FinishRefresh(null);
                return true;
            });
        }

        /// <summary>刷新结束的统一收尾：释放状态位，并补跑期间被跳过的手动刷新。</summary>
        private void FinishRefresh(OperationScope operation)
        {
            refreshRunning = false;
            if (operation != null)
            {
                operation.Succeed();
            }

            bool pending = refreshPending;
            refreshPending = false;
            if (pending)
            {
                RefreshDevices(true);
            }
        }

        /// <summary>
        /// adb devices -l 里可能出现的状态词。只有「序列号 + 状态词」这种结构才算一台设备，
        /// 命令行回显、错误提示之类的噪声不会被当成设备。
        /// </summary>
        private static readonly HashSet<string> DeviceStates = new HashSet<string>(
            new[]
            {
                "device", "offline", "unauthorized", "authorizing", "connecting",
                "recovery", "sideload", "bootloader", "host", "rescue", "no", "unknown"
            },
            StringComparer.OrdinalIgnoreCase);

        /// <summary>adb devices -l 状态词之后的附加字段名。</summary>
        private static bool IsDeviceListField(string name)
        {
            return string.Equals(name, "product", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "model", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "device", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "transport_id", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "usb", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>输出里是否带 adb devices 的固定表头：没有表头说明命令没正常执行，不能当成空列表。</summary>
        private static bool LooksLikeDeviceList(string content)
        {
            return !string.IsNullOrEmpty(content)
                && content.IndexOf("List of devices attached", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>序列号不含引号、反斜杠、重定向符号与盘符，排除错误信息与命令行回显被误当成设备。</summary>
        private static bool IsPlausibleSerial(string serial)
        {
            if (string.IsNullOrEmpty(serial)) return false;
            if (serial.IndexOf('"') >= 0 || serial.IndexOf('\\') >= 0 || serial.IndexOf('>') >= 0) return false;
            if (serial.Length >= 2 && char.IsLetter(serial[0]) && serial[1] == ':') return false;
            if (serial.IndexOf("adb.exe", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return true;
        }

        /// <summary>
        /// 解析 adb devices -l 的输出，返回状态为 device 的「设备标识 → 型号」。
        /// 序列号可能含空格，附加字段的值也可能含空格，所以先定位状态词：
        /// 状态词之前的 token 都属于序列号，之后按 "key:value" 拆字段。
        /// </summary>
        private static Dictionary<string, string> ParseReadyDevices(string content)
        {
            Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(content)) return result;

            foreach (string raw in content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;

                string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;

                // 从第二个 token 起找状态词：之前的是序列号，之后的都是附加字段
                int stateIndex = -1;
                for (int i = 1; i < parts.Length; i++)
                {
                    if (DeviceStates.Contains(parts[i]))
                    {
                        stateIndex = i;
                        break;
                    }
                }
                if (stateIndex < 1) continue;

                // 状态词后面要么没有内容，要么紧跟 "key:value" 字段，否则多半是错误文本
                if (stateIndex + 1 < parts.Length && parts[stateIndex + 1].IndexOf(':') <= 0) continue;

                // 只认就绪状态；offline、unauthorized 等非就绪状态跳过
                if (!string.Equals(parts[stateIndex], "device", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string address = string.Join(" ", parts, 0, stateIndex);
                if (!IsPlausibleSerial(address)) continue;

                string model = ParseDeviceListModel(parts, stateIndex + 1);
                if (!result.ContainsKey(address))
                {
                    result[address] = model;
                }
            }

            return result;
        }

        /// <summary>从状态词之后的附加字段里取 model 的值；字段值带空格时把后续 token 拼回去。</summary>
        private static string ParseDeviceListModel(string[] parts, int start)
        {
            string field = null;
            string value = null;
            string model = null;

            for (int i = start; i < parts.Length; i++)
            {
                string token = parts[i];
                int colon = token.IndexOf(':');
                if (colon > 0 && IsDeviceListField(token.Substring(0, colon)))
                {
                    if (string.Equals(field, "model", StringComparison.OrdinalIgnoreCase))
                    {
                        model = value;
                    }
                    field = token.Substring(0, colon);
                    value = token.Substring(colon + 1);
                }
                else if (field != null)
                {
                    value = string.IsNullOrEmpty(value) ? token : value + " " + token;
                }
            }

            if (string.Equals(field, "model", StringComparison.OrdinalIgnoreCase))
            {
                model = value;
            }
            return model;
        }

        /// <summary>
        /// 根据 adb devices 输出刷新设备列表（保持adb返回顺序，新设备插入到对应位置）
        /// </summary>
        private void RefreshDeviceList(string content)
        {
            if (!LooksLikeDeviceList(content))
            {
                // 命令失败、被中断或输出异常时保留当前列表，避免误清空并连带误报掉线
                return;
            }

            // 先把当前列表里已拿到的设备名同步到基线：掉线通知用它，
            // 而不是 ShowDeviceName 那种给列表卡片用的拼接文本
            foreach (Device exist in deviceAddressList)
            {
                if (confirmedDevices.ContainsKey(exist.DeviceMark) && !string.IsNullOrWhiteSpace(exist.DeviceInfo))
                {
                    confirmedDevices[exist.DeviceMark] = exist.DeviceInfo;
                }
            }

            Dictionary<string, string> readyDevices = ParseReadyDevices(content);
            int index = 0;
            List<string> deviceMarks = new List<string>();

            foreach (KeyValuePair<string, string> pair in readyDevices)
            {
                string address = pair.Key;
                string model = pair.Value;
                deviceMarks.Add(address);

                Device exist = deviceAddressList.FirstOrDefault(o => o.DeviceMark == address);
                if (exist == null)
                {
                    deviceAddressList.Insert(index, new Device
                    {
                        IsWifiConnect = Globals.IsValidIPEndPoint(address),
                        DeviceMark = address,
                        // 先用 devices -l 里的型号顶上，后台再用 getprop 补品牌
                        DeviceModel = model,
                        DeviceInfo = string.IsNullOrEmpty(model) ? Device.UnknownName : model,
                        ShowDeviceName = string.IsNullOrEmpty(model) ? Device.UnknownName : model
                    });
                }
                else
                {
                    int oldIndex = deviceAddressList.IndexOf(exist);
                    if (oldIndex != index)
                    {
                        deviceAddressList.Move(oldIndex, index);
                    }
                }
                index++;
            }

            // 移除已不存在的设备
            foreach (Device device in deviceAddressList.Where(o => !readyDevices.ContainsKey(o.DeviceMark)).ToList())
            {
                deviceAddressList.Remove(device);
            }

            foreach (Device device in deviceAddressList)
            {
                device.Refresh();
            }

            // 空列表时显示提示（HasItems不发送更改通知，需手动同步）
            emptyHint.Visibility = deviceAddressList.Count > 0 ? Visibility.Collapsed : Visibility.Visible;

            // 底部状态栏的设备数量
            UpdateDeviceCountText();

            // 托盘提示与设备上下线通知
            App.UpdateTrayStatus(deviceAddressList.Count);
            NotifyDeviceChanges(deviceMarks);
        }

        /// <summary>
        /// 比对已确认的基线，发现设备增减时不立即提示，先安排一次复核：
        /// 设备瞬时掉线、adb 输出抖动或无线连接短暂重连都不该被当成真正的上下线。
        /// 首次刷新只建立基线，避免启动时把已有设备全部报一遍。
        /// </summary>
        private void NotifyDeviceChanges(List<string> afterMarks)
        {
            if (!deviceListInitialized)
            {
                deviceListInitialized = true;
                ResetConfirmedDevices(afterMarks);
                return;
            }

            // 通知都关闭时基线也要跟着刷新，避免重新打开后把历史变化当成新事件补发
            if (!Globals.AppSettings.NOTIFY_DEVICE_CHANGE && !Globals.AppSettings.NOTIFY_REMOTE_DISCONNECT)
            {
                ResetConfirmedDevices(afterMarks);
                return;
            }

            if (!HasDeviceChange(afterMarks)) return;

            ScheduleDeviceChangeVerify();
        }

        /// <summary>按当前列表重建基线，已有的设备名保留下来。</summary>
        private void ResetConfirmedDevices(List<string> marks)
        {
            Dictionary<string, string> old = new Dictionary<string, string>(confirmedDevices, StringComparer.Ordinal);
            confirmedDevices.Clear();
            foreach (string mark in marks)
            {
                string name;
                confirmedDevices[mark] = old.TryGetValue(mark, out name) ? name : null;
            }
        }

        /// <summary>本轮就绪设备与已确认基线是否不一致。</summary>
        private bool HasDeviceChange(List<string> afterMarks)
        {
            if (confirmedDevices.Count != afterMarks.Count) return true;
            foreach (string mark in afterMarks)
            {
                if (!confirmedDevices.ContainsKey(mark)) return true;
            }
            return false;
        }

        /// <summary>
        /// 复核前的等待时间：覆盖一次 adb 快照抖动与短时重连，又不至于明显拖慢上下线提示。
        /// adb devices -l 本身通常几十毫秒到一两百毫秒，加上这段等待，总延迟在 1 秒左右。
        /// </summary>
        private const int DeviceChangeVerifyDelayMs = 800;

        /// <summary>
        /// 安排一次延迟复核：隔一小会儿再查一次 adb devices -l，
        /// 以复核结果为准发送上线/下线通知并更新基线。
        /// </summary>
        private void ScheduleDeviceChangeVerify()
        {
            if (deviceVerifyScheduled) return;
            deviceVerifyScheduled = true;

            DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(DeviceChangeVerifyDelayMs) };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                deviceVerifyScheduled = false;

                CmdExecutor.ExecuteCommandAndReturnAsync($"{adbPath} devices -l",
                    content =>
                    {
                        // 复核输出异常时保留基线，等下一次正常刷新再判断
                        if (!LooksLikeDeviceList(content)) return;

                        Dictionary<string, string> ready = ParseReadyDevices(content);
                        ApplyConfirmedDeviceChanges(new List<string>(ready.Keys));

                        // 复核结果与界面列表可能不一致（瞬时掉线的设备刚回来），用同一份输出同步界面，
                        // 不再另发一次 adb 命令，避免在设备反复抖动时形成刷新循环
                        RefreshDeviceList(content);
                    },
                    err =>
                    {
                        // 复核命令失败不改基线，避免把失败当成设备消失
                        return true;
                    });
            };
            timer.Start();
        }

        /// <summary>按复核结果更新基线，并发出确认后的上下线通知。</summary>
        private void ApplyConfirmedDeviceChanges(List<string> afterMarks)
        {
            // 三类通知各自受设置项控制：设备上下线、远程控制断开
            bool notifyDevice = Globals.AppSettings.NOTIFY_DEVICE_CHANGE;
            bool notifyRemote = Globals.AppSettings.NOTIFY_REMOTE_DISCONNECT;

            HashSet<string> now = new HashSet<string>(afterMarks, StringComparer.Ordinal);

            // 确认上线的设备先记入基线，再安排“已连接”提示
            List<string> added = new List<string>();
            foreach (string mark in afterMarks)
            {
                if (confirmedDevices.ContainsKey(mark)) continue;
                confirmedDevices[mark] = null;
                added.Add(mark);
            }

            // 确认离线的设备移出基线并提示
            foreach (string mark in confirmedDevices.Keys.Where(k => !now.Contains(k)).ToList())
            {
                string name = confirmedDevices[mark];
                confirmedDevices.Remove(mark);

                if (string.IsNullOrWhiteSpace(name))
                {
                    Device device = deviceAddressList.FirstOrDefault(d => d.DeviceMark == mark);
                    if (device != null) name = device.DeviceInfo;
                }
                if (string.IsNullOrWhiteSpace(name)) name = mark;

                if (RemoteControlWindow.IsOpenFor(mark))
                {
                    // 掉线打断了正在看的远程控制：优先用专门的提示
                    if (notifyRemote)
                    {
                        App.Notify(L.Get("S2293") + name + L.Get("S2294"),
                            BalloonIcon.Error);
                    }
                    else if (notifyDevice)
                    {
                        App.Notify(L.Get("S1328") + name + "\r\n" + mark);
                    }
                }
                else if (notifyDevice)
                {
                    App.Notify(L.Get("S1328") + name + "\r\n" + mark);
                }
            }

            if (!notifyDevice) return;

            foreach (string mark in added)
            {
                // 品牌是 devices -l 之后再用 getprop 异步补的：刷新瞬间往往只有
                // "23043RP34C" 这种型号代号，稍等取全名再提示
                NotifyDeviceConnected(mark);
            }
        }

        /// <summary>
        /// 设备上线提示：品牌型号由 getprop 异步补全，刷新瞬间只有 devices -l 里的型号代号
        /// （如 23043RP34C）。稍等再取名，让通知里显示“品牌 型号”，与列表第一行一致。
        /// </summary>
        private void NotifyDeviceConnected(string mark)
        {
            if (string.IsNullOrEmpty(mark)) return;

            const int tickMs = 400;             // 取品牌用短周期轮询，不必固定等满 1 秒
            const int maxBrandAttempts = 8;     // 在列表里等品牌最多约 3 秒，取不到也照实提示
            const int maxListAttempts = 25;     // 复核已确认在线但列表还没刷出来时最多约 10 秒
            int attempts = 0;
            int brandWaits = 0;

            DispatcherTimer timer = null;
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(tickMs) };
            timer.Tick += (s, e) =>
            {
                attempts++;

                Device device = deviceAddressList.FirstOrDefault(d => d.DeviceMark == mark);
                if (device == null)
                {
                    // 等待期间设备已被确认掉线：不再提示“已连接”（断开提示会另行处理）
                    if (!confirmedDevices.ContainsKey(mark))
                    {
                        timer.Stop();
                        return;
                    }

                    // 复核确认在线但界面列表还没刷出来：继续等，避免漏掉提示
                    if (attempts < maxListAttempts) return;

                    timer.Stop();
                    App.Notify(L.Get("S2295") + mark + "\r\n" + mark);
                    return;
                }

                // getprop 还没回来：再等一轮，避免通知里只剩型号代号
                if (string.IsNullOrWhiteSpace(device.DeviceBrand) && brandWaits < maxBrandAttempts)
                {
                    brandWaits++;
                    return;
                }

                timer.Stop();
                string name = string.IsNullOrWhiteSpace(device.DeviceInfo) ? mark : device.DeviceInfo;
                if (confirmedDevices.ContainsKey(mark))
                {
                    confirmedDevices[mark] = name;
                }
                App.Notify(L.Get("S2295") + name + "\r\n" + mark);
            };
            timer.Start();
        }

        private void connectDevice_Click(object sender, RoutedEventArgs e)
        {
            string address = deviceAddress.Text.Replace("：", ":");
            deviceAddress.Text = address;

            // 校验直接标在字段上（红框 + 下方一行红字），不再用 Dialog 打断
            if (!FormField.Check(deviceAddress, Globals.IsValidIPEndPoint(address),
                    L.Get("S2296")))
            {
                deviceAddress.Focus();
                return;
            }

            // 同一地址只允许一个连接操作，避免连点产生并发的 adb connect
            OperationScope operation = OperationHub.Begin(L.Get("S2297"), L.Get("S2298") + " " + address, null, address);
            if (operation == null)
            {
                // 同一地址重复点击静默；被其它操作挡住时提示一次
                ReportOperationBusy(L.Get("S2297"), address, address, null);
                return;
            }

            CmdExecutor.ExecuteCommandAndReturnAsync(new[] { $"{adbPath} connect {address}" }, result =>
            {
                if (IsConnectFailure(result))
                {
                    DiagnoseConnectFailure(operation, address, result);
                    return;
                }

                Globals.AppSettings.LAST_DEVICE_ADDRESS = address;

                string ip = address.Split(':')[0];
                List<string> history = Globals.AppSettings.DEVICE_ADDRESS_HISTORY.Where(item => !item.StartsWith(ip)).ToList();
                history.Insert(0, address);
                // 历史记录只保留最近 20 条，避免连接过的地址无限写进配置文件
                if (history.Count > 20) history.RemoveRange(20, history.Count - 20);
                Globals.AppSettings.DEVICE_ADDRESS_HISTORY = history;
                refreshDeviceAddressHistory();
                deviceAddress.Text = Globals.AppSettings.LAST_DEVICE_ADDRESS;

                // 先发起刷新（状态位再登记一条），再结束连接，避免状态位瞬间闪断
                Timer_Tick(null, null);
                operation.Succeed(L.Get("S2299"));
            }, err =>
            {
                DiagnoseConnectFailure(operation, address, err);
                return true;
            }, 30);
        }

        /// <summary>adb connect 的输出是否为失败（空输出按失败处理，避免静默当作成功）。</summary>
        private static bool IsConnectFailure(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return true;

            // ContainsAny 区分大小写，adb 与系统报错的大小写并不统一，统一转小写再比
            string text = output.ToLowerInvariant();

            return Globals.ContainsAny(text,
                "failed to connect", "failed to authenticate", "cannot connect", "unable to connect",
                "connection refused", "actively refused", L.Get("S2300"), L.Get("S2301"),
                "timed out", "timeout", L.Get("S2302"), L.Get("S0322"),
                "no route to host", "network is unreachable", "unreachable",
                "unable to resolve host", "name or service not known",
                "unauthorized", "protocol fault", "connection reset",
                "(10060)", "(10061)", "(10065)");
        }

        /// <summary>
        /// 把 adb connect 的常见失败翻译成「原因 + 下一步怎么做」。
        /// needsPairing 为 true 表示是认证/配对问题，调用方可以引导用户去配对。
        /// </summary>
        private static void DescribeConnectFailure(string output, out string title, out string detail,
            out bool needsPairing)
        {
            needsPairing = false;
            string text = output ?? string.Empty;
            string lower = text.ToLowerInvariant();
            string firstLine = FirstLine(text);

            // 1. 认证失败：Android 11+ 未配对，或 adb 密钥变化导致配对失效
            if (Globals.ContainsAny(lower, "failed to authenticate", "authentication", "unauthorized", "not authorized"))
            {
                needsPairing = true;
                title = L.Get("S2303");
                detail = L.Get("S2304")
                    + L.Get("S2305")
                    + L.Get("S2306");
                return;
            }

            // 2. 端口未监听：无线调试关闭、设备重启、端口变了
            //    老版本 adb 只输出 "failed to connect to x" 不带原因，归到这里最常见；
            //    未配对时部分 adb 版本也会报 10061，所以这里不能直接断定，交给 TCP 探测再定性
            if (Globals.ContainsAny(lower, "(10061)", "connection refused", "actively refused", L.Get("S2300"), "failed to connect"))
            {
                title = L.Get("S2307");
                detail = L.Get("S2308")
                    + L.Get("S2309")
                    + L.Get("S2310")
                    + L.Get("S2311");
                return;
            }

            // 3. 超时：IP 不可达或防火墙拦截
            if (Globals.ContainsAny(lower, "(10060)", "timed out", "timeout", L.Get("S2302"), L.Get("S0322")))
            {
                title = L.Get("S2312");
                detail = L.Get("S2313")
                    + L.Get("S2314")
                    + L.Get("S2315");
                return;
            }

            // 4. 网络不可达/地址解析失败
            if (Globals.ContainsAny(lower, "no route to host", "network is unreachable", "unreachable"))
            {
                title = L.Get("S2316");
                detail = L.Get("S2317");
                return;
            }
            if (Globals.ContainsAny(lower, "unable to resolve host", "name or service not known", "unknown host"))
            {
                title = L.Get("S2318");
                detail = L.Get("S2319");
                return;
            }

            // 5. adb 自身异常：协议错误、连接被重置、服务版本冲突
            if (Globals.ContainsAny(lower, "protocol fault", "connection reset", "adb server version", "daemon"))
            {
                title = L.Get("S2320");
                detail = L.Get("S2321");
                return;
            }

            title = L.Get("S2322");
            detail = L.Get("S2323")
                + (string.IsNullOrEmpty(firstLine) ? string.Empty : L.Get("S2324") + firstLine);
        }

        /// <summary>
        /// 认证失败时主动引导去配对：配对窗口默认扫码配对，配对成功后会自动按 IP 尝试连接并刷新列表。
        /// 不预填地址——配对端口与连接端口不是同一个，填连接端口反而容易误导。
        /// </summary>
        private void OfferPairing(string address)
        {
            bool go = Dialogs.Confirm(
                L.Get("S2325")
                + L.Get("S2326")
                + L.Get("S2327")
                + L.Get("S2328"),
                L.Get("S2329"), this, L.Get("S2330"), icon: MessageBoxImage.Question);

            if (!go) return;

            PairWindow.ShowSingleton(adbPath, null, () => RefreshDevices(false));
        }

        /// <summary>
        /// 连接失败后的定性：文本能确定原因就直接报。
        /// 「端口未开放」和「未配对」在部分 adb 版本里都会报 (10061)，光看文本分不出来，
        /// 因此再用 TCP 探测区分：端口能连上却连不通 adb，就是认证/配对问题；
        /// 端口真的不通，再查 mDNS 看是不是端口变了。
        /// </summary>
        private void DiagnoseConnectFailure(OperationScope operation, string address, string output)
        {
            string title;
            string detail;
            bool needsPairing;
            DescribeConnectFailure(output, out title, out detail, out needsPairing);

            if (needsPairing || title == "连接超时" || title == "网络不可达"
                || title == "地址无法解析" || title == "adb 服务异常")
            {
                operation.Fail(title, address, detail, output);
                if (needsPairing) OfferPairing(address);
                return;
            }

            string host;
            int port;
            if (!TrySplitEndpoint(address, out host, out port))
            {
                operation.Fail(title, address, detail, output);
                return;
            }

            // 探测最多等 1.2 秒，放到线程池，避免卡住界面
            Task.Run(() => TryTcpConnect(host, port, 1200)).ContinueWith(task =>
            {
                bool open = task.Status == TaskStatus.RanToCompletion && task.Result;

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (open)
                    {
                        operation.Fail(L.Get("S2303"), address,
                            L.Get("S2331")
                            + L.Get("S2332")
                            + L.Get("S2333"), output);
                        OfferPairing(address);
                        return;
                    }

                    RefineByMdns(operation, address, output, host);
                }));
            });
        }

        /// <summary>
        /// 端口不通时的补充判断：mDNS 里换个端口还能找到 → 端口已变化（顺手填入新地址）；
        /// 同端口仍在广播 → 未配对；完全找不到 → 无线调试没开。
        /// </summary>
        private void RefineByMdns(OperationScope operation, string address, string output, string host)
        {
            CmdExecutor.ExecuteCommandAndReturnAsync(new[] { adbPath + " mdns services" },
                result =>
                {
                    // 设备还在等着配对：优先提示，这类情况连接一定失败
                    string pairing = FindMdnsEndpointForHost(result, "_adb-tls-pairing._tcp", host);
                    if (pairing != null)
                    {
                        operation.Fail(L.Get("S2334"), address,
                            L.Get("S2335")
                            + L.Get("S2336"), output);
                        OfferPairing(address);
                        return;
                    }

                    string connectEndpoint = FindMdnsEndpointForHost(result, "_adb-tls-connect._tcp", host);

                    if (connectEndpoint != null
                        && !string.Equals(connectEndpoint, address, StringComparison.OrdinalIgnoreCase))
                    {
                        string ip = address.Split(':')[0];
                        List<string> history = Globals.AppSettings.DEVICE_ADDRESS_HISTORY
                            .Where(item => !item.StartsWith(ip)).ToList();
                        history.Insert(0, connectEndpoint);
                        Globals.AppSettings.DEVICE_ADDRESS_HISTORY = history;
                        refreshDeviceAddressHistory();
                        deviceAddress.Text = connectEndpoint;

                        operation.Fail(L.Get("S2337"), address,
                            L.Get("S2338")
                            + L.Get("S2339") + connectEndpoint + L.Get("S2340"), output);
                        return;
                    }

                    if (connectEndpoint != null)
                    {
                        operation.Fail(L.Get("S2303"), address,
                            L.Get("S2341")
                            + L.Get("S2342"), output);
                        OfferPairing(address);
                        return;
                    }

                    if (!HasAnyMdnsService(result))
                    {
                        // mDNS 一条服务都没查到：可能被防火墙挡了，也可能没收开无线调试，
                        // 这时不能断言原因，把两种可能都说清楚
                        operation.Fail(L.Get("S2307"), address,
                            L.Get("S2343")
                            + L.Get("S2344")
                            + L.Get("S2345"), output);
                        return;
                    }

                    operation.Fail(L.Get("S2346"), address,
                        L.Get("S2347")
                        + L.Get("S2348"), output);
                },
                err =>
                {
                    // mDNS 查询失败（被防火墙拦或 adb 不支持）时退回文本结论，并把两种常见原因都写清楚
                    operation.Fail(L.Get("S2307"), address,
                        L.Get("S2349")
                        + L.Get("S2310")
                        + L.Get("S2350"), output);
                    return true;
                }, 15);
        }

        /// <summary>在 mDNS 输出里找指定服务类型、且属于该主机的地址；找不到返回 null。</summary>
        private static string FindMdnsEndpointForHost(string output, string service, string host)
        {
            if (string.IsNullOrWhiteSpace(output)) return null;

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.IndexOf(service, StringComparison.OrdinalIgnoreCase) < 0) continue;

                string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;

                string endpoint = parts[parts.Length - 1].Trim();
                if (EndpointHostEquals(endpoint, host)) return endpoint;
            }
            return null;
        }

        /// <summary>mDNS 输出里是否至少有一条 adb 服务记录（用来区分「mDNS 不可用」与「服务没开」）。</summary>
        private static bool HasAnyMdnsService(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return false;

            return output.IndexOf("_adb", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>按最后一个冒号拆出主机与端口；端口非法时返回 false。</summary>
        private static bool TrySplitEndpoint(string address, out string host, out int port)
        {
            host = null;
            port = 0;
            if (string.IsNullOrWhiteSpace(address)) return false;

            int index = address.LastIndexOf(':');
            if (index <= 0 || index >= address.Length - 1) return false;

            host = address.Substring(0, index).Trim();
            return int.TryParse(address.Substring(index + 1).Trim(), out port)
                && port > 0 && port <= 65535;
        }

        private static bool EndpointHostEquals(string endpoint, string host)
        {
            string itemHost;
            int itemPort;
            return TrySplitEndpoint(endpoint, out itemHost, out itemPort)
                && string.Equals(itemHost, host, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 探测 ip:port 能否建立 TCP 连接；超时或异常都按「不通」处理。
        /// 超时后连接任务可能还要过一会儿才以异常收尾，这里必须把这个尾巴观察掉，
        /// 否则终结器线程会在 GC 时重新抛出未观察异常，弹一次与用户无关的错误框。
        /// </summary>
        private static bool TryTcpConnect(string host, int port, int timeoutMs)
        {
            TcpClient client = new TcpClient();
            Task connect = null;

            try
            {
                connect = client.ConnectAsync(host, port);
                if (connect.Wait(timeoutMs) && client.Connected)
                {
                    try { client.Close(); } catch { }
                    return true;
                }
            }
            catch (Exception)
            {
                // 连接被拒、网络不可达或等待超时都按「不通」处理
            }

            ObserveLateFailure(connect);
            try { client.Close(); } catch { }
            return false;
        }

        /// <summary>把连接任务的迟到异常标记为已观察，避免 TaskScheduler 在 GC 时重抛。</summary>
        private static void ObserveLateFailure(Task task)
        {
            if (task == null)
            {
                return;
            }

            task.ContinueWith(t =>
            {
                // 读一次 Exception 即算观察，随后异常对象交给 GC
                Exception ignored = t.Exception;
                GC.KeepAlive(ignored);
            }, TaskContinuationOptions.OnlyOnFaulted);
        }

        private void pairDevice_Click(object sender, RoutedEventArgs e)
        {
            // 独立窗口：不设 Owner，不阻塞主窗口；同一时刻只允许一个，配对成功后静默刷新设备列表
            PairWindow.ShowSingleton(adbPath, deviceAddress == null ? null : deviceAddress.Text,
                () => RefreshDevices(false));
        }

        /// <summary>
        /// 发现设备：打开独立窗口扫描 adb 的 mDNS 广播（_adb-tls-connect._tcp），
        /// 选中一台即填入地址并直接连接，省掉「填入地址 → 再点连接」这一步。
        /// </summary>
        private void discoverDevice_Click(object sender, RoutedEventArgs e)
        {
            HashSet<string> connected = new HashSet<string>(
                deviceAddressList.Select(d => d.DeviceMark).Where(m => !string.IsNullOrEmpty(m)),
                StringComparer.OrdinalIgnoreCase);

            DiscoverWindow.ShowSingleton(adbPath, connected, ApplyDiscoveredAddressAndConnect);
        }

        /// <summary>
        /// 把发现窗口选中的地址填进地址框并立刻连接：
        /// 直接复用「连接」的完整流程（格式校验、失败诊断、成功后写历史），不另走一套逻辑。
        /// </summary>
        private void ApplyDiscoveredAddressAndConnect(string address)
        {
            if (string.IsNullOrWhiteSpace(address)) return;

            deviceAddress.Text = address;
            connectDevice_Click(null, null);
        }

        private string[] SelectApkFile()
        {
            OpenFileDialog openFileDialog = new OpenFileDialog
            {
                // 只认标准 APK、分批改名文件（xxx.apk.1）与拆分包（.apks/.xapk/.apkm），不提供"所有文件"
                Filter = L.Get("S1712"),
                FilterIndex = 1,
                Multiselect = true,
                RestoreDirectory = true
            };

            if (openFileDialog.ShowDialog() == true)
            {
                // 获取选中的文件路径
                return openFileDialog.FileNames;
            }
            return null;
        }

        private void installApkItem_Click(object sender, RoutedEventArgs e)
        {
            Device device = GetSelectedDevice();
            if (device == null)
            {
                return;
            }
            string[] paths = SelectApkFile();
            if (paths == null || paths.Length == 0)
            {
                return;
            }
            OpenApkInstallWindow(new List<string>(paths), device);
        }

        /// <summary>打开可勾选的 APK 列表窗口，用户确认后再开始安装；paths 为空时打开空窗口由用户添加。</summary>
        private void OpenApkInstallWindow(IReadOnlyList<string> paths, Device device)
        {
            if (device == null) return;
            if (paths == null) paths = new List<string>();

            // 传入设备来源：安装窗口据此提供「同时装到其他设备」的批量分发
            ApkInstallWindow window = new ApkInstallWindow(paths, device, adbPath, GetConnectedDevices);
            window.Show();

            // 主窗口收在托盘或最小化时，新开的安装窗口没有宿主、又不在任务栏，
            // 单纯 Show 可能停在其它窗口后面，看起来像“点了没反应”，这里强制提到前台
            if (!IsVisible || WindowState == WindowState.Minimized)
            {
                bool topmost = window.Topmost;
                window.Topmost = true;
                window.Topmost = false;
                window.Topmost = topmost;
            }
            window.Activate();
            window.Focus();
        }

        /// <summary>当前列表中的全部设备（含被分发的目标），由安装窗口自行排除自身。</summary>
        private IEnumerable<Device> GetConnectedDevices()
        {
            return deviceAddressList.Where(d => d != null && !string.IsNullOrEmpty(d.DeviceMark)).ToList();
        }

        /// <summary>
        /// 远程控制：打开独立窗口实时显示设备画面，并把鼠标/键盘操作注入设备。
        /// Android 7.0（SDK 24）以下不支持 screenrecord 输出到 stdout，直接提示。
        /// </summary>
        private void remoteControlItem_Click(object sender, RoutedEventArgs e)
        {
            Device device = GetSelectedDevice();
            if (device == null)
            {
                return;
            }
            OpenRemoteControl(device.DeviceMark, device.HardwareKey, device.DeviceInfo);
        }

        /// <summary>文件管理：打开该设备的文件浏览窗口（同一设备只保留一个）。</summary>
        private void fileManagerItem_Click(object sender, RoutedEventArgs e)
        {
            Device device = GetSelectedDevice();
            if (device == null)
            {
                return;
            }
            OpenFileBrowser(device.DeviceMark, device.ShowDeviceName, device.HardwareKey, device);
        }

        /// <summary>
        /// 按设备序列号打开（或激活）文件浏览窗口。
        /// deviceKey 为硬件序列号：文件管理里补应用名/图标时，用它和应用列表共用同一份缓存。
        /// </summary>
        private void OpenFileBrowser(string deviceMark, string deviceName, string deviceKey = null, Device device = null)
        {
            if (string.IsNullOrEmpty(deviceMark)) return;

            if (FileBrowserWindow.TryActivate(deviceMark)) return;

            var window = new FileBrowserWindow(adbPath.Trim('"'), deviceMark, deviceName, deviceKey, device);
            window.Show();
        }

        /// <summary>
        /// 按设备序列号打开（或激活）远程控制窗口。
        /// 同一设备只允许一个窗口：已有活动窗口时直接激活；
        /// 已关闭（含后台清理尚未完成）的窗口视为已关闭，可以正常重新打开。
        /// deviceKey 为硬件序列号，用于保存窗口尺寸；deviceName 为设备名称（品牌 + 型号），
        /// 用于截屏/录屏目录。命令行启动时没有设备对象，两者都退回连接序列号由窗口自行查询。
        /// </summary>
        private void OpenRemoteControl(string deviceMark, string deviceKey = null, string deviceName = null)
        {
            if (string.IsNullOrEmpty(deviceMark))
            {
                return;
            }

            // 按序列号查已有窗口（登记表在 RemoteControlWindow 内部，线程安全）
            if (RemoteControlWindow.TryActivate(deviceMark))
            {
                return;
            }

            string adbExe = adbPath.Trim('"');

            CmdExecutor.ExecuteCommandAndReturnAsync($"{adbPath} -s {Globals.QuoteSerial(deviceMark)} shell getprop ro.build.version.sdk", result =>
            {
                int sdk = ParseSdkVersion(result);
                if (sdk > 0 && sdk < 24)
                {
                    Dialogs.Show(L.Get("S2351"), L.Get("S0007"), MessageBoxImage.Warning, this);
                    return;
                }

                // 查询 SDK 期间可能已经打开了同一设备的窗口，这里再确认一次
                if (RemoteControlWindow.TryActivate(deviceMark))
                {
                    return;
                }

                var window = new RemoteControlWindow(adbExe, deviceMark, "720x1280", 8000000,
                    deviceKey, deviceName);
                window.Show();
            });
        }

        /// <summary>从 cmd 回显中解析 SDK 版本号（取第一行可解析为整数的内容）。</summary>
        internal static int ParseSdkVersion(string output)
        {
            if (string.IsNullOrEmpty(output))
            {
                return 0;
            }
            foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int value;
                if (int.TryParse(line.Trim(), out value))
                {
                    return value;
                }
            }
            return 0;
        }

        private void disconnectDeviceItem_Click(object sender, RoutedEventArgs e)
        {
            Device device = GetSelectedDevice();
            if (device == null)
            {
                return;
            }

            if (!Dialogs.Confirm(L.Format("S2352", device.ShowDeviceName), L.Get("S0007"), this, L.Get("S2353"), icon: MessageBoxImage.Question))
            {
                return;
            }
            DisconnectDevice(device);
        }

        /// <summary>断开指定设备（主界面右键与托盘菜单共用同一套互斥与状态位）。</summary>
        internal void DisconnectDevice(Device device)
        {
            if (device == null)
            {
                return;
            }

            // 断开是“独占设备”操作：会移除 transport，必须等该设备上正在跑的其它命令结束
            OperationScope operation = OperationHub.Begin(L.Get("S0487"), L.Get("S2354") + " " + device.ShowDeviceName,
                device.ShowDeviceName, null, device.DeviceMark);
            if (operation == null)
            {
                ReportOperationBusy(L.Get("S0487"), device.ShowDeviceName, null, device.DeviceMark);
                return;
            }

            CmdExecutor.ExecuteCommandAndReturnAsync($"{adbPath} disconnect {device.SerialArg}", result =>
            {
                RefreshDevices(false);
                operation.Succeed(L.Get("S2355"));
            }, err =>
            {
                operation.Fail(L.Get("S2356"), device.ShowDeviceName, FirstLine(err), err);
                return true;
            });
        }

        private void disconnectAllDeviceItem_Click(object sender, RoutedEventArgs e)
        {
            if (Dialogs.Confirm(L.Get("S2357"), L.Get("S0007"), this, L.Get("S2358"), icon: MessageBoxImage.Question))
            {
                DisconnectAllDevices();
            }
        }

        /// <summary>断开所有设备（主界面右键与托盘菜单共用）。</summary>
        internal void DisconnectAllDevices()
        {
            OperationScope operation = OperationHub.Begin(L.Get("S0488"), L.Get("S2359"),
                null, null, OperationHub.AllDevicesKey);
            if (operation == null)
            {
                ReportOperationBusy(L.Get("S0488"), L.Get("S2360"), null, OperationHub.AllDevicesKey);
                return;
            }

            CmdExecutor.ExecuteCommandAndReturnAsync($"{adbPath} disconnect", result =>
            {
                RefreshDevices(false);
                operation.Succeed(L.Get("S2361"));
            }, err =>
            {
                operation.Fail(L.Get("S2362"), "adb disconnect", FirstLine(err), err);
                return true;
            });
        }

        private void deleteHistory_Click(object sender, RoutedEventArgs e)
        {
            var menuItem = (MenuItem)sender;
            var contextMenu = (ContextMenu)menuItem.Parent;
            var textBlock = (TextBlock)contextMenu.PlacementTarget;
            if (!Dialogs.Confirm(L.Format("S2363", textBlock.Text), L.Get("S0007"), this, L.Get("S0119"), icon: MessageBoxImage.Warning))
            {
                return;
            }
            Globals.AppSettings.DEVICE_ADDRESS_HISTORY.Remove(textBlock.Text);
            Globals.AppSettings.DEVICE_ADDRESS_HISTORY = Globals.AppSettings.DEVICE_ADDRESS_HISTORY;
            refreshDeviceAddressHistory();
        }

        private void deleteAllHistory_Click(object sender, RoutedEventArgs e)
        {
            if (Dialogs.Confirm(L.Get("S2364"), L.Get("S0007"), this, L.Get("S0236"), danger: true, icon: MessageBoxImage.Warning))
            {
                Globals.AppSettings.DEVICE_ADDRESS_HISTORY.Clear();
                Globals.AppSettings.DEVICE_ADDRESS_HISTORY = Globals.AppSettings.DEVICE_ADDRESS_HISTORY;
                refreshDeviceAddressHistory();
            }
        }

        private void refreshList_Click(object sender, RoutedEventArgs e)
        {
            Timer_Tick(null, null);
        }

        #region 《后台操作状态位》

        private static readonly Brush OperationBusyBrush = CreateOperationBrush(0x2A, 0x9F, 0xFF);
        private static readonly Brush OperationFailedBrush = CreateOperationBrush(0xE5, 0x48, 0x4D);
        private static readonly Brush OperationSuccessBrush = CreateOperationBrush(0x06, 0xAB, 0x26);
        private static readonly Brush OperationMutedBrush = CreateOperationBrush(0x6B, 0x72, 0x80);
        private static readonly Brush OperationIdleBrush = CreateOperationBrush(0xB0, 0xB7, 0xC3);

        // 状态位的胶囊底色：处理中浅蓝、失败浅红、成功浅绿，让右下角一眼能看出状态
        private static readonly Brush OperationBusyBackground = CreateOperationBrush(0xEF, 0xF6, 0xFF);
        private static readonly Brush OperationFailedBackground = CreateOperationBrush(0xFE, 0xF3, 0xF2);
        private static readonly Brush OperationSuccessBackground = CreateOperationBrush(0xF1, 0xFB, 0xF4);

        // 详情面板：运行中/失败的卡片底色与分组分隔线
        private static readonly Brush OperationBusyRowBackground = CreateOperationBrush(0xF5, 0xF9, 0xFF);
        private static readonly Brush OperationFailedRowBackground = CreateOperationBrush(0xFE, 0xF6, 0xF6);
        private static readonly Brush OperationDividerBrush = CreateOperationBrush(0xEA, 0xEE, 0xF3);

        /// <summary>详情弹窗的延迟收起计时器（鼠标在按钮与弹窗之间移动时不误关）。</summary>
        private DispatcherTimer operationPopupHideTimer;

        /// <summary>详情弹窗打开时每秒刷新一次已耗时。</summary>
        private DispatcherTimer operationPopupTimer;

        /// <summary>旋转动画是否正在运行（避免重复 BeginAnimation 把动画重置回起点）。</summary>
        private bool operationSpinnerRunning;

        /// <summary>本次详情是否由点击打开（点击视为明确查看意图）。</summary>
        private bool operationPopupPinned;

        /// <summary>本次详情打开期间鼠标是否进入过弹窗（真正看到了内容才算“已读”）。</summary>
        private bool operationPopupViewed;

        /// <summary>失败记录的右键菜单是否打开：打开期间不重建列表，避免菜单宿主被替换。</summary>
        private bool operationFailureMenuOpen;

        private static Brush CreateOperationBrush(byte r, byte g, byte b)
        {
            SolidColorBrush brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private void OperationHub_Changed(object sender, EventArgs e)
        {
            RefreshOperationStatus();
        }

        /// <summary>底部状态栏左下角：已连接设备数量与状态点（无设备时灰点，有设备时绿点）。</summary>
        private void UpdateDeviceCountText()
        {
            if (deviceCountText == null || deviceCountDot == null)
            {
                return;
            }

            int count = deviceAddressList == null ? 0 : deviceAddressList.Count;
            deviceCountText.Text = count > 0 ? L.Get("S0827") + " " + count + " " + L.DeviceUnit(count) : L.Get("S0571");
            deviceCountDot.Fill = count > 0 ? OperationSuccessBrush : OperationIdleBrush;
        }

        /// <summary>
        /// 按 OperationHub 的状态刷新表头：优先“处理中”，其次最近失败，最后是短暂的成功提示。
        /// </summary>
        private void RefreshOperationStatus()
        {
            int running = OperationHub.RunningCount;
            bool showSpinner = running > 0 && OperationHub.ShowSpinner;
            int unread = OperationHub.UnreadFailureCount;

            operationSpinner.Visibility = showSpinner ? Visibility.Visible : Visibility.Collapsed;

            // 状态点常驻：有未读失败为红色，处理中为蓝色（运行中），空闲/正常为绿色
            operationErrorDot.Visibility = Visibility.Visible;
            operationErrorDot.Fill = unread > 0
                ? OperationFailedBrush
                : (showSpinner ? OperationBusyBrush : OperationSuccessBrush);

            // 不可见时停掉动画，避免空转占用渲染线程
            RotateTransform spinnerRotate = operationSpinnerArc.RenderTransform as RotateTransform;
            if (showSpinner && !operationSpinnerRunning)
            {
                if (spinnerRotate != null)
                {
                    spinnerRotate.BeginAnimation(RotateTransform.AngleProperty,
                        new DoubleAnimation(0, 360, new Duration(TimeSpan.FromSeconds(0.9)))
                        {
                            RepeatBehavior = RepeatBehavior.Forever
                        });
                }
                operationSpinnerRunning = true;
            }
            else if (!showSpinner && operationSpinnerRunning)
            {
                if (spinnerRotate != null)
                {
                    spinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
                }
                operationSpinnerRunning = false;
            }

            string text;
            Brush color;
            Brush background = null;

            if (showSpinner)
            {
                // 只有一个操作时直接说明在做什么（“正在连接设备”），比统一的“处理中”更直观
                if (running > 1)
                {
                    text = L.Get("S2365") + running + ")";
                }
                else
                {
                    text = L.Get("S1770") + OperationHub.RunningOperations[0].Title;
                }
                color = OperationBusyBrush;
                background = OperationBusyBackground;
            }
            else if (unread > 0)
            {
                // 失败先完整显示几秒，之后文字回到“空闲”，红点继续表示有未查看的失败
                if (OperationHub.FailuresExpanded)
                {
                    OperationFailure last = OperationHub.RecentFailures.Count > 0
                        ? OperationHub.RecentFailures[OperationHub.RecentFailures.Count - 1]
                        : null;
                    text = last != null ? last.Title : unread + " " + L.Get("S2366");
                    color = OperationFailedBrush;
                    background = OperationFailedBackground;
                }
                else
                {
                    text = L.Get("S0572");
                    color = OperationMutedBrush;
                }
            }
            else if (!string.IsNullOrEmpty(OperationHub.SuccessText))
            {
                text = OperationHub.SuccessText;
                color = OperationSuccessBrush;
                background = OperationSuccessBackground;
            }
            else
            {
                // 常驻空闲态：绿点 + 灰字，几乎不占视觉重量
                text = L.Get("S0572");
                color = OperationMutedBrush;
            }

            operationStatusText.Text = text;
            operationStatusText.Foreground = color;
            operationStatus.Background = background != null ? background : Brushes.Transparent;

            if (operation_popup.IsOpen && !operationFailureMenuOpen)
            {
                BuildOperationPopup();
            }
        }

        /// <summary>填充详情弹窗：进行中的操作（含已耗时）+ 最近失败（含原因）。</summary>
        private void BuildOperationPopup()
        {
            operationPopupPanel.Children.Clear();

            IReadOnlyList<RunningOperation> running = OperationHub.RunningOperations;
            IReadOnlyList<OperationFailure> failures = OperationHub.RecentFailures;

            if (running.Count > 0)
            {
                operationPopupPanel.Children.Add(CreateOperationSectionHeader(L.Get("S2367"), OperationBusyBrush));
                for (int i = 0; i < running.Count; i++)
                {
                    RunningOperation operation = running[i];
                    operationPopupPanel.Children.Add(CreateOperationRow(
                        operation.Title, operation.Detail, operation.ElapsedText,
                        OperationBusyBrush, OperationBusyRowBackground, null));
                }
            }

            if (failures.Count > 0)
            {
                operationPopupPanel.Children.Add(CreateOperationSectionHeader(L.Get("S2368"), OperationFailedBrush, showClear: true));
                for (int i = failures.Count - 1; i >= 0; i--)
                {
                    OperationFailure failure = failures[i];
                    // 时间放到标题右侧，与运行中的耗时位置保持一致；明细行只留对象
                    operationPopupPanel.Children.Add(CreateOperationRow(
                        failure.Title, failure.Detail, failure.TimeText,
                        OperationFailedBrush, OperationFailedRowBackground, failure.Error, failure));
                }
            }

            if (running.Count == 0 && failures.Count == 0)
            {
                operationPopupPanel.Children.Add(new TextBlock
                {
                    Text = L.Get("S2369"),
                    FontSize = 11.5,
                    Foreground = OperationMutedBrush,
                    Margin = new Thickness(2, 2, 2, 0)
                });
            }
        }

        /// <summary>分组标题：彩色圆点 + 同色标题 + 分隔线，失败分组右侧可挂「清除」按钮。</summary>
        private FrameworkElement CreateOperationSectionHeader(string text, Brush color, bool showClear = false)
        {
            Grid header = new Grid { Margin = new Thickness(0, 6, 0, 6) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel title = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            title.Children.Add(new Border
            {
                Width = 7,
                Height = 7,
                CornerRadius = new CornerRadius(3.5),
                Background = color,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            });
            title.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = color,
                VerticalAlignment = VerticalAlignment.Center
            });
            header.Children.Add(title);

            Border line = new Border
            {
                Height = 1,
                Background = OperationDividerBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            Grid.SetColumn(line, 1);
            header.Children.Add(line);

            if (showClear)
            {
                Border clearButton = CreateClearFailuresButton();
                Grid.SetColumn(clearButton, 2);
                header.Children.Add(clearButton);
            }

            return header;
        }

        /// <summary>「清除」按钮：一键清掉所有失败记录，状态位立即回到空闲色。</summary>
        private Border CreateClearFailuresButton()
        {
            TextBlock label = new TextBlock
            {
                Text = L.Get("S0100"),
                FontSize = 11,
                Foreground = OperationMutedBrush
            };

            Border button = new Border
            {
                Background = OperationDividerBrush,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                ToolTip = L.Get("S2370"),
                Child = label
            };

            button.MouseEnter += (s, e) =>
            {
                button.Background = OperationFailedRowBackground;
                label.Foreground = OperationFailedBrush;
            };
            button.MouseLeave += (s, e) =>
            {
                button.Background = OperationDividerBrush;
                label.Foreground = OperationMutedBrush;
            };
            button.MouseLeftButtonUp += (s, e) =>
            {
                OperationHub.ClearFailures();
                e.Handled = true;
            };

            return button;
        }

        /// <summary>单条记录：浅色底小卡片，底色区分运行中（蓝）与失败（红）。失败记录额外支持右键复制。</summary>
        private FrameworkElement CreateOperationRow(string title, string detail, string elapsed,
            Brush color, Brush background, string error, OperationFailure failure = null)
        {
            StackPanel content = new StackPanel();

            Grid header = new Grid();
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // 不设 MaxWidth：Stretch + MaxWidth 会让受限宽度居中，看起来像缩进
            header.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = color,
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Left
            });

            if (!string.IsNullOrEmpty(elapsed))
            {
                TextBlock elapsedText = new TextBlock
                {
                    Text = elapsed,
                    FontSize = 11,
                    Foreground = OperationMutedBrush,
                    Margin = new Thickness(8, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(elapsedText, 1);
                header.Children.Add(elapsedText);
            }

            content.Children.Add(header);

            if (!string.IsNullOrEmpty(detail))
            {
                content.Children.Add(new TextBlock
                {
                    Text = detail,
                    FontSize = 11.5,
                    Foreground = OperationMutedBrush,
                    Margin = new Thickness(0, 3, 0, 0),
                    TextWrapping = TextWrapping.Wrap,
                    HorizontalAlignment = HorizontalAlignment.Left
                });
            }

            if (!string.IsNullOrEmpty(error))
            {
                content.Children.Add(new TextBlock
                {
                    Text = error,
                    FontSize = 11.5,
                    Foreground = OperationFailedBrush,
                    Margin = new Thickness(0, 3, 0, 0),
                    TextWrapping = TextWrapping.Wrap,
                    HorizontalAlignment = HorizontalAlignment.Left
                });
            }

            Border row = new Border
            {
                Background = background,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 0, 0, 5),
                Child = content
            };

            if (failure != null)
            {
                row.ContextMenu = CreateFailureContextMenu(failure);
                row.ToolTip = L.Get("S2371");
            }

            return row;
        }

        /// <summary>失败记录的右键菜单：完整信息（含原始输出）或仅错误内容。</summary>
        private ContextMenu CreateFailureContextMenu(OperationFailure failure)
        {
            string errorText = string.IsNullOrWhiteSpace(failure.FullError) ? failure.Error : failure.FullError;

            ContextMenu menu = new ContextMenu();
            // 菜单打开期间暂停每秒重建与自动收起，否则当前行会被替换、菜单被迫消失
            menu.Opened += (s, e) =>
            {
                operationFailureMenuOpen = true;
                StopOperationPopupTimer();
                if (operationPopupHideTimer != null) operationPopupHideTimer.Stop();
            };
            menu.Closed += (s, e) =>
            {
                operationFailureMenuOpen = false;
                if (!operation_popup.IsOpen) return;
                BuildOperationPopup();
                StartOperationPopupTimer();
                StartOperationPopupHideTimer();
            };

            MenuItem copyAll = new MenuItem { Header = L.Get("S2372") };
            MenuIcon.SetIcon(copyAll, "IconCopy");
            copyAll.Click += (s, e) => CopyTextToClipboard(BuildFailureCopyText(failure));
            MenuItem copyError = new MenuItem { Header = L.Get("S2373") };
            MenuIcon.SetIcon(copyError, "IconCopy");
            copyError.Click += (s, e) => CopyTextToClipboard(errorText ?? string.Empty);
            menu.Items.Add(copyAll);
            menu.Items.Add(copyError);
            return menu;
        }

        /// <summary>失败记录复制文本：标题、时间、操作对象与完整错误输出。</summary>
        private static string BuildFailureCopyText(OperationFailure failure)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine(failure.Title + "  " + failure.TimeText);
            if (!string.IsNullOrWhiteSpace(failure.Detail))
            {
                sb.AppendLine(L.Get("S2374") + failure.Detail);
            }
            string errorText = string.IsNullOrWhiteSpace(failure.FullError) ? failure.Error : failure.FullError;
            if (!string.IsNullOrWhiteSpace(errorText))
            {
                sb.AppendLine(L.Get("S2375"));
                sb.AppendLine(errorText.TrimEnd());
            }
            return sb.ToString().TrimEnd();
        }

        private static void CopyTextToClipboard(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            try
            {
                Clipboard.SetText(text);
            }
            catch
            {
                try { Clipboard.SetDataObject(text); } catch { }
            }
        }

        private void StartOperationPopupTimer()
        {
            if (operationPopupTimer == null)
            {
                operationPopupTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                operationPopupTimer.Tick += OperationPopupTimer_Tick;
            }
            operationPopupTimer.Start();
        }

        private void StopOperationPopupTimer()
        {
            if (operationPopupTimer != null)
            {
                operationPopupTimer.Stop();
            }
        }

        private void OperationPopupTimer_Tick(object sender, EventArgs e)
        {
            if (!operation_popup.IsOpen)
            {
                operationPopupTimer.Stop();
                return;
            }
            // 每秒重建，让“已耗时”跟着走
            BuildOperationPopup();
        }

        private void StartOperationPopupHideTimer()
        {
            if (operationPopupHideTimer == null)
            {
                return;
            }
            operationPopupHideTimer.Stop();
            operationPopupHideTimer.Start();
        }

        private void operationPopupHideTimer_Tick(object sender, EventArgs e)
        {
            operationPopupHideTimer.Stop();

            FrameworkElement content = operation_popup.Child as FrameworkElement;
            bool overPopup = content != null && content.IsMouseOver;
            if (operationStatus.IsMouseOver || overPopup)
            {
                return;
            }

            operation_popup.IsOpen = false;
            StopOperationPopupTimer();
        }

        /// <summary>悬停即展开详情：查看后台正在执行什么、最近失败的原因。</summary>
        private void operationStatus_MouseEnter(object sender, MouseEventArgs e)
        {
            if (operationPopupHideTimer != null)
            {
                operationPopupHideTimer.Stop();
            }
            if (operationStatus.Visibility != Visibility.Visible)
            {
                return;
            }

            operationPopupPinned = false;
            operation_popup.IsOpen = true;
            BuildOperationPopup();
            StartOperationPopupTimer();
        }

        private void operationStatus_MouseLeave(object sender, MouseEventArgs e)
        {
            StartOperationPopupHideTimer();
        }

        private void operationPopup_MouseEnter(object sender, MouseEventArgs e)
        {
            // 鼠标真正进入弹窗看过内容，关闭后就算“已读”
            operationPopupViewed = true;

            if (operationPopupHideTimer != null)
            {
                operationPopupHideTimer.Stop();
            }
        }

        private void operationPopup_MouseLeave(object sender, MouseEventArgs e)
        {
            StartOperationPopupHideTimer();
        }

        private void operationStatus_Click(object sender, RoutedEventArgs e)
        {
            // 已经点开过：再点一次收起
            if (operation_popup.IsOpen && operationPopupPinned)
            {
                operation_popup.IsOpen = false;
                StopOperationPopupTimer();
                return;
            }

            // 悬停打开时点击 = 固定查看；未打开时点击 = 打开并固定
            operationPopupPinned = true;
            if (!operation_popup.IsOpen)
            {
                operation_popup.IsOpen = true;
                BuildOperationPopup();
                StartOperationPopupTimer();
            }
        }

        /// <summary>
        /// 状态位在右下角，弹窗按默认方式向左对齐会伸出窗口右侧；
        /// 这里让弹窗右边缘与状态按钮右边缘对齐。
        /// </summary>
        private void operation_popup_Opened(object sender, EventArgs e)
        {
            operationPopupViewed = false;

            FrameworkElement content = operation_popup.Child as FrameworkElement;
            if (content == null)
            {
                return;
            }

            content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double width = content.DesiredSize.Width;
            if (width <= 0)
            {
                return;
            }

            operation_popup.HorizontalOffset = operationStatus.ActualWidth - width;
        }

        private void operation_popup_Closed(object sender, EventArgs e)
        {
            StopOperationPopupTimer();
            operationFailureMenuOpen = false;

            // 点开过、或鼠标真正进入弹窗看过内容，都算“已读”：
            // 红点恢复成当前状态对应的颜色（运行中蓝、空闲绿）
            bool viewed = operationPopupPinned || operationPopupViewed;
            operationPopupPinned = false;
            operationPopupViewed = false;

            if (viewed)
            {
                OperationHub.MarkFailuresRead();
            }
        }

        /// <summary>取错误信息首行，避免把整段 cmd 输出塞进状态位。</summary>
        private static string FirstLine(string text)
        {
            string fallback = L.Get("S2376");
            if (string.IsNullOrWhiteSpace(text))
            {
                return fallback;
            }

            int index = text.IndexOfAny(new[] { '\r', '\n' });
            string line = (index >= 0 ? text.Substring(0, index) : text).Trim();
            return line.Length == 0 ? fallback : line;
        }

        #endregion

        #region 《托盘菜单》

        /// <summary>托盘菜单：刷新设备列表（主窗口隐藏时同样生效）。</summary>
        internal void TrayRefreshDevices()
        {
            RefreshDevices(false);
        }

        /// <summary>托盘菜单：设置定时刷新间隔（秒，0 表示关闭），与主界面设置共用同一配置。</summary>
        internal void TraySetRefreshInterval(int seconds)
        {
            if (!IsValidRefreshInterval(seconds)) return;

            refreshIntervalSeconds = seconds;
            Globals.AppSettings.REFRESH_INTERVAL = seconds;
            ApplyRefreshInterval(seconds > 0);
        }

        /// <summary>托盘菜单：设置应用数据库缓存保留期限（天），与主界面设置共用同一配置。</summary>
        internal void TraySetAppCacheRetentionDays(int days)
        {
            if (!Globals.AppSettings.IsValidAppCacheRetentionDays(days)) return;

            Globals.AppSettings.APP_CACHE_RETENTION_DAYS = days;
            UpdateCacheRetentionUi();
        }

        /// <summary>托盘菜单：发现设备，复用主窗口 F6 / 发现按钮的入口。</summary>
        internal void TrayDiscoverDevices()
        {
            discoverDevice_Click(null, null);
        }

        /// <summary>托盘菜单：配对设备，复用主窗口 F8 / 配对按钮的入口。</summary>
        internal void TrayPairDevices()
        {
            pairDevice_Click(null, null);
        }

        /// <summary>托盘菜单：切换一个消息提醒选项，复用设置菜单的同一份逻辑。</summary>
        internal void TrayToggleNotifyOption(string tag)
        {
            ToggleNotifyOption(tag);
        }

        /// <summary>托盘菜单：设置开机启动模式，复用设置菜单的同一份逻辑。</summary>
        internal void TraySetAutoStartMode(string tag)
        {
            ApplyAutoStartMode(tag);
        }

        /// <summary>托盘菜单：确认后重启 adb 服务，复用设置菜单的确认文案与执行逻辑。</summary>
        internal void TrayRestartAdbServer()
        {
            RestartAdbServerWithConfirm();
        }

        /// <summary>托盘菜单：打开 adb 服务状态窗口，与「关于 → adb 服务状态」是同一个窗口。</summary>
        internal void TrayShowAdbStatus()
        {
            AdbStatusWindow.ShowSingle(new AdbStatusWindow(adbPath));
        }

        /// <summary>托盘菜单使用的设备快照：复制一份，避免菜单操作影响列表本身。</summary>
        internal List<Device> GetTrayDevices()
        {
            return deviceAddressList.ToList();
        }

        internal void TrayOpenRemoteControl(Device device)
        {
            if (device == null) return;
            OpenRemoteControl(device.DeviceMark, device.HardwareKey, device.DeviceInfo);
        }

        internal void TrayOpenAppList(Device device)
        {
            OpenAppList(device);
        }

        /// <summary>托盘菜单：打开空的安装应用窗口，由用户添加 APK 后安装。</summary>
        internal void TrayOpenApkInstall(Device device)
        {
            OpenApkInstallWindow(new List<string>(), device);
        }

        internal void TrayOpenShell(Device device)
        {
            OpenShell(device);
        }

        /// <summary>托盘菜单：打开指定设备的实时日志窗口。</summary>
        internal void TrayOpenRealtimeLog(Device device)
        {
            OpenRealtimeLog(device);
        }

        internal void TrayOpenFileBrowser(Device device)
        {
            if (device == null) return;
            OpenFileBrowser(device.DeviceMark, device.ShowDeviceName, device.HardwareKey, device);
        }

        /// <summary>托盘菜单：断开指定设备（菜单点击本身已是一次明确操作，不再二次确认）。</summary>
        internal void TrayDisconnectDevice(Device device)
        {
            DisconnectDevice(device);
        }

        /// <summary>托盘菜单：断开全部设备，与主界面右键菜单一样先确认一次。</summary>
        internal void TrayDisconnectAll()
        {
            if (Dialogs.Confirm(L.Get("S2357"), L.Get("S0007"), this, L.Get("S2358"),
                icon: MessageBoxImage.Question))
            {
                DisconnectAllDevices();
            }
        }

        /// <summary>
        /// 托盘设备菜单统一入口：托盘项复用设备右键菜单里的每一项。
        /// 设备右键项都通过 GetSelectedDevice() 取当前列表选中项，所以这里先把目标设备设为选中，
        /// 再调用同一个 Click 处理函数，避免为托盘复制一套业务逻辑。
        /// </summary>
        internal void TrayInvokeDeviceAction(Device device, string action)
        {
            if (device == null || string.IsNullOrEmpty(action)) return;

            // 托盘菜单打开时是设备快照，点击时设备可能已断开；只操作仍在当前列表里的设备
            Device target = deviceAddressList.FirstOrDefault(d =>
                string.Equals(d.DeviceMark, device.DeviceMark, StringComparison.OrdinalIgnoreCase));
            if (target == null)
            {
                Dialogs.Show(L.Get("S2377"), L.Get("S0007"), MessageBoxImage.Warning, this);
                return;
            }

            deviceList.SelectedItem = target;
            RoutedEventArgs args = new RoutedEventArgs();
            switch (action)
            {
                // 托盘里不弹系统文件选择框：主窗口可能收在托盘，没有宿主的选择框容易打不开；
                // 直接打开空的安装窗口，由用户点窗口内的按钮添加 APK
                case "installApkItem": TrayOpenApkInstall(target); break;
                case "remoteControlItem": remoteControlItem_Click(this, args); break;
                case "appList": appList_Click(this, args); break;
                case "fileManagerItem": fileManagerItem_Click(this, args); break;
                case "deviceInfoItem": deviceInfoItem_Click(this, args); break;
                case "portForwardItem": portForwardItem_Click(this, args); break;
                case "openShell": openShell_Click(this, args); break;
                case "commandPanelItem": commandPanelItem_Click(this, args); break;
                case "developerOptionsItem": developerOptionsItem_Click(this, args); break;

                case "logcatItem": logcatItem_Click(this, args); break;
                case "captureCrashItem": captureCrashItem_Click(this, args); break;
                case "captureBundleItem": captureBundleItem_Click(this, args); break;
                case "captureBugreportItem": captureBugreportItem_Click(this, args); break;
                case "openLogDirItem": openLogDirItem_Click(this, args); break;

                case "screenShotItem": screenShotItem_Click(this, args); break;
                case "screenShotClipboardItem": screenShotClipboardItem_Click(this, args); break;
                case "setScreenItem": setScreenItem_Click(this, args); break;
                case "screenPowerItem": screenPowerItem_Click(this, args); break;
                case "resetPXItem": resetPXItem_Click(this, args); break;
                case "resetDPIItem": resetDPIItem_Click(this, args); break;
                case "resetDisplayItem": resetDisplayItem_Click(this, args); break;

                case "rebootItem": rebootItem_Click(this, args); break;
                case "rebootRecoveryItem": rebootRecoveryItem_Click(this, args); break;
                case "rebootBootloaderItem": rebootBootloaderItem_Click(this, args); break;
                case "shutdownItem": shutdownItem_Click(this, args); break;

                case "wifiSwitchItem": wifiSwitchItem_Click(this, args); break;
                case "disconnectDeviceItem": disconnectDeviceItem_Click(this, args); break;
                case "disconnectAllDeviceItem": disconnectAllDeviceItem_Click(this, args); break;
            }
        }

        /// <summary>托盘菜单：检查更新，发现新版本时弹更新窗口，已是最新版本时提示。</summary>
        internal void TrayCheckUpdate()
        {
            // 更新窗口以主窗口为 Owner，先把主窗口显示出来，避免对话框挂在隐藏窗口上
            App.ShowMainWindow();
            CheckUpdateForUser();
        }

        #endregion

        /// <summary>
        /// 获取当前选中的设备，未选中时提示并返回null
        /// </summary>
        private Device GetSelectedDevice()
        {
            int index = deviceList.SelectedIndex;
            if (index < 0 || index >= deviceAddressList.Count)
            {
                Dialogs.Show(L.Get("S2378"), L.Get("S0007"), MessageBoxImage.Warning, this);
                return null;
            }
            return deviceAddressList[index];
        }

        /// <summary>
        /// 设备右键菜单打开时：先把被右键的那一行设为选中（菜单项都按选中设备操作，
        /// 不先选中就会作用到上一次选中的设备上），再按连接方式调整可用项。
        /// </summary>
        private void DeviceContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            ContextMenu menu = sender as ContextMenu;
            FrameworkElement target = menu == null ? null : menu.PlacementTarget as FrameworkElement;
            Device device = target == null ? null : target.DataContext as Device;

            if (device != null)
            {
                deviceList.SelectedItem = device;
            }

            // 菜单项在资源字典里，取不到字段，按 Tag 找
            MenuItem wifiSwitch = menu == null
                ? null
                : menu.Items.OfType<MenuItem>().FirstOrDefault(item => (item.Tag as string) == "wifiSwitch");
            if (wifiSwitch == null)
            {
                return;
            }

            // USB 转无线只对 USB 连接有意义：无线设备置灰并说明原因（配合 ToolTipService.ShowOnDisabled）
            bool usb = device != null && !device.IsWifiConnect;
            wifiSwitch.IsEnabled = usb;
            wifiSwitch.ToolTip = usb
                ? L.Get("S0486")
                : L.Get("S0831");
        }

        /// <summary>
        /// 对选中设备执行设置类命令（统一确认、执行、成功/失败提示流程）
        /// </summary>
        /// <param name="actionName">操作名称，如“恢复默认DPI”</param>
        /// <param name="commandFactory">根据设备生成要执行的命令</param>
        /// <param name="failTip">失败提示的补充说明</param>
        private void ExecuteDeviceSetting(string actionName, Func<Device, string> commandFactory, string failTip)
        {
            ExecuteDeviceSettings(actionName, d => new[] { commandFactory(d) }, failTip);
        }

        /// <summary>对选中设备依次执行多条设置命令，全部完成才提示成功。</summary>
        private void ExecuteDeviceSettings(string actionName, Func<Device, string[]> commandsFactory, string failTip)
        {
            Device device = GetSelectedDevice();
            if (device == null)
            {
                return;
            }
            if (!Dialogs.Confirm(L.Format("S2379", device.ShowDeviceName, actionName), L.Get("S0007"), this, L.Get("S0010"), icon: MessageBoxImage.Question))
            {
                return;
            }

            // wm 设置只改设备内的分辨率/DPI，与抓日志等只读命令无冲突，只需同类互斥
            OperationScope operation = OperationHub.Begin(actionName,
                L.Get("S2380") + " " + device.ShowDeviceName + " " + L.Get("S0344") + actionName,
                device.ShowDeviceName, WmLockPrefix + device.DeviceMark);
            if (operation == null)
            {
                ReportOperationBusy(actionName, device.ShowDeviceName, WmLockPrefix + device.DeviceMark, null);
                return;
            }

            // 结果统一在表头状态位提示，不再弹对话框打断操作
            CmdExecutor.ExecuteCommandAndReturnAsync(commandsFactory(device),
                result =>
                {
                    operation.Succeed(actionName + L.Get("S0202"));
                    RefreshOpenScreenInfo(device);
                },
                err =>
                {
                    operation.Fail(actionName + L.Get("S0203"), L.Get("S2381") + device.ShowDeviceName + L.Get("S2592"),
                        FirstLine(err) + "\r\n" + failTip, err);
                    return true;
                });
        }

        /// <summary>
        /// 操作因互斥被跳过时的提示：
        /// 被“另一个”操作挡住时记一条失败，让用户知道为什么没反应；
        /// 同一个操作被重复触发（如连点两次断开）静默忽略，不重复记录。
        /// </summary>
        private static void ReportOperationBusy(string actionTitle, string deviceName,
            string lockKey, string exclusiveKey)
        {
            RunningOperation conflict = OperationHub.FindConflict(lockKey, exclusiveKey);
            if (conflict == null || conflict.Title == actionTitle)
            {
                return;
            }

            OperationHub.RecordFailure(L.Get("S2382") + actionTitle, deviceName ?? string.Empty,
                L.Get("S2383") + conflict.Title + L.Get("S2384"));
        }

        /// <summary>
        /// 一键截屏：与远程控制窗口共用 screencap 流程与保存目录，按设备原始分辨率保存 PNG。
        /// </summary>
        private void screenShotItem_Click(object sender, RoutedEventArgs e)
        {
            CaptureScreenshot(false);
        }

        /// <summary>截屏成功后把 PNG 放进剪贴板，文件仍按原有规则保存一份。</summary>
        private void screenShotClipboardItem_Click(object sender, RoutedEventArgs e)
        {
            CaptureScreenshot(true);
        }

        /// <summary>
        /// 截屏公共流程：设备端 screencap → 本地 PNG。copyToClipboard 为 true 时
        /// 在 UI 线程把文件解码后放进剪贴板，解码失败只影响复制，不影响已保存的文件。
        /// </summary>
        private void CaptureScreenshot(bool copyToClipboard)
        {
            Device device = GetSelectedDevice();
            if (device == null) return;

            string actionName = copyToClipboard ? L.Get("S2385") : L.Get("S0465");
            string lockKey = ScreenCaptureLockPrefix + device.DeviceMark;
            OperationScope operation = OperationHub.Begin(actionName,
                L.Get("S2386") + " " + device.ShowDeviceName + " " + L.Get("S2387"),
                device.ShowDeviceName, lockKey);
            if (operation == null)
            {
                ReportOperationBusy(actionName, device.ShowDeviceName, lockKey, null);
                return;
            }

            string adb = adbPath;
            string serial = device.DeviceMark;
            string folder = string.IsNullOrWhiteSpace(device.DeviceInfo) ? Device.UnknownName : device.DeviceInfo;

            Task.Run(() =>
            {
                DeviceScreenCapture.Result result;
                try
                {
                    result = DeviceScreenCapture.Capture(adb, serial, folder);
                }
                catch (Exception ex)
                {
                    result = DeviceScreenCapture.Result.Fail(ex.Message);
                }

                try
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (result == null || !result.Success)
                        {
                            string error = result == null || string.IsNullOrWhiteSpace(result.Error)
                                ? L.Get("S2388")
                                : result.Error;
                            operation.Fail(actionName + L.Get("S0203"), device.ShowDeviceName, error);
                            return;
                        }

                        if (!copyToClipboard)
                        {
                            operation.Succeed(L.Get("S2389"));
                            ShowCollectedResult(L.Get("S2390"), result.Path);
                            return;
                        }

                        string copyError;
                        if (ImageClipboard.TryCopyFile(result.Path, out copyError))
                        {
                            operation.Succeed(L.Get("S2391"));
                            Dialogs.Show(L.Get("S2392") + result.Path,
                                L.Get("S0237"), MessageBoxImage.Information, this);
                        }
                        else
                        {
                            operation.Fail(actionName + L.Get("S0203"), device.ShowDeviceName,
                                L.Get("S2393") + copyError);
                            Dialogs.Show(L.Get("S2394") + copyError
                                + L.Get("S2395") + result.Path, L.Get("S0007"), MessageBoxImage.Warning, this);
                        }
                    }));
                }
                catch
                {
                    // 应用已在退出：文件可能已落盘，但界面无需再更新
                    operation.Dispose();
                }
            });
        }

        /// <summary>
        /// 解析 “wm size; echo @@; wm density” 的输出：
        /// @@ 之前是分辨率、之后是密度，各自分别取 Physical / Override 值。
        /// </summary>
        private static ScreenInfo ParseScreenInfo(string output)
        {
            ScreenInfo info = new ScreenInfo();
            if (string.IsNullOrWhiteSpace(output))
            {
                return info;
            }

            bool densitySection = false;
            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                if (line == "@@")
                {
                    densitySection = true;
                    continue;
                }

                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                string key = line.Substring(0, colon).Trim();
                string value = line.Substring(colon + 1).Trim();
                if (value.Length == 0)
                {
                    continue;
                }

                bool isOverride = key.IndexOf("Override", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isPhysical = key.IndexOf("Physical", StringComparison.OrdinalIgnoreCase) >= 0;

                if (!densitySection)
                {
                    if (isOverride) info.OverrideSize = value;
                    else if (isPhysical) info.PhysicalSize = value;
                }
                else
                {
                    if (isOverride) info.OverrideDensity = value;
                    else if (isPhysical) info.PhysicalDensity = value;
                }
            }
            return info;
        }

        /// <summary>
        /// 修改显示参数：一次读回分辨率与 DPI，在同一个窗口里编辑（分辨率一行、DPI 一行），
        /// 确认后只下发用户实际改动过的那几项。
        /// </summary>
        private void setScreenItem_Click(object sender, RoutedEventArgs e)
        {
            Device device = GetSelectedDevice();
            if (device == null || !CheckWmSupported(device, L.Get("S2396")))
            {
                return;
            }

            OperationScope operation = OperationHub.Begin(L.Get("S2397"),
                L.Get("S1127") + " " + device.ShowDeviceName + " " + L.Get("S2398"),
                device.ShowDeviceName, WmLockPrefix + device.DeviceMark);
            if (operation == null)
            {
                ReportOperationBusy(L.Get("S2397"), device.ShowDeviceName, WmLockPrefix + device.DeviceMark, null);
                return;
            }

            // 一次 shell 会话取回两组参数，减少 adb 往返；@@ 作为分隔标记
            CmdExecutor.ExecuteCommandAndReturnAsync(
                $"{adbPath} -s {device.SerialArg} shell \"wm size; echo @@; wm density\"",
                result =>
                {
                    operation.Succeed();

                    ScreenInfo info = ParseScreenInfo(result);
                    ScreenSettingWindow dialog = new ScreenSettingWindow(
                        device.ShowDeviceName, info, device.DeviceMark, device);

                    // 非模态窗口：设备在打开时就固定下来，之后主窗口切换选中也不会影响这次设置
                    dialog.Confirmed += value => ApplyScreenSettings(device, info, value);
                    // 窗口里的「恢复默认」与菜单的「恢复默认显示」走同一条执行路径
                    dialog.ResetRequested += () => PerformResetDisplay(device);
                    ScreenSettingWindow.ShowSingle(dialog);
                },
                err =>
                {
                    operation.Fail(L.Get("S2399"), device.ShowDeviceName, FirstLine(err), err);
                    return true;
                });
        }

        /// <summary>
        /// 下发显示参数修改：只处理与当前生效值不同的项；两项都改时在同一个 shell 会话里顺序执行。
        /// 设备在窗口打开时就固定下来，不依赖当前列表选中项。
        /// </summary>
        private void ApplyScreenSettings(Device device, ScreenInfo current, ScreenSettingResult result)
        {
            if (device == null || result == null)
            {
                return;
            }

            bool sizeChanged = !SameScreenValue(current == null ? null : current.CurrentSize, result.Size);
            bool densityChanged = !SameScreenValue(current == null ? null : current.CurrentDensity, result.Density);

            List<string> commands = new List<string>();
            if (sizeChanged)
            {
                commands.Add($"{adbPath} -s {device.SerialArg} shell wm size {result.Size}");
            }
            if (densityChanged)
            {
                commands.Add($"{adbPath} -s {device.SerialArg} shell wm density {result.Density}");
            }

            // 什么也没改：直接返回，不刷状态位
            if (commands.Count == 0)
            {
                return;
            }

            string actionName = sizeChanged && densityChanged ? L.Get("S2396")
                : sizeChanged ? L.Get("S2400") : L.Get("S2401");
            string failTip = L.Get("S2579");

            OperationScope operation = OperationHub.Begin(actionName,
                L.Get("S2380") + " " + device.ShowDeviceName + " " + L.Get("S0344") + actionName,
                device.ShowDeviceName, WmLockPrefix + device.DeviceMark);
            if (operation == null)
            {
                ReportOperationBusy(actionName, device.ShowDeviceName, WmLockPrefix + device.DeviceMark, null);
                return;
            }

            CmdExecutor.ExecuteCommandAndReturnAsync(commands.ToArray(),
                result2 =>
                {
                    operation.Succeed(actionName + L.Get("S0202"));
                    RefreshOpenScreenInfo(device);
                },
                err =>
                {
                    operation.Fail(actionName + L.Get("S0203"), device.ShowDeviceName, FirstLine(err) + "\r\n" + failTip, err);
                    return true;
                });
        }

        /// <summary>
        /// 比较显示参数：忽略大小写与空白，“1080x2340” 与 “1080X2340” 视为相同。
        /// <paramref name="input"/> 为空视为「没改动」。
        /// </summary>
        private static bool SameScreenValue(string current, string input)
        {
            if (string.IsNullOrWhiteSpace(input))
            {
                return true;
            }
            if (string.IsNullOrWhiteSpace(current))
            {
                return false;
            }

            return string.Equals(current.Trim(), input.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 设置或恢复默认成功后，刷新该设备已打开的显示设置窗口。
        /// 没有打开就不查，避免多跑一条命令。
        /// </summary>
        private void RefreshOpenScreenInfo(Device device)
        {
            if (device == null)
            {
                return;
            }

            ScreenSettingWindow window = ScreenSettingWindow.FindOpen(device.DeviceMark);
            if (window == null)
            {
                return;
            }

            CmdExecutor.ExecuteCommandAndReturnAsync(
                $"{adbPath} -s {device.SerialArg} shell \"wm size; echo @@; wm density\"",
                result => window.UpdateInfo(ParseScreenInfo(result)));
        }

        /// <summary>Android 4.4（API 19）以下没有 wm 命令，提前拦住并提示。</summary>
        private bool CheckWmSupported(Device device, string actionName)
        {
            if (device.SdkVersion > 0 && device.SdkVersion < 19)
            {
                OperationHub.RecordFailure(L.Get("S2382") + actionName, device.ShowDeviceName,
                    L.Get("S2402"));
                return false;
            }
            return true;
        }

        private void resetPXItem_Click(object sender, RoutedEventArgs e)
        {
            ExecuteDeviceSetting(L.Get("S0472"), d => $"{adbPath} -s {d.SerialArg} shell wm size reset", L.Get("S2403"));
        }

        private void resetDPIItem_Click(object sender, RoutedEventArgs e)
        {
            ExecuteDeviceSetting(L.Get("S0473"), d => $"{adbPath} -s {d.SerialArg} shell wm density reset", L.Get("S2403"));
        }

        /// <summary>
        /// 恢复默认显示：两条 reset 放进同一个设备 shell 顺序执行，执行完再把结果读回来验证。
        /// 拆成两个 adb 进程时，第一条 reset 会重启显示配置，第二条容易在过渡期里丢掉，
        /// 表现为「只恢复了一半」；回读校验能避免把这种半成功报成成功。
        /// </summary>
        private void resetDisplayItem_Click(object sender, RoutedEventArgs e)
        {
            Device device = GetSelectedDevice();
            if (device == null)
            {
                return;
            }
            if (!Dialogs.Confirm(L.Format("S2404", device.ShowDeviceName), L.Get("S0007"), this, L.Get("S0010"), icon: MessageBoxImage.Question))
            {
                return;
            }

            PerformResetDisplay(device);
        }

        /// <summary>
        /// 恢复默认显示的实际执行：菜单项与「显示设置」窗口里的「恢复默认」按钮共用，
        /// 确认环节由调用方处理，这里只管执行与回读校验。
        /// </summary>
        private void PerformResetDisplay(Device device)
        {
            if (device == null)
            {
                return;
            }

            string actionName = L.Get("S0474");
            OperationScope operation = OperationHub.Begin(actionName,
                L.Get("S2380") + " " + device.ShowDeviceName + " " + L.Get("S0344") + actionName,
                device.ShowDeviceName, WmLockPrefix + device.DeviceMark);
            if (operation == null)
            {
                ReportOperationBusy(actionName, device.ShowDeviceName, WmLockPrefix + device.DeviceMark, null);
                return;
            }

            const string script = "wm size reset; wm density reset; echo @@S; wm size; echo @@D; wm density";
            CmdExecutor.ExecuteCommandAndReturnAsync(
                $"{adbPath} -s {device.SerialArg} shell \"{script}\"",
                result =>
                {
                    string residual;
                    if (TryFindResidualOverride(result, out residual))
                    {
                        operation.Fail(actionName + L.Get("S2405"), device.ShowDeviceName,
                            L.Get("S2406") + residual + L.Get("S2580"), null);
                        RefreshOpenScreenInfo(device);
                        return;
                    }

                    operation.Succeed(actionName + L.Get("S0202"));
                    RefreshOpenScreenInfo(device);
                },
                err =>
                {
                    operation.Fail(actionName + L.Get("S0203"), device.ShowDeviceName,
                        FirstLine(err) + L.Get("S2403"), err);
                    return true;
                });
        }

        /// <summary>从 reset 之后的回读结果里找出仍然存在的 Override 项（分辨率与 DPI 都查）。</summary>
        private static bool TryFindResidualOverride(string output, out string residual)
        {
            residual = null;
            if (string.IsNullOrWhiteSpace(output))
            {
                return false;
            }

            bool densitySection = false;
            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line == "@@S")
                {
                    densitySection = false;
                    continue;
                }
                if (line == "@@D")
                {
                    densitySection = true;
                    continue;
                }

                if (!line.StartsWith("Override", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int colon = line.IndexOf(':');
                string value = colon > 0 ? line.Substring(colon + 1).Trim() : line;
                residual = (residual == null ? string.Empty : residual + "、")
                    + (densitySection ? "DPI " : L.Get("S2173") + " ") + value;
            }

            return residual != null;
        }

        #region 《设备信息与电源》

        /// <summary>屏幕与电源设置的同类互斥键前缀：不会与抓日志、文件传输互斥。</summary>
        private const string ScreenLockPrefix = "screen:";

        /// <summary>开发者选项读取的同类互斥键前缀，避免与屏幕、电源和其它设备操作互相阻塞。</summary>
        private const string DeveloperOptionsLockPrefix = "developer-options:";

        /// <summary>
        /// 设备信息：打开只读概览窗口（电池、存储、内存、处理器、网络与屏幕），
        /// 窗口自己拉取数据并支持刷新，不占用主界面状态位。
        /// </summary>
        private void deviceInfoItem_Click(object sender, RoutedEventArgs e)
        {
            OpenDeviceInfo(GetSelectedDevice());
        }

        /// <summary>点击设备图标直接打开该设备的设备信息窗口，并同步列表选中项。</summary>
        private void deviceIcon_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            FrameworkElement element = sender as FrameworkElement;
            Device device = element == null ? null : element.DataContext as Device;
            if (device == null)
            {
                return;
            }

            deviceList.SelectedItem = device;
            OpenDeviceInfo(device);
            e.Handled = true;
        }

        private void OpenDeviceInfo(Device device)
        {
            if (device == null)
            {
                return;
            }

            // 传完整名称「品牌型号 · 连接方式 (序列号)」，窗口标题与顶部都用这一串
            DeviceInfoWindow.ShowSingle(new DeviceInfoWindow(
                adbPath, device.DeviceMark, device.ShowDeviceName,
                string.IsNullOrEmpty(device.HardwareKey) ? device.DeviceMark : device.HardwareKey,
                device.KindIconKey, device.IsRooted, device.Kind));
        }

        /// <summary>端口转发：打开该设备的转发面板，查看、添加与删除 forward / reverse 规则。</summary>
        private void portForwardItem_Click(object sender, RoutedEventArgs e)
        {
            Device device = GetSelectedDevice();
            if (device == null)
            {
                return;
            }

            PortForwardWindow.ShowSingle(new PortForwardWindow(
                adbPath, device.DeviceMark, device.ShowDeviceName,
                string.IsNullOrEmpty(device.HardwareKey) ? device.DeviceMark : device.HardwareKey, device));
        }

        /// <summary>
        /// 屏幕与电源：一次读回亮度、休眠时间、自动旋转、固定方向与保持常亮，
        /// 在独立窗口内修改并立即写入设备，窗口自身负责任务队列与状态提示。
        /// </summary>
        private void screenPowerItem_Click(object sender, RoutedEventArgs e)
        {
            Device device = GetSelectedDevice();
            if (device == null)
            {
                return;
            }

            OperationScope operation = OperationHub.Begin(L.Get("S2407"),
                L.Get("S1127") + " " + device.ShowDeviceName + " " + L.Get("S2408"),
                device.ShowDeviceName, ScreenLockPrefix + device.DeviceMark);
            if (operation == null)
            {
                ReportOperationBusy(L.Get("S2407"), device.ShowDeviceName, ScreenLockPrefix + device.DeviceMark, null);
                return;
            }

            CmdExecutor.ExecuteCommandAndReturnAsync(
                ScreenPowerState.BuildCommand(adbPath, device.SerialArg),
                result =>
                {
                    operation.Succeed();

                    ScreenPowerState state = ScreenPowerState.Parse(result);
                    ScreenPowerWindow window = new ScreenPowerWindow(
                        adbPath, device.SerialArg, device.ShowDeviceName, state, device.DeviceMark, device);

                    // 非模态窗口：设备在打开时就固定下来，之后主界面切换选中也不会影响这次设置
                    ScreenPowerWindow.ShowSingle(window);
                },
                err =>
                {
                    operation.Fail(L.Get("S2409"), device.ShowDeviceName, FirstLine(err), err);
                    return true;
                });
        }

        /// <summary>
        /// 开发者选项：一次读回动画缩放、显示点按、指针位置与不保留活动，
        /// 在独立窗口内修改并立即写入设备。读取完成后打开，避免窗口里先闪默认值。
        /// </summary>
        private void developerOptionsItem_Click(object sender, RoutedEventArgs e)
        {
            Device device = GetSelectedDevice();
            if (device == null)
            {
                return;
            }

            string lockKey = DeveloperOptionsLockPrefix + device.DeviceMark;
            OperationScope operation = OperationHub.Begin(L.Get("S2410"),
                L.Get("S1127") + " " + device.ShowDeviceName + " " + L.Get("S2411"),
                device.ShowDeviceName, lockKey);
            if (operation == null)
            {
                ReportOperationBusy(L.Get("S2410"), device.ShowDeviceName, lockKey, null);
                return;
            }

            CmdExecutor.ExecuteCommandAndReturnAsync(
                DeveloperOptionsState.BuildCommand(adbPath, device.SerialArg),
                result =>
                {
                    operation.Succeed();

                    DeveloperOptionsState state = DeveloperOptionsState.Parse(result);
                    DeveloperOptionsWindow window = new DeveloperOptionsWindow(
                        adbPath, device.SerialArg, device.ShowDeviceName, state,
                        string.IsNullOrEmpty(device.HardwareKey) ? device.DeviceMark : device.HardwareKey, device);

                    // 非模态窗口：设备在打开时就固定下来，之后主界面切换选中也不会影响这次设置
                    DeveloperOptionsWindow.ShowSingle(window);
                },
                err =>
                {
                    operation.Fail(L.Get("S2412"), device.ShowDeviceName, FirstLine(err), err);
                    return true;
                });
        }

        private void rebootItem_Click(object sender, RoutedEventArgs e)
        {
            ExecutePowerAction(L.Get("S0477"), d => $"{adbPath} -s {d.SerialArg} reboot",
                L.Get("S2413"), false);
        }

        private void rebootRecoveryItem_Click(object sender, RoutedEventArgs e)
        {
            ExecutePowerAction(L.Get("S0479"), d => $"{adbPath} -s {d.SerialArg} reboot recovery",
                L.Get("S2414"), true);
        }

        private void rebootBootloaderItem_Click(object sender, RoutedEventArgs e)
        {
            ExecutePowerAction(L.Get("S0481"), d => $"{adbPath} -s {d.SerialArg} reboot bootloader",
                L.Get("S2415"), true);
        }

        private void shutdownItem_Click(object sender, RoutedEventArgs e)
        {
            ExecutePowerAction(L.Get("S0483"), d => $"{adbPath} -s {d.SerialArg} shell svc power shutdown",
                L.Get("S2416"), true);
        }

        /// <summary>
        /// 电源类操作：会中断设备连接，必须作为「独占设备」执行，
        /// 等该设备上正在跑的命令结束后再下发。
        /// </summary>
        private void ExecutePowerAction(string actionName, Func<Device, string> commandFactory,
            string confirmTip, bool danger)
        {
            Device device = GetSelectedDevice();
            if (device == null)
            {
                return;
            }

            if (!Dialogs.Confirm(L.Format("S2379", device.ShowDeviceName, actionName) + confirmTip,
                L.Get("S0007"), this, actionName, danger: danger, icon: MessageBoxImage.Warning))
            {
                return;
            }

            OperationScope operation = OperationHub.Begin(actionName,
                L.Get("S2380") + " " + device.ShowDeviceName + " " + L.Get("S0344") + actionName,
                device.ShowDeviceName, null, device.DeviceMark);
            if (operation == null)
            {
                ReportOperationBusy(actionName, device.ShowDeviceName, null, device.DeviceMark);
                return;
            }

            CmdExecutor.ExecuteCommandAndReturnAsync(commandFactory(device),
                result =>
                {
                    operation.Succeed(actionName + L.Get("S2417"));
                    // 设备即将或已经离线，刷新一次让列表尽快反映真实状态
                    RefreshDevices(false);
                },
                err =>
                {
                    operation.Fail(actionName + L.Get("S0203"), device.ShowDeviceName, FirstLine(err), err);
                    return true;
                });
        }

        /// <summary>
        /// USB 转无线调试：读取设备局域网 IP → 开启 5555 端口 → 等 adbd 重启后自动连接。
        /// 全程作为「独占设备」执行，因为 tcpip 会重启 adbd 并打断当前连接。
        /// </summary>
        private void wifiSwitchItem_Click(object sender, RoutedEventArgs e)
        {
            Device device = GetSelectedDevice();
            if (device == null)
            {
                return;
            }

            if (device.IsWifiConnect)
            {
                Dialogs.Show(L.Get("S2418"), L.Get("S0007"), MessageBoxImage.Information, this);
                return;
            }

            if (!Dialogs.Confirm(
                L.Get("S2419") + device.ShowDeviceName + L.Get("S2420")
                + L.Get("S2421"),
                L.Get("S0007"), this, L.Get("S2422"), icon: MessageBoxImage.Question))
            {
                return;
            }

            OperationScope operation = OperationHub.Begin(L.Get("S0485"),
                L.Get("S1127") + " " + device.ShowDeviceName + " " + L.Get("S2423"),
                device.ShowDeviceName, null, device.DeviceMark);
            if (operation == null)
            {
                ReportOperationBusy(L.Get("S0485"), device.ShowDeviceName, null, device.DeviceMark);
                return;
            }

            CmdExecutor.ExecuteCommandAndReturnAsync(
                $"{adbPath} -s {device.SerialArg} shell \"ip -f inet addr show\"",
                result =>
                {
                    string address = TryGetLanAddress(result);
                    if (address == null)
                    {
                        operation.Fail(L.Get("S2424"), device.ShowDeviceName,
                            L.Get("S2425"));
                        return;
                    }

                    CmdExecutor.ExecuteCommandAndReturnAsync(
                        $"{adbPath} -s {device.SerialArg} tcpip 5555",
                        result2 =>
                        {
                            if (Globals.ContainsAny(result2, "error", "cannot", "not found"))
                            {
                                operation.Fail(L.Get("S2424"), device.ShowDeviceName, FirstLine(result2), result2);
                                return;
                            }

                            // adbd 会重启并重新监听端口，等它恢复后再连接，避免刚断开就连接失败
                            DispatcherTimer delay = new DispatcherTimer
                            {
                                Interval = TimeSpan.FromMilliseconds(1500)
                            };
                            delay.Tick += (s2, e2) =>
                            {
                                delay.Stop();
                                ConnectWirelessDevice(device, address, operation);
                            };
                            delay.Start();
                        },
                        err2 =>
                        {
                            operation.Fail(L.Get("S2424"), device.ShowDeviceName, FirstLine(err2), err2);
                            return true;
                        });
                },
                err =>
                {
                    operation.Fail(L.Get("S2424"), device.ShowDeviceName, FirstLine(err), err);
                    return true;
                });
        }

        /// <summary>tcpip 之后连接无线地址：成功则提示并刷新列表，失败给出排查建议。</summary>
        private void ConnectWirelessDevice(Device device, string address, OperationScope operation)
        {
            string endpoint = address + ":5555";
            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { $"{adbPath} connect {endpoint}" },
                result =>
                {
                    if (IsConnectFailure(result))
                    {
                        string title;
                        string detail;
                        bool needsPairing;
                        DescribeConnectFailure(result, out title, out detail, out needsPairing);

                        operation.Fail(L.Get("S2424"), device.ShowDeviceName,
                            L.Get("S2426") + " " + endpoint + " " + L.Get("S2427") + detail);
                        return;
                    }

                    operation.Succeed(L.Get("S2428"));
                    RefreshDevices(false);
                    Dialogs.Show(
                        L.Get("S2429") + endpoint + "\r\n"
                        + L.Get("S2430")
                        + L.Get("S2431"),
                        L.Get("S0237"), MessageBoxImage.Information, this);
                },
                err =>
                {
                    string title;
                    string detail;
                    bool needsPairing;
                    DescribeConnectFailure(err, out title, out detail, out needsPairing);

                    operation.Fail(L.Get("S2424"), device.ShowDeviceName,
                        L.Get("S2426") + " " + endpoint + " " + L.Get("S2427") + detail, err);
                    return true;
                });
        }

        /// <summary>
        /// 从 `ip -f inet addr show` 的输出里取局域网 IPv4：
        /// 优先 wlan，其次 eth / ap / rmnet，跳过回环地址。
        /// </summary>
        private static string TryGetLanAddress(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
            {
                return null;
            }

            string current = null;
            Dictionary<string, string> found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();

                int inet = line.IndexOf("inet ", StringComparison.Ordinal);
                if (inet < 0)
                {
                    // 网卡行形如「2: wlan0: <BROADCAST,MULTICAST,UP>」
                    if (line.IndexOf(':') > 0 && line.IndexOf("mtu", StringComparison.OrdinalIgnoreCase) > 0)
                    {
                        string[] parts = line.Split(':');
                        if (parts.Length >= 2)
                        {
                            current = parts[1].Trim();
                        }
                    }
                    continue;
                }

                string address = line.Substring(inet + 5).Trim();
                int space = address.IndexOf(' ');
                if (space > 0) address = address.Substring(0, space);
                int slash = address.IndexOf('/');
                if (slash > 0) address = address.Substring(0, slash);

                if (address.Length == 0 || address.StartsWith("127.", StringComparison.Ordinal))
                {
                    continue;
                }

                string key = string.IsNullOrEmpty(current) ? "?" : current;
                if (!found.ContainsKey(key))
                {
                    found[key] = address;
                }
            }

            foreach (string prefix in new[] { "wlan", "eth", "ap", "rmnet" })
            {
                foreach (KeyValuePair<string, string> item in found)
                {
                    if (item.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        return item.Value;
                    }
                }
            }

            foreach (KeyValuePair<string, string> item in found)
            {
                return item.Value;
            }
            return null;
        }

        /// <summary>
        /// 重启 adb 服务（全局动作，入口在「设置」菜单）：kill-server 再 start-server，用于连接卡死或设备不显示。
        /// </summary>
        private void restartAdbItem_Click(object sender, RoutedEventArgs e)
        {
            // 从设置弹窗点出来时先收起弹窗，避免确认框关掉后菜单还挂着
            if (setup_popup != null)
            {
                setup_popup.IsOpen = false;
            }

            RestartAdbServerWithConfirm();
        }

        /// <summary>重启 adb 服务的公共流程：设置菜单与托盘菜单共用同一段确认文案。</summary>
        private void RestartAdbServerWithConfirm()
        {
            if (!Dialogs.Confirm(
                L.Get("S1693"),
                L.Get("S0007"), this, L.Get("S1694"), icon: MessageBoxImage.Warning))
            {
                return;
            }

            RestartAdbServer();
        }

        /// <summary>
        /// 杀掉并重新拉起 adb 服务（USB transport 重新枚举，无线设备需要重新连接）。
        /// </summary>
        private void RestartAdbServer()
        {
            OperationScope operation = OperationHub.Begin(L.Get("S0199"),
                L.Get("S2432"), null, null, OperationHub.AllDevicesKey);
            if (operation == null)
            {
                ReportOperationBusy(L.Get("S0199"), L.Get("S2360"), null, OperationHub.AllDevicesKey);
                return;
            }

            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { $"{adbPath} kill-server", $"{adbPath} start-server" },
                result =>
                {
                    operation.Succeed(L.Get("S2433"));
                    RefreshDevices(false);
                },
                err =>
                {
                    operation.Fail(L.Get("S2434"), L.Get("S2360"), FirstLine(err), err);
                    return true;
                });
        }

        #endregion

        private void logcatItem_Click(object sender, RoutedEventArgs e)
        {
            OpenRealtimeLog(GetSelectedDevice());
        }

        /// <summary>打开指定设备的实时日志窗口（主界面右键菜单与托盘菜单共用）。</summary>
        internal void OpenRealtimeLog(Device device)
        {
            if (device == null) return;

            // SerialArg 已带引号，这里必须传原始序列号，否则会变成 ""序列号"" 导致 adb 找不到设备
            new DeviceLogWindow(adbPath, device.DeviceMark, device.DeviceInfo, device.HardwareKey, device).Show();
        }

        private void captureCrashItem_Click(object sender, RoutedEventArgs e)
        {
            Device device = GetSelectedDevice();
            if (device == null) return;

            OperationScope operation = OperationHub.Begin(L.Get("S0459"),
                L.Get("S2435") + " " + device.ShowDeviceName + " " + L.Get("S0459"), device.ShowDeviceName,
                LogLockPrefix + device.DeviceMark);
            if (operation == null)
            {
                ReportOperationBusy(L.Get("S0459"), device.ShowDeviceName, LogLockPrefix + device.DeviceMark, null);
                return;
            }

            LogCollector.CaptureCrashAsync(adbPath, device.DeviceMark, device.DeviceInfo,
                (ok, error, path) =>
                {
                    if (!ok)
                    {
                        operation.Fail(L.Get("S2436"), device.ShowDeviceName, error);
                        return;
                    }
                    operation.Succeed();
                    ShowCollectedResult(L.Get("S2437"), path);
                });
        }

        private void captureBundleItem_Click(object sender, RoutedEventArgs e)
        {
            Device device = GetSelectedDevice();
            if (device == null) return;

            OperationScope operation = OperationHub.Begin(L.Get("S0460"),
                L.Get("S2435") + " " + device.ShowDeviceName + " " + L.Get("S0460"), device.ShowDeviceName,
                LogLockPrefix + device.DeviceMark);
            if (operation == null)
            {
                ReportOperationBusy(L.Get("S0460"), device.ShowDeviceName, LogLockPrefix + device.DeviceMark, null);
                return;
            }

            LogCollector.CaptureBundleAsync(adbPath, device.DeviceMark, device.DeviceInfo,
                (ok, error, path) =>
                {
                    if (!ok)
                    {
                        operation.Fail(L.Get("S2438"), device.ShowDeviceName, error);
                        return;
                    }
                    operation.Succeed();
                    ShowCollectedResult(L.Get("S2439"), path);
                });
        }

        /// <summary>
        /// 抓取完整报告：adb bugreport，包含系统全部缓冲日志、转储与设备信息，
        /// 体积可达几十 MB、耗时数分钟，失败时只影响本次导出。
        /// </summary>
        private void captureBugreportItem_Click(object sender, RoutedEventArgs e)
        {
            Device device = GetSelectedDevice();
            if (device == null) return;

            if (!Dialogs.Confirm(
                L.Get("S2440")
                + L.Get("S2441"),
                L.Get("S0007"), this, L.Get("S2442"), icon: MessageBoxImage.Question))
            {
                return;
            }

            OperationScope operation = OperationHub.Begin(L.Get("S0461"),
                L.Get("S2435") + " " + device.ShowDeviceName + " " + L.Get("S0461"), device.ShowDeviceName,
                LogLockPrefix + device.DeviceMark);
            if (operation == null)
            {
                ReportOperationBusy(L.Get("S0461"), device.ShowDeviceName, LogLockPrefix + device.DeviceMark, null);
                return;
            }

            LogCollector.CaptureBugreportAsync(adbPath, device.DeviceMark, device.DeviceInfo,
                (ok, error, path) =>
                {
                    if (!ok)
                    {
                        operation.Fail(L.Get("S2443"), device.ShowDeviceName, error);
                        return;
                    }
                    operation.Succeed();
                    ShowCollectedResult(L.Get("S2444"), path);
                });
        }

        /// <summary>
        /// 关于菜单：打开配置文件夹（%APPDATA%\AdbTools）。
        /// 日志、设备日志、缓存、截图录像与数据库都在它下面，用户不必再逐个找路径。
        /// </summary>
        private void openConfigDirItem_Click(object sender, RoutedEventArgs e)
        {
            about_popup.IsOpen = false;

            try
            {
                string dir = Globals.AppDataDirectory;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start("explorer.exe", "\"" + dir + "\"");
            }
            catch (Exception ex)
            {
                Dialogs.Show(L.Get("S2445") + ex.Message, L.Get("S0992"), MessageBoxImage.Error, this);
            }
        }

        private void openLogDirItem_Click(object sender, RoutedEventArgs e)
        {
            Device device = GetSelectedDevice();
            string dir = device != null
                ? LogCollector.GetDeviceLogDirectory(device.DeviceInfo)
                : Globals.DeviceLogsDirectory;

            try
            {
                System.Diagnostics.Process.Start("explorer.exe", dir);
            }
            catch (Exception ex)
            {
                Dialogs.Show(L.Get("S2446") + ex.Message, L.Get("S0992"), MessageBoxImage.Error, this);
            }
        }

        private void ShowCollectedResult(string title, string path)
        {
            string message = title + "\r\n" + path + L.Get("S2447");
            if (Dialogs.Confirm(message, L.Get("S0237"), this, L.Get("S0102"), icon: MessageBoxImage.Information))
            {
                try
                {
                    System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + path + "\"");
                }
                catch
                {
                    // 打开失败不影响文件本身
                }
            }
        }

        /// <summary>命令台：独立窗口，输入一条 adb 命令后在窗口里直接看输出。</summary>
        private void commandPanelItem_Click(object sender, RoutedEventArgs e)
        {
            Device device = GetSelectedDevice();
            if (device == null) return;

            CommandWindow.ShowSingle(new CommandWindow(adbPath, device.DeviceMark, device.ShowDeviceName,
                deviceAddressList.ToList(), device));
        }

        /// <summary>adb 服务状态：全局窗口，不依赖选中的设备，入口在「关于」菜单。</summary>
        private void adbStatusItem_Click(object sender, RoutedEventArgs e)
        {
            // 从关于弹窗点出来时先收起弹窗，避免状态窗口盖住还挂着的菜单
            if (about_popup != null)
            {
                about_popup.IsOpen = false;
            }

            AdbStatusWindow.ShowSingle(new AdbStatusWindow(adbPath));
        }

        private void openShell_Click(object sender, RoutedEventArgs e)
        {
            Device device = GetSelectedDevice();
            if (device == null)
            {
                return;
            }
            OpenShell(device);
        }

        /// <summary>为指定设备打开系统命令行 Shell（主界面与托盘菜单共用）。</summary>
        private void OpenShell(Device device)
        {
            if (device == null) return;
            CmdExecutor.ExecuteCommandByShell($"{adbPath} -s {device.SerialArg} shell ");
        }

        #region 《版本更新》

        private void updateVersion_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                return;
            }
            // 点击时重新请求一次：缓存里的版本可能已经过时
            CheckUpdateForUser();
        }

        /// <summary>
        /// 用户主动检查更新：有新版本才弹更新窗口；
        /// 服务端已没有新版本时提示并隐藏标题栏的升级图标，检查失败则只提示。
        /// 标题栏升级图标、关于菜单、托盘菜单共用。
        /// </summary>
        private void CheckUpdateForUser()
        {
            if (updateChecking || updateDownloading)
            {
                return;
            }

            // 登记为后台任务：查询发布信息要走网络，期间主界面状态位显示「正在检查更新」，
            // 结束无论成功失败都要收尾，避免状态位卡在处理中。
            OperationScope operation = OperationHub.Begin(L.Get("S0553"), L.Get("S2448"),
                null, "check-update");
            if (operation == null)
            {
                return;
            }

            updateChecking = true;

            RequestJson.UpdateCheck(this,
                githubReleases =>
                {
                    updateChecking = false;
                    operation.Succeed(L.Get("S2449"));
                    UpdateVersion(githubReleases);
                },
                message =>
                {
                    updateChecking = false;
                    if (message == null)
                    {
                        // 已是最新版本：升级图标失去意义，直接隐藏
                        HideUpdateIcon();
                        operation.Succeed(L.Get("S2450"));
                        Dialogs.Show(L.Get("S2451") + App.Version + "。", L.Get("S0553"),
                            MessageBoxImage.Information, this);
                        return;
                    }
                    operation.Fail(L.Get("S0553"), L.Get("S2452"), L.Get("S2453"), message);
                    Dialogs.Show(message, L.Get("S0553"), MessageBoxImage.Warning, this);
                });
        }

        /// <summary>隐藏标题栏的升级图标，并清掉缓存的版本信息与提示。</summary>
        private void HideUpdateIcon()
        {
            updateVersion.Visibility = Visibility.Collapsed;
            updateVersion.Tag = null;
            updateVersion.ToolTip = null;
        }

        /// <summary>在升级图标右侧显示下载百分比（从下载进度回调线程切回 UI 线程）。</summary>
        private void ShowUpdatePercent(int percent)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => ShowUpdatePercent(percent)));
                return;
            }
            updateDownloadPercentText.Text = percent + "%";
            updateDownloadPercentText.Visibility = Visibility.Visible;
        }

        /// <summary>隐藏下载百分比（下载结束或失败后恢复常驻图标状态）。</summary>
        private void HideUpdatePercent()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(HideUpdatePercent));
                return;
            }
            updateDownloadPercentText.Visibility = Visibility.Collapsed;
        }

        private void UpdateVersion(GithubReleases githubReleases)
        {
            if (githubReleases == null)
            {
                return;
            }

            // 升级改为下载 Releases 中的安装程序附件（兼容 AdbToolsInstaller.exe 与 AdbToolsInstaller-1.5.2.exe）
            GithubReleasesAssets asset = githubReleases.Assets?
                .FirstOrDefault(a => RequestJson.IsInstallerAsset(a.Name));
            if (asset == null || string.IsNullOrEmpty(asset.browser_download_url))
            {
                Dialogs.Show(L.Get("S0962"), L.Get("S0007"), MessageBoxImage.Warning, this);
                return;
            }

            updateVersion.Visibility = Visibility.Visible;
            updateVersion.Tag = githubReleases;

            // 已在后台下载中：不弹更新窗口，直接提示进度即可
            if (updateDownloading)
            {
                Dialogs.Show(L.Format("S2454", updateDownloadPercent), L.Get("S0007"), MessageBoxImage.Information, this);
                return;
            }
            updateVersion.ToolTip = L.Get("S2455");

            // 新版本提示：可立即更新，也可直接打开该版本的 Release 页面查看更新说明
            UpdateWindow dialog = new UpdateWindow(githubReleases.tag_name,
                RequestJson.GetReleasePageUrl(githubReleases.tag_name))
            {
                Owner = this
            };
            if (dialog.ShowDialog() != true || !dialog.StartUpdate)
            {
                return;
            }

            // 下载到 %APPDATA%\AdbTools\cache：与其它临时文件统一管理，
            // 每次启动由 Globals.CleanupCacheDirectory 清空
            string targetPath = Globals.GetCacheFilePath(
                "AdbToolsInstaller_" + githubReleases.tag_name + ".exe");

            // 后台下载：不禁用窗口、不改光标、不占用标题，仅在更新图标上提示进度，
            // 避免网络较差时界面看起来像卡死。下载完成后的启动安装流程保持不变。
            updateDownloading = true;
            updateDownloadPercent = 0;
            updateVersion.ToolTip = L.Get("S2456");
            ShowUpdatePercent(0);

            WebClient client = new WebClient();
            client.Headers.Add("User-Agent", "AdbTools");

            client.DownloadProgressChanged += (s, e) =>
            {
                updateDownloadPercent = e.ProgressPercentage;
                updateVersion.ToolTip = L.Get("S2457") + " " + e.ProgressPercentage + "%";
                ShowUpdatePercent(e.ProgressPercentage);
            };

            client.DownloadFileCompleted += (s, e) =>
            {
                client.Dispose();
                updateDownloading = false;
                updateVersion.ToolTip = L.Get("S2455");
                HideUpdatePercent();

                if (e.Error != null)
                {
                    // 失败时删掉半截安装包，不等下次启动才清
                    try { if (File.Exists(targetPath)) File.Delete(targetPath); } catch { }
                    Dialogs.Show(L.Get("S2458") + e.Error.Message, L.Get("S0992"), MessageBoxImage.Error, this);
                    return;
                }

                try
                {
                    // 启动安装程序；安装程序会主动结束正在运行的 AdbTools/Update 进程后再覆盖安装。
                    // 选了「静默升级」就带上 --silent：安装器不显示任何窗口，装完自动重新打开主程序。
                    System.Diagnostics.ProcessStartInfo installer =
                        new System.Diagnostics.ProcessStartInfo(targetPath) { UseShellExecute = true };
                    if (dialog.SilentUpdate)
                    {
                        installer.Arguments = RequestJson.SilentInstallArgument;
                    }
                    System.Diagnostics.Process.Start(installer);
                }
                catch (Exception ex)
                {
                    // 安装器没能启动，下载的安装包留着也没用，顺手清掉
                    try { if (File.Exists(targetPath)) File.Delete(targetPath); } catch { }
                    Dialogs.Show(L.Get("S2459") + ex.Message, L.Get("S0992"), MessageBoxImage.Error, this);
                    return;
                }

                // 安装更新属于程序主动退出：统一退出流程（释放托盘、清理远程窗口）
                App.ExitApplication();
            };

            try
            {
                client.DownloadFileAsync(new Uri(RequestJson.GetDownloadUrl(asset.browser_download_url)), targetPath);
            }
            catch (Exception ex)
            {
                client.Dispose();
                updateDownloading = false;
                updateVersion.ToolTip = null;
                HideUpdatePercent();
                try { if (File.Exists(targetPath)) File.Delete(targetPath); } catch { }
                Dialogs.Show(L.Get("S2458") + ex.Message, L.Get("S0992"), MessageBoxImage.Error, this);
            }
        }

        #endregion

        #region 《关于菜单及控制》

        private void about_Click(object sender, RoutedEventArgs e)
        {
            // 每次打开都回到默认状态：右侧二级菜单收起
            HideAboutSubMenu();
            about_popup.IsOpen = true;
        }

        /// <summary>关闭关于菜单时收起右侧二级菜单，下次打开回到默认状态</summary>
        private void about_popup_Closed(object sender, EventArgs e)
        {
            HideAboutSubMenu();
        }

        /// <summary>鼠标进入「开源仓库」项或右侧仓库卡片时展开仓库入口（与版本信息互斥）</summary>
        private void repoMenu_MouseEnter(object sender, MouseEventArgs e)
        {
            hideAboutMenuTimer?.Stop();
            versionMenuColumn.Visibility = Visibility.Collapsed;
            updateSourceMenuColumn.Visibility = Visibility.Collapsed;
            repoMenuColumn.Visibility = Visibility.Visible;
        }

        /// <summary>鼠标进入「版本信息」项或右侧版本卡片时展开版本入口（与开源仓库互斥）</summary>
        private void versionMenu_MouseEnter(object sender, MouseEventArgs e)
        {
            hideAboutMenuTimer?.Stop();
            repoMenuColumn.Visibility = Visibility.Collapsed;
            // 这里不要顺手收起三级卡片：弹层尺寸一变，WPF 会重新触发一次本方法
            //（鼠标其实还停在「更新源」项上），一收就再也打不开了
            versionMenuColumn.Visibility = Visibility.Visible;
            // 配置文件可能被外部改过，每次展开都以配置为准刷新对号
            UpdateUpdateSourceUi();
        }

        /// <summary>鼠标离开时延迟判断，避免在菜单与卡片之间的间隙被误收起</summary>
        private void repoMenu_MouseLeave(object sender, MouseEventArgs e)
        {
            ScheduleHideAboutSubMenu();
        }

        private void versionMenu_MouseLeave(object sender, MouseEventArgs e)
        {
            ScheduleHideAboutSubMenu();
        }

        /// <summary>鼠标进入「更新源」项或三级卡片时展开更新源选项</summary>
        private void updateSourceMenu_MouseEnter(object sender, MouseEventArgs e)
        {
            hideAboutMenuTimer?.Stop();
            if (updateSourceMenuColumn.Visibility != Visibility.Visible)
            {
                // 记下展开时的光标位置，供延迟收起判断光标是否真的移开
                updateSourceOpenPoint = Mouse.GetPosition(this);
            }
            updateSourceMenuColumn.Visibility = Visibility.Visible;
        }

        private void updateSourceMenu_MouseLeave(object sender, MouseEventArgs e)
        {
            ScheduleHideAboutSubMenu();
        }

        /// <summary>整块弹层离开：无论从哪一级离开，都重新按光标位置判一次要不要收起</summary>
        private void aboutMenu_MouseLeave(object sender, MouseEventArgs e)
        {
            ScheduleHideAboutSubMenu();
        }

        /// <summary>
        /// 弹层内光标移动：每次都重新判一次。
        /// 关闭能不能触发不再依赖某一级卡片是否收到 MouseLeave，从三级卡片退回到二级卡片同样会收起。
        /// </summary>
        private void aboutMenu_MouseMove(object sender, MouseEventArgs e)
        {
            ScheduleHideAboutSubMenu();
        }

        private void ScheduleHideAboutSubMenu()
        {
            hideAboutMenuTimer?.Stop();
            hideAboutMenuTimer?.Start();
        }

        /// <summary>
        /// 延迟收起：按光标当前位置逐级判断，离开哪一级就收哪一级。
        /// 不依赖 IsMouseOver / DirectlyOver：三级卡片一展开，弹层尺寸随之变化，WPF 会重新摆放弹层，
        /// 这两个值会短暂失真；之前只要鼠标还在二级卡片上就直接 return，三级卡片展开后再也收不起来。
        /// </summary>
        private void hideAboutMenuTimer_Tick(object sender, EventArgs e)
        {
            hideAboutMenuTimer.Stop();

            // 三级卡片：停在三级卡片或「更新源」项上才算停留，退回二级卡片其他地方、离开弹层都收起。
            // 光标没真正移动过时不动它：展开三级卡片会把弹层撑宽，WPF 重新摆放弹层的瞬间光标可能“离开”。
            bool onUpdateSource = IsMouseOnElement(updateSourceMenuColumn) || IsMouseOnElement(updateSourceMenuBtn);
            bool keepUpdateSource = onUpdateSource || !HasCursorMovedFrom(updateSourceOpenPoint);

            // 二级卡片：停在版本卡片、「版本信息」项、更新源项或三级卡片上都算停留
            bool onVersion = IsMouseOnElement(versionMenuColumn) || IsMouseOnElement(versionMenuBtn) || keepUpdateSource;
            bool onRepository = IsMouseOnElement(repoMenuColumn) || IsMouseOnElement(repoMenuBtn);

            // 三级卡片挂在版本卡片上：父级一收起，它必须跟着收起，避免留下孤立的浮层
            if (!onVersion || !keepUpdateSource)
            {
                updateSourceMenuColumn.Visibility = Visibility.Collapsed;
            }
            if (!onVersion)
            {
                versionMenuColumn.Visibility = Visibility.Collapsed;
            }
            if (!onRepository)
            {
                repoMenuColumn.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>
        /// 光标是否落在这个元素上：按光标在元素坐标系里的位置判断，并留几像素余量，
        /// 让二级卡片与三级卡片之间的窄间隙不算离开。弹层尺寸变化后比 IsMouseOver 可靠。
        /// </summary>
        private static bool IsMouseOnElement(FrameworkElement element, double tolerance = 4)
        {
            if (element == null || !element.IsVisible)
            {
                return false;
            }

            Point point = Mouse.GetPosition(element);
            return point.X >= -tolerance && point.Y >= -tolerance
                && point.X <= element.ActualWidth + tolerance
                && point.Y <= element.ActualHeight + tolerance;
        }

        /// <summary>光标是否已经从参考点移开：用来忽略弹层重排瞬间产生的假离开事件。</summary>
        private bool HasCursorMovedFrom(Point reference, double threshold = 6)
        {
            Point current = Mouse.GetPosition(this);
            return Math.Abs(current.X - reference.X) > threshold
                || Math.Abs(current.Y - reference.Y) > threshold;
        }

        /// <summary>收起右侧的二级、三级菜单卡片（开源仓库 / 版本信息 / 更新源）</summary>
        private void HideAboutSubMenu()
        {
            hideAboutMenuTimer?.Stop();
            repoMenuColumn.Visibility = Visibility.Collapsed;
            versionMenuColumn.Visibility = Visibility.Collapsed;
            updateSourceMenuColumn.Visibility = Visibility.Collapsed;
        }

        private void projectAddress_Click(object sender, RoutedEventArgs e)
        {
            about_popup.IsOpen = false;
            CmdExecutor.StartExe("https://github.com/hcjike/AdbTools");
        }


        private void projectAddressMirror_Click(object sender, RoutedEventArgs e)
        {
            about_popup.IsOpen = false;
            CmdExecutor.StartExe("https://code.hcjike.com/hcjike/adbtools");
        }

        private void cheackUpdate_Click(object sender, RoutedEventArgs e)
        {
            about_popup.IsOpen = false;
            CheckUpdateForUser();
        }

        /// <summary>
        /// 切换更新源：立即写入全局配置并同步对号。
        /// 两个源的版本进度可能不同，旧的更新提示不再可信，直接撤掉，等用户点「检查更新」重新确认。
        /// </summary>
        private void updateSource_Click(object sender, RoutedEventArgs e)
        {
            Button button = sender as Button;
            string source = button == null ? null : button.Tag as string;
            if (string.IsNullOrEmpty(source)
                || string.Equals(source, Globals.AppSettings.UPDATE_SOURCE, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Globals.AppSettings.UPDATE_SOURCE = source;
            UpdateUpdateSourceUi();
            HideUpdateIcon();
        }

        /// <summary>同步「更新源」二级项的当前取值与两个选项的对号，与全局配置保持一致。</summary>
        private void UpdateUpdateSourceUi()
        {
            bool github = Globals.AppSettings.IS_GITHUB_UPDATE_SOURCE;
            updateSourceMenuText.Text = github ? L.Get("S2460") : L.Get("S2461");
            MenuIcon.SetChecked(updateSourceGiteaItem, !github);
            MenuIcon.SetChecked(updateSourceGithubItem, github);
        }

        #endregion

        #region 《设置菜单及控制》

        private void setup_Click(object sender, RoutedEventArgs e)
        {
            // 每次打开都回到默认状态：右侧二级菜单全部收起
            HideOptionColumns();
            UpdateNotifyUi();
            UpdateExitModeUi();
            UpdateCacheRetentionUi();
            setup_popup.IsOpen = true;
        }

        /// <summary>关闭设置菜单时收起所有二级菜单，下次打开回到默认状态</summary>
        private void setup_popup_Closed(object sender, EventArgs e)
        {
            HideOptionColumns();
        }

        /// <summary>通知选项：多选，点一次切换一次并立即写入配置；二级菜单保持展开便于连续勾选。</summary>
        private void notifyOption_Click(object sender, RoutedEventArgs e)
        {
            Button item = sender as Button;
            if (item == null) return;

            ToggleNotifyOption(item.Tag as string);
        }

        /// <summary>切换一个消息提醒选项：设置菜单与托盘菜单共用同一份逻辑。</summary>
        private void ToggleNotifyOption(string tag)
        {
            switch (tag)
            {
                case "device":
                    Globals.AppSettings.NOTIFY_DEVICE_CHANGE = !Globals.AppSettings.NOTIFY_DEVICE_CHANGE;
                    break;
                case "install":
                    Globals.AppSettings.NOTIFY_INSTALL_RESULT = !Globals.AppSettings.NOTIFY_INSTALL_RESULT;
                    break;
                case "remote":
                    Globals.AppSettings.NOTIFY_REMOTE_DISCONNECT = !Globals.AppSettings.NOTIFY_REMOTE_DISCONNECT;
                    break;
                case "pair":
                    Globals.AppSettings.NOTIFY_PAIR_RESULT = !Globals.AppSettings.NOTIFY_PAIR_RESULT;
                    break;
                case "silentStart":
                    Globals.AppSettings.NOTIFY_SILENT_START = !Globals.AppSettings.NOTIFY_SILENT_START;
                    break;
            }
            UpdateNotifyUi();
        }

        /// <summary>关闭窗口时的行为：单选，选完即收起菜单。</summary>
        private void exitMode_Click(object sender, RoutedEventArgs e)
        {
            Button item = sender as Button;
            if (item == null) return;

            bool toTray = string.Equals(item.Tag as string, "tray", StringComparison.Ordinal);
            if (!toTray && AutoStartManager.GetMode() == AutoStartMode.Silent)
            {
                // 兜底：静默启动下该按钮已禁用，这里防止状态刚变化时仍能点进来
                Dialogs.Show(L.Get("S2462") +
                    L.Get("S2463"),
                    L.Get("S2464"), MessageBoxImage.Information, this, topmostWhenOwnerless: true);
                UpdateExitModeUi();
                return;
            }

            Globals.AppSettings.CLOSE_TO_TRAY = toTray;
            UpdateExitModeUi();

            HideOptionColumns();
            setup_popup.IsOpen = false;
        }

        /// <summary>
        /// 开机自启：单选，写当前用户注册表 Run 项（不自动启动 = 删除该值），选完即收起菜单。
        /// 不需要管理员权限：写 HKCU 属于当前用户自己的权限范围。
        /// </summary>
        private void autoStartMode_Click(object sender, RoutedEventArgs e)
        {
            Button item = sender as Button;
            if (item == null) return;

            ApplyAutoStartMode(item.Tag as string);

            HideOptionColumns();
            setup_popup.IsOpen = false;
        }

        /// <summary>应用开机启动模式：设置菜单与托盘菜单共用同一份逻辑。</summary>
        private void ApplyAutoStartMode(string tag)
        {
            AutoStartMode mode = ParseAutoStartTag(tag);
            if (!AutoStartManager.SetMode(mode, out string error))
            {
                // 写注册表失败（组策略禁用启动项 / 安全软件拦截）：明确告知，避免用户以为已生效
                Dialogs.Show(L.Get("S2465") + error, L.Get("S2466"),
                    MessageBoxImage.Warning, this, topmostWhenOwnerless: true);
                UpdateAutoStartUi();
                return;
            }

            // 静默启动要求程序常驻托盘：原本是“直接退出”的自动改为“最小化到托盘”
            bool exitModeChanged = false;
            if (mode == AutoStartMode.Silent && !Globals.AppSettings.CLOSE_TO_TRAY)
            {
                Globals.AppSettings.CLOSE_TO_TRAY = true;
                exitModeChanged = true;
            }

            UpdateAutoStartUi();
            UpdateExitModeUi();

            if (exitModeChanged)
            {
                App.Notify(L.Get("S2467"));
            }
        }

        /// <summary>把菜单项的 Tag 转成开机启动状态</summary>
        private static AutoStartMode ParseAutoStartTag(string tag)
        {
            switch (tag)
            {
                case "normal": return AutoStartMode.Normal;
                case "silent": return AutoStartMode.Silent;
                default: return AutoStartMode.Disabled;
            }
        }

        /// <summary>同步「开机自启」的对号：以注册表实际值为准（单选）</summary>
        private void UpdateAutoStartUi()
        {
            AutoStartMode mode = AutoStartManager.GetMode();
            MenuIcon.SetChecked(autoStartOffItem, mode == AutoStartMode.Disabled);
            MenuIcon.SetChecked(autoStartNormalItem, mode == AutoStartMode.Normal);
            MenuIcon.SetChecked(autoStartSilentItem, mode == AutoStartMode.Silent);
        }

        /// <summary>同步通知选项的对号。</summary>
        private void UpdateNotifyUi()
        {
            MenuIcon.SetChecked(notifyDeviceItem, Globals.AppSettings.NOTIFY_DEVICE_CHANGE);
            MenuIcon.SetChecked(notifyInstallItem, Globals.AppSettings.NOTIFY_INSTALL_RESULT);
            MenuIcon.SetChecked(notifyRemoteItem, Globals.AppSettings.NOTIFY_REMOTE_DISCONNECT);
            MenuIcon.SetChecked(notifyPairItem, Globals.AppSettings.NOTIFY_PAIR_RESULT);
            MenuIcon.SetChecked(notifySilentStartItem, Globals.AppSettings.NOTIFY_SILENT_START);
        }

        /// <summary>
        /// 同步“关闭窗口时”的对号（单选）。
        /// 静默启动要求程序常驻托盘，此时禁用“直接退出”，
        /// 并把配置里残留的“直接退出”纠正为“最小化到托盘”。
        /// </summary>
        private void UpdateExitModeUi()
        {
            bool silentAutoStart = AutoStartManager.GetMode() == AutoStartMode.Silent;
            if (silentAutoStart && !Globals.AppSettings.CLOSE_TO_TRAY)
            {
                // 静默启动与直接退出互斥：以常驻托盘为准（手工改过配置也会被纠正）
                Globals.AppSettings.CLOSE_TO_TRAY = true;
            }

            bool toTray = Globals.AppSettings.CLOSE_TO_TRAY;
            MenuIcon.SetChecked(exitToTrayItem, toTray);
            MenuIcon.SetChecked(exitDirectItem, !toTray);

            // 禁用的选项要能说明原因（ToolTipService.ShowOnDisabled 已在 XAML 打开）
            exitDirectItem.IsEnabled = !silentAutoStart;
            exitDirectItem.ToolTip = silentAutoStart
                ? L.Get("S2468")
                : L.Get("S0520");
        }

        /// <summary>标题栏置顶按钮：点一次切换一次，并立即写入配置</summary>
        private void windowTopmostButton_Click(object sender, RoutedEventArgs e)
        {
            this.Topmost = !this.Topmost;
            Globals.AppSettings.WINDOW_TOPMOST = this.Topmost;
            UpdateTopmostUi();
        }

        /// <summary>同步标题栏置顶按钮：置顶时整块蓝底白图标，关闭时透明底灰图标</summary>
        private void UpdateTopmostUi()
        {
            windowTopmostButton.Tag = this.Topmost ? "on" : "off";
            windowTopmostButton.ToolTip = this.Topmost
                ? L.Get("S2469")
                : L.Get("S2470");
        }

        /// <summary>当前展开的二级菜单及其对应的主菜单项</summary>
        private FrameworkElement _activeOptionColumn;
        private FrameworkElement _activeOptionAnchor;

        /// <summary>鼠标进入「定时刷新」：在右侧展开间隔选项二级菜单</summary>
        private void refreshInterval_MouseEnter(object sender, MouseEventArgs e)
        {
            UpdateRefreshIntervalUi();
            ShowOptionColumn(refreshIntervalColumn, refreshIntervalBtn);
        }

        /// <summary>鼠标进入「通知」：展开通知多选二级菜单</summary>
        private void notifyBtn_MouseEnter(object sender, MouseEventArgs e)
        {
            UpdateNotifyUi();
            ShowOptionColumn(notifyColumn, notifyBtn);
        }

        /// <summary>鼠标进入「关闭窗口时」：展开单选二级菜单</summary>
        private void exitModeBtn_MouseEnter(object sender, MouseEventArgs e)
        {
            UpdateExitModeUi();
            ShowOptionColumn(exitColumn, exitModeBtn);
        }

        /// <summary>
        /// 鼠标进入「开机自启」：展开三态单选二级菜单。
        /// 状态不存配置，每次展开都直接读当前用户注册表 Run 项（微秒级，不会卡顿），
        /// 因此用户在任务管理器里手动启停过启动项之后，这里显示的对号也是真实的。
        /// </summary>
        private void autoStartBtn_MouseEnter(object sender, MouseEventArgs e)
        {
            UpdateAutoStartUi();
            ShowOptionColumn(autoStartColumn, autoStartBtn);
        }

        /// <summary>鼠标进入「缓存清理」：展开自动清理与立即清理的二级菜单</summary>
        private void cacheRetentionBtn_MouseEnter(object sender, MouseEventArgs e)
        {
            UpdateCacheRetentionUi();
            ShowOptionColumn(cacheRetentionColumn, cacheRetentionBtn);
        }

        /// <summary>鼠标进入「自动清理」：展开保留期限的三级菜单</summary>
        private void cacheScheduledBtn_MouseEnter(object sender, MouseEventArgs e)
        {
            hideIntervalTimer?.Stop();
            UpdateCacheRetentionUi();
            AlignOptionColumn(cacheScheduledColumn, cacheScheduledBtn);
            cacheScheduledColumn.Visibility = Visibility.Visible;
        }

        /// <summary>选择应用数据库缓存的保留期限（天），下次启动时按该期限清理</summary>
        private void cacheRetention_Click(object sender, RoutedEventArgs e)
        {
            Button item = sender as Button;
            if (item == null) return;

            int days;
            if (!int.TryParse(item.Tag as string, out days)) return;
            if (!Globals.AppSettings.IsValidAppCacheRetentionDays(days)) return;

            Globals.AppSettings.APP_CACHE_RETENTION_DAYS = days;
            UpdateCacheRetentionUi();

            HideOptionColumns();
            setup_popup.IsOpen = false;
        }

        /// <summary>同步自动清理三级菜单的对号：当前保留期限打勾（单选）</summary>
        private void UpdateCacheRetentionUi()
        {
            if (cacheRetentionPanel == null) return;

            int current = Globals.AppSettings.APP_CACHE_RETENTION_DAYS;
            foreach (UIElement child in cacheRetentionPanel.Children)
            {
                Button item = child as Button;
                if (item == null || item.Tag == null) continue;

                int days;
                if (!int.TryParse(item.Tag.ToString(), out days)) continue;

                MenuIcon.SetChecked(item, days == current);
            }
        }

        /// <summary>设置菜单：立即清理全部缓存，确认后由主菜单与托盘菜单共用</summary>
        private void cacheClearAll_Click(object sender, RoutedEventArgs e)
        {
            HideOptionColumns();
            setup_popup.IsOpen = false;
            ClearAllCacheWithConfirm();
        }

        /// <summary>托盘菜单：立即清理全部缓存，复用设置菜单的确认文案与执行逻辑。</summary>
        internal void TrayClearAllCache()
        {
            ClearAllCacheWithConfirm();
        }

        /// <summary>二次确认后清空所有缓存设备的全部缓存，后台执行并提示结果。</summary>
        private void ClearAllCacheWithConfirm()
        {
            if (!Dialogs.Confirm(L.Get("S2615"), L.Get("S2614"), this, L.Get("S2614"),
                danger: true, icon: MessageBoxImage.Warning))
            {
                return;
            }

            OperationScope operation = OperationHub.Begin(L.Get("S2614"),
                L.Get("S2615"), null, "cache-clear-all");
            if (operation == null) return;

            Task.Run(() =>
            {
                string error = null;
                try
                {
                    AppLabelStore.ClearAll();
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (error != null)
                    {
                        AppLog.Write("立即清理全部缓存失败：{0}", error);
                        operation.Fail(L.Get("S2614"), L.Get("S0924"), error);
                        Dialogs.Show(L.Get("S0924") + error, L.Get("S0007"),
                            MessageBoxImage.Error, this);
                        return;
                    }

                    operation.Succeed(L.Get("S2616"));
                    Dialogs.Show(L.Get("S2616"), L.Get("S0007"),
                        MessageBoxImage.Information, this);
                }));
            });
        }

        /// <summary>鼠标进入「语言」：展开简/繁/英二级菜单</summary>
        private void languageBtn_MouseEnter(object sender, MouseEventArgs e)
        {
            UpdateLanguageUi();
            ShowOptionColumn(languageColumn, languageBtn);
        }

        /// <summary>选择界面语言，即时刷新资源并写入配置</summary>
        private void language_Click(object sender, RoutedEventArgs e)
        {
            Button item = sender as Button;
            if (item == null || item.Tag == null) return;

            string code = item.Tag.ToString();
            if (code != LocalizationManager.Auto
                && code != LocalizationManager.ZhCn
                && code != LocalizationManager.ZhTw
                && code != LocalizationManager.EnUs) return;

            LocalizationManager.SetLanguage(code);
            UpdateLanguageUi();

            HideOptionColumns();
            setup_popup.IsOpen = false;

            if (Dialogs.Confirm(L.Get("S2583"), L.Get("S0001"), this, L.Get("S2584"),
                cancelText: L.Get("S2586")))
            {
                App.RestartApplication();
            }
        }

        /// <summary>同步语言二级菜单的对号：当前选择打勾（单选）</summary>
        private void UpdateLanguageUi()
        {
            if (languagePanel == null) return;
            foreach (UIElement child in languagePanel.Children)
            {
                Button item = child as Button;
                if (item == null || item.Tag == null) continue;
                MenuIcon.SetChecked(item, string.Equals(item.Tag.ToString(), LocalizationManager.LanguageCode,
                    StringComparison.OrdinalIgnoreCase));
            }
        }

        /// <summary>鼠标进入已展开的二级菜单：取消收起</summary>
        private void optionColumn_MouseEnter(object sender, MouseEventArgs e)
        {
            hideIntervalTimer?.Stop();
        }

        /// <summary>鼠标离开主菜单项或二级菜单：延迟判断，避免在两者间隙被误收起</summary>
        private void optionItem_MouseLeave(object sender, MouseEventArgs e)
        {
            hideIntervalTimer?.Stop();
            hideIntervalTimer?.Start();
        }

        /// <summary>展开指定二级菜单，并把它的顶边对齐到对应的主菜单项</summary>
        private void ShowOptionColumn(FrameworkElement column, FrameworkElement anchor)
        {
            hideIntervalTimer?.Stop();

            if (refreshIntervalColumn != column) refreshIntervalColumn.Visibility = Visibility.Collapsed;
            if (notifyColumn != column) notifyColumn.Visibility = Visibility.Collapsed;
            if (exitColumn != column) exitColumn.Visibility = Visibility.Collapsed;
            if (autoStartColumn != column) autoStartColumn.Visibility = Visibility.Collapsed;
            if (cacheRetentionColumn != column && cacheScheduledColumn != column)
                cacheRetentionColumn.Visibility = Visibility.Collapsed;
            if (cacheScheduledColumn != column)
                cacheScheduledColumn.Visibility = Visibility.Collapsed;
            if (languageColumn != column) languageColumn.Visibility = Visibility.Collapsed;

            AlignOptionColumn(column, anchor);
            column.Visibility = Visibility.Visible;
            _activeOptionColumn = column;
            _activeOptionAnchor = anchor;
        }

        /// <summary>子菜单顶边与锚点顶边对齐（按实际布局算，不写死像素偏移）</summary>
        private void AlignOptionColumn(FrameworkElement column, FrameworkElement anchor)
        {
            try
            {
                Point point = anchor.TransformToAncestor(setupPopupGrid).Transform(new Point(0, 0));
                column.Margin = new Thickness(4, point.Y, 0, 0);
            }
            catch
            {
                // 布局尚未完成时保留默认偏移，不影响功能
            }
        }

        /// <summary>延迟收起：鼠标已不在主菜单项、二级与三级菜单上时才真正收起</summary>
        private void hideIntervalTimer_Tick(object sender, EventArgs e)
        {
            hideIntervalTimer.Stop();

            FrameworkElement column = _activeOptionColumn;
            FrameworkElement anchor = _activeOptionAnchor;
            if (column != null && column.IsMouseOver) return;
            if (anchor != null && anchor.IsMouseOver) return;
            if (cacheScheduledColumn != null && cacheScheduledColumn.Visibility == Visibility.Visible
                && (cacheScheduledColumn.IsMouseOver || cacheScheduledBtn.IsMouseOver)) return;

            HideOptionColumns();
        }

        /// <summary>收起所有二级与三级菜单</summary>
        private void HideOptionColumns()
        {
            hideIntervalTimer?.Stop();
            refreshIntervalColumn.Visibility = Visibility.Collapsed;
            notifyColumn.Visibility = Visibility.Collapsed;
            exitColumn.Visibility = Visibility.Collapsed;
            autoStartColumn.Visibility = Visibility.Collapsed;
            cacheRetentionColumn.Visibility = Visibility.Collapsed;
            cacheScheduledColumn.Visibility = Visibility.Collapsed;
            languageColumn.Visibility = Visibility.Collapsed;
            _activeOptionColumn = null;
            _activeOptionAnchor = null;
        }

        /// <summary>选择定时刷新间隔</summary>
        private void refreshInterval_Click(object sender, RoutedEventArgs e)
        {
            Button item = (Button)sender;
            refreshIntervalSeconds = int.Parse(item.Tag.ToString());

            // 持久化到配置文件，下次启动沿用
            Globals.AppSettings.REFRESH_INTERVAL = refreshIntervalSeconds;

            // 选择后立即刷新一次，无需等待第一个周期
            ApplyRefreshInterval(refreshIntervalSeconds > 0);

            HideOptionColumns();
            setup_popup.IsOpen = false;
        }

        /// <summary>合法的定时刷新间隔（秒），0表示关闭</summary>
        private static bool IsValidRefreshInterval(int seconds)
        {
            return seconds == 0 || seconds == 3 || seconds == 5 || seconds == 10
                || seconds == 15 || seconds == 20 || seconds == 30 || seconds == 60;
        }

        /// <summary>按当前间隔设置启停计时器并同步界面</summary>
        /// <param name="refreshNow">是否立即刷新一次</param>
        private void ApplyRefreshInterval(bool refreshNow)
        {
            if (refreshIntervalSeconds <= 0)
            {
                refreshTimer.Stop();
            }
            else
            {
                refreshTimer.Interval = TimeSpan.FromSeconds(refreshIntervalSeconds);
                refreshTimer.Stop();
                refreshTimer.Start();
                if (refreshNow)
                {
                    RefreshDevices(false);
                }
            }
            UpdateRefreshIntervalUi();
        }

        /// <summary>
        /// 同步定时刷新菜单的显示状态：当前生效的间隔打勾。
        /// 与「通知」「关闭窗口时」两级菜单一致——每项第一格是固定宽度的对号，避免选中后文字左右跳动。
        /// </summary>
        private void UpdateRefreshIntervalUi()
        {
            if (refreshIntervalPanel == null) return;

            foreach (UIElement child in refreshIntervalPanel.Children)
            {
                Button item = child as Button;
                if (item == null || item.Tag == null) continue;

                int seconds;
                if (!int.TryParse(item.Tag.ToString(), out seconds)) continue;

                MenuIcon.SetChecked(item, seconds == refreshIntervalSeconds);
            }
        }
        #endregion

        #region 《应用包管理》

        /// <summary>
        /// 打开应用列表：一次性展示全部应用，并直接在列表里启动、停用、启用、卸载。
        /// 独立窗口（不依附主窗口），同一台设备只保留一个实例，重复点击时把已有窗口带到前台。
        /// </summary>
        private void appList_Click(object sender, RoutedEventArgs e)
        {
            Device device = GetSelectedDevice();
            if (device == null)
            {
                return;
            }
            OpenAppList(device);
        }

        /// <summary>打开指定设备的应用列表窗口（主界面与托盘菜单共用）。</summary>
        private void OpenAppList(Device device)
        {
            if (device == null) return;

            // 设备列表刷新时已顺带读回硬件序列号，直接用；同一台手机 USB / IP / 无线只开一个窗口
            if (!string.IsNullOrEmpty(device.HardwareKey))
            {
                OpenAppListWindow(device, device.HardwareKey);
                return;
            }

            // 老设备或读取失败：现补一次，取不到时 AppDeviceKey 会退回连接序列号
            AppDeviceKey.ResolveAsync(adbPath, device.SerialArg, device.DeviceMark,
                key => OpenAppListWindow(device, key));
        }

        /// <summary>
        /// 按设备键打开（或激活）应用列表窗口：键相同说明是同一台手机，
        /// 已经有窗口就还原并带到前台，不重复创建。
        /// </summary>
        private void OpenAppListWindow(Device device, string deviceKey)
        {
            string key = BuildAppListWindowKey(device, deviceKey);

            AppListWindow opened;
            if (appListWindows.TryGetValue(key, out opened))
            {
                if (opened.IsLoaded)
                {
                    if (opened.WindowState == WindowState.Minimized)
                    {
                        opened.WindowState = WindowState.Normal;
                    }
                    opened.Activate();
                    return;
                }
                appListWindows.Remove(key);
            }

            AppListWindow window = new AppListWindow
            {
                AdbPath = adbPath,
                DeviceInfo = device
            };
            window.Closed += (s, args) => appListWindows.Remove(key);
            appListWindows[key] = window;
            window.Show();
        }

        /// <summary>
        /// 窗口去重键：序列号能唯一标识设备时用它，USB 与无线连接会落到同一个键上；
        /// 模拟器、克隆机常见通用序列号（如 0123456789ABCDEF）重复度高，
        /// 此时退回连接标识，避免两台不同设备被当成同一台。
        /// </summary>
        private static string BuildAppListWindowKey(Device device, string deviceKey)
        {
            const string SimulatorSerial = "0123456789ABCDEF";

            bool serialUsable = !string.IsNullOrEmpty(deviceKey)
                && !string.Equals(deviceKey, AppDeviceKey.Unknown, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(deviceKey, SimulatorSerial, StringComparison.OrdinalIgnoreCase);

            if (serialUsable)
            {
                return "serial:" + deviceKey;
            }

            string fallback = device.DeviceMark;
            if (string.IsNullOrEmpty(fallback))
            {
                fallback = device.SerialArg;
            }
            return "mark:" + (fallback ?? string.Empty);
        }

        #endregion

        #region 《拖放安装》

        private bool dragFilevalid = false;
        private int maxFileCount = Globals.DropLimits.MaxFileCount;

        /// <summary>拖放提示的兜底巡检：DragLeave 漏发时把卡片上的蒙层收掉。</summary>
        private readonly DragHintWatchdog dragHintWatch;

        /// <summary>当前显示着拖放蒙层的卡片；为 null 表示没有。</summary>
        private Grid dragOverlayGrid;

        /// <summary>上一次分析过的拖入内容；同一批文件在卡片之间移动时不重复分析。</summary>
        private string lastDropKey;
        private bool lastDropValid;
        private string lastDropHint;

        /// <summary>拖放蒙层底色（冻结画刷，DragOver 高频触发时不重复创建对象）。</summary>
        private static readonly Brush DragOverlayBrush = CreateDragOverlayBrush();

        private static Brush CreateDragOverlayBrush()
        {
            var brush = new SolidColorBrush(Color.FromArgb(0x70, 0x1f, 0x29, 0x3b));
            brush.Freeze();
            return brush;
        }

        private void listBoxItem_DragEnter(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                string[] files = (string[])e.Data.GetData(DataFormats.FileDrop);

                // DragEnter 在卡片内部子元素之间移动时也会反复触发，同一批文件只分析一次
                string key = ApkDropHelper.BuildCacheKey(files);
                if (key != lastDropKey)
                {
                    // 新的一次拖入：先把上一次拖拽可能留下的蒙层全部收掉
                    ResetAllDragOverlays();

                    var result = ApkDropHelper.Analyze(
                        files, maxFileCount, null, 0, Globals.DropLimits.MaxApkCount, false, L.Get("S2471"), null);
                    lastDropKey = key;
                    lastDropValid = result.Valid;
                    lastDropHint = result.HintText;
                }

                dragFilevalid = lastDropValid;
                e.Effects = dragFilevalid ? DragDropEffects.Copy : DragDropEffects.None;

                if (sender is Grid grid) ShowDragOverlay(grid);
            }
            e.Handled = true;
        }

        /// <summary>
        /// 半透明深色蒙层提示拖放目标（直接设置卡片背景，本地值会覆盖样式中的悬停/选中效果，
        /// 拖放结束后清除）。整个列表同一时刻只允许一张卡片带蒙层。
        /// </summary>
        private void ShowDragOverlay(Grid grid)
        {
            dragHintWatch.Start();

            // 已经停在目标卡片上：DragOver 会高频触发，不重复设置
            if (ReferenceEquals(dragOverlayGrid, grid)) return;

            // 切换目标卡片时先清掉其它卡片上的残留蒙层（OLE 偶尔漏发 DragLeave，会留下多个）
            ResetAllDragOverlays();

            if (grid.FindName("itemCard") is Border itemCard)
            {
                itemCard.Background = DragOverlayBrush;
            }
            if (grid.FindName("dragLabelBorder") is Border labelBorder)
            {
                // 可用时主题蓝底白字；不可用时翻成白底深红字，蓝底上的浅色红字对比太低会发虚
                labelBorder.Background = lastDropValid
                    ? (Brush)FindResource("TipToastBackground")
                    : Brushes.White;
                labelBorder.Visibility = Visibility.Visible;
            }
            if (grid.FindName("dragLabel") is Label dragLabel)
            {
                dragLabel.Content = lastDropHint;
                dragLabel.Foreground = lastDropValid
                    ? Brushes.White
                    : new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C));
                dragLabel.Visibility = Visibility.Visible;
                dragLabel.FontWeight = FontWeights.Bold;
            }

            dragOverlayGrid = grid;
        }

        /// <summary>兜底收起：漏发 DragLeave 时按真实鼠标状态清掉残留的蒙层。</summary>
        private void HideDragOverlay()
        {
            ResetAllDragOverlays();
            dragFilevalid = false;
            lastDropKey = null;
        }

        private void listBoxItem_DragLeave(object sender, DragEventArgs e)
        {
            if (sender is Grid grid)
            {
                // 卡片内部子元素之间移动也会冒泡 DragLeave，指针还在卡片里就不算离开
                Point p = e.GetPosition(grid);
                if (p.X >= 0 && p.Y >= 0 && p.X <= grid.ActualWidth && p.Y <= grid.ActualHeight)
                {
                    e.Handled = true;
                    return;
                }

                ResetDragOverlay(grid);
                if (ReferenceEquals(dragOverlayGrid, grid))
                {
                    dragOverlayGrid = null;
                    dragHintWatch.Stop();
                }
            }
            e.Handled = true;
        }

        /// <summary>
        /// 拖拽离开整个列表（列表项之间移动的 DragLeave 已被列表项处理，这里用 handledEventsToo 兜底）：
        /// 指针真的出了列表就把所有蒙层收掉。
        /// </summary>
        private void deviceList_DragLeave(object sender, DragEventArgs e)
        {
            Point p = e.GetPosition(deviceList);
            if (p.X < 0 || p.Y < 0 || p.X > deviceList.ActualWidth || p.Y > deviceList.ActualHeight)
            {
                ResetAllDragOverlays();
                dragFilevalid = false;
                dragHintWatch.Stop();
            }
        }

        private void listBoxItem_DragOver(object sender, DragEventArgs e)
        {
            // 只认文件拖放，其它类型（如拖拽设备行）不显示提示
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                dragFilevalid = false;
                e.Effects = DragDropEffects.None;
                e.Handled = true;
                return;
            }

            e.Effects = dragFilevalid ? DragDropEffects.Copy : DragDropEffects.None;

            // 指针停在哪张卡片就保证只有哪张卡片带蒙层（DragEnter 漏发时也能自愈）
            if (sender is Grid grid) ShowDragOverlay(grid);
            e.Handled = true;
        }

        private void listBoxItem_Drop(object sender, DragEventArgs e)
        {
            bool valid = dragFilevalid;

            // 先恢复所有卡片的背景和标签（可能在别的卡片上还残留着蒙层）
            ResetAllDragOverlays();
            dragHintWatch.Stop();
            lastDropKey = null;      // 下一次拖入重新分析，已安装列表可能已经变化

            if (e.Data.GetDataPresent(DataFormats.FileDrop) && valid
                && ((FrameworkElement)sender).DataContext is Device targetDevice)
            {
                bool dropExceeded;
                List<string> apkList = ApkDropHelper.CollectApkFiles(
                    (string[])e.Data.GetData(DataFormats.FileDrop), maxFileCount, out dropExceeded);
                if (apkList.Count > 0)
                {
                    // 先弹出可勾选的 APK 列表，再由用户决定开始安装
                    OpenApkInstallWindow(apkList, targetDevice);
                }
            }
            e.Handled = true;
        }

        /// <summary>
        /// 恢复拖放提示：清除卡片背景的本地值（恢复样式的选中底色）并隐藏标签
        /// </summary>
        private static void ResetDragOverlay(Grid grid)
        {
            if (grid.FindName("itemCard") is Border itemCard)
            {
                itemCard.ClearValue(Border.BackgroundProperty);
            }
            if (grid.FindName("dragLabel") is Label dragLabel)
            {
                dragLabel.Visibility = Visibility.Collapsed;
                dragLabel.Content = "";
            }
            if (grid.FindName("dragLabelBorder") is Border labelBorder)
            {
                labelBorder.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>
        /// 把设备列表里所有卡片上的蒙层全收掉。列表项是虚拟化的、DataTemplate 的
        /// FindName 也可能指向别的实例，所以直接遍历可视树按名字清理最稳妥。
        /// </summary>
        private void ResetAllDragOverlays()
        {
            if (deviceList != null) ResetDragOverlaysInTree(deviceList);
            dragOverlayGrid = null;
        }

        private static void ResetDragOverlaysInTree(DependencyObject root)
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);

                if (child is Border border && border.Name == "dragLabelBorder")
                {
                    border.Visibility = Visibility.Collapsed;
                }
                else if (child is Label label && label.Name == "dragLabel")
                {
                    label.Visibility = Visibility.Collapsed;
                    label.Content = "";
                }
                else if (child is Border card && card.Name == "itemCard")
                {
                    card.ClearValue(Border.BackgroundProperty);
                }

                ResetDragOverlaysInTree(child);
            }
        }

        #endregion
    }
}
