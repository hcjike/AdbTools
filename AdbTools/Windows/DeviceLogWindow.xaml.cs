using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

using AdbTools;
using AdbTools.Common;

namespace AdbTools.Windows
{
    /// <summary>日志行：文本 + 按级别着色的前景色。</summary>
    public sealed class LogLine
    {
        public LogLine(string text, Brush foreground)
        {
            Text = text;
            Foreground = foreground;
        }

        public string Text { get; }
        public Brush Foreground { get; }
    }

    /// <summary>支持批量增删的 ObservableCollection；用 Reset 通知，兼容 WPF 的 ListCollectionView。</summary>
    internal sealed class RangeObservableCollection<T> : ObservableCollection<T>
    {
        public void AddRange(IEnumerable<T> items)
        {
            ApplyBatch(items, 0);
        }

        public void RemoveRange(int index, int count)
        {
            if (count <= 0) return;
            if (index < 0 || index + count > Count) throw new ArgumentOutOfRangeException(nameof(count));

            if (index == 0)
            {
                ApplyBatch(null, count);
                return;
            }

            for (int i = 0; i < count; i++) Items.RemoveAt(index);
            NotifyReset();
        }

        public void ApplyBatch(IEnumerable<T> itemsToAdd, int removeFromStart)
        {
            if (removeFromStart < 0 || removeFromStart > Count)
                throw new ArgumentOutOfRangeException(nameof(removeFromStart));

            var added = itemsToAdd == null ? new List<T>() : new List<T>(itemsToAdd);
            if (removeFromStart == 0 && added.Count == 0) return;

            for (int i = 0; i < removeFromStart; i++) Items.RemoveAt(0);
            foreach (T item in added) Items.Add(item);
            NotifyReset();
        }

        private void NotifyReset()
        {
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    /// <summary>
    /// 独立的设备日志窗口：流式读取 logcat，支持缓冲区切换、级别与关键字过滤、
    /// 暂停/继续、清空、保存到日志目录。
    /// </summary>
    public partial class DeviceLogWindow : Window
    {
        private const int MaxVisibleLines = 5000;
        private const int MaxRawLines = 20000;
        private const int MaxFrozenLines = 20000;
        private const int MaxPendingLines = 5000;
        private const int FlushBatchSize = 400;
        private const int InitialTailLines = 200;

        // 与 Android Studio logcat 对齐的级别配色（Holo 体系）
        private static readonly Brush VerboseBrush = Frozen("#FFA8A8A8");   // V 灰
        private static readonly Brush DebugBrush = Frozen("#FF33B5E5");     // D 蓝
        private static readonly Brush InfoBrush = Frozen("#FF99CC00");      // I 绿
        private static readonly Brush WarningBrush = Frozen("#FFFFBB33");   // W 橙
        private static readonly Brush ErrorBrush = Frozen("#FFFF4444");     // E 红
        private static readonly Brush AssertBrush = Frozen("#FFAA66CC");    // F/A 紫

        private static readonly Brush RunningBrush = Frozen("#FF34C38F");
        private static readonly Brush PausedBrush = Frozen("#FFF0B45A");

        private readonly string _adbPath;
        private readonly string _serial;
        private readonly string _deviceName;

        private readonly RangeObservableCollection<LogLine> _visible = new RangeObservableCollection<LogLine>();
        private readonly List<string> _raw = new List<string>();
        private readonly List<LogLine> _pending = new List<LogLine>();
        private readonly object _rawLock = new object();
        private readonly object _pendingLock = new object();
        private readonly object _processLock = new object();

        private Process _process;
        private Thread _reader;
        private volatile bool _closing;
        private bool _paused;
        private string _buffer = "main";
        private volatile int _minLevel;
        private volatile string _keyword = string.Empty;
        private volatile bool _tailDisabled;
        private bool _suppressAutoWrapEvent;
        private int _streamGeneration;

        /// <summary>状态栏临时提示（复制成功等），到期后自动恢复常规状态。</summary>
        private string _flashMessage;
        private DateTime _flashUntil;

        private DispatcherTimer _flushTimer;
        private DispatcherTimer _filterTimer;

        public DeviceLogWindow(string adbPath, string serial, string deviceName, string initialKeyword = null)
        {
            InitializeComponent();

            // 无边框窗口：统一自绘圆角/阴影/边缘缩放，最大化限制在系统工作区
            CustomWindowHelper.EnableCustomChrome(this, chromeRoot, chromeContent, titleBar,
                enableResize: true, shadowMargin: 16, cornerRadius: 10);
            CustomWindowHelper.EnableTitleBarDrag(this, titleBar);
            CustomWindowHelper.EnableMinimize(this, windowMinButton);
            CustomWindowHelper.EnableMaximize(this, windowMaxButton, maximizeIcon, restoreIcon);
            CustomWindowHelper.EnableClose(this, windowCloseButton);

            _adbPath = adbPath;
            _serial = serial;
            _deviceName = deviceName;
            Title = string.IsNullOrEmpty(deviceName) ? "设备日志" : "设备日志 - " + deviceName;

            logList.ItemsSource = _visible;

            // 自动换行：按全局配置初始化，切换时立即保存
            bool wrap = Globals.AppSettings.LOG_WRAP_LINES;
            _suppressAutoWrapEvent = true;
            autoWrapBox.IsChecked = wrap;
            _suppressAutoWrapEvent = false;
            ApplyWrap(wrap);

            InitBuffers();
            InitLevels();

            if (!string.IsNullOrEmpty(initialKeyword))
            {
                filterBox.Text = initialKeyword;
                _keyword = initialKeyword.Trim();
            }

            _flushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _flushTimer.Tick += (s, e) => FlushPending();

            _filterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _filterTimer.Tick += (s, e) =>
            {
                _filterTimer.Stop();
                _keyword = filterBox.Text.Trim();
                RebuildView();
            };
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            _flushTimer.Start();
            StartStream();
        }

        /// <summary>自动换行开关：切换行模板并持久化。</summary>
        private void AutoWrap_Changed(object sender, RoutedEventArgs e)
        {
            if (_suppressAutoWrapEvent) return;

            bool wrap = autoWrapBox.IsChecked == true;
            if (Globals.AppSettings.LOG_WRAP_LINES != wrap)
            {
                Globals.AppSettings.LOG_WRAP_LINES = wrap;
            }
            ApplyWrap(wrap);
        }

        /// <summary>重新开启自动滚动时，用最新缓存重建视图并回到底部。</summary>
        private void AutoScroll_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded || autoScrollBox.IsChecked != true) return;
            RebuildView();
        }

        /// <summary>换行开启时行宽贴合视口、禁用横向滚动条；关闭时恢复横向滚动。</summary>
        private void ApplyWrap(bool wrap)
        {
            logList.ItemTemplate = (DataTemplate)FindResource(wrap ? "LogLineWrap" : "LogLineNoWrap");
            ScrollViewer.SetHorizontalScrollBarVisibility(logList,
                wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            _closing = true;
            Interlocked.Increment(ref _streamGeneration);
            try { _flushTimer?.Stop(); } catch { }
            try { _filterTimer?.Stop(); } catch { }
            KillProcessCore();
        }

        private void InitBuffers()
        {
            AddBuffer("main", "main 主日志");
            AddBuffer("system", "system 系统");
            AddBuffer("crash", "crash 崩溃");
            AddBuffer("events", "events 事件");
            AddBuffer("all", "全部缓冲");
            bufferBox.SelectedIndex = 0;
            UpdateBufferTooltip();
        }

        private void AddBuffer(string tag, string text)
        {
            var item = new ComboBoxItem
            {
                Content = text,
                Tag = tag,
                ToolTip = GetBufferTip(tag)
            };
            // 提示文案较长，延长显示时间，避免还没看完就消失
            ToolTipService.SetShowDuration(item, 20000);
            bufferBox.Items.Add(item);
        }

        private void InitLevels()
        {
            AddLevel(0, "全部级别");
            AddLevel(1, "Debug 及以上");
            AddLevel(2, "Info 及以上");
            AddLevel(3, "Warn 及以上");
            AddLevel(4, "Error 及以上");
            levelBox.SelectedIndex = 0;
            UpdateLevelTooltip();
        }

        private void AddLevel(int level, string text)
        {
            var item = new ComboBoxItem
            {
                Content = text,
                Tag = level,
                ToolTip = GetLevelTip(level)
            };
            ToolTipService.SetShowDuration(item, 20000);
            levelBox.Items.Add(item);
        }

        /// <summary>按当前缓冲更新组合框本身的悬停说明。</summary>
        private void UpdateBufferTooltip()
        {
            ComboBoxItem item = bufferBox.SelectedItem as ComboBoxItem;
            bufferBox.ToolTip = GetBufferTip(item?.Tag as string ?? "main");
        }

        /// <summary>按当前级别更新组合框本身的悬停说明。</summary>
        private void UpdateLevelTooltip()
        {
            levelBox.ToolTip = GetLevelTip(_minLevel);
        }

        /// <summary>缓冲项的详细说明，下拉项与选中框共用。</summary>
        private static string GetBufferTip(string tag)
        {
            switch (tag)
            {
                case "system":
                    return "system（系统）：系统服务与框架层输出，排查权限、服务异常时使用";
                case "crash":
                    return "crash（崩溃）：只含崩溃堆栈，体积小，定位闪退最快";
                case "events":
                    return "events（事件）：Activity 启动、ANR、进程死亡等系统事件";
                case "all":
                    return "全部缓冲：包含 main / system / crash / events，最全但体积最大";
                default:
                    return "main（主日志）：应用与系统服务的常规输出，排查异常最常用";
            }
        }

        /// <summary>级别项的详细说明，下拉项与选中框共用。</summary>
        private static string GetLevelTip(int level)
        {
            switch (level)
            {
                case 1:
                    return "Debug 及以上：过滤 Verbose 日志，减少噪音";
                case 2:
                    return "Info 及以上：只看常规信息、警告与错误";
                case 3:
                    return "Warn 及以上：快速定位异常与失败";
                case 4:
                    return "Error 及以上：只看明确的错误与致命异常";
                default:
                    return "全部级别：Verbose / Debug / Info / Warn / Error / Fatal";
            }
        }

        private void Buffer_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded) return;

            ComboBoxItem item = bufferBox.SelectedItem as ComboBoxItem;
            string buffer = item?.Tag as string ?? "main";
            UpdateBufferTooltip();
            if (string.Equals(buffer, _buffer, StringComparison.Ordinal)) return;

            _buffer = buffer;
            ClearLocal();
            StartStream();
        }

        private void Level_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded) return;

            ComboBoxItem item = levelBox.SelectedItem as ComboBoxItem;
            _minLevel = item?.Tag is int level ? level : 0;
            UpdateLevelTooltip();
            RebuildView();
        }

        private void Filter_TextChanged(object sender, TextChangedEventArgs e)
        {
            // 构造阶段设置初始关键字时定时器还没建好，直接记录即可
            if (_filterTimer == null)
            {
                _keyword = filterBox.Text.Trim();
                return;
            }

            _filterTimer.Stop();
            _filterTimer.Start();
        }

        private void Pause_Click(object sender, RoutedEventArgs e)
        {
            _paused = !_paused;
            pauseButton.Content = _paused ? "继续" : "暂停";
            UpdateStatus();
        }

        private void Clear_Click(object sender, RoutedEventArgs e)
        {
            if (!Dialogs.Confirm(
                "将清空当前显示，并同时清除设备端「" + _buffer + "」缓冲区的日志。是否继续？",
                "清空日志", this, "清空", danger: true, icon: MessageBoxImage.Warning)) return;

            ClearLocal();
            LogCollector.ClearBuffer(_adbPath, _serial, _buffer);
            UpdateStatus("已请求清空设备端日志缓冲");
        }

        private void LogList_KeyDown(object sender, KeyEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;

            if (e.Key == Key.C)
            {
                CopyLines(false);
                e.Handled = true;
            }
            else if (e.Key == Key.A)
            {
                logList.SelectAll();
                e.Handled = true;
            }
        }

        /// <summary>
        /// 复制日志：all 为 true 时复制当前显示的全部行；
        /// 否则复制选中行，未选中任何行时等同于复制全部。
        /// </summary>
        private void CopyLines(bool all)
        {
            StringBuilder builder = new StringBuilder();
            int count = 0;

            if (all || logList.SelectedItems.Count == 0)
            {
                foreach (LogLine line in _visible)
                {
                    builder.AppendLine(line.Text);
                    count++;
                }
            }
            else
            {
                // 按显示顺序复制，避免跟随点击顺序打乱日志
                var selected = new HashSet<LogLine>();
                foreach (object item in logList.SelectedItems)
                {
                    LogLine line = item as LogLine;
                    if (line != null) selected.Add(line);
                }

                foreach (LogLine line in _visible)
                {
                    if (!selected.Contains(line)) continue;
                    builder.AppendLine(line.Text);
                    count++;
                }
            }

            if (count == 0) return;

            try
            {
                Clipboard.SetText(builder.ToString());
                Flash("已复制 " + count + " 行到剪贴板");
            }
            catch (Exception ex)
            {
                Dialogs.Show("复制失败：" + ex.Message, "错误", MessageBoxImage.Error, this);
            }
        }

        /// <summary>在状态栏短暂显示一条提示，2 秒后恢复常规状态。</summary>
        private void Flash(string message)
        {
            _flashMessage = message;
            _flashUntil = DateTime.UtcNow.AddSeconds(2);
            UpdateStatus();
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string dir = LogCollector.GetDeviceLogDirectory(_deviceName);
                string name = "logcat-" + _buffer + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt";
                string path = Path.Combine(dir, name);

                StringBuilder sb = new StringBuilder();
                sb.AppendLine("AdbTools " + App.Version);
                sb.AppendLine("抓取时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendLine("设备名称：" + _deviceName);
                sb.AppendLine("序列号：" + _serial);
                sb.AppendLine("缓冲：" + _buffer);
                sb.AppendLine("关键字：" + (_keyword.Length > 0 ? _keyword : "-"));
                sb.AppendLine(new string('-', 60));
                foreach (LogLine line in _visible)
                {
                    sb.AppendLine(line.Text);
                }

                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));

                if (Dialogs.Confirm(
                    "已保存到：\r\n" + path + "\r\n是否打开所在文件夹？",
                    "保存成功", this, "打开", icon: MessageBoxImage.Information))
                {
                    Process.Start("explorer.exe", "/select,\"" + path + "\"");
                }
            }
            catch (Exception ex)
            {
                Dialogs.Show("保存失败：" + ex.Message, "错误", MessageBoxImage.Error, this);
            }
        }

        private void OpenDir_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start("explorer.exe", LogCollector.GetDeviceLogDirectory(_deviceName));
            }
            catch (Exception ex)
            {
                Dialogs.Show("打开目录失败：" + ex.Message, "错误", MessageBoxImage.Error, this);
            }
        }

        private void Restart_Click(object sender, RoutedEventArgs e)
        {
            ClearLocal();
            StartStream();
        }

        private void StartStream()
        {
            // 立即作废旧流，避免旧读取线程继续写缓存；真正启动放到后台线程。
            int generation = Interlocked.Increment(ref _streamGeneration);
            ThreadPool.QueueUserWorkItem(_ => StartStreamCore(generation));
        }

        private void StartStreamCore(int generation)
        {
            KillProcessCore();
            if (_closing || generation != _streamGeneration) return;

            bool useTail = !_tailDisabled;
            string arguments = "-s " + Globals.QuoteSerial(_serial)
                + " logcat -b " + _buffer
                + (useTail ? " -T " + InitialTailLines : string.Empty)
                + " -v threadtime";

            var psi = new ProcessStartInfo(_adbPath, arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            Process process = new Process { StartInfo = psi };
            var stderr = new StringBuilder();
            var stderrLock = new object();
            process.ErrorDataReceived += (s, e) =>
            {
                if (string.IsNullOrEmpty(e.Data)) return;
                lock (stderrLock) stderr.AppendLine(e.Data);
                AddLine("[adb] " + e.Data);
            };

            try
            {
                process.Start();
                process.BeginErrorReadLine();
            }
            catch (Exception ex)
            {
                UpdateStatusOnUi("启动日志流失败：" + ex.Message);
                try { process.Dispose(); } catch { }
                return;
            }

            lock (_processLock)
            {
                if (_closing || generation != _streamGeneration)
                {
                    TryTerminateProcess(process);
                    return;
                }
                _process = process;
            }
            UpdateStatusOnUi("日志流已启动");

            _reader = new Thread(() => ReaderLoop(process, generation, useTail, stderr, stderrLock))
            {
                IsBackground = true,
                Name = "device-logcat"
            };
            _reader.Start();
        }

        private void ReaderLoop(Process process, int generation, bool useTail,
            StringBuilder stderr, object stderrLock)
        {
            try
            {
                string line;
                while (!_closing && generation == _streamGeneration
                    && (line = process.StandardOutput.ReadLine()) != null)
                {
                    AddLine(line);
                }
            }
            catch
            {
                // 关闭窗口/重连时进程被结束，读取会抛异常，属正常退出
            }

            if (_closing || generation != _streamGeneration) return;

            if (useTail && !_tailDisabled)
            {
                string errorText;
                lock (stderrLock) errorText = stderr.ToString();
                if (IsUnsupportedTailOption(errorText))
                {
                    _tailDisabled = true;
                    UpdateStatusOnUi("设备 logcat 不支持 -T，已切换到兼容模式");
                    StartStream();
                    return;
                }
            }

            UpdateStatusOnUi("日志流已结束，设备可能已断开，可点「重连」");
        }

        private static bool IsUnsupportedTailOption(string stderr)
        {
            if (string.IsNullOrEmpty(stderr)) return false;
            return stderr.IndexOf("unrecognized option", StringComparison.OrdinalIgnoreCase) >= 0
                || stderr.IndexOf("unknown option", StringComparison.OrdinalIgnoreCase) >= 0
                || stderr.IndexOf("invalid option", StringComparison.OrdinalIgnoreCase) >= 0
                || stderr.IndexOf("bad option", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void KillProcessCore()
        {
            Process process;
            lock (_processLock)
            {
                process = _process;
                _process = null;
            }
            if (process != null) TryTerminateProcess(process);
        }

        private static void TryTerminateProcess(Process process)
        {
            try { if (!process.HasExited) process.Kill(); } catch { }
            try { process.Dispose(); } catch { }
        }

        private void UpdateStatusOnUi(string hint = null)
        {
            if (_closing) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_closing) UpdateStatus(hint);
                }));
            }
            catch { }
        }

        private void AddLine(string line)
        {
            if (string.IsNullOrEmpty(line)) return;

            lock (_rawLock)
            {
                _raw.Add(line);
                if (_raw.Count > MaxRawLines) _raw.RemoveRange(0, _raw.Count - MaxRawLines);
            }

            int level = GetLevel(line);
            if (!Matches(line, level)) return;

            LogLine item = new LogLine(line, BrushForLevel(level, line));
            lock (_pendingLock)
            {
                _pending.Add(item);
                if (_pending.Count > MaxPendingLines)
                    _pending.RemoveRange(0, _pending.Count - MaxPendingLines);
            }
        }

        private bool Matches(string line, int level)
        {
            if (level < _minLevel) return false;
            if (_keyword.Length > 0
                && line.IndexOf(_keyword, StringComparison.OrdinalIgnoreCase) < 0) return false;
            return true;
        }

        private static Brush BrushForLevel(int level, string line)
        {
            if (line.StartsWith("[adb]", StringComparison.Ordinal)) return ErrorBrush;
            // 缓冲区分隔行（--------- beginning of main）用灰色，不抢眼
            if (line.StartsWith("---------", StringComparison.Ordinal)) return VerboseBrush;

            switch (level)
            {
                case 0:
                    return VerboseBrush;
                case 1:
                    return DebugBrush;
                case 3:
                    return WarningBrush;
                case 4:
                    return ErrorBrush;
                case 5:
                    return AssertBrush;
                default:
                    return InfoBrush;
            }
        }

        private static Brush Frozen(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        /// <summary>
        /// 从 threadtime 行中取日志级别：日期 时间 PID TID 级别 ...
        /// 取不到（如 "--------- beginning of main"）时按 I 处理。
        /// </summary>
        private static int GetLevel(string line)
        {
            int token = 0;
            int i = 0;
            while (i < line.Length)
            {
                while (i < line.Length && line[i] == ' ') i++;
                if (i >= line.Length) break;

                int start = i;
                while (i < line.Length && line[i] != ' ') i++;
                token++;

                if (token == 5)
                {
                    switch (char.ToUpperInvariant(line[start]))
                    {
                        case 'V': return 0;
                        case 'D': return 1;
                        case 'I': return 2;
                        case 'W': return 3;
                        case 'E': return 4;
                        case 'F': return 5;
                        case 'A': return 5;
                        default: return 2;
                    }
                }
            }
            // 无级别行（堆栈续行等）按 Info 处理，保证开启级别过滤后仍能看到堆栈内容
            return 2;
        }

        private void FlushPending()
        {
            if (_paused) return;

            bool follow = autoScrollBox.IsChecked == true;
            int limit = follow ? MaxVisibleLines : MaxFrozenLines;

            LogLine[] lines;
            lock (_pendingLock)
            {
                if (_pending.Count == 0) return;

                // 关闭自动滚动后不再从顶部裁剪，避免当前阅读位置漂移；到上限才暂停追加。
                if (!follow && _visible.Count >= limit)
                {
                    UpdateStatus();
                    return;
                }

                int take = Math.Min(_pending.Count, FlushBatchSize);
                if (!follow) take = Math.Min(take, limit - _visible.Count);
                lines = new LogLine[take];
                _pending.CopyTo(0, lines, 0, take);
                _pending.RemoveRange(0, take);
            }

            if (follow)
            {
                int excess = Math.Max(0, _visible.Count + lines.Length - MaxVisibleLines);
                _visible.ApplyBatch(lines, excess);
            }
            else
            {
                // 正常 Add 不会重建虚拟面板，能保持当前滚动位置；Reset 会带来轻微抖动。
                foreach (LogLine line in lines) _visible.Add(line);
            }

            UpdateStatus();
            if (follow) ScrollToBottom();
        }

        private void RebuildView()
        {
            lock (_pendingLock) _pending.Clear();

            string[] snapshot;
            lock (_rawLock) snapshot = _raw.ToArray();

            var rebuilt = new List<LogLine>();
            int start = Math.Max(0, snapshot.Length - MaxVisibleLines);
            for (int i = start; i < snapshot.Length; i++)
            {
                int level = GetLevel(snapshot[i]);
                if (Matches(snapshot[i], level))
                {
                    rebuilt.Add(new LogLine(snapshot[i], BrushForLevel(level, snapshot[i])));
                }
            }

            _visible.ApplyBatch(rebuilt, _visible.Count);

            UpdateStatus();
            ScrollToBottom();
        }

        /// <summary>
        /// 只纵向滚动到底部：ScrollIntoView 会连带把横向偏移一起拉走，
        /// 导致长行日志的横向滚动条看起来位置异常。
        /// </summary>
        private void ScrollToBottom()
        {
            if (_closing || autoScrollBox.IsChecked != true) return;

            // Reset 通知会让列表在后续布局阶段重建，立即读 ScrollableHeight 拿到的是旧值。
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_closing || autoScrollBox.IsChecked != true) return;

                logList.UpdateLayout();
                ScrollViewer viewer = FindScrollViewer(logList);
                if (viewer != null)
                {
                    viewer.ScrollToVerticalOffset(viewer.ScrollableHeight);
                }
            }), DispatcherPriority.Background);
        }

        private static ScrollViewer FindScrollViewer(DependencyObject parent)
        {
            if (parent == null) return null;

            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                ScrollViewer viewer = child as ScrollViewer;
                if (viewer != null) return viewer;

                ScrollViewer nested = FindScrollViewer(child);
                if (nested != null) return nested;
            }
            return null;
        }

        private void ClearLocal()
        {
            lock (_rawLock) _raw.Clear();
            lock (_pendingLock) _pending.Clear();
            _visible.Clear();
            UpdateStatus();
        }

        private void UpdateStatus(string hint = null)
        {
            int rawCount;
            lock (_rawLock) rawCount = _raw.Count;

            statusDot.Fill = _paused
                ? PausedBrush
                : (hint != null && hint.IndexOf("结束", StringComparison.Ordinal) >= 0
                    ? ErrorBrush
                    : RunningBrush);

            string text = hint ??
                ("缓冲 " + _buffer + "    共接收 " + rawCount + " 行，显示 " + _visible.Count + " 行");
            if (hint == null && _paused) text += "（已暂停）";

            if (hint == null)
            {
                if (_flashMessage != null && DateTime.UtcNow < _flashUntil)
                {
                    text = _flashMessage + "    " + text;
                }
                else
                {
                    _flashMessage = null;
                }
            }

            statusText.Text = text;
        }
    }
}
