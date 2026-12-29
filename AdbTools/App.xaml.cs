using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Threading;
using AdbTools.Notify;
using AdbTools.RemoteControl;
using AdbTools.Tray;
using Hardcodet.Wpf.TaskbarNotification;

using AdbTools.Common;
using AdbTools.Localization;
using AdbTools.Windows;

namespace AdbTools
{
    /// <summary>
    /// App.xaml 的交互逻辑
    /// </summary>
    public partial class App : Application
    {
        [DllImport("User32.dll")]
        private static extern bool ShowWindowAsync(System.IntPtr hWnd, int cmdShow);
        [DllImport("User32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int cmdShow);
        [DllImport("User32.dll")]
        private static extern bool SetForegroundWindow(System.IntPtr hWnd);
        [DllImport("User32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegisterWindowMessage(string message);
        [DllImport("User32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        [DllImport("User32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("User32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

        /// <summary>所有托盘通知与 Toast 统一使用的标题，不随界面语言变化。</summary>
        internal const string NotificationTitle = "AdbTools";

        /// <summary>
        /// 应用通知使用的 AUMID。Windows 需要它把 Toast 归属到本程序；
        /// 安装器安装与升级时会把该 AUMID 的显示名更新为 NotificationTitle。
        /// </summary>
        internal const string AppUserModelId = "Hcjike.AdbTools";

        /// <summary>广播句柄：向所有顶层窗口广播消息，隐藏的主窗口同样能收到。</summary>
        private static readonly IntPtr HwndBroadcast = new IntPtr(0xffff);

        /// <summary>全局滚动条粗细（像素）。</summary>
        private const double ThinScrollBarSize = 8;

        /// <summary>第二个实例用它通知已运行实例“把主窗口显示出来”。</summary>
        internal static int ShowMainWindowMessage { get; private set; }

        /// <summary>
        /// 跨进程唤出主窗口的命名事件。不依赖窗口消息：
        /// 静默启动的主窗口只建了句柄、从未显示，可能收不到广播，内核事件更可靠。
        /// </summary>
        private const string ShowMainWindowEventName = "AdbTools.ShowMainWindow.IPC";

        /// <summary>第一个实例持有的唤出事件（退出时释放）。</summary>
        private static EventWaitHandle showMainWindowEvent;

        /// <summary>在线程池上等待唤出事件的注册句柄。</summary>
        private static RegisteredWaitHandle showMainWindowWait;

        /// <summary>系统托盘图标；程序启动后创建，退出时释放。</summary>
        internal static TrayIconHost TrayIcon { get; private set; }

        /// <summary>已确认退出：主窗口关闭时不再隐藏到托盘。</summary>
        internal static bool ExitRequested { get; private set; }

        /// <summary>退出后需要重新启动进程（例如切换界面语言）。</summary>
        private static bool RestartRequested;

        /// <summary>重启启动标记：让新实例等待旧进程完全退出，避免被单实例检测误判。</summary>
        private const string RestartArgument = "--adbtools-restart";

        /// <summary>
        /// 本次是否以「开机静默启动」方式运行（命令行带 --silent）：
        /// 不显示主窗口，只在系统托盘里后台运行。
        /// </summary>
        internal static bool StartSilent { get; private set; }

        /// <summary>
        /// adb.exe 的完整路径。建窗前已完成存在性校验，主窗口与各子窗口统一取这里，
        /// 避免多处拼接路径不一致。
        /// </summary>
        internal static string AdbExecutablePath { get; private set; }

        /// <summary>当前主窗口实例（可能已隐藏到托盘）。</summary>
        internal static MainWindow MainWindowInstance => Current?.MainWindow as MainWindow;

        public static string Version => Assembly.GetExecutingAssembly().GetName().Version.ToString(3);

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // 在任何窗口或提示创建之前加载界面语言资源
            LocalizationManager.Initialize();

            // 全局收窄滚动条：按 Loaded 类处理器直接写本地值。
            // 隐式 ScrollBar 样式在 ListBox / ListView 里可能被模板或主题的局部值盖掉，
            // 这里在每个滚动条加载时强制设成 8px，所有窗口（含后开的子窗口）都生效。
            EventManager.RegisterClassHandler(typeof(ScrollBar), FrameworkElement.LoadedEvent,
                new RoutedEventHandler((sender, _) =>
                {
                    var bar = (ScrollBar)sender;
                    if (bar.Orientation == Orientation.Vertical)
                    {
                        bar.Width = ThinScrollBarSize;
                        bar.MinWidth = ThinScrollBarSize;
                        bar.MaxWidth = ThinScrollBarSize;
                    }
                    else
                    {
                        bar.Height = ThinScrollBarSize;
                        bar.MinHeight = ThinScrollBarSize;
                        bar.MaxHeight = ThinScrollBarSize;
                    }
                }));

            // 同一字符串注册出来的消息号相同，两个实例都能对上
            ShowMainWindowMessage = RegisterWindowMessage("AdbTools.ShowMainWindow");

            // 语言切换触发的重启：旧进程可能尚未完全退出，先等它消失，
            // 否则会被下面的「同名进程已运行」判定当成第二个实例直接关掉。
            if (HasCommandLineArgument(RestartArgument))
            {
                for (int i = 0; i < 60; i++)
                {
                    Process self = Process.GetCurrentProcess();
                    if (Array.Find(Process.GetProcessesByName(self.ProcessName), p => p.Id != self.Id) == null)
                        break;
                    Thread.Sleep(150);
                }
            }

            // 已运行相同程序时，激活已有窗口并退出当前实例
            Process current = Process.GetCurrentProcess();
            Process[] processes = Process.GetProcessesByName(current.ProcessName);
            Process running = Array.Find(processes, p => p.Id != current.Id);

            if (running != null)
            {
                HandleRunningInstance(running);
                Current.Shutdown();
                return;
            }

            // 让 Windows 通知（Toast）把本程序识别出来；通知中心里显示的应用名由下面这步写定。
            // 失败只影响通知归属/名称，不影响功能。
            try { SetCurrentProcessExplicitAppUserModelID(AppUserModelId); } catch { }
            ToastService.EnsureIdentity();

            // 缓存一律"用完即清理"：启动时清空 cache（含上次残留的更新安装包）
            Globals.CleanupCacheDirectory();
            // 截屏临时文件异常退出时可能残留，同样在启动时清掉
            RemoteControl.RemoteCaptureStorage.CleanupTempFiles();
            // 诊断包工作目录与旧的设备日志按保留份数回收
            Common.LogCollector.CleanupOnStartup();

            //UI线程未捕获异常处理事件（UI主线程）
            Current.DispatcherUnhandledException += Current_DispatcherUnhandledException;
            //非UI线程未捕获异常处理事件(例如自己创建的一个子线程)
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
            //Task线程内未捕获异常处理事件
            TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;

            StartSilent = HasCommandLineArgument(AutoStartManager.SilentArgument);

            // 程序级基础资源：与窗口无关，放在建窗之前完成，
            // 这样静默启动（不弹主窗口）时同样可靠；缺资源则直接退出，不再进窗口
            if (!InitializeRuntimeResources())
            {
                Shutdown(1);
                return;
            }

            // 主窗口不再由 StartupUri 创建：这里统一创建，
            // 是否显示由静默标志决定
            AdbTools.Windows.MainWindow main = new AdbTools.Windows.MainWindow();
            MainWindow = main;

            if (StartSilent)
            {
                // 静默启动不显示窗口，但必须先把窗口句柄建出来：
                // 1) 第二个实例靠广播消息唤出主窗口，没有 HWND 就收不到消息；
                // 2) 子窗口/对话框以主窗口为宿主时也要求句柄已存在。
                // EnsureHandle 只创建句柄，不会显示窗口。
                new WindowInteropHelper(main).EnsureHandle();
                main.StartBackgroundWork();
            }
            else
            {
                main.Show();
            }

            // 窗口已创建，再注册唤出监听：保证事件到达时 MainWindow 一定存在，
            // 后续双击带 --silent 的快捷方式时由第二个实例 Set 它。
            StartShowMainWindowListener();

            // 托盘图标：关闭窗口后继续后台运行，右键菜单提供常用操作与退出入口。
            // 放到首帧渲染之后再创建，避免图标解码与菜单构建拖慢窗口出现（静默启动同样需要）
            Dispatcher.BeginInvoke(new Action(InitializeTray), DispatcherPriority.ApplicationIdle);

            // 静默启动提示：排在托盘创建之后执行（同优先级按入队顺序），
            // 这样 Toast 不可用时还能退回托盘气泡
            if (StartSilent)
            {
                Dispatcher.BeginInvoke(new Action(NotifySilentStarted), DispatcherPriority.ApplicationIdle);
            }
        }

        /// <summary>
        /// 静默启动后告知用户程序已在后台运行。
        /// 由设置里的「消息提醒 → 静默启动」控制（默认开启）；手动启动不会走到这里。
        /// </summary>
        private static void NotifySilentStarted()
        {
            if (!Globals.AppSettings.NOTIFY_SILENT_START) return;

            Notify(L.Get("S0642"));
        }

        /// <summary>命令行里是否带指定参数（不区分大小写）</summary>
        private static bool HasCommandLineArgument(string argument)
        {
            foreach (string arg in Environment.GetCommandLineArgs())
            {
                if (string.Equals(arg, argument, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 程序级基础资源初始化：只做与窗口无关的准备，建窗前调用，
        /// 返回 false 表示缺少必需资源，调用方应直接退出。
        /// </summary>
        private static bool InitializeRuntimeResources()
        {
            // adb 工具集是全部功能的前提：缺任何一个都无法运行
            string adbExe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "adb.exe");
            string adbDll1 = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AdbWinApi.dll");
            string adbDll2 = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AdbWinUsbApi.dll");
            if (!File.Exists(adbExe) || !File.Exists(adbDll1) || !File.Exists(adbDll2))
            {
                // 开机静默启动时不能弹框挡住桌面：只落日志，由调用方静默退出
                if (StartSilent)
                {
                    AppExceptionLog.WriteMessage("启动检查", "adb工具集丢失，静默启动退出");
                }
                else
                {
                    // 此时主窗口还没创建，也未必能自绘窗口，保留系统对话框
                    MessageBox.Show(L.Get("S0990"), L.Get("S0007"), MessageBoxButton.OK, MessageBoxImage.Error);
                }
                return false;
            }

            AdbExecutablePath = adbExe;

            // adb 31.0.2+ 默认禁用 mDNS 发现，而扫码配对依赖 mDNS 发现手机广播的配对服务。
            // 仅设置环境变量（只影响本进程之后启动的 adb server，不触碰已在运行的 server）。
            // 旧版 adb 忽略此变量，安全。
            try
            {
                Environment.SetEnvironmentVariable("ADB_MDNS_OPENSCREEN", "1");
            }
            catch
            {
                // 设置失败不影响其它功能
            }

            // 配置文件中未设置代理时，将默认代理写入配置（首次启动即固定下来）
            if (!Globals.AppSettings.IS_GITHUB_PROXY)
            {
                Globals.AppSettings.GITHUB_PROXY = Globals.AppSettings.GITHUB_PROXY;
            }

            return true;
        }

        /// <summary>
        /// 第一个实例注册唤出监听：第二个实例 Set 命名事件后，本实例在线程池
        /// 收到信号，再切回 UI 线程把主窗口显示出来。
        /// </summary>
        private static void StartShowMainWindowListener()
        {
            try
            {
                // 第一个实例负责创建；createdNew 为 false 说明句柄已存在，直接复用
                showMainWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowMainWindowEventName);
                showMainWindowWait = ThreadPool.RegisterWaitForSingleObject(
                    showMainWindowEvent,
                    (state, timedOut) =>
                    {
                        if (timedOut) return;
                        Application app = Current;
                        if (app != null)
                        {
                            app.Dispatcher.BeginInvoke(new Action(ShowMainWindow));
                        }
                    },
                    null,
                    Timeout.Infinite,
                    false);
            }
            catch (Exception ex)
            {
                AppExceptionLog.Write("单实例", ex);
            }
        }

        /// <summary>释放唤出事件监听（退出时调用）。</summary>
        private static void StopShowMainWindowListener()
        {
            try { showMainWindowWait?.Unregister(null); } catch { }
            showMainWindowWait = null;
            try { showMainWindowEvent?.Dispose(); } catch { }
            showMainWindowEvent = null;
        }

        /// <summary>
        /// 第二个实例通知已运行实例显示主窗口。命名事件全程走内核对象，
        /// 不受“创建后一直隐藏的窗口收不到广播”这一限制。成功返回 true。
        /// </summary>
        private static bool SignalShowMainWindow()
        {
            try
            {
                using (EventWaitHandle target = EventWaitHandle.OpenExisting(ShowMainWindowEventName))
                {
                    target.Set();
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private void HandleRunningInstance(Process instance)
        {
            // 首选命名事件：与窗口消息无关，静默启动的隐藏窗口同样能被唤醒
            SignalShowMainWindow();

            int targetPid = 0;
            try { targetPid = instance.Id; } catch { }

            // 静默启动时主窗口只 EnsureHandle 建了句柄、从未 Show 过：
            // 这类"创建后一直隐藏"的窗口不会进入 HWND_BROADCAST 的投递目标，
            // 光靠广播会石沉大海，必须按进程 ID 枚举它的顶层窗口（含隐藏窗口）直接投递。
            if (targetPid != 0)
            {
                try
                {
                    EnumWindows((hwnd, _) =>
                    {
                        uint pid;
                        GetWindowThreadProcessId(hwnd, out pid);
                        if (pid == targetPid)
                        {
                            PostMessage(hwnd, ShowMainWindowMessage, IntPtr.Zero, IntPtr.Zero);
                        }
                        return true;
                    }, IntPtr.Zero);
                }
                catch { }
            }

            // 广播 + 句柄兜底保留：兼容窗口曾显示过（收到过广播）的旧实例
            try { PostMessage(HwndBroadcast, ShowMainWindowMessage, IntPtr.Zero, IntPtr.Zero); } catch { }

            try
            {
                if (instance.MainWindowHandle != IntPtr.Zero)
                {
                    ShowWindowAsync(instance.MainWindowHandle, 1);
                    SetForegroundWindow(instance.MainWindowHandle);
                }
            }
            catch { }
        }

        /// <summary>创建系统托盘图标（主窗口加载后调用，只创建一次）。</summary>
        internal static void InitializeTray()
        {
            if (TrayIcon != null) return;
            try
            {
                TrayIcon = new TrayIconHost();
            }
            catch
            {
                // 托盘创建失败时程序仍可正常使用，只是没有后台图标
            }
        }

        /// <summary>把主窗口显示出来并激活（托盘菜单、左键、第二个实例都走这里）。</summary>
        internal static void ShowMainWindow()
        {
            MainWindow main = MainWindowInstance;

            // 静默启动时窗口只创建了句柄、从未显示，IsLoaded 为 false 属于正常情况，
            // 这里不能再用 IsLoaded 过滤；窗口已关闭时 Show 会抛异常，下面统一兜住
            if (main == null) return;

            // 通知回调可能来自后台线程，UI 操作必须回到主窗口的 Dispatcher
            if (!main.Dispatcher.CheckAccess())
            {
                main.Dispatcher.BeginInvoke(new Action(ShowMainWindow));
                return;
            }

            try
            {
                if (main.WindowState == WindowState.Minimized)
                {
                    main.WindowState = WindowState.Normal;
                }

                // 无条件 Show：Show 对已显示窗口是幂等的；静默启动时窗口只有句柄，
                // 必须真正显示，不能再用 IsVisible 判断跳过。
                main.Show();

                // Win32 兜底：SW_SHOW 能把「只有句柄、从未显示」的隐藏窗口显示出来；
                // SW_RESTORE 只对最小化窗口有效，对隐藏窗口无效，所以这里用 SW_SHOW。
                IntPtr hwnd = new WindowInteropHelper(main).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    ShowWindow(hwnd, 5); // SW_SHOW
                    SetForegroundWindow(hwnd);
                }

                main.Activate();

                // 与 PairWindow / ScreenSettingWindow 一致的强提醒手法：
                // 从后台唤出时进程不在前台，Activate 可能只闪任务栏；置顶切换一次
                // 把窗口压到最上层，再恢复用户原来的置顶设置。
                bool topmost = main.Topmost;
                main.Topmost = true;
                main.Topmost = false;
                main.Topmost = topmost;
                main.Focus();
            }
            catch (Exception ex)
            {
                // 窗口正在关闭等异常情况忽略，但要留痕便于排查
                AppExceptionLog.Write("唤出主窗口", ex);
            }
        }

        /// <summary>左键单击托盘图标：主窗口在前台时收起，否则显示到前台。</summary>
        internal static void ToggleMainWindow()
        {
            MainWindow main = MainWindowInstance;
            if (main == null) return;

            if (main.IsVisible && main.WindowState != WindowState.Minimized && main.IsActive)
            {
                main.Hide();
                return;
            }
            ShowMainWindow();
        }

        /// <summary>
        /// 弹系统通知：第一行作为标题，其余作为正文。
        /// 前台也照常提醒，后台同样走这条路；返回 false 表示通知没发出去。
        /// </summary>
        /// <param name="tag">同类通知的分组标识，用于后续聚合/替换</param>
        internal static bool Notify(string message, BalloonIcon icon = BalloonIcon.Info, string tag = null)
        {
            return NotifyCenter.Inform(message, ToKind(icon), tag);
        }

        /// <summary>
        /// 操作结果类通知（如批量安装结果）：通知被关闭或发不出去时改用对话框，
        /// 避免“结果只在通知里、通知又被关掉”导致用户完全不知道结果。
        /// 一次性、可忽略的事件（如配对成功）请直接用 <see cref="Notify"/>，不要弹窗。
        /// </summary>
        /// <param name="notifyAllowed">对应的通知开关是否为开</param>
        /// <param name="owner">对话框宿主窗口，可空（自动使用主窗口）</param>
        internal static void NotifyResult(string message, string tag = null,
            BalloonIcon icon = BalloonIcon.Info, bool notifyAllowed = true, Window owner = null)
        {
            NotifyCenter.InformResult(message, ToKind(icon), tag, notifyAllowed, owner);
        }

        private static NotifyKind ToKind(BalloonIcon icon)
        {
            return icon == BalloonIcon.Error ? NotifyKind.Error
                 : icon == BalloonIcon.Warning ? NotifyKind.Warning
                 : NotifyKind.Info;
        }

        /// <summary>更新托盘提示文本（版本 + 设备数）。</summary>
        internal static void UpdateTrayStatus(int deviceCount)
        {
            TrayIconHost tray = TrayIcon;
            if (tray != null)
            {
                tray.UpdateStatus(deviceCount);
            }
        }

        /// <summary>
        /// 托盘菜单「退出」：不再二次确认，直接走统一退出流程。
        /// 用 BeginInvoke 排到当前鼠标消息处理完之后，避免在托盘菜单回调里直接销毁托盘图标；
        /// 不弹对话框、不做额外等待，用户点完即退出。
        /// </summary>
        internal static void ExitFromTray()
        {
            Application app = Current;
            if (app == null) return;
            app.Dispatcher.BeginInvoke(new Action(ExitApplication), DispatcherPriority.Background);
        }

        /// <summary>
        /// 唯一退出入口：先关远程控制窗口并等后台清理把设备端服务停掉，
        /// 再释放托盘图标，最后关窗口并退出进程。
        /// </summary>
        internal static void ExitApplication()
        {
            if (ExitRequested) return;
            ExitRequested = true;

            try
            {
                RemoteControlWindow.CloseAll();
                // 给后台清理一点时间收尾，避免设备端 scrcpy server 残留
                RemoteControlWindow.WaitAllCleanup(2500);
            }
            catch { }

            TrayIconHost tray = TrayIcon;
            TrayIcon = null;
            if (tray != null)
            {
                try { tray.Dispose(); } catch { }
            }

            try { Current?.Shutdown(); } catch { }
        }

        /// <summary>退出当前实例并在单实例句柄释放后重启，使全部窗口以新语言重建。</summary>
        internal static void RestartApplication()
        {
            RestartRequested = true;
            ExitFromTray();
        }

        private void TaskScheduler_UnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
        {
            // 先落盘再提示：异常日志是排查这类问题的唯一线索
            AppExceptionLog.Write("Task 线程未处理异常", e.Exception);

            Dispatcher.Invoke(new Action(() =>
            {
                MessageBox.Show(L.Get("S0991") + e.Exception?.Message, L.Get("S0992"), MessageBoxButton.OK, MessageBoxImage.Error);
            }));
            // 标记为已处理，避免进程退出时再次抛出
            e.SetObserved();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            StopShowMainWindowListener();

            // Environment.Exit 会跳过终结器，托盘图标必须先自行释放，否则任务栏会残留
            TrayIconHost tray = TrayIcon;
            TrayIcon = null;
            if (tray != null)
            {
                try { tray.Dispose(); } catch { }
            }

            base.OnExit(e);

            if (RestartRequested)
            {
                try
                {
                    string exe = Assembly.GetExecutingAssembly().Location;
                    string arguments = string.Join(" ", Environment.GetCommandLineArgs()
                        .Skip(1)
                        .Where(a => !string.Equals(a, RestartArgument, StringComparison.OrdinalIgnoreCase))
                        .Select(a => a.Contains(" ") ? "\"" + a + "\"" : a)
                        .Concat(new[] { RestartArgument }));
                    Process.Start(new ProcessStartInfo(exe, arguments)
                    {
                        WorkingDirectory = Path.GetDirectoryName(exe),
                        UseShellExecute = true
                    });
                }
                catch (Exception ex)
                {
                    AppExceptionLog.Write("重启程序", ex);
                }
            }

            Environment.Exit(0);
        }

        private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            // 先落盘再提示
            Exception exception = e.ExceptionObject as Exception;
            if (exception != null)
            {
                AppExceptionLog.Write("非UI线程未处理异常", exception);
            }
            else
            {
                AppExceptionLog.WriteMessage("非UI线程未处理异常", e.ExceptionObject?.ToString());
            }

            Dispatcher.Invoke(new Action(() =>
            {
                string message = exception != null ? exception.Message : e.ExceptionObject?.ToString();
                MessageBox.Show(L.Get("S0993") + message, L.Get("S0992"), MessageBoxButton.OK, MessageBoxImage.Error);
            }));
        }

        private void Current_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            var comException = e.Exception as COMException;
            if (comException != null && comException.ErrorCode == -2147221040)
            {
                // 忽略剪贴板相关的COM异常
                e.Handled = true;
                return;
            }

            e.Handled = true;

            // 先落盘再提示
            AppExceptionLog.Write("UI线程未处理异常", e.Exception);

            Dispatcher.Invoke(new Action(() =>
            {
                MessageBox.Show(L.Get("S0994") + e.Exception.Message, L.Get("S0992"), MessageBoxButton.OK, MessageBoxImage.Error);
            }));
        }
    }
}
