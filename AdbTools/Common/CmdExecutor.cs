using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

using AdbTools;

namespace AdbTools.Common
{
    public delegate void ExecuteResult(string result);
    public delegate bool ExecuteErrResult(string err);

    /// <summary>流式输出回调：一次拿到若干行（已按时间/长度合并），不保证整行对齐。</summary>
    public delegate void ExecuteChunkResult(string chunk);

    public class CmdExecutor
    {
        /// <summary>
        /// 连续写入多条命令时的间隔，确保前一条命令已启动后再喂入下一条输入
        /// （如 adb pair 需先进入配对码输入状态）
        /// </summary>
        private const int COMMAND_INTERVAL_MS = 50;

        /// <summary>默认超时时间（秒）。adb 冷启动、WiFi 唤醒与重连都可能耗时数秒，仅作兜底。</summary>
        private const int DefaultTimeoutSeconds = 60;

        /// <summary>单次命令最多保留的输出字符数，防止异常命令（如误用 logcat）把内存吃满。</summary>
        private const int MaxOutputChars = 8 * 1024 * 1024;

        /// <summary>结束进程树/等待输出时的兜底等待时间。</summary>
        private const int KillWaitMs = 3000;

        public static void ExecuteCommandAndReturnAsync(string command)
        {
            ExecuteCommandAndReturnAsync(new[] { command }, null, null);
        }

        public static void ExecuteCommandAndReturnAsync(string command, ExecuteResult executeResult)
        {
            ExecuteCommandAndReturnAsync(new[] { command }, executeResult, null);
        }

        public static void ExecuteCommandAndReturnAsync(string command, ExecuteResult executeResult, ExecuteErrResult errorResult)
        {
            ExecuteCommandAndReturnAsync(new[] { command }, executeResult, errorResult);
        }

        /// <summary>
        /// 异步执行命令并通过回调返回结果（回调在UI线程执行）
        /// </summary>
        /// <param name="commands">命令列表，逐行写入cmd执行</param>
        /// <param name="executeResult">成功回调</param>
        /// <param name="errorResult">错误回调，返回true表示已自行处理，不再触发成功回调</param>
        /// <param name="timeout">超时时间（秒），超时后强制结束进程。
        /// 注意：adb冷启动、WiFi设备唤醒与重连均可能耗时数秒，默认值需留足余量，仅用于兜底防止无限挂起</param>
        public static void ExecuteCommandAndReturnAsync(string[] commands, ExecuteResult executeResult,
            ExecuteErrResult errorResult, int timeout = DefaultTimeoutSeconds)
        {
            if (commands == null || commands.Length == 0)
            {
                NotifyUi(executeResult, string.Empty);
                return;
            }
            if (timeout <= 0) timeout = DefaultTimeoutSeconds;

            // 命令最长可能阻塞到超时，用后台线程：既不会拖住进程退出，也不占用线程池
            var worker = new Thread(() => RunCommands(commands, executeResult, errorResult, null, timeout))
            {
                IsBackground = true,
                Name = "cmd-executor"
            };
            worker.Start();
        }

        /// <summary>
        /// 流式执行：输出边产生边通过 chunkResult 回调（同样切回 UI 线程），
        /// 进程结束后仍以 executeResult 回传完整输出。用于边读边渲染的场景。
        /// </summary>
        public static void ExecuteCommandStreamingAsync(string[] commands, ExecuteChunkResult chunkResult,
            ExecuteResult executeResult, ExecuteErrResult errorResult, int timeout = DefaultTimeoutSeconds)
        {
            if (commands == null || commands.Length == 0)
            {
                NotifyUi(executeResult, string.Empty);
                return;
            }
            if (timeout <= 0) timeout = DefaultTimeoutSeconds;

            var worker = new Thread(() => RunCommands(commands, executeResult, errorResult, chunkResult, timeout))
            {
                IsBackground = true,
                Name = "cmd-executor"
            };
            worker.Start();
        }

        /// <summary>在后台线程执行命令并回传结果。</summary>
        private static void RunCommands(string[] commands, ExecuteResult executeResult,
            ExecuteErrResult errorResult, ExecuteChunkResult chunkResult, int timeout)
        {
            string ret = string.Empty;
            string err = string.Empty;
            bool timedOut = false;

            EnsureStdinEncodingWithoutBom();

            try
            {
                using (Process process = new Process())
                {
                    process.StartInfo = new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        // adb 以 UTF-8 输出；不指定时 .NET 按系统 ANSI 解码，中文路径会变成乱码。
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8
                    };

                    // 边执行边异步读取输出：
                    // 先 WaitForExit 再 ReadToEnd 会在输出超过管道缓冲区（约 4KB）时死锁，
                    // 例如 pm list packages / dumpsys 这类输出较大的命令会一直卡到超时。
                    var stdout = new StringBuilder();
                    var stderr = new StringBuilder();
                    var pump = new ChunkPump(chunkResult);
                    // cmd.exe 的横幅、提示符与命令回显按系统代码页输出，用 UTF-8 解码必然是乱码；
                    // 这些行不属于命令本身的结果，统一在进入缓冲区前丢掉
                    var outputFilter = new CmdOutputFilter(commands);
                    process.OutputDataReceived += (s, e) =>
                    {
                        string line = outputFilter.Filter(e.Data);
                        if (line == null) return;

                        AppendLine(stdout, line);
                        pump.Push(line);
                    };
                    process.ErrorDataReceived += (s, e) => AppendLine(stderr, e.Data);

                    process.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();

                    try
                    {
                        // 关闭命令行回显，避免 cmd.exe 按 ANSI 代码页回显含中文的命令造成乱码噪声。
                        process.StandardInput.WriteLine("@echo off");

                        bool wroteAny = false;
                        foreach (string command in commands)
                        {
                            if (string.IsNullOrWhiteSpace(command)) continue;

                            // 只在多条命令之间等待（如 adb pair 需要先进入配对码输入状态）；
                            // 单条命令与最后一条后面不再 sleep，省掉固定的 50ms 延迟
                            if (wroteAny) Thread.Sleep(COMMAND_INTERVAL_MS);
                            process.StandardInput.WriteLine(command);
                            wroteAny = true;
                        }

                        process.StandardInput.WriteLine("exit");
                        // 写完 exit 立刻关闭输入流：cmd 读到 EOF 后会退出，
                        // 单条命令调用依赖这一点结束进程，不要改成只依赖 exit。
                        process.StandardInput.Close();
                    }
                    catch (Exception)
                    {
                        // 命令自身提前退出（例如命令里带了 exit）时写入会失败，不影响结果读取
                    }

                    if (!process.WaitForExit(timeout * 1000))
                    {
                        timedOut = true;
                        KillProcessTree(process);
                    }

                    WaitForOutputDrain(process);
                    // 收尾时把缓冲区里剩下的行推出去，保证流式回调拿到最后一段
                    pump.Flush();

                    ret = stdout.ToString();
                    err = stderr.ToString();
                }
            }
            catch (Exception ex)
            {
                err = "命令执行异常：" + ex.Message;
            }

            if (timedOut)
            {
                // 超时会让调用方拿到半截输出，必须显式告知，避免被当成成功
                string timeoutMessage = "命令执行超时（" + timeout + " 秒），已终止。";
                err = string.IsNullOrWhiteSpace(err)
                    ? timeoutMessage
                    : err.TrimEnd() + Environment.NewLine + timeoutMessage;
            }

            NotifyUi(executeResult, errorResult, ret, err);
        }

        /// <summary>
        /// cmd.exe 从管道读取命令时，如果标准输入编码带 BOM，第一条命令会被 BOM 污染，
        /// 表现为"系统找不到指定的路径"（实际是 "\uFEFF\"adb.exe\" ..."）。
        /// 控制台输入编码为 UTF-8 时改成不带 BOM 的默认编码；GUI 进程没有控制台，改动会失败，忽略即可。
        /// </summary>
        private static void EnsureStdinEncodingWithoutBom()
        {
            try
            {
                if (Console.InputEncoding.GetPreamble().Length > 0)
                {
                    Console.InputEncoding = Encoding.Default;
                }
            }
            catch
            {
                // 无控制台或不允许修改时忽略，后续写入保持原行为
            }
        }

        /// <summary>
        /// 把每行输出攒成小块再推送：每行都切一次 UI 线程的话，
        /// 像 thermal_zone、/proc/cpuinfo 这种上百行的输出会挤爆消息队列。
        /// </summary>
        private sealed class ChunkPump
        {
            /// <summary>距离上次推送超过该时长就合并推一次。</summary>
            private const int FlushMs = 40;

            /// <summary>缓冲区超过该长度立刻推送，避免读大段输出时延迟变大。</summary>
            private const int FlushChars = 4096;

            private readonly ExecuteChunkResult _callback;
            private readonly StringBuilder _pending = new StringBuilder();
            private readonly object _gate = new object();
            private int _lastFlushTick;

            public ChunkPump(ExecuteChunkResult callback)
            {
                _callback = callback;
                _lastFlushTick = Environment.TickCount;
            }

            public void Push(string line)
            {
                if (_callback == null || line == null)
                {
                    return;
                }

                string chunk = null;
                lock (_gate)
                {
                    _pending.AppendLine(line);

                    int now = Environment.TickCount;
                    if (_pending.Length >= FlushChars || unchecked(now - _lastFlushTick) >= FlushMs)
                    {
                        chunk = Take();
                        _lastFlushTick = now;
                    }
                }

                if (chunk != null)
                {
                    NotifyUiChunk(_callback, chunk);
                }
            }

            public void Flush()
            {
                if (_callback == null)
                {
                    return;
                }

                string chunk;
                lock (_gate)
                {
                    chunk = Take();
                }

                if (chunk != null)
                {
                    NotifyUiChunk(_callback, chunk);
                }
            }

            /// <summary>取走缓冲区内容并清空；调用方需持有 _gate。</summary>
            private string Take()
            {
                if (_pending.Length == 0)
                {
                    return null;
                }

                string text = _pending.ToString();
                _pending.Clear();
                return text;
            }
        }

        /// <summary>把流式片段切回 UI 线程；应用正在退出时直接丢弃。</summary>
        private static void NotifyUiChunk(ExecuteChunkResult callback, string chunk)
        {
            Application app = Application.Current;
            if (app == null)
            {
                return;
            }

            Dispatcher dispatcher = app.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                return;
            }

            try
            {
                dispatcher.BeginInvoke((Action)(() => callback(chunk)));
            }
            catch (Exception)
            {
                // 应用正在退出，忽略
            }
        }

        /// <summary>
        /// 过滤 cmd.exe 自带的启动噪声：系统横幅、版权行、提示符、命令回显与收尾的 exit。
        /// 这些行按系统代码页输出，用 UTF-8 解码必然是乱码，而且不属于命令本身的结果。
        /// 只在匹配到明确特征时丢弃，命令的真实输出原样保留。
        /// </summary>
        private sealed class CmdOutputFilter
        {
            private readonly HashSet<string> _commands =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            /// <summary>是否已经出现过一行真实输出；启动阶段的空行一并丢掉。</summary>
            private bool _started;

            public CmdOutputFilter(string[] commands)
            {
                if (commands != null)
                {
                    foreach (string command in commands)
                    {
                        if (string.IsNullOrWhiteSpace(command)) continue;
                        _commands.Add(command.Trim());
                    }
                }

                // exit 由执行器追加，回显它同样没有价值
                _commands.Add("exit");
                _commands.Add("exit /b");
            }

            /// <summary>返回 null 表示该行是启动噪声，应当丢弃。</summary>
            public string Filter(string line)
            {
                if (line == null) return null;

                string text = line.Trim();

                if (!_started)
                {
                    if (text.Length == 0) return null;
                    if (IsBannerLine(text)) return null;
                    if (IsPromptLine(text, _commands)) return null;
                    if (_commands.Contains(text)) return null;

                    _started = true;
                    return line;
                }

                // 输出开始后仍可能出现回显与提示符，按同样特征丢弃
                if (_commands.Contains(text)) return null;
                if (IsPromptLine(text, _commands)) return null;

                return line;
            }

            private static bool IsBannerLine(string text)
            {
                return text.StartsWith("Microsoft Windows [", StringComparison.OrdinalIgnoreCase)
                    || text.StartsWith("(c) Microsoft", StringComparison.OrdinalIgnoreCase);
            }

            /// <summary>
            /// 形如 C:\path&gt; 或 C:\path&gt;adb devices 的行；只认盘符开头的提示符，
            /// 避免误伤命令输出里正常带 &gt; 的文本。
            /// </summary>
            private static bool IsPromptLine(string text, HashSet<string> commands)
            {
                if (text.Length < 3) return false;
                if (!char.IsLetter(text[0]) || text[1] != ':') return false;

                int gt = text.IndexOf('>');
                if (gt <= 1) return false;

                string tail = text.Substring(gt + 1).Trim();
                if (tail.Length == 0) return true;
                if (tail.Equals("@echo off", StringComparison.OrdinalIgnoreCase)) return true;
                return commands.Contains(tail);
            }
        }

        /// <summary>追加一行输出，超过上限后停止累积，避免异常命令把内存吃满。</summary>
        private static void AppendLine(StringBuilder builder, string line)
        {
            if (line == null) return;
            if (builder.Length >= MaxOutputChars) return;
            builder.AppendLine(line);
        }

        /// <summary>
        /// 进程结束后再等一次，确保 OutputDataReceived 把管道里的剩余数据读完；
        /// 直接取 StringBuilder 可能拿到半截输出。
        /// </summary>
        private static void WaitForOutputDrain(Process process)
        {
            try
            {
                if (process.HasExited)
                {
                    // 无参 WaitForExit 会等待异步输出事件全部处理完
                    process.WaitForExit();
                }
                else
                {
                    process.WaitForExit(KillWaitMs);
                }
            }
            catch
            {
                // 进程句柄已释放等异常，忽略
            }
        }

        /// <summary>
        /// 结束进程树：adb.exe 是 cmd.exe 的子进程，只 Kill 父进程会留下孤儿 adb 进程。
        /// 优先用 taskkill /T 一并结束；失败时退回 Kill。
        /// </summary>
        private static void KillProcessTree(Process process)
        {
            try
            {
                if (process.HasExited) return;
            }
            catch
            {
                return;
            }

            try
            {
                var psi = new ProcessStartInfo("taskkill", "/T /F /PID " + process.Id)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using (Process killer = Process.Start(psi))
                {
                    if (killer != null) killer.WaitForExit(KillWaitMs);
                }
            }
            catch
            {
                try { process.Kill(); } catch { }
            }
        }

        /// <summary>
        /// 过滤 adb 首次启动时输出到 stderr 的正常提示（不同版本文案略有差异）：
        /// * daemon not running; starting now at tcp:5037
        /// * daemon started successfully
        /// 其余输出（含真正的错误、超时提示）原样保留，不影响失败判定。
        /// </summary>
        private static string FilterBenignAdbMessages(string err)
        {
            if (string.IsNullOrWhiteSpace(err)) return string.Empty;

            StringBuilder remaining = null;
            using (StringReader reader = new StringReader(err))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    string text = line.Trim().TrimStart('*').Trim();
                    if (text.StartsWith("daemon not running", StringComparison.OrdinalIgnoreCase) ||
                        text.StartsWith("daemon started successfully", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (remaining == null) remaining = new StringBuilder();
                    remaining.AppendLine(line);
                }
            }
            return remaining == null ? string.Empty : remaining.ToString();
        }

        /// <summary>把回调切回 UI 线程；应用正在退出时直接丢弃，避免抛异常。</summary>
        private static void NotifyUi(ExecuteResult executeResult, string result)
        {
            NotifyUi(executeResult, null, result, string.Empty);
        }

        private static void NotifyUi(ExecuteResult executeResult, ExecuteErrResult errorResult,
            string result, string err)
        {
            // adb 首次执行会自动拉起 daemon，启动提示走 stderr；先过滤这些正常提示，
            // 避免没有 adb 环境的电脑首次打开程序时把命令误判为失败。
            string meaningfulErr = FilterBenignAdbMessages(err);

            Action callback = () =>
            {
                // 错误回调返回 true 表示已自行处理，不再触发成功回调
                if (!string.IsNullOrWhiteSpace(meaningfulErr) && errorResult != null && errorResult(meaningfulErr))
                {
                    return;
                }
                if (executeResult != null) executeResult(result);
            };

            Application app = Application.Current;
            if (app == null) return;

            Dispatcher dispatcher = app.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;

            try
            {
                // BeginInvoke：调用线程不等待 UI，退出/阻塞时不会互相死等
                dispatcher.BeginInvoke(callback);
            }
            catch (Exception)
            {
                // 应用正在退出，忽略
            }
        }

        /// <summary>
        /// 通过系统shell执行命令（会显示命令行窗口）
        /// </summary>
        public static void ExecuteCommandByShell(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return;

            try
            {
                using (Process process = new Process())
                {
                    process.StartInfo.FileName = "cmd.exe";
                    process.StartInfo.UseShellExecute = true;
                    process.StartInfo.CreateNoWindow = false;
                    process.StartInfo.Arguments = $"/c \"{command}\"";
                    process.Start();
                }
            }
            catch (Exception)
            {
                Dialogs.Show("启动命令行窗口失败！", "提示", MessageBoxImage.Warning);
            }
        }

        public static bool StartExe(string exePath)
        {
            return StartExe(exePath, new List<string>());
        }

        /// <summary>
        /// 启动外部程序（支持URL，将调用默认浏览器打开）
        /// </summary>
        public static bool StartExe(string exePath, List<string> cmdArges)
        {
            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = cmdArges == null || cmdArges.Count == 0 ? "" : string.Join(" ", cmdArges),
                UseShellExecute = true
            };

            try
            {
                Process.Start(startInfo);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
