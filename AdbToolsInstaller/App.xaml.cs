using System;
using System.IO;
using System.Reflection;
using System.Windows;

namespace AdbToolsInstaller
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            InstallerLocalization.Initialize();

#if UNINSTALLER_ONLY
            // 独立卸载程序（不含安装载荷）：始终进入卸载模式
            new MainWindow(uninstallMode: true).Show();
#else
            // 静默开关与主程序的启动参数保持同一种写法（--silent）；
            // /silent、-silent 只为兼容旧版安装器写进注册表的命令行与旧脚本
            bool silent = HasArg(e.Args, "--silent")
                || HasArg(e.Args, "/silent") || HasArg(e.Args, "-silent");
            // 以 uninstall.exe 名义启动（控制面板卸载入口复制的同名文件）即视为卸载模式，无需再传 --uninstall
            bool uninstall = HasArg(e.Args, "--uninstall")
                || HasArg(e.Args, "/uninstall") || HasArg(e.Args, "-uninstall")
                || string.Equals(Path.GetFileName(Assembly.GetExecutingAssembly().Location), InstallConsts.UninstallExeName, StringComparison.OrdinalIgnoreCase);

            if (uninstall)
            {
                if (silent)
                {
                    RunUninstall(true);
                    Shutdown();
                    return;
                }
                // 交互式卸载：弹出仅含“卸载”的窗口
                new MainWindow(uninstallMode: true).Show();
                return;
            }

            if (silent)
            {
                string path = InstallEngine.GetInstalledPath() ?? InstallEngine.DefaultInstallPath();
                if (RunInstall(path, silent))
                {
                    // 静默安装全程没有窗口：装完直接把主程序拉起来，
                    // 升级场景下用户点一次「静默升级」就能回到新版本，不需要再手动打开
                    StandardLaunch.Start(Path.Combine(path, InstallConsts.AppExe));
                }
                Shutdown();
                return;
            }

            // 交互模式：显示主窗口
            new MainWindow().Show();
#endif
        }

        private static bool HasArg(string[] args, string s)
        {
            foreach (var a in args)
                if (string.Equals(a, s, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        /// <summary>执行安装，返回是否成功（静默安装据此决定要不要拉起主程序）。</summary>
        private static bool RunInstall(string path, bool silent)
        {
            try
            {
                InstallEngine.Install(path, m => { if (!silent) Console.WriteLine(m); }, p => { });
                // 静默安装没有交互窗口，同样把语言选择写入主程序配置，全新安装时创建配置文件
                InstallerLocalization.WriteToMainAppConfig(InstallerLocalization.SelectedLanguage, path);
                return true;
            }
            catch (Exception ex)
            {
                if (silent) Console.WriteLine(L.Get("I0013") + ex.Message);
                else System.Windows.MessageBox.Show(L.Get("I0013") + ex.Message, L.Get("I0014"), MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }

        private static void RunUninstall(bool silent)
        {
            try
            {
                InstallEngine.Uninstall(false, m => { if (!silent) Console.WriteLine(m); }, p => { });
            }
            catch (Exception ex)
            {
                if (silent) Console.WriteLine(L.Get("I0015") + ex.Message);
                else System.Windows.MessageBox.Show(L.Get("I0015") + ex.Message, L.Get("I0014"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}
