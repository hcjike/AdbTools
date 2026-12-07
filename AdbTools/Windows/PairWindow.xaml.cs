using Hardcodet.Wpf.TaskbarNotification;
using QRCoder;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

using AdbTools;
using AdbTools.Common;

namespace AdbTools.Windows
{
    /// <summary>
    /// 配对窗口：同一界面内切换「配对码」与「扫码配对」两种方式。
    /// 扫码协议同 Android Studio：二维码载荷为 WIFI:T:ADB;S:实例名;P:配对码;;
    /// 手机扫码后以「实例名」广播 _adb-tls-pairing._tcp 服务，
    /// 借助自带 adb 的 mdns services 发现设备配对地址后执行 adb pair 完成配对。
    /// </summary>
    public partial class PairWindow : Window
    {
        public string AdbPath { get; set; }

        public string Address { get; set; }

        /// <summary>本次窗口是否完成配对（含扫码配对），供调用方刷新设备列表</summary>
        public bool PairSucceeded { get; private set; }

        /// <summary>配对完成（含自动连接）后通知主窗口刷新设备列表的回调</summary>
        private Action pairedCallback;

        /// <summary>手机扫码后广播的配对服务类型</summary>
        private const string PAIRING_SERVICE = "_adb-tls-pairing._tcp";

        /// <summary>配对完成后手机广播的连接服务类型</summary>
        private const string CONNECT_SERVICE = "_adb-tls-connect._tcp";

        /// <summary>轮询 mDNS 服务列表的间隔（毫秒）</summary>
        private const int POLL_INTERVAL_MS = 2000;

        /// <summary>单次 adb 命令超时（毫秒）</summary>
        private const int COMMAND_TIMEOUT_MS = 20000;

        /// <summary>配对失败最大重试次数（应对扫码瞬间服务未就绪的竞态）</summary>
        private const int MAX_PAIR_RETRY = 5;

        /// <summary>二维码中的实例名（S 字段），手机扫码后以此为名广播配对服务</summary>
        private string serviceName;

        /// <summary>配对码（P 字段），同时用于 adb pair</summary>
        private string pairPin;

        /// <summary>窗口关闭 / 切回配对码时标记，通知后台线程退出</summary>
        private volatile bool stopFlag;

        /// <summary>二维码代数：重新生成时递增，旧监听线程比对后代次退出</summary>
        private int generation;

        /// <summary>配对码方式正在执行 adb pair：期间锁住整个窗口，避免重复提交或中途改输入</summary>
        private bool pairing;

        /// <summary>窗口是否已关闭：结果回调晚到时不碰已销毁的控件</summary>
        private bool closed;

        public PairWindow()
        {
            InitializeComponent();
        }

        /// <summary>当前打开的配对窗口；同一时刻只允许存在一个。</summary>
        private static PairWindow current;

        /// <summary>
        /// 打开配对窗口：不设置 Owner，不依附主窗口（主窗口隐藏时也能用）；已打开时把现有窗口带到前台。
        /// </summary>
        /// <param name="adbPath">adb 可执行文件路径。</param>
        /// <param name="address">预填的配对地址，可为空。</param>
        /// <param name="paired">配对成功且窗口关闭后的回调（用于刷新设备列表），可为空。</param>
        public static void ShowSingleton(string adbPath, string address, Action paired)
        {
            if (current != null)
            {
                current.pairedCallback = paired;
                BringToFront(current);
                return;
            }

            PairWindow window = new PairWindow
            {
                AdbPath = adbPath,
                Address = address,
                pairedCallback = paired
            };
            current = window;
            window.Closed += (s, e) =>
            {
                current = null;
                if (window.PairSucceeded && paired != null)
                {
                    paired();
                }
            };
            window.Show();
        }

        /// <summary>把已打开的配对窗口带到前台（从托盘唤出时进程未必在前台，Activate 可能只闪任务栏）。</summary>
        private static void BringToFront(Window window)
        {
            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }

            window.Show();
            window.Activate();
            window.Topmost = true;
            window.Topmost = false;
            window.Focus();
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(Address))
            {
                this.deviceAddress.Text = Address;
            }

            // 默认选中「扫码配对」：加载即生成二维码并开始监听
            if (tabQr.IsChecked == true)
            {
                GenerateQr();
            }
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            stopFlag = true;
            closed = true;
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

        /// <summary>标题栏关闭按钮：与点系统 × 完全等价，走正常关闭流程。</summary>
        private void closeButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        // ===== 方式切换 =====
        private void Tab_Checked(object sender, RoutedEventArgs e)
        {
            // XAML 解析阶段 tabQr 的 IsChecked="True" 会提前触发本事件，
            // 此时其它控件尚未创建，直接忽略；初始生成由 Window_Loaded 完成
            if (tabQr == null || tabCode == null || codePanel == null || qrPanel == null)
            {
                return;
            }
            // ToggleButton 无 GroupName，手动互斥
            bool qr = sender == tabQr;
            tabQr.IsChecked = qr;
            tabCode.IsChecked = !qr;

            // 切换后窗口高度要跟着新面板走。无边框 + SizeToContent 直接改可见性时，
            // 可能先按“两个面板同时存在”的中间高度布局一次，表现为跳一下再收缩。
            // 先锁住当前高度、切完再交回自动测量，保证只按新面板重算一次。
            double currentHeight = ActualHeight;
            SizeToContent = SizeToContent.Manual;
            if (currentHeight > 0)
            {
                Height = currentHeight;
            }

            codePanel.Visibility = qr ? Visibility.Collapsed : Visibility.Visible;
            qrPanel.Visibility = qr ? Visibility.Visible : Visibility.Collapsed;

            SizeToContent = SizeToContent.Height;

            if (qr)
            {
                stopFlag = false;
                SetDiscoverHint(null);
                GenerateQr();
            }
            else
            {
                stopFlag = true;
                // 配对码方式：先试着自己找配对地址（手机停在「使用配对码配对设备」页面时就会广播配对服务）
                ProbePairAddress();
            }
        }

        // ===== 配对码方式 =====
        private void pairCode_Click(object sender, RoutedEventArgs e)
        {
            // 正在配对：按钮已转圈并屏蔽点击，这里再兜一层（键盘 Enter 也会走到这）
            if (pairing) return;

            string address = deviceAddress.Text.Replace("：", ":");
            deviceAddress.Text = address;
            string code = pairCode.Text;

            // 输入校验直接标在字段上（红框 + 气泡说明），不再用 Dialog 打断操作
            if (!FormField.Check(deviceAddress, Globals.IsValidIPEndPoint(address),
                    "配对地址格式不对，应形如 192.168.0.1:5555"))
            {
                deviceAddress.Focus();
                deviceAddress.SelectAll();
                return;
            }
            if (!FormField.Check(pairCode, !string.IsNullOrWhiteSpace(code), "请输入手机显示的 6 位配对码"))
            {
                pairCode.Focus();
                pairCode.SelectAll();
                return;
            }

            SetPairingState(true);
            // 第二条为配对码，由 adb pair 从stdin读取
            CmdExecutor.ExecuteCommandAndReturnAsync(new[] { $"{AdbPath} pair {address}", code }, result =>
            {
                // 等待期间窗口被关掉（Alt+F4 / 系统退出）：不再碰已销毁的控件
                if (closed) return;

                SetPairingState(false);
                if (Globals.ContainsAny(result, "Successfully"))
                {
                    // 配对成功直接关闭窗口，不弹提示（失败情况仍正常提示）
                    PairSucceeded = true;

                    // 无线调试的连接端口是随机的：配对成功后按 mDNS 找该 IP 的连接端口并自动连上，
                    // 否则回主窗口手填 5555 往往连不上（与扫码方式一致）
                    string ip = address.Substring(0, address.LastIndexOf(':'));
                    new Thread(() => AutoConnect(ip)) { IsBackground = true }.Start();

                    this.Close();

                    // 窗口已关闭，按「设置 → 消息提醒 → 配对结果」决定是否通知；
                    // 开关关闭或通知发不出去都不再提醒，结果以设备列表为准。
                    if (Globals.AppSettings.NOTIFY_PAIR_RESULT)
                    {
                        App.Notify("配对成功\r\n" + address + "\r\n正在连接设备…", BalloonIcon.Info, "pair");
                    }
                }
                else
                {
                    Dialogs.Show("设备配对失败！\r\n1.确认IP地址和端口是否处于配对状态；\r\n2.配对码输入是否正确。", "提示", MessageBoxImage.Warning, this);
                }
            }, null);
        }

        // ===== 配对地址自动发现 =====

        /// <summary>「发现」按钮：列出局域网内正在广播配对服务的设备，选中后自动填入地址。</summary>
        private void discoverPairAddress_Click(object sender, RoutedEventArgs e)
        {
            DiscoverWindow.ShowSingleton(AdbPath, null, address =>
            {
                deviceAddress.Text = address;
                if (!closed)
                {
                    pairCode.Focus();
                }
            }, PAIRING_SERVICE);

            SetDiscoverHint(null);
        }

        /// <summary>
        /// 切到「配对码」后自动扫一次配对服务：只发现一台就直接填好，省掉手动抄地址；
        /// 地址框已有内容（主窗口带入）时不覆盖用户输入。
        /// </summary>
        private void ProbePairAddress()
        {
            if (closed || !string.IsNullOrWhiteSpace(deviceAddress.Text)) return;

            SetDiscoverHint("正在自动查找配对地址…");

            // 扫描要起 adb 进程（冷启动可能几秒），放后台线程，避免冻住窗口
            new Thread(() =>
            {
                List<string> addresses = FindServices(PAIRING_SERVICE);

                try
                {
                    Dispatcher.Invoke(new Action(() =>
                    {
                        if (closed) return;

                        if (addresses.Count == 1)
                        {
                            deviceAddress.Text = addresses[0];
                            SetDiscoverHint("已自动填入发现的配对地址，输入手机显示的配对码即可配对。");
                        }
                        else if (addresses.Count > 1)
                        {
                            SetDiscoverHint("发现 " + addresses.Count + " 台可配对设备，点「发现」选择。");
                        }
                        else
                        {
                            SetDiscoverHint("未发现设备：请先在手机上打开「无线调试 → 使用配对码配对设备」。");
                        }
                    }));
                }
                catch (Exception)
                {
                    // 窗口已关闭时的竞态，忽略
                }
            })
            { IsBackground = true }.Start();
        }

        /// <summary>配对地址行下方的提示：null 表示收起</summary>
        private void SetDiscoverHint(string text)
        {
            if (closed || discoverHint == null) return;

            discoverHint.Text = text ?? string.Empty;
            discoverHint.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>列出指定服务类型当前广播的全部 IP:端口（配对地址候选）。</summary>
        private List<string> FindServices(string serviceType)
        {
            List<string> list = new List<string>();
            string output = ExecuteAdb("mdns services", 8000);
            if (string.IsNullOrEmpty(output)) return list;

            foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!line.Contains(serviceType)) continue;

                string[] tokens = line.Trim().Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length < 3) continue;

                string endpoint = tokens[tokens.Length - 1];
                if (!Globals.IsValidIPEndPoint(endpoint)) continue;

                if (!list.Contains(endpoint)) list.Add(endpoint);
            }
            return list;
        }

        // ===== 扫码方式 =====
        /// <summary>生成新的配对码与二维码，并重新开始监听</summary>
        private void GenerateQr()
        {
            Random random = new Random(Guid.NewGuid().GetHashCode());
            pairPin = random.Next(100000, 1000000).ToString();
            serviceName = $"adbtools-{Guid.NewGuid().ToString("N").Substring(0, 8)}";
            pairCodeText.Text = pairPin;
            qrImage.Source = RenderQr($"WIFI:T:ADB;S:{serviceName};P:{pairPin};;");
            statusText.Text = "等待手机扫码…";
            StartPoll();
        }

        private void regenerate_Click(object sender, RoutedEventArgs e)
        {
            GenerateQr();
        }

        /// <summary>渲染二维码为 PNG 位图</summary>
        private BitmapImage RenderQr(string payload)
        {
            using (QRCodeGenerator generator = new QRCodeGenerator())
            using (QRCodeData data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M))
            using (PngByteQRCode qr = new PngByteQRCode(data))
            {
                byte[] png = qr.GetGraphic(8);
                BitmapImage image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = new MemoryStream(png);
                image.EndInit();
                image.Freeze();
                return image;
            }
        }

        /// <summary>启动监听线程（每代二维码独立线程，旧线程经代次比对自动退出）</summary>
        private void StartPoll()
        {
            int gen = ++generation;
            new Thread(() => PollLoop(gen)) { IsBackground = true }.Start();
        }

        /// <summary>轮询发现配对服务并自动执行 adb pair</summary>
        private void PollLoop(int gen)
        {
            int retries = 0;
            DateTime lastHint = DateTime.Now;
            while (!stopFlag && !PairSucceeded && gen == generation)
            {
                string address = FindService(PAIRING_SERVICE, serviceName);
                if (address != null)
                {
                    // 出现同名配对服务，说明手机已完成扫码，直接配对
                    SetStatus($"已发现设备 {address}，正在配对…");
                    string output = ExecuteAdb($"pair {address} {pairPin}");
                    if (stopFlag || gen != generation)
                    {
                        return;
                    }
                    if (Globals.ContainsAny(output, "Successfully"))
                    {
                        PairSucceeded = true;
                        OnPairSuccess(address);
                        return;
                    }
                    retries++;
                    if (retries >= MAX_PAIR_RETRY)
                    {
                        SetStatus("配对失败！请点击「重新生成二维码」后重新扫描，或返回使用输入配对码方式。");
                        return;
                    }
                }
                else if ((DateTime.Now - lastHint).TotalSeconds > 30)
                {
                    SetStatus("仍未发现设备：请确认 ①手机与电脑同一 Wi-Fi；②手机停留在「使用二维码配对设备」界面；③电脑防火墙未拦截 mDNS(5353/UDP)。");
                    lastHint = DateTime.Now;
                }
                Thread.Sleep(POLL_INTERVAL_MS);
            }
        }

        /// <summary>配对成功后直接关闭窗口，自动连接在后台异步进行</summary>
        private void OnPairSuccess(string pairAddress)
        {
            PairSucceeded = true;
            string ip = pairAddress.Substring(0, pairAddress.LastIndexOf(':'));

            // 自动连接放到后台线程，最多尝试 3 次；即使窗口已关闭也静默推进，不阻塞 UI
            new Thread(() => AutoConnect(ip)) { IsBackground = true }.Start();

            Dispatcher.Invoke(new Action(() =>
            {
                if (stopFlag)
                {
                    return;
                }
                // 配对成功直接关闭窗口，不弹提示（失败情况仍正常提示）
                Close();
            }));
        }

        /// <summary>后台自动连接已配对设备（尽力而为，失败不影响配对结果）</summary>
        private void AutoConnect(string ip)
        {
            // 不依赖 stopFlag：窗口关闭后仍需完成有限的几次连接尝试，线程独立运行、自然结束
            for (int i = 0; i < 3; i++)
            {
                string connectAddress = FindService(CONNECT_SERVICE, null, ip);
                if (connectAddress != null)
                {
                    ExecuteAdb($"connect {connectAddress}");
                    // 连上之后主窗口的设备列表才真正多出这台设备，此时刷新才有意义
                    NotifyPaired();
                    return;
                }
                Thread.Sleep(POLL_INTERVAL_MS);
            }
        }

        /// <summary>通知主窗口刷新设备列表（只通知一次，可跨线程调用）</summary>
        private void NotifyPaired()
        {
            Action callback = pairedCallback;
            pairedCallback = null;
            if (callback == null) return;

            try
            {
                Dispatcher.Invoke(callback);
            }
            catch (Exception)
            {
                // 应用退出时的竞态，忽略
            }
        }

        /// <summary>
        /// 查询 adb 的 mDNS 服务列表并筛选目标地址
        /// 输出格式：实例名 + 服务类型 + IP:端口（制表符分隔）
        /// </summary>
        /// <param name="serviceType">服务类型，如 _adb-tls-pairing._tcp</param>
        /// <param name="instanceName">实例名精确匹配，null 时不过滤</param>
        /// <param name="sameIp">限定与该 IP 同主机的服务，null 时不过滤</param>
        private string FindService(string serviceType, string instanceName, string sameIp = null)
        {
            string output = ExecuteAdb("mdns services", 8000);
            if (string.IsNullOrEmpty(output))
            {
                return null;
            }
            foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!line.Contains(serviceType))
                {
                    continue;
                }
                string[] tokens = line.Trim().Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length < 3)
                {
                    continue;
                }
                if (instanceName != null && !tokens[0].Equals(instanceName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string endpoint = tokens[tokens.Length - 1];
                int colon = endpoint.LastIndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }
                if (sameIp != null && !endpoint.Substring(0, colon).Equals(sameIp, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!Globals.IsValidIPEndPoint(endpoint))
                {
                    continue;
                }
                return endpoint;
            }
            return null;
        }

        /// <summary>直接执行 adb 命令并返回输出（超时强杀，异常返回空串）</summary>
        private string ExecuteAdb(string arguments, int timeoutMs = COMMAND_TIMEOUT_MS)
        {
            try
            {
                using (Process process = new Process())
                {
                    // AdbPath 由调用方传入，可能带双引号（如 "adb.exe"），Process.FileName 不能带引号
                    process.StartInfo.FileName = AdbPath.Trim('"');
                    process.StartInfo.Arguments = arguments;
                    process.StartInfo.UseShellExecute = false;
                    process.StartInfo.RedirectStandardOutput = true;
                    process.StartInfo.RedirectStandardError = true;
                    process.StartInfo.CreateNoWindow = true;
                    process.Start();
                    if (!process.WaitForExit(timeoutMs))
                    {
                        process.Kill();
                        return string.Empty;
                    }
                    return process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
                }
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        /// <summary>更新状态提示（后台线程安全）</summary>
        private void SetStatus(string text)
        {
            if (stopFlag)
            {
                return;
            }
            try
            {
                Dispatcher.Invoke(new Action(() => { statusText.Text = text; }));
            }
            catch (Exception)
            {
                // 窗口关闭或应用退出时的竞态，忽略
            }
        }

        /// <summary>
        /// 配对等待状态的唯一入口：转圈做在配对按钮上，同时锁住窗口内其它控件。
        /// 不再弹覆盖全窗的半透明遮罩（观感差，还会把刚输入的地址与配对码一起盖住）。
        /// </summary>
        private void SetPairingState(bool busy)
        {
            pairing = busy;

            // 配对期间不允许改输入、切方式、重新生成；
            // 关闭按钮保留可用，作为「adbd 迟迟不返回」时的唯一退路（关闭后结果回调会被自动丢弃）
            deviceAddress.IsEnabled = !busy;
            pairCode.IsEnabled = !busy;
            tabQr.IsEnabled = !busy;
            tabCode.IsEnabled = !busy;
            regenerate.IsEnabled = !busy;

            // 配对按钮本身不置灰（灰底 + 白色转圈不好看），改为切到「转圈 + 配对中…」并屏蔽点击
            pairDevice.IsHitTestVisible = !busy;
            pairDeviceText.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
            pairDeviceBusy.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

            if (busy)
            {
                var spin = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                };
                pairSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, spin);
            }
            else
            {
                pairSpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            }
        }

        /// <summary>F6 自动发现配对地址、Enter 走「配对码」主路径、Esc 关闭窗口。</summary>
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            // 配对执行中：Esc 关闭与 Enter 重复提交都屏蔽，等结果回来再恢复交互
            if (pairing) return;

            // F6 与首页「发现」同一键位，但只对「配对码」页签有效（二维码页签用不到配对地址）
            if (e.Key == Key.F6 && codePanel.Visibility == Visibility.Visible)
            {
                e.Handled = true;
                discoverPairAddress_Click(null, null);
                return;
            }

            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
                return;
            }

            if (e.Key == Key.Enter && (deviceAddress.IsFocused || pairCode.IsFocused))
            {
                e.Handled = true;
                pairCode_Click(null, null);
            }
        }
    }
}
