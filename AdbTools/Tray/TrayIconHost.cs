using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using AdbTools.bean;
using Hardcodet.Wpf.TaskbarNotification;

using AdbTools.Common;
using AdbTools.Windows;

namespace AdbTools.Tray
{
    /// <summary>
    /// 系统托盘图标：左键唤出主窗口，右键菜单提供常用操作，并负责通知气泡。
    /// 菜单项全部转调主窗口已实现的方法，这里不保存任何业务状态。
    /// </summary>
    internal sealed class TrayIconHost : IDisposable
    {
        private readonly TaskbarIcon _icon;
        private readonly MenuItem _remoteMenuItem;
        private readonly MenuItem _appListMenuItem;
        private readonly MenuItem _apkInstallMenuItem;
        private readonly MenuItem _fileMenuItem;
        private readonly MenuItem _shellMenuItem;
        private readonly MenuItem _realtimeLogMenuItem;
        private readonly MenuItem _disconnectMenuItem;
        private readonly MenuItem _refreshIntervalMenuItem;
        private readonly List<MenuItem> _refreshIntervalItems = new List<MenuItem>();

        private bool _disposed;

        public TrayIconHost()
        {
            _remoteMenuItem = new MenuItem { Header = "远程控制" };
            _appListMenuItem = new MenuItem { Header = "应用列表" };
            _apkInstallMenuItem = new MenuItem { Header = "安装应用" };
            _fileMenuItem = new MenuItem { Header = "文件管理" };
            _shellMenuItem = new MenuItem { Header = "Shell 窗口" };
            _realtimeLogMenuItem = new MenuItem { Header = "实时日志" };
            _disconnectMenuItem = new MenuItem { Header = "断开设备" };

            // 定时刷新子菜单：与主界面设置共用同一配置，展开时同步勾选
            _refreshIntervalMenuItem = new MenuItem { Header = "定时刷新" };
            AddRefreshIntervalItem("关闭", 0);
            AddRefreshIntervalItem("3 秒", 3);
            AddRefreshIntervalItem("5 秒", 5);
            AddRefreshIntervalItem("10 秒", 10);
            AddRefreshIntervalItem("15 秒", 15);
            AddRefreshIntervalItem("20 秒", 20);
            AddRefreshIntervalItem("30 秒", 30);
            AddRefreshIntervalItem("60 秒", 60);
            _refreshIntervalMenuItem.SubmenuOpened += (s, e) => UpdateRefreshIntervalChecks();

            // 先放占位项，保证没有设备时子菜单箭头也能显示，展开时会被真实内容替换
            _remoteMenuItem.Items.Add(new MenuItem { Header = "（暂无已连接设备）", IsEnabled = false });
            _appListMenuItem.Items.Add(new MenuItem { Header = "（暂无已连接设备）", IsEnabled = false });
            _apkInstallMenuItem.Items.Add(new MenuItem { Header = "（暂无已连接设备）", IsEnabled = false });
            _fileMenuItem.Items.Add(new MenuItem { Header = "（暂无已连接设备）", IsEnabled = false });
            _shellMenuItem.Items.Add(new MenuItem { Header = "（暂无已连接设备）", IsEnabled = false });
            _realtimeLogMenuItem.Items.Add(new MenuItem { Header = "（暂无已连接设备）", IsEnabled = false });
            _disconnectMenuItem.Items.Add(new MenuItem { Header = "（暂无已连接设备）", IsEnabled = false });

            // 设备子菜单在展开时才填充，保证内容始终与当前设备列表一致
            _remoteMenuItem.SubmenuOpened += (s, e) => FillDeviceMenu(_remoteMenuItem, RemoteControlDevice);
            _appListMenuItem.SubmenuOpened += (s, e) => FillDeviceMenu(_appListMenuItem, OpenAppListDevice);
            _apkInstallMenuItem.SubmenuOpened += (s, e) => FillDeviceMenu(_apkInstallMenuItem, OpenApkInstallDevice);
            _fileMenuItem.SubmenuOpened += (s, e) => FillDeviceMenu(_fileMenuItem, OpenFileBrowserDevice);
            _shellMenuItem.SubmenuOpened += (s, e) => FillDeviceMenu(_shellMenuItem, OpenShellDevice);
            _realtimeLogMenuItem.SubmenuOpened += (s, e) => FillDeviceMenu(_realtimeLogMenuItem, OpenRealtimeLogDevice);
            _disconnectMenuItem.SubmenuOpened += (s, e) => FillDeviceMenu(_disconnectMenuItem, DisconnectDevice);

            ContextMenu menu = new ContextMenu();
            menu.Items.Add(CreateItem("刷新设备", (s, e) => App.MainWindowInstance?.TrayRefreshDevices()));
            // 配对窗口是独立窗口，主窗口隐藏时也能直接打开
            menu.Items.Add(CreateItem("配对设备", (s, e) => PairWindow.ShowSingleton(
                MainWindow.adbPath, null, () => App.MainWindowInstance?.TrayRefreshDevices())));
            menu.Items.Add(_refreshIntervalMenuItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(_apkInstallMenuItem);
            menu.Items.Add(_remoteMenuItem);
            menu.Items.Add(_appListMenuItem);
            menu.Items.Add(_fileMenuItem);
            menu.Items.Add(_shellMenuItem);
            menu.Items.Add(_realtimeLogMenuItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(_disconnectMenuItem);
            menu.Items.Add(CreateItem("断开全部设备", (s, e) => App.MainWindowInstance?.TrayDisconnectAll()));
            menu.Items.Add(new Separator());
            menu.Items.Add(CreateItem("检查更新", (s, e) => App.MainWindowInstance?.TrayCheckUpdate()));
            menu.Items.Add(new Separator());
            menu.Items.Add(CreateItem("退出", (s, e) => App.ExitFromTray()));

            _icon = new TaskbarIcon
            {
                ToolTipText = "Adb连接工具",
                ContextMenu = menu,
                // 不等待双击判定，单击立刻响应
                NoLeftClickDelay = true
            };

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

        /// <summary>托盘提示文本：版本 + 当前设备数。</summary>
        public void UpdateStatus(int deviceCount)
        {
            if (_disposed || _icon == null) return;

            string text = "Adb连接工具 v" + App.Version;
            text += deviceCount > 0 ? "\r\n已连接 " + deviceCount + " 台设备" : "\r\n暂无已连接设备";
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

        private void FillDeviceMenu(MenuItem parent, Action<Device> action)
        {
            parent.Items.Clear();

            List<Device> devices = App.MainWindowInstance?.GetTrayDevices();
            if (devices == null || devices.Count == 0)
            {
                parent.Items.Add(new MenuItem { Header = "（暂无已连接设备）", IsEnabled = false });
                return;
            }

            foreach (Device device in devices)
            {
                Device target = device;
                MenuItem item = new MenuItem { Header = device.ShowDeviceName };
                item.Click += (s, e) => action(target);
                parent.Items.Add(item);
            }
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
        private void AddRefreshIntervalItem(string header, int seconds)
        {
            MenuItem item = new MenuItem { Header = header, IsCheckable = true, Tag = seconds };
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

        private static MenuItem CreateItem(string header, RoutedEventHandler handler)
        {
            MenuItem item = new MenuItem { Header = header };
            item.Click += handler;
            return item;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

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
