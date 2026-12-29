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
        private bool _suppressLanguageChange = true;

        public MainWindow(bool uninstallMode = false)
        {
            InitializeComponent();
            InstallerLocalization.Changed += RefreshLocalizedTexts;

            foreach (System.Windows.Controls.ComboBoxItem item in LanguageBox.Items)
            {
                if (string.Equals(item.Tag as string, InstallerLocalization.SelectedLanguage, StringComparison.OrdinalIgnoreCase))
                {
                    LanguageBox.SelectedItem = item;
                    break;
                }
            }
            _suppressLanguageChange = false;

            if (uninstallMode) SetupUninstallMode();
            else LoadState();
        }

        protected override void OnClosed(EventArgs e)
        {
            InstallerLocalization.Changed -= RefreshLocalizedTexts;
            base.OnClosed(e);
        }

        private void LanguageBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_suppressLanguageChange) return;
            var item = LanguageBox.SelectedItem as System.Windows.Controls.ComboBoxItem;
            string culture = item?.Tag as string;
            if (!string.IsNullOrEmpty(culture)) InstallerLocalization.SetLanguage(culture);
        }

        private void RefreshLocalizedTexts()
        {
            if (_uninstallMode) SetupUninstallMode();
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
            Title = L.Get("I0035");
            HeaderTitle.Text = L.Get("I0035");
            HeaderSubtitle.Text = L.Get("I0036");

            InstallPanel.Visibility = Visibility.Collapsed;
            string installed = InstallEngine.GetInstalledPath();
            StatusText.Text = L.Get("I0037")  + " " + L.Get("I0065") + L.Get("I0038")
                + (string.IsNullOrEmpty(installed) ? "" : (L.Get("I0039") + installed));
            LogBox.Text = L.Get("I0040");
            DeleteConfigPanel.Visibility = Visibility.Visible;
            InstallButton.Visibility = Visibility.Collapsed;
            // “确定”用主按钮（蓝色）样式，“取消”保持幽灵样式，两者大小一致
            UninstallButton.Visibility = Visibility.Visible;
            UninstallButton.Style = (Style)FindResource("PrimaryButton");
            UninstallButton.Content = L.Get("I0041");
            UninstallButton.Width = 120;
            UninstallButton.Margin = new Thickness(0, 0, 8, 0);
            ExitButton.Content = L.Get("I0012");
            ExitButton.Width = 120;
            _uninstallMode = true;
        }

        private void LoadState()
        {
            string installed = InstallEngine.GetInstalledPath();
            string installedVer = InstallEngine.GetInstalledVersion();
            string pkgVer = InstallEngine.GetPackageVersion();
            string pkgVerText = string.IsNullOrEmpty(pkgVer) ? L.Get("I0042") : ("v" + pkgVer);
            _upgrading = !string.IsNullOrEmpty(installed) && Directory.Exists(installed);
            _isDowngrade = false;

            if (_upgrading)
            {
                PathBox.Text = installed;
                var vi = NormalizeVersion(installedVer);
                var vp = NormalizeVersion(pkgVer);

                if (vi == null || vp == null)
                {
                    StatusText.Text = L.Get("I0043")  + " " + (installedVer ?? L.Get("I0044")) + L.Get("I0045")  + " " + pkgVerText
                        + L.Get("I0046");
                    InstallButton.Content = L.Get("I0047");
                }
                else
                {
                    int cmp = vp.CompareTo(vi);
                    if (cmp > 0)
                    {
                        StatusText.Text = L.Get("I0043")  + " " + installedVer + L.Get("I0045")  + " " + pkgVerText
                            + L.Get("I0048");
                        InstallButton.Content = L.Get("I0047");
                    }
                    else if (cmp < 0)
                    {
                        StatusText.Text = L.Get("I0043")  + " " + installedVer + L.Get("I0045")  + " " + pkgVerText
                            + L.Get("I0049");
                        InstallButton.Content = L.Get("I0050");
                        _isDowngrade = true;
                    }
                    else
                    {
                        StatusText.Text = L.Get("I0043")  + " " + installedVer + L.Get("I0045")  + " " + pkgVerText
                            + L.Get("I0051");
                        InstallButton.Content = L.Get("I0052");
                    }
                }
                UninstallButton.Visibility = Visibility.Visible;
            }
            else
            {
                PathBox.Text = InstallEngine.DefaultInstallPath();
                StatusText.Text = L.Get("I0053")  + " " + L.Get("I0065") + " " + pkgVerText
                    +  " " + L.Get("I0054");
                InstallButton.Content = L.Get("I0010");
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
                dlg.Description = L.Get("I0055") + L.Get("I0065") + L.Get("I0056");
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                    PathBox.Text = AppendProductFolder(dlg.SelectedPath);
            }
        }

        /// <summary>
        /// 选择的目录末尾自动补上默认目录名 AdbTools；若已以新版或旧版中文目录名结尾则不重复追加。
        /// 例：选择 D:\Apps → D:\Apps\AdbTools；选择 D:\Apps\AdbTools 或 D:\Apps\Adb连接工具 → 保持不变。
        /// </summary>
        private static string AppendProductFolder(string selected)
        {
            if (string.IsNullOrWhiteSpace(selected)) return selected;

            string full;
            try { full = Path.GetFullPath(selected.Trim()); }
            catch { return selected; }

            string trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string name = Path.GetFileName(trimmed);
            if (string.Equals(name, InstallConsts.DefaultFolderName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, InstallConsts.LegacyProductName, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }

            return Path.Combine(full, InstallConsts.DefaultFolderName);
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
                System.Windows.MessageBox.Show(L.Get("I0057"), L.Get("I0058"), MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (_isDowngrade)
            {
                if (System.Windows.MessageBox.Show(
                    L.Get("I0059"),
                    L.Get("I0060"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
            }
            SetBusy(true);
            LogBox.Clear();
            Task.Run(() =>
            {
                try
                {
                    InstallEngine.Install(path, Log, SetProgress);
                    // 安装完成后把安装界面所选语言写入主程序配置，下次启动主程序直接使用
                    InstallerLocalization.WriteToMainAppConfig(InstallerLocalization.SelectedLanguage, path);
                    Dispatcher.Invoke(() =>
                    {
                        System.Windows.MessageBox.Show(L.Get("I0061"), L.Get("I0062"), MessageBoxButton.OK, MessageBoxImage.Information);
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
                        Log(L.Get("I0063") + ex.Message);
                        System.Windows.MessageBox.Show(L.Get("I0013") + ex.Message, L.Get("I0014"), MessageBoxButton.OK, MessageBoxImage.Error);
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
                if (System.Windows.MessageBox.Show(L.Get("I0037")  + " " + L.Get("I0065") + L.Get("I0038"), L.Get("I0011"),
                        MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;

                try
                {
                    string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
                    Process.Start(new ProcessStartInfo(exe, "--uninstall") { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    System.Windows.MessageBox.Show(L.Get("I0064") + ex.Message, L.Get("I0014"), MessageBoxButton.OK, MessageBoxImage.Error);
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
                    Log(L.Get("I0063") + ex.Message);
                }
                Dispatcher.Invoke(() =>
                {
                    if (err == null)
                    {
                        System.Windows.MessageBox.Show(L.Get("I0032"), L.Get("I0062"), MessageBoxButton.OK, MessageBoxImage.Information);
                        Environment.Exit(0);
                    }
                    else
                    {
                        System.Windows.MessageBox.Show(L.Get("I0015") + err, L.Get("I0014"), MessageBoxButton.OK, MessageBoxImage.Error);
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
