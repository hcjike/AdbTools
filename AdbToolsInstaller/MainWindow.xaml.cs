using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace AdbToolsInstaller
{
    public partial class MainWindow : Window
    {
        private bool _upgrading;
        private bool _uninstallMode;
        private bool _isDowngrade;

        public MainWindow(bool uninstallMode = false)
        {
            InitializeComponent();
            if (uninstallMode) SetupUninstallMode();
            else LoadState();
        }

        /// <summary>无边框窗口：顶部蓝色标题区按住可拖动窗口。</summary>
        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed || IsInteractiveSource(e.OriginalSource))
            {
                return;
            }

            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // 鼠标已提前松开时 DragMove 会抛异常，忽略即可
            }
        }

        private static bool IsInteractiveSource(object source)
        {
            DependencyObject current = source as DependencyObject;
            while (current != null)
            {
                if (current is System.Windows.Controls.Button ||
                    current is System.Windows.Controls.TextBox ||
                    current is System.Windows.Controls.ComboBox ||
                    current is System.Windows.Controls.CheckBox)
                {
                    return true;
                }

                Visual visual = current as Visual;
                current = visual != null ? VisualTreeHelper.GetParent(visual) : LogicalTreeHelper.GetParent(current);
            }
            return false;
        }

        private void Minimize_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void CloseCaption_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void SetupUninstallMode()
        {
            // 安装/卸载为两个独立窗口：卸载窗口的标题与顶部文案单独区分
            Title = "Adb连接工具 卸载程序";
            HeaderTitle.Text = "Adb连接工具 卸载程序";
            HeaderSubtitle.Text = "安全卸载 · 可选择是否保留用户配置";

            InstallPanel.Visibility = Visibility.Collapsed;
            string installed = InstallEngine.GetInstalledPath();
            StatusText.Text = "确定要卸载 " + InstallConsts.ProductName + " 吗？"
                + (string.IsNullOrEmpty(installed) ? "" : ("\n安装位置：" + installed));
            LogBox.Text = "点击“确定”开始卸载…";
            DeleteConfigPanel.Visibility = Visibility.Visible;
            InstallButton.Visibility = Visibility.Collapsed;
            // “确定”用主按钮（蓝色）样式，“取消”保持幽灵样式，两者大小一致
            UninstallButton.Visibility = Visibility.Visible;
            UninstallButton.Style = (Style)FindResource("PrimaryButton");
            UninstallButton.Content = "确定";
            UninstallButton.Width = 120;
            UninstallButton.Margin = new Thickness(0, 0, 8, 0);
            ExitButton.Content = "退出";
            ExitButton.Width = 120;
            _uninstallMode = true;
        }

        private void LoadState()
        {
            string installed = InstallEngine.GetInstalledPath();
            string installedVer = InstallEngine.GetInstalledVersion();
            string pkgVer = InstallEngine.GetPackageVersion();
            string pkgVerText = string.IsNullOrEmpty(pkgVer) ? "（未知版本）" : ("v" + pkgVer);
            _upgrading = !string.IsNullOrEmpty(installed) && Directory.Exists(installed);
            _isDowngrade = false;

            if (_upgrading)
            {
                PathBox.Text = installed;
                var vi = NormalizeVersion(installedVer);
                var vp = NormalizeVersion(pkgVer);

                if (vi == null || vp == null)
                {
                    StatusText.Text = "已安装版本 " + (installedVer ?? "（未知）") + "，当前安装包版本 " + pkgVerText
                        + "，将覆盖安装到原位置。";
                    InstallButton.Content = "升级安装";
                }
                else
                {
                    int cmp = vp.CompareTo(vi);
                    if (cmp > 0)
                    {
                        StatusText.Text = "已安装版本 " + installedVer + "，当前安装包版本 " + pkgVerText
                            + "，将升级到新版本并覆盖到原位置。";
                        InstallButton.Content = "升级安装";
                    }
                    else if (cmp < 0)
                    {
                        StatusText.Text = "已安装版本 " + installedVer + "，当前安装包版本 " + pkgVerText
                            + "，当前安装包较旧，将降级为旧版本并覆盖到原位置。";
                        InstallButton.Content = "降级安装";
                        _isDowngrade = true;
                    }
                    else
                    {
                        StatusText.Text = "已安装版本 " + installedVer + "，当前安装包版本 " + pkgVerText
                            + "，版本相同，将重新安装并覆盖到原位置。";
                        InstallButton.Content = "重新安装";
                    }
                }
                UninstallButton.Visibility = Visibility.Visible;
            }
            else
            {
                PathBox.Text = InstallEngine.DefaultInstallPath();
                StatusText.Text = "首次安装：将安装 " + InstallConsts.ProductName + " " + pkgVerText
                    + " 到以下位置（系统中保持唯一条目，支持升级覆盖与卸载）：";
                InstallButton.Content = "安装";
                UninstallButton.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>
        /// 把 "1.4" / "1.4.0" / "1.4.0.0" 归一化为四段 Version 便于比较；无法解析返回 null。
        /// </summary>
        private static Version NormalizeVersion(string s)
        {
            Version v;
            if (string.IsNullOrWhiteSpace(s)) return null;
            if (!Version.TryParse(s.Trim(), out v)) return null;
            return new Version(v.Major, v.Minor,
                v.Build < 0 ? 0 : v.Build,
                v.Revision < 0 ? 0 : v.Revision);
        }

        private void Browse_Click(object sender, RoutedEventArgs e)
        {
            using (var dlg = new System.Windows.Forms.FolderBrowserDialog())
            {
                dlg.SelectedPath = PathBox.Text;
                dlg.Description = "选择安装目录（将自动创建 " + InstallConsts.ProductName + " 文件夹）";
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                    PathBox.Text = AppendProductFolder(dlg.SelectedPath);
            }
        }

        /// <summary>
        /// 选择的目录末尾自动补上本程序目录名；若已以该目录名结尾则不重复追加。
        /// 例：选择 D:\Apps → D:\Apps\Adb连接工具；选择 D:\Apps\Adb连接工具 → 保持不变。
        /// </summary>
        private static string AppendProductFolder(string selected)
        {
            if (string.IsNullOrWhiteSpace(selected)) return selected;

            string full;
            try { full = Path.GetFullPath(selected.Trim()); }
            catch { return selected; }

            string name = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.Equals(name, InstallConsts.ProductName, StringComparison.OrdinalIgnoreCase))
            {
                return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }

            return Path.Combine(full, InstallConsts.ProductName);
        }

        private void SetBusy(bool busy)
        {
            InstallButton.IsEnabled = !busy;
            UninstallButton.IsEnabled = !busy;
            ExitButton.IsEnabled = !busy;
            BrowseButton.IsEnabled = !busy;
            PathBox.IsEnabled = !busy;
            if (busy)
            {
                // 统一使用确定态进度（按执行项推进），避免出现不确定的无限滑动动画
                Progress.IsIndeterminate = false;
                Progress.Value = 0;
                PercentText.Text = "";
                PercentText.Visibility = Visibility.Collapsed;
            }
            else
            {
                Progress.IsIndeterminate = false;
                Progress.Value = 0;
            }
        }

        private void Log(string msg)
        {
            Dispatcher.Invoke(() => { LogBox.AppendText(msg + Environment.NewLine); LogBox.ScrollToEnd(); });
        }

        private void SetProgress(int p)
        {
            Dispatcher.Invoke(() =>
            {
                if (p >= 0)
                {
                    Progress.IsIndeterminate = false;
                    Progress.Value = Math.Max(0, Math.Min(100, p));
                    PercentText.Text = p + "%";
                    PercentText.Visibility = Visibility.Visible;
                }
            });
        }

        private void Install_Click(object sender, RoutedEventArgs e)
        {
            string path = PathBox.Text.Trim();
            if (string.IsNullOrEmpty(path))
            {
                System.Windows.MessageBox.Show("请选择安装目录。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (_isDowngrade)
            {
                if (System.Windows.MessageBox.Show(
                    "当前安装包版本比已安装版本更旧，将降级覆盖安装。\n是否继续？",
                    "降级确认", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
            }
            SetBusy(true);
            LogBox.Clear();
            Task.Run(() =>
            {
                try
                {
                    InstallEngine.Install(path, Log, SetProgress);
                    Dispatcher.Invoke(() =>
                    {
                        System.Windows.MessageBox.Show("安装完成！", "完成", MessageBoxButton.OK, MessageBoxImage.Information);
                        if (LaunchCheck.IsChecked == true)
                        {
                            // 必须以普通权限启动：安装程序是管理员进程，直接 Process.Start 会让主程序
                            // 继承提升后的令牌，从而被 UIPI 拦住资源管理器的拖放，导致拖拽安装失效。
                            StandardLaunch.Start(Path.Combine(path, InstallConsts.AppExe));
                        }
                        Close();
                    });
                }
                catch (Exception ex)
                {
                    Dispatcher.Invoke(() =>
                    {
                        Log("错误：" + ex.Message);
                        System.Windows.MessageBox.Show("安装失败：" + ex.Message, "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                        SetBusy(false);
                    });
                }
            });
        }

        private void Uninstall_Click(object sender, RoutedEventArgs e)
        {
            if (!_uninstallMode)
            {
                // 安装/升级窗口里的“卸载”：先确认，再关闭本窗口，并以 /uninstall 参数重新打开专属卸载窗口
                if (System.Windows.MessageBox.Show("确定要卸载 " + InstallConsts.ProductName + " 吗？", "卸载",
                        MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;

                try
                {
                    string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                    Process.Start(new ProcessStartInfo(exe, "--uninstall") { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    System.Windows.MessageBox.Show("无法打开卸载窗口：" + ex.Message, "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                Close();
                return;
            }

            // 专属卸载窗口：确认已在上一步完成，这里直接执行（勾选框决定是否删除配置）
            // 注意：必须在 UI 线程先读取 CheckBox 状态，不能放到后台线程里访问 UI 对象
            bool deleteConfig = DeleteConfigCheck.IsChecked == true;
            SetBusy(true);
            LogBox.Clear();
            Task.Run(() =>
            {
                string err = null;
                try
                {
                    InstallEngine.Uninstall(deleteConfig, Log, SetProgress);
                }
                catch (Exception ex)
                {
                    err = ex.Message;
                    Log("错误：" + ex.Message);
                }
                Dispatcher.Invoke(() =>
                {
                    if (err == null)
                    {
                        System.Windows.MessageBox.Show("卸载完成。", "完成", MessageBoxButton.OK, MessageBoxImage.Information);
                        Environment.Exit(0);
                    }
                    else
                    {
                        System.Windows.MessageBox.Show("卸载失败：" + err, "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                        SetBusy(false);
                    }
                });
            });
        }

        private void Exit_Click(object sender, RoutedEventArgs e) => Close();
    }

    /// <summary>
    /// 让 WinForms 的 FolderBrowserDialog 能挂靠到 WPF 窗口（模态居中）。
    /// </summary>
    public class WindowWrapper : System.Windows.Forms.IWin32Window
    {
        public WindowWrapper(IntPtr handle) { Handle = handle; }
        public IntPtr Handle { get; }
    }
}
