using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace AdbTools.Common
{
    /// <summary>开机启动状态：对应设置菜单里的三个选项</summary>
    internal enum AutoStartMode
    {
        /// <summary>关闭：不随系统启动，只能手动打开</summary>
        Disabled = 0,
        /// <summary>开机自启：登录 Windows 后正常显示主窗口</summary>
        Normal = 1,
        /// <summary>开机静默启动：登录后不显示窗口，直接进托盘在后台运行</summary>
        Silent = 2
    }

    /// <summary>
    /// 开机启动开关：只读写当前用户注册表 Run 项（HKCU），不需要管理员权限
    /// （程序本身是 asInvoker，装在 Program Files 里也只读 exe，不涉及提权）。
    /// 状态不落任何配置：每次读取都以注册表实际值为准，
    /// 用户在任务管理器里启停过启动项之后，菜单里的对号依然是真实状态。
    /// </summary>
    internal static class AutoStartManager
    {
        /// <summary>静默启动的命令行参数（App 启动时据此决定是否显示主窗口）</summary>
        public const string SilentArgument = "--silent";

        /// <summary>Run 项下的值名：用程序名，用户在任务管理器里能直接看懂</summary>
        private const string ValueName = "AdbTools";

        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

        /// <summary>
        /// 读取当前的开机启动状态；注册表里没有该项时视为关闭。
        /// 这里只读不写：值存在但指向的不是当前 exe（程序被挪过目录、重装到别处）时，
        /// 一律按未开启处理，启动过程不擅自修改用户的注册表。
        /// </summary>
        public static AutoStartMode GetMode()
        {
            string command;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath))
                {
                    command = key?.GetValue(ValueName) as string;
                }
            }
            catch
            {
                // 注册表读不到时按关闭显示，避免菜单打不开
                return AutoStartMode.Disabled;
            }

            if (string.IsNullOrWhiteSpace(command)) return AutoStartMode.Disabled;

            // 启动项指向的不是当前程序时视为未开启：可能是程序被挪过目录或重装到别处。
            // 只做判断、不回写，程序启动与菜单展开都不修改注册表。
            if (!string.Equals(ExtractExecutablePath(command), ExecutablePath, StringComparison.OrdinalIgnoreCase))
            {
                return AutoStartMode.Disabled;
            }

            return command.IndexOf(SilentArgument, StringComparison.OrdinalIgnoreCase) >= 0
                ? AutoStartMode.Silent
                : AutoStartMode.Normal;
        }

        /// <summary>
        /// 写入开机启动状态（关闭 = 删除 Run 项下的值）。
        /// 写当前用户注册表不需要管理员；被组策略或安全软件拦截时返回 false 并给出原因。
        /// </summary>
        public static bool SetMode(AutoStartMode mode, out string error)
        {
            error = null;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                       ?? Registry.CurrentUser.CreateSubKey(RunKeyPath))
                {
                    if (key == null)
                    {
                        error = "无法打开当前用户的启动项注册表键";
                        return false;
                    }

                    if (mode == AutoStartMode.Disabled)
                    {
                        key.DeleteValue(ValueName, false);
                    }
                    else
                    {
                        key.SetValue(ValueName, BuildCommand(mode), RegistryValueKind.String);
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                // 常见原因：组策略禁用启动项、安全软件拦截、注册表权限被改
                error = ex.Message;
                return false;
            }
        }

        /// <summary>当前程序的完整路径（取主模块路径，避免工作目录/相对路径干扰）</summary>
        private static string ExecutablePath
        {
            get
            {
                try
                {
                    using (Process process = Process.GetCurrentProcess())
                    {
                        string path = process.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(path)) return path;
                    }
                }
                catch
                {
                    // 取不到时退回程序目录下的默认 exe 名
                }

                return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "AdbTools.exe");
            }
        }

        /// <summary>Run 项的值内容：路径含空格（Program Files）必须整体加引号</summary>
        private static string BuildCommand(AutoStartMode mode)
        {
            string command = "\"" + ExecutablePath + "\"";
            return mode == AutoStartMode.Silent ? command + " " + SilentArgument : command;
        }

        /// <summary>从 Run 值里取出 exe 路径，用于判断启动项是否仍指向当前程序</summary>
        private static string ExtractExecutablePath(string command)
        {
            string trimmed = command.Trim();
            if (trimmed.StartsWith("\"", StringComparison.Ordinal))
            {
                int end = trimmed.IndexOf('"', 1);
                return end > 1 ? trimmed.Substring(1, end - 1) : trimmed;
            }

            return trimmed;
        }
    }
}
