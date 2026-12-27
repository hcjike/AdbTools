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
            var worker = new Thread(() => RunCommands(commands, executeResult, errorResult, null, timeout,
                CancellationToken.None))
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
            ExecuteCommandStreamingAsync(commands, chunkResult, executeResult, errorResult, timeout,
                CancellationToken.None);
        }

        /// <summary>
        /// 流式执行的取消版本：cancelToken 触发后会结束整棵进程树并提前返回，
        /// 供命令台的停止按钮与窗口关闭使用。
        /// </summary>
        public static void ExecuteCommandStreamingAsync(string[] commands, ExecuteChunkResult chunkResult,
            ExecuteResult executeResult, ExecuteErrResult errorResult, int timeout, CancellationToken cancelToken)
        {
            if (commands == null || commands.Length == 0)
            {
                NotifyUi(executeResult, string.Empty);
                return;
            }
            if (timeout <= 0) timeout = DefaultTimeoutSeconds;

            var worker = new Thread(() => RunCommands(commands, executeResult, errorResult, chunkResult, timeout,
                cancelToken))
            {
                IsBackground = true,
                Name = "cmd-executor"
            };
            worker.Start();
        }

        /// <summary>在后台线程执行命令并回传结果。</summary>
        private static void RunCommands(string[] commands, ExecuteResult executeResult,
            ExecuteErrResult errorResult, ExecuteChunkResult chunkResult, int timeout,
            CancellationToken cancelToken)
        {
            string ret = string.Empty;
            string err = string.Empty;
            bool timedOut = false;
            bool canceled = false;

            try
            {
                using (Process process = new Process())
                {
                    process.StartInfo = new ProcessStartInfo
                    {
                        FileName = "cmd.exe",
                        // /d 跳过注册表里的 AutoRun，/q 关闭命令回显：
                        // 回显行按系统代码页输出，与 UTF-8 解码不一致，既会污染命令台，
                        // 也会让 adb devices 的结果里混进命令行本身，把设备数算多。
                        Arguments = "/d /q",
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                        // 输出不交给 StreamReader 固定编码解码，见下方按字节逐行解码的说明
                    };

                    // 边执行边读取输出：先 WaitForExit 再 ReadToEnd 会在输出超过管道缓冲区
                    //（约 4KB）时死锁，例如 pm list packages / dumpsys 这类大输出会一直卡到超时。
                    // 这里直接从字节流读，避免固定编码带来的乱码（adb 的设备侧输出是 UTF-8，
                    // 本机路径却是系统 ANSI 字节，同一路输出里混着两种编码）。
                    var stdout = new StringBuilder();
                    var stderr = new StringBuilder();
                    var pump = new ChunkPump(chunkResult);
                    // 推给界面的字符总量上限：后台缓冲已受 MaxOutputChars 约束，
                    // 但流式推送此前没有上限，海量输出会把 UI 消息队列淹没
                    long pushedChars = 0;
                    // cmd.exe 的横幅与提示符按系统代码页输出，与 UTF-8 解码不一致，也不属于命令结果：
                    // 横幅整行丢弃，提示符会与紧随其后的输出粘在同一行，由过滤器剥掉前缀
                    var outputFilter = new CmdOutputFilter(commands);

                    process.Start();

                    Thread stdoutReader = StartLineReader(process.StandardOutput.BaseStream, line =>
                    {
                        string filtered = outputFilter.Filter(line);
                        if (filtered == null) return;

                        AppendLine(stdout, filtered);
                        if (pushedChars < MaxOutputChars)
                        {
                            pushedChars += filtered.Length + 1;
                            pump.Push(filtered);
                        }
                    });
                    Thread stderrReader = StartLineReader(process.StandardError.BaseStream,
                        line => AppendLine(stderr, line));

                    // 命令走管道写入，cmd 用系统 ANSI 代码页解析这些字节：写出时必须用同一代码页，
                    // 否则像 D:\Program Files\Adb连接工具\adb.exe 这样的中文路径会被解坏，
                    // 表现为 cmd 报"系统找不到指定的路径"或 adb 收到乱码参数。
                    // .NET 4.6.2 的 ProcessStartInfo 不能指定 StandardInputEncoding，只能自己包一层。
                    StreamWriter stdin = null;
                    try
                    {
                        stdin = new StreamWriter(process.StandardInput.BaseStream, Encoding.Default)
                        {
                            AutoFlush = true
                        };

                        bool wroteAny = false;
                        foreach (string command in commands)
                        {
                            if (string.IsNullOrWhiteSpace(command)) continue;

                            // 只在多条命令之间等待（如 adb pair 需要先进入配对码输入状态）；
                            // 单条命令与最后一条后面不再 sleep，省掉固定的 50ms 延迟
                            if (wroteAny) Thread.Sleep(COMMAND_INTERVAL_MS);
                            stdin.WriteLine(command);
                            wroteAny = true;
                        }

                        stdin.WriteLine("exit");
                        // 写完 exit 立刻关闭输入流：cmd 读到 EOF 后会退出，
                        // 单条命令调用依赖这一点结束进程，不要改成只依赖 exit。
                        stdin.Close();
                    }
                    catch (Exception)
                    {
                        // 命令自身提前退出（例如命令里带了 exit）时写入会失败，不影响结果读取
                    }
                    finally
                    {
                        // 写入失败时也要把 EOF 送出去，否则 cmd 会一直等输入直到超时
                        try { if (stdin != null) stdin.Close(); } catch { }
                    }

                    // 轮询等待退出：既能响应取消，也保留超时兜底
                    const int pollMs = 150;
                    int elapsedMs = 0;
                    int timeoutMs = timeout * 1000;
                    while (true)
                    {
                        int remaining = timeoutMs - elapsedMs;
                        if (remaining <= 0)
                        {
                            timedOut = true;
                            KillProcessTree(process);
                            break;
                        }

                        int step = Math.Min(pollMs, remaining);
                        if (process.WaitForExit(step))
                        {
                            break;
                        }
                        elapsedMs += step;

                        if (cancelToken.IsCancellationRequested)
                        {
                            canceled = true;
                            KillProcessTree(process);
                            break;
                        }
                    }

                    // 进程退出后管道随之关闭，读线程读到 EOF 自行结束；等它们收完再汇总
                    JoinReader(stdoutReader);
                    JoinReader(stderrReader);
                    // 收尾时把缓冲区里剩下的行推出去，保证流式回调拿到最后一段
                    pump.Flush();

                    ret = stdout.ToString();
                    err = stderr.ToString();
                }
            }
            catch (Exception ex)
            {
                err = L.Get("S0647") + ex.Message;
            }

            if (canceled)
            {
                string cancelMessage = L.Get("S0648");
                err = string.IsNullOrWhiteSpace(err)
                    ? cancelMessage
                    : err.TrimEnd() + Environment.NewLine + cancelMessage;
            }
            else if (timedOut)
            {
                // 超时会让调用方拿到半截输出，必须显式告知，避免被当成成功
                string timeoutMessage = L.Get("S0649") + timeout + " " + L.Get("S0650");
                err = string.IsNullOrWhiteSpace(err)
                    ? timeoutMessage
                    : err.TrimEnd() + Environment.NewLine + timeoutMessage;
            }

            NotifyUi(executeResult, errorResult, ret, err);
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
        /// 过滤 cmd.exe 自带的启动噪声：系统横幅、版权行与提示符，外加兜底的命令回显。
        /// 命令回显已由 /q 关闭；横幅与提示符按系统代码页输出，与 UTF-8 解码不一致，
        /// 而且不属于命令本身的结果。只在匹配到明确特征时丢弃，命令的真实输出原样保留。
        /// </summary>
        private sealed class CmdOutputFilter
        {
            private readonly HashSet<string> _commands =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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

                // cmd 的提示符不换行，会粘在紧跟其后的第一条输出前面，
                // 先剥掉提示符前缀，剩下的才是命令真正输出的内容
                string body;
                if (TryStripPrompt(text, out body)) text = body;
                if (text.Length == 0) return null;

                if (IsBannerLine(text)) return null;

                // 回显（旧系统里 /q 未生效时可能出现）与收尾的 exit 一并丢弃
                if (_commands.Contains(text)) return null;

                return text;
            }

            private static bool IsBannerLine(string text)
            {
                return text.StartsWith("Microsoft Windows [", StringComparison.OrdinalIgnoreCase)
                    || text.StartsWith("(c) Microsoft", StringComparison.OrdinalIgnoreCase);
            }

            /// <summary>
            /// 剥离形如 C:\path&gt; 或 C:\path&gt;adb devices 的提示符前缀。
            /// 只认盘符开头且带 &gt; 的行首，避免误伤输出里正常含 &gt; 的文本。
            /// </summary>
            private static bool TryStripPrompt(string text, out string rest)
            {
                rest = text;

                if (text.Length < 3) return false;
                if (!char.IsLetter(text[0]) || text[1] != ':') return false;

                int gt = text.IndexOf('>');
                if (gt <= 1) return false;

                rest = text.Substring(gt + 1).Trim();
                return true;
            }
        }

        /// <summary>追加一行输出，超过上限后停止累积，避免异常命令把内存吃满。</summary>
        private static void AppendLine(StringBuilder builder, string line)
        {
            if (line == null) return;
            if (builder.Length >= MaxOutputChars) return;
            builder.AppendLine(line);
        }

        /// <summary>读取输出时用于识别非法 UTF-8 序列：遇到就说明这行是系统 ANSI 字节。</summary>
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        /// <summary>系统 ANSI 编码，用来还原 adb 输出的本机路径、cmd 自带的中文提示。</summary>
        private static readonly Encoding SystemAnsi = Encoding.Default;

        /// <summary>
        /// 从输出流按行读取：按字节切行再逐行解码，一行一个回调。
        /// 输出能超过管道缓冲区，必须边读边处理，不能等进程结束再读。
        /// </summary>
        private static Thread StartLineReader(Stream stream, Action<string> onLine)
        {
            Thread reader = new Thread(() =>
            {
                byte[] buffer = new byte[8192];
                MemoryStream pending = new MemoryStream();

                try
                {
                    int read;
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        int start = 0;
                        for (int i = 0; i < read; i++)
                        {
                            if (buffer[i] != (byte)'\n') continue;

                            pending.Write(buffer, start, i - start);
                            start = i + 1;

                            string line = DecodeLine(pending);
                            if (line != null) onLine(line);
                            pending.SetLength(0);
                        }

                        if (start < read) pending.Write(buffer, start, read - start);
                    }

                    // 最后一行可能没有换行符
                    string tail = DecodeLine(pending);
                    if (tail != null) onLine(tail);
                }
                catch (Exception)
                {
                    // 进程被强杀时管道会先断开，读失败属于正常收尾
                }
                finally
                {
                    try { pending.Dispose(); } catch { }
                    try { stream.Dispose(); } catch { }
                }
            })
            {
                IsBackground = true,
                Name = "cmd-output-reader"
            };

            reader.Start();
            return reader;
        }

        /// <summary>
        /// 逐行解码：先按 UTF-8 严格解码，失败说明这行是系统 ANSI 字节
        ///（adb 打印本机路径、cmd 自带中文提示都是这种），退回 ANSI 解码。
        /// 返回 null 表示空行。
        /// </summary>
        private static string DecodeLine(MemoryStream pending)
        {
            int length = (int)pending.Length;
            if (length == 0) return null;

            byte[] bytes = pending.GetBuffer();
            if (bytes[length - 1] == (byte)'\r') length--;
            if (length == 0) return null;

            try
            {
                return StrictUtf8.GetString(bytes, 0, length);
            }
            catch (DecoderFallbackException)
            {
                return SystemAnsi.GetString(bytes, 0, length);
            }
        }

        /// <summary>等读线程把管道里的剩余数据读完；被强杀的进程可能迟迟不关管道，最多等一小会儿。</summary>
        private static void JoinReader(Thread reader)
        {
            if (reader == null) return;

            try
            {
                if (!reader.Join(KillWaitMs)) reader.Interrupt();
            }
            catch
            {
                // 线程已结束等异常，忽略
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
                Dialogs.Show(L.Get("S1009"), L.Get("S0007"), MessageBoxImage.Warning);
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
