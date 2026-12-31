using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using AdbTools.bean;
using Hardcodet.Wpf.TaskbarNotification;

using AdbTools.Common;
using AdbTools.Localization;
using AdbTools.Windows;

namespace AdbTools.Tray
{
    /// <summary>
    /// 系统托盘图标：左键唤出主窗口，右键菜单提供常用操作，并负责通知气泡。
    /// 菜单项全部转调主窗口已实现的方法，这里不保存任何业务状态。
    /// </summary>
    internal sealed class TrayIconHost : IDisposable
    {
        /// <summary>菜单项文字的最大宽度：超长设备名在此截断成省略号，避免菜单被撑得无限宽。</summary>
        private const double MenuTextMaxWidth = 220;

        /// <summary>主界面设备右键菜单里「断开所有设备」的 x:Name：托盘设备二级菜单据此跳过该项。</summary>
        private const string DisconnectAllMenuName = "disconnectAllDeviceItem";

        private readonly TaskbarIcon _icon;
        private MenuItem _refreshIntervalMenuItem;
        private readonly List<MenuItem> _refreshIntervalItems = new List<MenuItem>();
        private MenuItem _notifyMenuItem;
        private readonly List<MenuItem> _notifyItems = new List<MenuItem>();
        private MenuItem _autoStartMenuItem;
        private readonly List<MenuItem> _autoStartItems = new List<MenuItem>();
        private MenuItem _cacheRetentionMenuItem;
        private readonly List<MenuItem> _cacheRetentionItems = new List<MenuItem>();
        private MenuItem _languageMenuItem;
        private readonly List<MenuItem> _languageItems = new List<MenuItem>();
        /// <summary>托盘菜单顶部动态插入的设备项（每台设备一个二级菜单），每次打开菜单重建。</summary>
        private readonly List<MenuItem> _deviceEntries = new List<MenuItem>();
        /// <summary>设备区之后的固定菜单项，与设备区一起按顺序重建。</summary>
        private readonly List<object> _staticItems = new List<object>();
        private readonly ContextMenu _menu;

        private bool _disposed;

        public TrayIconHost()
        {
            BuildStaticItems();
            LocalizationManager.LanguageChanged += OnLanguageChanged;

            _menu = new ContextMenu();
            // 托盘菜单挂在托盘图标上，不在任何窗口的可视树里，隐式样式不一定能自动继承到；
            // 这里显式套用全站的右键菜单样式（白底圆角 + 柔和投影），与窗口内菜单保持一致
            _menu.Style = Application.Current?.TryFindResource(typeof(ContextMenu)) as Style;
            RebuildMenu();

            _icon = new TaskbarIcon
            {
                ToolTipText = L.Get("S0449"),
                ContextMenu = _menu,
                // 不等待双击判定，单击立刻响应
                NoLeftClickDelay = true
            };

            // 每次弹出右键菜单前重建设备区，保证内容与当前设备列表一致
            _icon.TrayContextMenuOpen += (s, e) => RebuildMenu();

            // 图标解码失败不应该让整个托盘失效：先建好图标与菜单，再单独设置图片
            try
            {
                _icon.IconSource = BitmapFrame.Create(new Uri("pack://application:,,,/icon.ico"));
            }
            catch
            {
                // 缺少图标资源时托盘仍可显示系统默认空图标
            }

            // 左键单击切换主窗口显示/隐藏；不注册双击，避免一次双击触发两次切换
            _icon.TrayLeftMouseUp += (s, e) => App.ToggleMainWindow();

            _icon.Visibility = Visibility.Visible;
        }

        /// <summary>构建固定菜单项与全部子菜单；语言切换时重建以刷新文字。</summary>
        private void BuildStaticItems()
        {
            _refreshIntervalItems.Clear();
            _notifyItems.Clear();
            _autoStartItems.Clear();
            _cacheRetentionItems.Clear();
            _languageItems.Clear();
            _staticItems.Clear();

            // 定时刷新子菜单：图标、文字与勾选项与主界面「设置 → 定时刷新」保持一致
            _refreshIntervalMenuItem = CreateMenuItem(L.Get("S0417"), "IconClock");
            AddRefreshIntervalItem(L.Get("S0023"), 0, "IconCircleX");
            AddRefreshIntervalItem(L.Get("S0501"), 3, "IconClock");
            AddRefreshIntervalItem(L.Get("S0502"), 5, "IconClock");
            AddRefreshIntervalItem(L.Get("S0503"), 10, "IconClock");
            AddRefreshIntervalItem(L.Get("S0504"), 15, "IconClock");
            AddRefreshIntervalItem(L.Get("S0505"), 20, "IconClock");
            AddRefreshIntervalItem(L.Get("S0506"), 30, "IconClock");
            AddRefreshIntervalItem(L.Get("S0507"), 60, "IconClock");
            _refreshIntervalMenuItem.SubmenuOpened += (s, e) => UpdateRefreshIntervalChecks();

            // 消息提醒子菜单：多选，图标与勾选项与主界面「设置 → 消息提醒」一致
            _notifyMenuItem = CreateMenuItem(L.Get("S0493"), "IconBell");
            AddNotifyItem(L.Get("S0509"), "device", "IconPhone");
            AddNotifyItem(L.Get("S0511"), "install", "IconDownload");
            AddNotifyItem(L.Get("S0513"), "remote", "IconRemote");
            AddNotifyItem(L.Get("S0515"), "pair", "IconWifi");
            AddNotifyItem(L.Get("S0517"), "silentStart", "IconMinimize");
            _notifyMenuItem.SubmenuOpened += (s, e) => UpdateNotifyChecks();

            // 开机启动子菜单：单选，每次展开都读注册表，状态与主界面「开机自启」一致
            _autoStartMenuItem = CreateMenuItem(L.Get("S0823"), "IconPower");
            AddAutoStartItem(L.Get("S0523"), "disabled", "IconBan");
            AddAutoStartItem(L.Get("S0525"), "normal", "IconWindow");
            AddAutoStartItem(L.Get("S0517"), "silent", "IconMinimize");
            _autoStartMenuItem.SubmenuOpened += (s, e) => UpdateAutoStartChecks();

            // 缓存清理子菜单：自动清理与立即清理，与主界面「设置 → 缓存清理」一致
            _cacheRetentionMenuItem = CreateMenuItem(L.Get("S0499"), "IconTrash");
            _cacheRetentionMenuItem.ToolTip = L.Get("S0498");
            MenuItem scheduledItem = CreateMenuItem(L.Get("S2612"), "IconClock");
            scheduledItem.SubmenuOpened += (s, e) => UpdateCacheRetentionChecks();
            _cacheRetentionMenuItem.Items.Add(scheduledItem);
            AddCacheRetentionItem(scheduledItem, L.Get("S0528"), 1, "IconClock");
            AddCacheRetentionItem(scheduledItem, L.Get("S0530"), 3, "IconClock");
            AddCacheRetentionItem(scheduledItem, L.Get("S0532"), 7, "IconClock");
            AddCacheRetentionItem(scheduledItem, L.Get("S0534"), 15, "IconClock");
            AddCacheRetentionItem(scheduledItem, L.Get("S0536"), 30, "IconClock");
            AddCacheRetentionItem(scheduledItem, L.Get("S0538"), 60, "IconClock");
            AddCacheRetentionItem(scheduledItem, L.Get("S0540"), 90, "IconClock");
            AddCacheRetentionItem(scheduledItem, L.Get("S0542"), 180, "IconClock");
            MenuItem clearNowItem = CreateItem(L.Get("S2614"),
                (s, e) => App.MainWindowInstance?.TrayClearAllCache(), "IconTrash");
            clearNowItem.ToolTip = L.Get("S2617");
            _cacheRetentionMenuItem.Items.Add(clearNowItem);

            // 语言子菜单：单选，与主界面「设置 → 语言」共用 LocalizationManager
            _languageMenuItem = CreateMenuItem(L.Get("S0001"), "IconGlobe");
            _languageMenuItem.ToolTip = L.Get("S0006");
            AddLanguageItem(L.Get("S0002"), LocalizationManager.Auto, "IconGlobe");
            AddLanguageItem(L.Get("S0003"), LocalizationManager.ZhCn, "IconGlobe");
            AddLanguageItem(L.Get("S0004"), LocalizationManager.ZhTw, "IconGlobe");
            AddLanguageItem(L.Get("S0005"), LocalizationManager.EnUs, "IconGlobe");
            _languageMenuItem.SubmenuOpened += (s, e) => UpdateLanguageChecks();

            // 设备区之后的固定项：单台设备的操作都收进各自的二级菜单，这里只放全局动作
            _staticItems.Add(new Separator());
            _staticItems.Add(CreateItem(L.Get("S0824"), (s, e) => App.MainWindowInstance?.TrayRefreshDevices(), "IconRefresh"));
            _staticItems.Add(CreateItem(L.Get("S0439"), (s, e) => App.MainWindowInstance?.TrayDiscoverDevices(), "IconRadar"));
            _staticItems.Add(CreateItem(L.Get("S0573"), (s, e) => App.MainWindowInstance?.TrayPairDevices(), "IconKey"));
            _staticItems.Add(_refreshIntervalMenuItem);
            _staticItems.Add(_notifyMenuItem);
            _staticItems.Add(_autoStartMenuItem);
            _staticItems.Add(_cacheRetentionMenuItem);
            _staticItems.Add(_languageMenuItem);
            // adb 服务相关的全局动作，与上面的日常操作分开一段
            _staticItems.Add(new Separator());
            // 断开全部设备属于全局动作，直接放在一级菜单，设备二级菜单里不再重复这一项
            _staticItems.Add(CreateItem(L.Get("S0488"), (s, e) => App.MainWindowInstance?.TrayDisconnectAll(), "IconCircleX"));
            _staticItems.Add(CreateItem(L.Get("S0194"), (s, e) => App.MainWindowInstance?.TrayShowAdbStatus(), "IconMonitor"));
            _staticItems.Add(CreateItem(L.Get("S0199"), (s, e) => App.MainWindowInstance?.TrayRestartAdbServer(), "IconReset"));
            _staticItems.Add(new Separator());
            _staticItems.Add(CreateItem(L.Get("S0553"), (s, e) => App.MainWindowInstance?.TrayCheckUpdate(), "IconRefresh"));
            _staticItems.Add(new Separator());
            _staticItems.Add(CreateItem(L.Get("S0825"), (s, e) => App.ExitFromTray(), "IconExit"));
        }

        /// <summary>界面语言变化后重建固定菜单项与文案，托盘菜单无需重启即可同步。</summary>
        private void OnLanguageChanged()
        {
            if (_disposed || _menu == null) return;
            BuildStaticItems();
            RebuildMenu();
            _icon.ToolTipText = L.Get("S0449");
        }

        /// <summary>托盘提示文本：版本 + 当前设备数。</summary>
        public void UpdateStatus(int deviceCount)
        {
            if (_disposed || _icon == null) return;

            string text = L.Get("S0826") + App.Version;
            text += deviceCount > 0 ? L.Get("S0827") + " " + deviceCount + " " + L.DeviceUnit(deviceCount) : L.Get("S0829");
            _icon.ToolTipText = text;
        }

        /// <summary>弹一条系统通知（只做提醒，不含点击动作）；返回 false 表示没发出去。</summary>
        public bool Notify(string title, string message, BalloonIcon icon)
        {
            if (_disposed || _icon == null) return false;
            try
            {
                _icon.ShowBalloonTip(title, message, icon);
                return true;
            }
            catch
            {
                // 通知失败不影响主流程
                return false;
            }
        }

        /// <summary>重建右键菜单：顶部按当前设备各生成一个二级菜单，其后是固定项。</summary>
        private void RebuildMenu()
        {
            _deviceEntries.Clear();
            _menu.Items.Clear();

            List<Device> devices = App.MainWindowInstance?.GetTrayDevices();
            if (devices == null || devices.Count == 0)
            {
                _deviceEntries.Add(CreateDisabledItem(L.Get("S0830"), "IconPhone"));
            }
            else
            {
                foreach (Device device in devices)
                {
                    _deviceEntries.Add(CreateDeviceEntry(device));
                }
            }

            foreach (MenuItem entry in _deviceEntries)
            {
                _menu.Items.Add(entry);
            }

            foreach (object item in _staticItems)
            {
                _menu.Items.Add(item);
            }
        }

        /// <summary>单台设备的二级菜单：直接复用设备列表右键菜单的全部层级。</summary>
        private static MenuItem CreateDeviceEntry(Device device)
        {
            MenuItem entry = new MenuItem
            {
                Header = CreateHeader(device.ShowDeviceName),
                // 名字被截断时，悬停可看到完整的设备名、连接方式与连接标识
                ToolTip = BuildDeviceToolTip(device)
            };
            // 图标形状跟随设备形态，颜色仍由列表页的连接方式徽章表达
            MenuIcon.SetIcon(entry, device.KindIconKey);
            // 二级菜单在悬停约 400ms 后展开，提示提前一点点出现并停留更久，免得还没看清就被挡住
            ToolTipService.SetInitialShowDelay(entry, 300);
            ToolTipService.SetShowDuration(entry, 30000);

            // 直接读取 MainWindow 的设备右键菜单资源，递归复制菜单项、分隔符和所有子菜单；
            // 这样右键菜单以后增删项，托盘会自动同步，不用在这里维护第二份菜单结构。
            ContextMenu source = App.MainWindowInstance?.TryFindResource("ListBoxItemContextMenu") as ContextMenu;
            if (source == null)
            {
                AddFallbackDeviceMenu(entry, device);
                return entry;
            }

            foreach (object item in source.Items)
            {
                // 「断开所有设备」是全局动作，托盘里已经提到一级菜单，设备二级菜单不再重复
                MenuItem named = item as MenuItem;
                if (named != null && named.Name == DisconnectAllMenuName) continue;

                object clone = CloneDeviceMenuItem(item, device);
                if (clone != null) entry.Items.Add(clone);
            }
            return entry;
        }

        /// <summary>递归复制一个右键菜单项；有子菜单就保留完整层级，叶子项改为转发到托盘设备动作。</summary>
        private static object CloneDeviceMenuItem(object sourceItem, Device device)
        {
            if (sourceItem is Separator) return new Separator();

            MenuItem source = sourceItem as MenuItem;
            if (source == null) return null;

            MenuItem clone = new MenuItem
            {
                Header = source.Header,
                ToolTip = source.ToolTip,
                Tag = source.Tag,
                IsCheckable = source.IsCheckable,
                IsChecked = source.IsChecked,
                IsEnabled = source.IsEnabled,
                InputGestureText = source.InputGestureText,
                StaysOpenOnClick = source.StaysOpenOnClick,
                Cursor = source.Cursor
            };
            MenuIcon.SetData(clone, MenuIcon.GetData(source));
            ToolTipService.SetShowOnDisabled(clone, ToolTipService.GetShowOnDisabled(source));
            ToolTipService.SetShowDuration(clone, ToolTipService.GetShowDuration(source));

            if (source.Items.Count > 0)
            {
                foreach (object child in source.Items)
                {
                    object clonedChild = CloneDeviceMenuItem(child, device);
                    if (clonedChild != null) clone.Items.Add(clonedChild);
                }
            }
            else if (!string.IsNullOrEmpty(source.Name))
            {
                // 右键菜单项都按当前选中设备工作，托盘入口会先把目标设备设为选中再调用同一个处理函数
                string action = source.Name;
                clone.Click += (s, e) => App.MainWindowInstance?.TrayInvokeDeviceAction(device, action);
            }

            // USB 转无线只对 USB 连接可用，和主界面右键菜单的打开逻辑保持一致
            if ((source.Tag as string) == "wifiSwitch")
            {
                bool usb = device != null && !device.IsWifiConnect;
                clone.IsEnabled = usb;
                clone.ToolTip = usb
                    ? L.Get("S0486")
                    : L.Get("S0831");
                ToolTipService.SetShowOnDisabled(clone, true);
            }

            return clone;
        }

        /// <summary>找不到右键菜单资源时的兜底：保留最常用的几项，避免托盘完全不可用。</summary>
        private static void AddFallbackDeviceMenu(MenuItem entry, Device device)
        {
            entry.Items.Add(CreateItem(L.Get("S0174"), (s, e) => RemoteControlDevice(device), "IconRemote"));
            entry.Items.Add(CreateItem(L.Get("S0251"), (s, e) => OpenAppListDevice(device), "IconApps"));
            entry.Items.Add(CreateItem(L.Get("S0201"), (s, e) => OpenApkInstallDevice(device), "IconDownload"));
            entry.Items.Add(CreateItem(L.Get("S0020"), (s, e) => OpenFileBrowserDevice(device), "IconFolder"));
            entry.Items.Add(CreateItem(L.Get("S0832"), (s, e) => OpenShellDevice(device), "IconTerminal"));
            entry.Items.Add(CreateItem(L.Get("S0404"), (s, e) => OpenRealtimeLogDevice(device), "IconPulse"));
            entry.Items.Add(CreateItem(L.Get("S0465"), (s, e) => App.MainWindowInstance?.TrayInvokeDeviceAction(device, "screenShotItem"), "IconCamera"));
            entry.Items.Add(new Separator());
            entry.Items.Add(CreateItem(L.Get("S0487"), (s, e) => DisconnectDevice(device), "IconPower"));
        }

        /// <summary>不可点击的提示项（例如“暂无已连接设备”）。</summary>
        private static MenuItem CreateDisabledItem(string header, string iconKey)
        {
            MenuItem item = new MenuItem { Header = CreateHeader(header), IsEnabled = false };
            MenuIcon.SetIcon(item, iconKey);
            return item;
        }

        /// <summary>
        /// 菜单项标题：宽度到上限即省略，超出部分靠悬停提示查看。
        /// 直接用字符串做 Header 时，菜单卡片会按文字实际宽度铺开；
        /// 设备名里带「品牌 型号 · WiFi (192.168.x.x:5555)」这类长串时菜单会被撑得很宽，故统一限宽。
        /// </summary>
        private static TextBlock CreateHeader(string text)
        {
            return new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = MenuTextMaxWidth,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        /// <summary>悬停提示：完整设备名、连接方式、连接标识（序列号或 IP:端口）分行显示。</summary>
        private static string BuildDeviceToolTip(Device device)
        {
            List<string> lines = new List<string>();
            lines.Add(string.IsNullOrWhiteSpace(device.DeviceInfo) ? device.ShowDeviceName : device.DeviceInfo);
            lines.Add(L.Get("S0833") + device.ConnectWay);
            if (!string.IsNullOrWhiteSpace(device.DeviceMark))
            {
                lines.Add(L.Get("S0834") + device.DeviceMark);
            }
            return string.Join(Environment.NewLine, lines.ToArray());
        }

        private static void RemoteControlDevice(Device device)
        {
            App.MainWindowInstance?.TrayOpenRemoteControl(device);
        }

        private static void OpenAppListDevice(Device device)
        {
            App.MainWindowInstance?.TrayOpenAppList(device);
        }

        private static void OpenApkInstallDevice(Device device)
        {
            App.MainWindowInstance?.TrayOpenApkInstall(device);
        }

        private static void OpenShellDevice(Device device)
        {
            App.MainWindowInstance?.TrayOpenShell(device);
        }

        private static void OpenRealtimeLogDevice(Device device)
        {
            App.MainWindowInstance?.TrayOpenRealtimeLog(device);
        }

        private static void OpenFileBrowserDevice(Device device)
        {
            App.MainWindowInstance?.TrayOpenFileBrowser(device);
        }

        private static void DisconnectDevice(Device device)
        {
            App.MainWindowInstance?.TrayDisconnectDevice(device);
        }

        /// <summary>向定时刷新子菜单追加一个间隔选项（秒，0 表示关闭）。</summary>
        private void AddRefreshIntervalItem(string header, int seconds, string iconKey)
        {
            MenuItem item = new MenuItem { Header = header, IsCheckable = true, Tag = seconds };
            MenuIcon.SetIcon(item, iconKey);
            item.Click += (s, e) =>
            {
                App.MainWindowInstance?.TraySetRefreshInterval(seconds);
                UpdateRefreshIntervalChecks();
            };
            _refreshIntervalItems.Add(item);
            _refreshIntervalMenuItem.Items.Add(item);
        }

        /// <summary>同步勾选状态：只有当前生效的间隔被勾选。</summary>
        private void UpdateRefreshIntervalChecks()
        {
            int current = Globals.AppSettings.REFRESH_INTERVAL;
            foreach (MenuItem item in _refreshIntervalItems)
            {
                item.IsChecked = item.Tag is int && (int)item.Tag == current;
            }
        }

        /// <summary>向消息提醒子菜单追加一个多选选项。</summary>
        private void AddNotifyItem(string header, string tag, string iconKey)
        {
            MenuItem item = new MenuItem
            {
                Header = header,
                IsCheckable = true,
                StaysOpenOnClick = true,
                Tag = tag
            };
            MenuIcon.SetIcon(item, iconKey);
            item.Click += (s, e) =>
            {
                App.MainWindowInstance?.TrayToggleNotifyOption(tag);
                UpdateNotifyChecks();
            };
            _notifyItems.Add(item);
            _notifyMenuItem.Items.Add(item);
        }

        /// <summary>同步消息提醒勾选状态：与设置菜单、配置文件共用同一份数据。</summary>
        private void UpdateNotifyChecks()
        {
            foreach (MenuItem item in _notifyItems)
            {
                switch (item.Tag as string)
                {
                    case "device": item.IsChecked = Globals.AppSettings.NOTIFY_DEVICE_CHANGE; break;
                    case "install": item.IsChecked = Globals.AppSettings.NOTIFY_INSTALL_RESULT; break;
                    case "remote": item.IsChecked = Globals.AppSettings.NOTIFY_REMOTE_DISCONNECT; break;
                    case "pair": item.IsChecked = Globals.AppSettings.NOTIFY_PAIR_RESULT; break;
                    case "silentStart": item.IsChecked = Globals.AppSettings.NOTIFY_SILENT_START; break;
                }
            }
        }

        /// <summary>向开机启动子菜单追加一个单选选项。</summary>
        private void AddAutoStartItem(string header, string tag, string iconKey)
        {
            MenuItem item = new MenuItem { Header = header, IsCheckable = true, Tag = tag };
            MenuIcon.SetIcon(item, iconKey);
            item.Click += (s, e) =>
            {
                App.MainWindowInstance?.TraySetAutoStartMode(tag);
                UpdateAutoStartChecks();
            };
            _autoStartItems.Add(item);
            _autoStartMenuItem.Items.Add(item);
        }

        /// <summary>同步开机启动勾选状态：以注册表里的实际启动项为准。</summary>
        private void UpdateAutoStartChecks()
        {
            AutoStartMode mode = AutoStartManager.GetMode();
            foreach (MenuItem item in _autoStartItems)
            {
                switch (item.Tag as string)
                {
                    case "disabled": item.IsChecked = mode == AutoStartMode.Disabled; break;
                    case "normal": item.IsChecked = mode == AutoStartMode.Normal; break;
                    case "silent": item.IsChecked = mode == AutoStartMode.Silent; break;
                }
            }
        }

        /// <summary>向自动清理子菜单追加一个保留期限选项（天）。</summary>
        private void AddCacheRetentionItem(MenuItem parent, string header, int days, string iconKey)
        {
            MenuItem item = new MenuItem
            {
                Header = header,
                IsCheckable = true,
                Tag = days,
                ToolTip = days == 1 ? L.Get("S0527") : L.Get("S0835") + " " + days + " " + L.Get("S0836")
            };
            MenuIcon.SetIcon(item, iconKey);
            item.Click += (s, e) =>
            {
                App.MainWindowInstance?.TraySetAppCacheRetentionDays(days);
                UpdateCacheRetentionChecks();
            };
            _cacheRetentionItems.Add(item);
            parent.Items.Add(item);
        }

        /// <summary>同步缓存清理勾选状态：与设置菜单、配置文件共用同一份数据。</summary>
        private void UpdateCacheRetentionChecks()
        {
            int current = Globals.AppSettings.APP_CACHE_RETENTION_DAYS;
            foreach (MenuItem item in _cacheRetentionItems)
            {
                item.IsChecked = item.Tag is int && (int)item.Tag == current;
            }
        }

        /// <summary>向语言子菜单追加一个单选选项。</summary>
        private void AddLanguageItem(string header, string code, string iconKey)
        {
            MenuItem item = new MenuItem { Header = header, IsCheckable = true, Tag = code };
            MenuIcon.SetIcon(item, iconKey);
            item.Click += (s, e) => SwitchLanguage(code);
            _languageItems.Add(item);
            _languageMenuItem.Items.Add(item);
        }

        /// <summary>同步语言勾选状态：与主界面语言菜单、配置文件共用 LocalizationManager。</summary>
        private void UpdateLanguageChecks()
        {
            foreach (MenuItem item in _languageItems)
            {
                item.IsChecked = string.Equals(item.Tag as string, LocalizationManager.LanguageCode,
                    StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>托盘切换界面语言：即时刷新资源并询问是否重启生效。</summary>
        private void SwitchLanguage(string code)
        {
            if (code != LocalizationManager.Auto
                && code != LocalizationManager.ZhCn
                && code != LocalizationManager.ZhTw
                && code != LocalizationManager.EnUs) return;
            if (string.Equals(code, LocalizationManager.LanguageCode, StringComparison.OrdinalIgnoreCase)) return;

            _menu.IsOpen = false;
            LocalizationManager.SetLanguage(code);
            UpdateLanguageChecks();

            if (Dialogs.Confirm(L.Get("S2583"), L.Get("S0001"), App.MainWindowInstance, L.Get("S2584"),
                cancelText: L.Get("S2586")))
            {
                App.RestartApplication();
            }
        }

        /// <summary>创建带图标的菜单项（iconKey 为 ControlStyle.xaml 里的几何资源键）。</summary>
        private static MenuItem CreateMenuItem(string header, string iconKey)
        {
            MenuItem item = new MenuItem { Header = header };
            MenuIcon.SetIcon(item, iconKey);
            return item;
        }

        private static MenuItem CreateItem(string header, RoutedEventHandler handler, string iconKey = null)
        {
            MenuItem item = new MenuItem { Header = header };
            MenuIcon.SetIcon(item, iconKey);
            item.Click += handler;
            return item;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            LocalizationManager.LanguageChanged -= OnLanguageChanged;

            try
            {
                _icon.Visibility = Visibility.Collapsed;
                _icon.Dispose();
            }
            catch
            {
                // 退出流程中忽略
            }
        }
    }
}
