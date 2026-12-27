using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

using AdbTools.Common;

namespace AdbTools.Windows
{
    /// <summary>
    /// 发现设备窗口：扫描 adb 的 mDNS 广播并列出结果，由用户挑一台填回地址框。
    /// 支持两类服务：连接服务（_adb-tls-connect._tcp，主窗口「发现」用）
    /// 与配对服务（_adb-tls-pairing._tcp，配对窗口的「配对码」用）。
    /// 这里只做「找 + 选 + 填」，连不连接、配不配对仍由调用方决定。
    /// </summary>
    public partial class DiscoverWindow : Window
    {
        /// <summary>设备开启无线调试后广播的连接服务</summary>
        private const string CONNECT_SERVICE = "_adb-tls-connect._tcp";

        /// <summary>手机停留在「使用配对码配对设备」页面时广播的配对服务</summary>
        private const string PAIRING_SERVICE = "_adb-tls-pairing._tcp";

        /// <summary>单次扫描超时（秒）：adb 冷启动 + mDNS 查询需要几秒</summary>
        private const int SCAN_TIMEOUT_SECONDS = 20;

        /// <summary>当前打开的发现窗口；同一时刻只允许存在一个</summary>
        private static DiscoverWindow current;

        /// <summary>本次扫描的服务类型，默认找可连接的设备</summary>
        private string serviceType = CONNECT_SERVICE;

        /// <summary>是否在找配对地址：配对端口与连接端口不同，两者不能混用</summary>
        private bool IsPairing
        {
            get { return string.Equals(serviceType, PAIRING_SERVICE, StringComparison.OrdinalIgnoreCase); }
        }

        private readonly ObservableCollection<DiscoveredDevice> devices = new ObservableCollection<DiscoveredDevice>();

        /// <summary>已在主窗口连接列表里的地址：列表里加「已在连接列表」标记</summary>
        private HashSet<string> connectedAddresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>选中后回填地址的回调（由主窗口提供）</summary>
        private Action<string> picked;

        /// <summary>窗口已关闭：扫描回调晚到时不再碰已销毁的控件</summary>
        private bool closed;

        public string AdbPath { get; set; }

        public DiscoverWindow()
        {
            InitializeComponent();
            deviceList.ItemsSource = devices;
            ApplyServiceType();
        }

        /// <summary>
        /// 按服务类型刷新标题、说明与主按钮：
        /// 找连接设备时选中即连接（一步到位），找配对地址时只填入（配对码还要手输，不能直接执行）。
        /// </summary>
        private void ApplyServiceType()
        {
            bool pairing = IsPairing;
            Title = pairing ? L.Get("S2263") : L.Get("S0439");
            titleText.Text = Title;
            hintText.Text = pairing
                ? L.Get("S2264")
                : L.Get("S2265");
            fillButton.Content = pairing ? L.Get("S0445") : L.Get("S0561");
            fillButton.ToolTip = pairing
                ? L.Get("S2266")
                : L.Get("S2267");
        }

        /// <summary>
        /// 打开发现窗口：不设置 Owner，不阻塞主窗口；已打开时带到前台并重新扫描。
        /// </summary>
        /// <param name="adbPath">adb 可执行文件路径（可带引号）。</param>
        /// <param name="connected">已在连接列表里的地址，用于标注，可为空。</param>
        /// <param name="picked">用户选中设备后的回调，参数为 IP:端口。</param>
        /// <param name="serviceType">要找的服务类型，默认连接服务；配对时传 _adb-tls-pairing._tcp。</param>
        public static void ShowSingleton(string adbPath, IEnumerable<string> connected, Action<string> picked,
            string serviceType = null)
        {
            string targetService = string.IsNullOrEmpty(serviceType) ? CONNECT_SERVICE : serviceType;

            if (current != null)
            {
                // 复用同一个窗口：回填回调、已连接集合与服务类型都换成最新的一份
                current.picked = picked;
                current.serviceType = targetService;
                current.ApplyServiceType();
                current.connectedAddresses = new HashSet<string>(
                    (connected ?? Enumerable.Empty<string>()).Where(address => !string.IsNullOrEmpty(address)),
                    StringComparer.OrdinalIgnoreCase);
                BringToFront(current);
                current.StartScan();
                return;
            }

            DiscoverWindow window = new DiscoverWindow
            {
                AdbPath = adbPath,
                picked = picked,
                serviceType = targetService
            };
            if (connected != null)
            {
                window.connectedAddresses = new HashSet<string>(
                    connected.Where(address => !string.IsNullOrEmpty(address)),
                    StringComparer.OrdinalIgnoreCase);
            }
            window.ApplyServiceType();

            current = window;
            window.Closed += (s, e) => { current = null; };
            window.Show();
        }

        /// <summary>把已打开的发现窗口带到前台（进程未必在前台时，Activate 可能只闪任务栏）。</summary>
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
            StartScan();
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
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

        // ===== 扫描 =====
        private void rescanButton_Click(object sender, RoutedEventArgs e)
        {
            StartScan();
        }

        /// <summary>执行 adb mdns services，结果回到 UI 线程后填进列表</summary>
        private void StartScan()
        {
            if (closed) return;

            devices.Clear();
            statusText.Text = IsPairing ? L.Get("S2268") : L.Get("S2269");
            emptyText.Text = L.Get("S0442");
            emptyText.Visibility = Visibility.Visible;
            rescanButton.IsEnabled = false;
            fillButton.IsEnabled = false;

            // 与主窗口一致：adbPath 可能带双引号，直接拼在命令首部
            CmdExecutor.ExecuteCommandAndReturnAsync(new[] { AdbPath + " mdns services" },
                OnScanResult, OnScanError, SCAN_TIMEOUT_SECONDS);
        }

        private void OnScanResult(string result)
        {
            if (closed) return;

            rescanButton.IsEnabled = true;

            foreach (DiscoveredDevice device in ParseEndpoints(result, connectedAddresses, serviceType))
            {
                devices.Add(device);
            }

            if (devices.Count == 0)
            {
                statusText.Text = IsPairing ? L.Get("S2270") : L.Get("S2271");
                emptyText.Text = IsPairing
                    ? L.Get("S2272")
                    : L.Get("S2273");
                emptyText.Visibility = Visibility.Visible;
                return;
            }

            emptyText.Visibility = Visibility.Collapsed;
            fillButton.IsEnabled = true;
            // 默认选中第一台并把焦点交给列表：上下键换选、回车直接生效
            deviceList.SelectedIndex = 0;
            deviceList.Focus();
            statusText.Text = L.Get("S0563") + " " + devices.Count + " " + L.Get("S2274")
                + (IsPairing ? L.Get("S2275") : L.Get("S2276")) + L.Get("S2277");
        }

        private bool OnScanError(string err)
        {
            if (closed) return true;

            rescanButton.IsEnabled = true;
            string reason = FirstLine(err);
            statusText.Text = L.Get("S2278") + reason;
            emptyText.Text = L.Get("S2279") + reason + L.Get("S2280");
            emptyText.Visibility = Visibility.Visible;

            return true; // 已自行提示，不再触发成功回调
        }

        /// <summary>
        /// 从 adb mdns services 输出里筛出指定服务类型的 IP:端口。
        /// 行格式：实例名 + 服务类型 + IP:端口（空格或制表符分隔），最后一段永远是地址。
        /// </summary>
        private static List<DiscoveredDevice> ParseEndpoints(string output, HashSet<string> connected,
            string serviceType)
        {
            List<DiscoveredDevice> list = new List<DiscoveredDevice>();
            if (string.IsNullOrWhiteSpace(output)) return list;

            bool pairing = string.Equals(serviceType, PAIRING_SERVICE, StringComparison.OrdinalIgnoreCase);
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.IndexOf(serviceType, StringComparison.OrdinalIgnoreCase) < 0) continue;

                string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;

                string endpoint = parts[parts.Length - 1].Trim();
                if (endpoint.IndexOf(':') <= 0) continue;
                if (!seen.Add(endpoint)) continue;

                // mDNS 实例名里的空格会转义成 \032，还原后更好辨认
                string name = parts[0].Trim('"').Replace("\\032", " ");
                bool known = connected != null && connected.Contains(endpoint);

                list.Add(new DiscoveredDevice
                {
                    Address = endpoint,
                    Note = string.IsNullOrWhiteSpace(name)
                        ? (known ? L.Get("S2281") : (pairing ? L.Get("S2282") : L.Get("S2283")))
                        : (known ? name + " " + L.Get("S2284") : name)
                });
            }
            return list;
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return L.Get("S2285");

            foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!string.IsNullOrWhiteSpace(line)) return line.Trim();
            }
            return text.Trim();
        }

        // ===== 选择与填入 =====
        private void fillButton_Click(object sender, RoutedEventArgs e)
        {
            Accept();
        }

        private void deviceList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (deviceList.SelectedItem != null)
            {
                Accept();
            }
        }

        /// <summary>把选中的地址交给调用方（首页直接连接 / 配对窗口填入地址）并关闭窗口</summary>
        private void Accept()
        {
            DiscoveredDevice device = deviceList.SelectedItem as DiscoveredDevice;
            if (device == null)
            {
                statusText.Text = L.Get("S2286");
                return;
            }

            Action<string> callback = picked;
            picked = null; // 只回填一次
            if (callback != null)
            {
                callback(device.Address);
            }
            Close();
        }

        /// <summary>Esc 关闭；Enter 直接对选中项生效（焦点在按钮上时交给按钮自己，避免误触）。</summary>
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
                return;
            }

            if (e.Key == Key.Enter)
            {
                if (Keyboard.FocusedElement is ButtonBase) return;
                e.Handled = true;
                Accept();
            }
        }
    }

    /// <summary>发现窗口的列表项：地址 + 一行说明（实例名、是否已在连接列表）。</summary>
    public class DiscoveredDevice
    {
        public string Address { get; set; }

        public string Note { get; set; }
    }
}
