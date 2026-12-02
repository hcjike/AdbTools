using System;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Threading;

namespace AdbToolsInstaller
{
    /// <summary>
    /// 以普通权限（中等完整性级别）启动安装好的主程序。
    ///
    /// 背景：安装程序的清单是 requireAdministrator，它直接 Process.Start 出来的子进程会继承
    /// 已提升的令牌，主程序因此变成“以管理员身份运行”。此时 Windows 的 UIPI（用户界面特权隔离）
    /// 会拦截资源管理器（普通权限）发起的 OLE 拖放，表现为把 APK 拖到设备卡片上完全没有反应。
    ///
    /// 做法：把启动请求转交给当前登录用户的桌面外壳（explorer.exe）执行。资源管理器运行在
    /// 普通权限下，由它创建出来的进程自然也是普通权限，拖拽随之恢复正常。
    /// </summary>
    internal static class StandardLaunch
    {
        /// <summary>
        /// 启动目标程序。已在运行或启动成功返回 true，启动失败返回 false。
        /// </summary>
        public static bool Start(string exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath)) return false;

            string full;
            try { full = Path.GetFullPath(exePath.Trim().Trim('"')); }
            catch { return false; }
            if (!File.Exists(full)) return false;

            string workingDir = Path.GetDirectoryName(full);
            string processName = Path.GetFileNameWithoutExtension(full);

            // 已经有一个在跑了（例如单实例程序），没必要再启动
            if (IsRunning(processName)) return true;

            // 非提升环境本来就是普通权限，直接启动即可
            if (!IsElevated()) return StartDirect(full, workingDir);

            // 关键一步：交给 explorer.exe 代为启动，避免继承安装程序的管理员令牌
            try
            {
                var psi = new ProcessStartInfo(ExplorerPath(), "\"" + full + "\"")
                {
                    UseShellExecute = true
                };
                Process.Start(psi);
            }
            catch
            {
                // 资源管理器路径异常时再试一次简单的写法
                try { Process.Start(new ProcessStartInfo("explorer.exe", "\"" + full + "\"") { UseShellExecute = true }); }
                catch { return StartDirect(full, workingDir); }
            }

            // explorer.exe 只是把请求转交给外壳，命令本身会立即返回，需要稍等进程真正出现
            if (WaitForProcess(processName, TimeSpan.FromSeconds(8))) return true;

            // 外壳转发没成功（资源管理器异常等）时兜底，至少有程序可用
            return StartDirect(full, workingDir);
        }

        /// <summary>当前进程是否已提升（管理员完整令牌）。</summary>
        private static bool IsElevated()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    // 过滤令牌里的 Administrators 是 deny-only，这里会正确返回 false
                    return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch { return false; }
        }

        private static string ExplorerPath()
        {
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string exe = Path.Combine(windows, "explorer.exe");
            return File.Exists(exe) ? exe : "explorer.exe";
        }

        private static bool StartDirect(string exePath, string workingDir)
        {
            try
            {
                Process.Start(new ProcessStartInfo(exePath)
                {
                    UseShellExecute = true,
                    WorkingDirectory = workingDir
                });
                return true;
            }
            catch { return false; }
        }

        private static bool IsRunning(string processName)
        {
            try
            {
                Process[] list = Process.GetProcessesByName(processName);
                try { return list.Length > 0; }
                finally { foreach (Process p in list) p.Dispose(); }
            }
            catch { return false; }
        }

        private static bool WaitForProcess(string processName, TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < timeout)
            {
                if (IsRunning(processName)) return true;
                Thread.Sleep(150);
            }
            return IsRunning(processName);
        }
    }
}
