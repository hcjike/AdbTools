using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;

using AdbTools;

namespace AdbTools.Common
{
    /// <summary>
    /// 设备日志快捷收集：崩溃日志、诊断包。
    /// 产物统一放在 %APPDATA%\AdbTools\logs\&lt;序列号&gt;\ 下，便于用户直接反馈。
    /// </summary>
    internal static class LogCollector
    {
        /// <summary>命令超时，dumpsys 在负载高的设备上可能较慢。</summary>
        private const int CommandTimeoutMs = 60000;

        /// <summary>bugreport 需要打包全部日志与转储，负载高的设备可能跑几分钟，单独给更长的超时。</summary>
        private const int BugreportTimeoutMs = 300000;

        /// <summary>每台设备保留的产物份数：bugreport 单个可达上百 MB，保留太多会明显占用磁盘。</summary>
        private const int CrashRetention = 20;
        private const int DiagnoseRetention = 10;
        private const int BugreportRetention = 3;

        /// <summary>
        /// 取设备日志目录（%APPDATA%\AdbTools\DeviceLogs\设备名称），不存在时创建。
        /// 与程序运行日志 logs 分开；用设备名称而不是序列号，避免目录里出现连接串。
        /// </summary>
        public static string GetDeviceLogDirectory(string deviceName)
        {
            string dir = Path.Combine(Globals.DeviceLogsDirectory, Sanitize(deviceName));
            try
            {
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            }
            catch
            {
                // 目录不可写时由后续写入报错
            }
            return dir;
        }

        /// <summary>抓取 crash 缓冲区并保存为文本文件。</summary>
        public static void CaptureCrashAsync(string adbPath, string serial, string deviceName,
            Action<bool, string, string> completed)
        {
            RunAsync(() =>
            {
                string dir = GetDeviceLogDirectory(deviceName);
                string file = Path.Combine(dir, "crash-" + Timestamp() + ".txt");
                string output = Run(adbPath, serial, "logcat -b crash -d -v threadtime");
                File.WriteAllText(file,
                    BuildHeader(deviceName, serial, "logcat -b crash -d") + output,
                    new UTF8Encoding(true));
                PruneOldFiles(dir, "crash-*.txt", CrashRetention);
                return file;
            }, completed);
        }

        /// <summary>
        /// 抓取诊断包：logcat 全量/崩溃、dropbox 崩溃记录、内存与 CPU、设备信息，
        /// 打包成 zip 返回路径。
        /// </summary>
        public static void CaptureBundleAsync(string adbPath, string serial, string deviceName,
            Action<bool, string, string> completed)
        {
            RunAsync(() =>
            {
                string dir = GetDeviceLogDirectory(deviceName);
                string stamp = Timestamp();
                string work = Path.Combine(dir, "diagnose-" + stamp);
                string zip = Path.Combine(dir, "diagnose-" + stamp + ".zip");
                if (Directory.Exists(work))
                {
                    try { Directory.Delete(work, true); } catch { }
                }
                if (File.Exists(zip))
                {
                    try { File.Delete(zip); } catch { }
                }

                try
                {
                    Directory.CreateDirectory(work);

                    WriteFile(work, "logcat_all.txt",
                        Run(adbPath, serial, "logcat -b all -d -v threadtime"));
                    WriteFile(work, "logcat_crash.txt",
                        Run(adbPath, serial, "logcat -b crash -d -v threadtime"));
                    WriteFile(work, "dropbox_crash.txt",
                        Run(adbPath, serial, "shell \"dumpsys dropbox --print data_app_crash | tail -n 300\""));
                    WriteFile(work, "meminfo.txt",
                        Run(adbPath, serial, "shell \"dumpsys meminfo | head -n 150\""));
                    WriteFile(work, "cpuinfo.txt",
                        Run(adbPath, serial, "shell dumpsys cpuinfo"));
                    WriteFile(work, "battery.txt",
                        Run(adbPath, serial, "shell dumpsys battery"));
                    WriteFile(work, "storage.txt",
                        Run(adbPath, serial, "shell \"df -h\""));
                    WriteFile(work, "network.txt",
                        Run(adbPath, serial, "shell \"ip -f inet addr show\""));
                    WriteFile(work, "device.txt", BuildDeviceInfo(adbPath, serial));
                    WriteFile(work, "meta.txt", BuildHeader(deviceName, serial, L.Get("S0653")));

                    ZipFile.CreateFromDirectory(work, zip, CompressionLevel.Optimal, false);
                    PruneOldFiles(dir, "diagnose-*.zip", DiagnoseRetention);
                    return zip;
                }
                catch
                {
                    // 打包失败时不留半截 zip
                    TryDeleteFile(zip);
                    throw;
                }
                finally
                {
                    // 无论成功失败都清掉工作目录，失败时不留一堆散落文本
                    try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { }
                }
            }, completed);
        }

        /// <summary>
        /// 抓取完整报告（adb bugreport）：由 adb 自己打包系统全部缓冲日志、dumpsys 输出与设备信息，
        /// 结果是一个 zip。体积大、耗时长，因此单独给足超时。
        /// </summary>
        public static void CaptureBugreportAsync(string adbPath, string serial, string deviceName,
            Action<bool, string, string> completed)
        {
            RunAsync(() =>
            {
                string dir = GetDeviceLogDirectory(deviceName);
                string file = Path.Combine(dir, "bugreport-" + Timestamp() + ".zip");
                string textFile = Path.ChangeExtension(file, ".txt");

                bool ok;
                string output = RunCore(adbPath, serial, "bugreport \"" + file + "\"", BugreportTimeoutMs, out ok);

                if (!ok)
                {
                    // 超时或失败时 adb 可能已经写出半截 zip/txt，删掉避免白占空间
                    TryDeleteFile(file);
                    TryDeleteFile(textFile);
                    throw new InvalidOperationException(FirstLine(output) ?? "adb bugreport 执行失败");
                }

                // 老版本 adb 不支持 zip 时会改成 .txt 输出，两种都认
                if (!File.Exists(file))
                {
                    if (File.Exists(textFile))
                    {
                        PruneOldFiles(dir, "bugreport-*.txt", BugreportRetention);
                        return textFile;
                    }

                    throw new InvalidOperationException(FirstLine(output) ?? "adb bugreport 没有生成文件");
                }

                PruneOldFiles(dir, "bugreport-*.zip", BugreportRetention);
                return file;
            }, completed);
        }

        /// <summary>
        /// 启动时整理设备日志目录：清掉异常退出留下的诊断包工作目录，
        /// 并按保留份数回收旧的崩溃日志、诊断包与完整报告。
        /// </summary>
        public static void CleanupOnStartup()
        {
            try
            {
                if (!Directory.Exists(Globals.DeviceLogsDirectory)) return;

                foreach (string dir in Directory.GetDirectories(Globals.DeviceLogsDirectory))
                {
                    // 诊断包工作目录是 diagnose-&lt;时间戳&gt; 的文件夹，正式产物是同名 zip
                    foreach (string sub in Directory.GetDirectories(dir))
                    {
                        if (Path.GetFileName(sub).StartsWith("diagnose-", StringComparison.OrdinalIgnoreCase))
                        {
                            try { Directory.Delete(sub, true); } catch { }
                        }
                    }

                    PruneOldFiles(dir, "crash-*.txt", CrashRetention);
                    PruneOldFiles(dir, "diagnose-*.zip", DiagnoseRetention);
                    PruneOldFiles(dir, "bugreport-*.zip", BugreportRetention);
                    PruneOldFiles(dir, "bugreport-*.txt", BugreportRetention);
                }
            }
            catch
            {
                // 清理失败不影响启动
            }
        }

        /// <summary>只保留目录内最新的 keep 份文件，多余的删除；删不掉时跳过，下次再清。</summary>
        private static void PruneOldFiles(string directory, string pattern, int keep)
        {
            try
            {
                string[] files = Directory.GetFiles(directory, pattern);
                if (files.Length <= keep) return;

                foreach (string file in files
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .Skip(keep))
                {
                    try { File.Delete(file); } catch { }
                }
            }
            catch
            {
                // 清理失败不影响主流程
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path);
            }
            catch
            {
                // 被占用时跳过
            }
        }

        /// <summary>取输出的第一行有效内容，用于错误提示。</summary>
        private static string FirstLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;

            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length > 0) return line.Length > 300 ? line.Substring(0, 300) : line;
            }
            return null;
        }

        /// <summary>清空设备端指定缓冲区的日志。</summary>
        public static void ClearBuffer(string adbPath, string serial, string buffer)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string args = string.Equals(buffer, "all", StringComparison.OrdinalIgnoreCase)
                    ? "logcat -c"
                    : "logcat -b " + buffer + " -c";
                Run(adbPath, serial, args);
            });
        }

        private static void WriteFile(string directory, string name, string content)
        {
            try
            {
                File.WriteAllText(Path.Combine(directory, name), content, new UTF8Encoding(true));
            }
            catch
            {
                // 单个文件失败不影响整个诊断包
            }
        }

        private static string BuildHeader(string deviceName, string serial, string content)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("AdbTools " + App.Version);
            sb.AppendLine(L.Get("S1042") + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine(L.Get("S1043") + (deviceName ?? "-"));
            sb.AppendLine(L.Get("S1044") + (serial ?? "-"));
            sb.AppendLine(L.Get("S1045") + content);
            sb.AppendLine(new string('-', 60));
            sb.AppendLine();
            return sb.ToString();
        }

        private static string BuildDeviceInfo(string adbPath, string serial)
        {
            StringBuilder sb = new StringBuilder();
            string[] props =
            {
                "ro.product.brand",
                "ro.product.manufacturer",
                "ro.product.model",
                "ro.build.version.release",
                "ro.build.version.sdk",
                "ro.build.display.id"
            };

            foreach (string prop in props)
            {
                sb.AppendLine(prop + ": " + Run(adbPath, serial, "shell getprop " + prop).Trim());
            }

            sb.AppendLine("wm size: " + Run(adbPath, serial, "shell wm size").Trim());
            sb.AppendLine("wm density: " + Run(adbPath, serial, "shell wm density").Trim());
            sb.AppendLine("uptime: " + Run(adbPath, serial, "shell cat /proc/uptime").Trim());
            return sb.ToString();
        }

        /// <summary>执行一条 adb 命令并返回标准输出（失败时返回错误信息，不抛异常）。</summary>
        private static string Run(string adbPath, string serial, string arguments,
            int timeoutMs = CommandTimeoutMs)
        {
            bool ok;
            return RunCore(adbPath, serial, arguments, timeoutMs, out ok);
        }

        /// <summary>
        /// 执行命令并返回输出；ok 仅在进程按时退出且退出码为 0 时为 true，
        /// 用于区分超时被杀与正常结束（bugreport 超时要删掉半截文件）。
        /// </summary>
        private static string RunCore(string adbPath, string serial, string arguments,
            int timeoutMs, out bool ok)
        {
            ok = false;
            try
            {
                var psi = new ProcessStartInfo(adbPath,
                    "-s " + Globals.QuoteSerial(serial) + " " + arguments)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                using (Process process = new Process { StartInfo = psi })
                {
                    StringBuilder error = new StringBuilder();
                    process.ErrorDataReceived += (s, e) =>
                    {
                        if (!string.IsNullOrEmpty(e.Data)) error.AppendLine(e.Data);
                    };

                    process.Start();
                    process.BeginErrorReadLine();
                    string output = process.StandardOutput.ReadToEnd();

                    if (!process.WaitForExit(timeoutMs))
                    {
                        try { process.Kill(); } catch { }
                        // 等进程真正退出再返回，调用方随后删半截文件时句柄已释放
                        try { process.WaitForExit(3000); } catch { }
                    }
                    else
                    {
                        ok = process.ExitCode == 0;
                    }

                    if (string.IsNullOrEmpty(output) && error.Length > 0)
                    {
                        output = error.ToString();
                    }
                    return output ?? string.Empty;
                }
            }
            catch (Exception ex)
            {
                return L.Get("S0752") + ex.Message + Environment.NewLine;
            }
        }

        private static void RunAsync(Func<string> work, Action<bool, string, string> completed)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string path = null;
                string error = null;
                try
                {
                    path = work();
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }

                Application.Current.Dispatcher.BeginInvoke(new Action(() =>
                {
                    completed?.Invoke(error == null, error, path);
                }));
            });
        }

        private static string Timestamp()
        {
            return DateTime.Now.ToString("yyyyMMdd-HHmmss");
        }

        private static string Sanitize(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "unknown";

            foreach (char invalid in Path.GetInvalidFileNameChars())
            {
                value = value.Replace(invalid, '_');
            }

            // Windows 目录名不能以点或空格结尾，控制面板里也会显示得很奇怪
            value = value.Trim().TrimEnd('.', ' ');
            if (value.Length == 0) return "unknown";
            if (value.Length > 60) value = value.Substring(0, 60).TrimEnd('.', ' ');
            return value.Length == 0 ? "unknown" : value;
        }
    }
}
