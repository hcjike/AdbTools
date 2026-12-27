using System;
using System.Collections.Generic;
using System.Windows.Threading;

namespace AdbTools.Common
{
    /// <summary>
    /// 一条正在执行的后台操作，供主界面表头状态位展示。
    /// </summary>
    internal sealed class RunningOperation
    {
        public string Title { get; set; }

        /// <summary>详细动作描述（如“正在对 Redmi K40 执行 wm density reset”）。</summary>
        public string Detail { get; set; }

        public string DeviceName { get; set; }

        /// <summary>同类互斥键：相同键的操作不允许同时执行（同一连接、同一设备的同类操作）。</summary>
        public string LockKey { get; set; }

        /// <summary>
        /// 独占键：操作会中断整台设备的连接（断开、tcpip 重启 adbd）或全部设备（AllDevicesKey）时设置。
        /// 与同设备上的一切操作互斥；为空表示只占用“同类互斥键”。
        /// </summary>
        public string ExclusiveKey { get; set; }

        public DateTime StartedAt { get; set; }

        public string ElapsedText
        {
            get
            {
                int seconds = (int)(DateTime.Now - StartedAt).TotalSeconds;
                if (seconds < 60)
                {
                    return seconds + " " + L.Get("S0654");
                }
                return (seconds / 60) + " " + L.Get("S0655") + " " + (seconds % 60) + " " + L.Get("S0654");
            }
        }
    }

    /// <summary>一条失败记录（保留最近若干条，供状态位展开查看）。</summary>
    internal sealed class OperationFailure
    {
        public string Title { get; set; }

        public string Detail { get; set; }

        /// <summary>界面展示的精简错误（首行 + 提示）。</summary>
        public string Error { get; set; }

        /// <summary>完整错误输出（右键复制用，不直接展示，避免撑高详情面板）。</summary>
        public string FullError { get; set; }

        public DateTime Time { get; set; }

        public string TimeText
        {
            get { return Time.ToString("HH:mm:ss"); }
        }
    }

    /// <summary>
    /// 后台操作的统一入口：所有用户可见的 adb 操作都从这里登记，
    /// 主界面表头的状态位只是它的一个观察者。
    ///
    /// 设计要点：
    /// 1. 引用计数 + 操作清单，并发时不会出现“先结束的关掉后结束的动画”；
    /// 2. 250ms 延迟显示，几十毫秒的快操作不闪；
    /// 3. 失败记录独立于运行状态，常驻显示直到用户展开看过；
    /// 4. 同一 LockKey 互斥，避免同一台设备上并发执行互相打断的命令。
    /// 所有成员只在 UI 线程访问（调用方均为 UI 线程或已切回 UI 线程的回调）。
    /// </summary>
    internal static class OperationHub
    {
        /// <summary>与任何设备操作都互斥的键（如“断开所有设备”）。</summary>
        public const string AllDevicesKey = "*all-devices";

        /// <summary>保留的失败记录条数。</summary>
        private const int MaxFailures = 5;

        /// <summary>状态位最短显示时长：点击后立即出现，快操作也不会一闪而过。</summary>
        private const int MinShowMs = 500;

        /// <summary>成功提示的停留时长。</summary>
        private const int SuccessHoldMs = 2000;

        /// <summary>失败文字完整显示的时长；超时后只保留一个小红点，避免右下角长期挂着红字。</summary>
        private const int FailureCompactDelayMs = 5000;

        private static readonly List<RunningOperation> _running = new List<RunningOperation>();
        private static readonly List<OperationFailure> _failures = new List<OperationFailure>();

        private static DispatcherTimer _hideTimer;
        private static DispatcherTimer _successTimer;
        private static DispatcherTimer _failureCompactTimer;
        private static bool _showSpinner;
        private static DateTime _spinnerShownAt;
        private static string _successText;

        /// <summary>运行状态或失败/成功提示发生变化时触发（UI 线程）。</summary>
        public static event EventHandler Changed;

        public static IReadOnlyList<RunningOperation> RunningOperations
        {
            get { return _running; }
        }

        public static IReadOnlyList<OperationFailure> RecentFailures
        {
            get { return _failures; }
        }

        public static int RunningCount
        {
            get { return _running.Count; }
        }

        /// <summary>未读的失败条数：展开看过之后清零。</summary>
        public static int UnreadFailureCount { get; private set; }

        /// <summary>失败提示是否仍显示完整文字：超时后只保留红点，悬停/点击仍可查看详情。</summary>
        public static bool FailuresExpanded { get; private set; }

        /// <summary>状态位是否显示旋转动画：操作一发起即为 true，结束后至少再保持片刻。</summary>
        public static bool ShowSpinner
        {
            get { return _showSpinner; }
        }

        public static string SuccessText
        {
            get { return _successText; }
        }

        /// <summary>
        /// 登记一条后台操作。返回 null 表示同键操作正在执行，调用方应提示用户稍后重试。
        /// </summary>
        /// <param name="title">短标题，如“连接设备”</param>
        /// <param name="detail">详细动作，如“正在连接 192.168.0.5:5555”</param>
        /// <param name="deviceName">设备名，可空</param>
        /// <param name="lockKey">同类互斥键，可空表示不参与同类互斥</param>
        /// <param name="exclusiveKey">独占键：断开、tcpip 等会中断设备连接的操作传设备标识，断开全部传 AllDevicesKey</param>
        public static OperationScope Begin(string title, string detail, string deviceName = null,
            string lockKey = null, string exclusiveKey = null)
        {
            if (FindConflict(lockKey, exclusiveKey) != null)
            {
                return null;
            }

            RunningOperation operation = new RunningOperation
            {
                Title = title,
                Detail = detail,
                DeviceName = deviceName,
                LockKey = lockKey,
                ExclusiveKey = exclusiveKey,
                StartedAt = DateTime.Now
            };
            // 点击后立即显示：不再等 250ms，避免“点了没反应”的错觉；
            // 快操作靠结束后的最短显示时长兜住，不会闪。
            if (_hideTimer != null)
            {
                _hideTimer.Stop();
            }
            if (_running.Count == 0)
            {
                _showSpinner = true;
                _spinnerShownAt = DateTime.Now;
            }

            _running.Add(operation);
            NotifyChanged();
            return new OperationScope(operation);
        }

        /// <summary>
        /// 清空所有失败记录（详情面板里的「清除」按钮调用）：
        /// 列表清空、未读清零，状态位随即回到空闲色。
        /// </summary>
        public static void ClearFailures()
        {
            if (_failures.Count == 0 && UnreadFailureCount == 0)
            {
                return;
            }

            _failures.Clear();
            UnreadFailureCount = 0;
            FailuresExpanded = false;

            if (_failureCompactTimer != null)
            {
                _failureCompactTimer.Stop();
            }

            NotifyChanged();
        }

        /// <summary>展开看过失败记录后调用，红点消失。</summary>
        public static void MarkFailuresRead()
        {
            if (UnreadFailureCount == 0)
            {
                return;
            }
            UnreadFailureCount = 0;
            FailuresExpanded = false;
            if (_failureCompactTimer != null)
            {
                _failureCompactTimer.Stop();
            }
            NotifyChanged();
        }

        /// <summary>结束一条操作（幂等，供 OperationScope 调用）。</summary>
        internal static void End(RunningOperation operation)
        {
            if (operation == null)
            {
                return;
            }

            if (!_running.Remove(operation))
            {
                return;
            }

            if (_running.Count == 0)
            {
                HideSpinnerAfterMinShow();
            }
            NotifyChanged();
        }

        internal static void RecordFailure(string title, string detail, string error, string fullError = null)
        {
            string normalizedTitle = string.IsNullOrEmpty(title) ? L.Get("S0656") : title;

            // 完整输出仅在复制时使用，限制长度避免异常命令把大量输出留在内存里
            const int maxFullErrorChars = 64 * 1024;
            if (!string.IsNullOrEmpty(fullError) && fullError.Length > maxFullErrorChars)
            {
                fullError = fullError.Substring(0, maxFullErrorChars) + L.Get("S0657");
            }

            // 同一条操作（同一标题 + 同一对象）反复失败只保留最新一条：
            // 例如同一个连接重试多次，列表里不会堆出多条一样的记录。
            for (int i = _failures.Count - 1; i >= 0; i--)
            {
                OperationFailure existing = _failures[i];
                if (existing.Title != normalizedTitle || existing.Detail != detail)
                {
                    continue;
                }

                existing.Error = error;
                existing.FullError = fullError;
                existing.Time = DateTime.Now;
                _failures.RemoveAt(i);
                _failures.Add(existing);   // 移到末尾，保持“最新的在最后”

                if (UnreadFailureCount == 0)
                {
                    UnreadFailureCount = 1;
                }
                FailuresExpanded = true;
                StartFailureCompactTimer();
                NotifyChanged();
                return;
            }

            _failures.Add(new OperationFailure
            {
                Title = normalizedTitle,
                Detail = detail,
                Error = error,
                FullError = fullError,
                Time = DateTime.Now
            });

            while (_failures.Count > MaxFailures)
            {
                _failures.RemoveAt(0);
            }

            UnreadFailureCount++;
            FailuresExpanded = true;
            StartFailureCompactTimer();
            NotifyChanged();
        }

        /// <summary>失败文字显示几秒后自动收成红点，避免状态栏长期占着一行红字。</summary>
        private static void StartFailureCompactTimer()
        {
            if (_failureCompactTimer == null)
            {
                _failureCompactTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(FailureCompactDelayMs) };
                _failureCompactTimer.Tick += FailureCompactTimer_Tick;
            }
            _failureCompactTimer.Stop();
            _failureCompactTimer.Start();
        }

        private static void FailureCompactTimer_Tick(object sender, EventArgs e)
        {
            _failureCompactTimer.Stop();
            if (!FailuresExpanded)
            {
                return;
            }
            FailuresExpanded = false;
            NotifyChanged();
        }

        internal static void ShowSuccess(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            _successText = text;
            if (_successTimer == null)
            {
                _successTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SuccessHoldMs) };
                _successTimer.Tick += SuccessTimer_Tick;
            }
            _successTimer.Stop();
            _successTimer.Start();
            NotifyChanged();
        }

        private static void SuccessTimer_Tick(object sender, EventArgs e)
        {
            _successTimer.Stop();
            _successText = null;
            NotifyChanged();
        }

        /// <summary>
        /// 找出与给定键冲突的运行中操作，没有则返回 null。
        /// 分三层：
        /// 1. 全局独占（断开所有设备）与任何操作互斥；
        /// 2. 独占设备（断开、tcpip 重启 adbd）与同设备上的一切操作互斥；
        /// 3. 同类互斥键相同才冲突（同一连接、同一设备的同类操作）。
        /// 只读操作（wm reset、logcat -d、adb devices）之间互不相斥，可以真正并行。
        /// </summary>
        public static RunningOperation FindConflict(string lockKey, string exclusiveKey)
        {
            bool newIsGlobal = exclusiveKey == AllDevicesKey;

            for (int i = 0; i < _running.Count; i++)
            {
                RunningOperation running = _running[i];
                string runningLock = running.LockKey;
                string runningExclusive = running.ExclusiveKey;

                // 1. 断开所有设备会断掉全部 transport，与任何正在执行的操作都冲突
                if (newIsGlobal || runningExclusive == AllDevicesKey)
                {
                    return running;
                }

                // 2. 独占设备：与同设备上的一切操作冲突（双向判断，谁先发起都一样）
                if (!string.IsNullOrEmpty(exclusiveKey) && exclusiveKey == runningExclusive)
                {
                    return running;
                }
                if (!string.IsNullOrEmpty(runningExclusive) && runningExclusive == exclusiveKey)
                {
                    return running;
                }

                // 3. 同类互斥
                if (!string.IsNullOrEmpty(lockKey) && lockKey == runningLock)
                {
                    return running;
                }
            }
            return null;
        }

        /// <summary>
        /// 已经立即显示之后，至少保持 MinShowMs 再收起，
        /// 这样几十毫秒的快操作也能让用户看到“正在执行”，而不是闪一下。
        /// </summary>
        private static void HideSpinnerAfterMinShow()
        {
            int elapsed = (int)(DateTime.Now - _spinnerShownAt).TotalMilliseconds;
            int delay = MinShowMs - elapsed;
            if (delay <= 0)
            {
                _showSpinner = false;
                return;
            }

            if (_hideTimer == null)
            {
                _hideTimer = new DispatcherTimer();
                _hideTimer.Tick += HideTimer_Tick;
            }
            _hideTimer.Interval = TimeSpan.FromMilliseconds(delay);
            _hideTimer.Stop();
            _hideTimer.Start();
        }

        private static void HideTimer_Tick(object sender, EventArgs e)
        {
            _hideTimer.Stop();
            if (_running.Count > 0)
            {
                return;
            }
            _showSpinner = false;
            NotifyChanged();
        }

        internal static void NotifyChanged()
        {
            EventHandler handler = Changed;
            if (handler != null)
            {
                handler(null, EventArgs.Empty);
            }
        }
    }

    /// <summary>
    /// 一次后台操作的作用域：成功、失败或直接释放都会把它从运行清单里移除。
    /// 回调式 API 无法用 using 包住时，可在每个回调分支里显式调用 Succeed/Fail。
    /// </summary>
    internal sealed class OperationScope : IDisposable
    {
        private readonly RunningOperation _operation;
        private bool _closed;

        internal OperationScope(RunningOperation operation)
        {
            _operation = operation;
        }

        /// <summary>更新当前详细动作（长任务分步执行时用）。</summary>
        public void Detail(string detail)
        {
            if (_closed)
            {
                return;
            }
            _operation.Detail = detail;
            OperationHub.NotifyChanged();
        }

        /// <summary>结束操作；text 非空时在状态位短暂显示成功提示。</summary>
        public void Succeed(string text = null)
        {
            if (_closed)
            {
                return;
            }
            _closed = true;
            OperationHub.End(_operation);
            OperationHub.ShowSuccess(text);
        }

        /// <summary>结束操作并记录失败；fullError 为完整原始输出，供右键复制使用。</summary>
        public void Fail(string title, string detail, string error, string fullError = null)
        {
            if (_closed)
            {
                return;
            }
            _closed = true;
            OperationHub.End(_operation);
            OperationHub.RecordFailure(title, detail, error, fullError);
        }

        /// <summary>兜底收尾：调用方漏写结果时也不会把状态位卡在“处理中”。</summary>
        public void Dispose()
        {
            if (_closed)
            {
                return;
            }
            _closed = true;
            OperationHub.End(_operation);
        }
    }
}
