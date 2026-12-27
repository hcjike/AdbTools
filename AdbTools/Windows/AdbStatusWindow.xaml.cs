using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

using AdbTools.Common;

namespace AdbTools.Windows
{
    /// <summary>状态面板里的一行：标题、值、补充说明与值的颜色。</summary>
    public sealed class AdbStatusRow
    {
        public string Label { get; set; }
        public string Value { get; set; }
        public string Note { get; set; }
        public Brush ValueBrush { get; set; }

        public bool HasNote
        {
            get { return !string.IsNullOrWhiteSpace(Note); }
        }
    }

    /// <summary>
    /// adb 服务状态：把「内置 adb 版本、后台服务是否在跑、5037 端口占用、已连接设备、
    /// 系统 PATH 里的 adb 是否冲突」集中在一页，出连接问题时先看这里，
    /// 不用自己去敲 adb version、tasklist 与 netstat。
    /// </summary>
    public partial class AdbStatusWindow : Window
    {
        private static readonly Brush OkBrush = CreateBrush(0x04, 0x78, 0x57);
        private static readonly Brush WarnBrush = CreateBrush(0xB4, 0x53, 0x09);
        private static readonly Brush ErrorBrush = CreateBrush(0xDC, 0x26, 0x26);
        private static readonly Brush NormalBrush = CreateBrush(0x1F, 0x29, 0x37);

        /// <summary>拼接 adb 命令用，保留调用方传入的外层引号。</summary>
        private readonly string _adbPath;

        /// <summary>展示与路径比较用，去掉外层引号。</summary>
        private readonly string _adbPathDisplay;

        private readonly ObservableCollection<AdbStatusRow> _rows = new ObservableCollection<AdbStatusRow>();
        private bool _busy;

        private string _versionText = string.Empty;
        private string _versionNote = string.Empty;
        private string _processText = string.Empty;
        private string _processNote = string.Empty;
        private string _portText = string.Empty;
        private string _portNote = string.Empty;
        private string _devicesText = string.Empty;
        private string _devicesNote = string.Empty;
        private string _systemAdbText = string.Empty;
        private string _systemAdbNote = string.Empty;

        private static AdbStatusWindow _openWindow;

        public AdbStatusWindow(string adbPath)
        {
            InitializeComponent();

            _adbPath = string.IsNullOrWhiteSpace(adbPath) ? "adb.exe" : adbPath;
            _adbPathDisplay = TrimOuterQuotes(_adbPath);
            statusList.ItemsSource = _rows;
        }

        /// <summary>全局只保留一个状态窗口，重复打开带到前台并刷新。</summary>
        public static void ShowSingle(AdbStatusWindow window)
        {
            if (window == null) return;

            if (_openWindow != null && _openWindow.IsVisible)
            {
                if (_openWindow.WindowState == WindowState.Minimized)
                {
                    _openWindow.WindowState = WindowState.Normal;
                }
                _openWindow.Activate();
                _openWindow.Topmost = true;
                _openWindow.Topmost = false;
                _openWindow.Focus();
                _openWindow.LoadAsync();
                return;
            }

            _openWindow = window;
            window.Closed += (s, e) =>
            {
                if (ReferenceEquals(_openWindow, window)) _openWindow = null;
            };
            window.Show();
        }

        public static void CloseOpen()
        {
            if (_openWindow == null) return;

            try { _openWindow.Close(); } catch { }
            _openWindow = null;
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            LoadAsync();
        }

        /// <summary>顺序读取四项状态：版本 → 设备 → 进程 → 端口 → 系统 adb。</summary>
        private void LoadAsync()
        {
            if (_busy) return;

            _busy = true;
            refreshButton.IsEnabled = false;
            restartButton.IsEnabled = false;
            updatedText.Text = string.Empty;
            SetStatus(L.Get("S0837"), NormalBrush);
            ShowPlaceholder();

            Run(_adbPath + " version",
                result =>
                {
                    string[] lines = SplitLines(result);
                    string first = lines.Length > 0 ? lines[0].Trim() : L.Get("S0838");
                    string version = string.Empty;
                    foreach (string line in lines)
                    {
                        if (line.TrimStart().StartsWith("Version ", StringComparison.OrdinalIgnoreCase))
                        {
                            version = line.Trim();
                            break;
                        }
                    }

                    _versionText = string.IsNullOrEmpty(version) ? first : first + Environment.NewLine + version;
                    _versionNote = L.Get("S1665");
                    LoadDevices();
                },
                err =>
                {
                    _versionText = L.Get("S1666");
                    _versionNote = FirstLine(err);
                    LoadDevices();
                });
        }

        private void LoadDevices()
        {
            Run(_adbPath + " devices -l",
                result =>
                {
                    List<string[]> devices = new List<string[]>();
                    foreach (string raw in SplitLines(result))
                    {
                        string serial;
                        string state;
                        if (!TryParseDeviceLine(raw, out serial, out state)) continue;
                        devices.Add(new[] { serial, state });
                    }

                    if (devices.Count == 0)
                    {
                        _devicesText = L.Get("S1667");
                        _devicesNote = L.Get("S1668");
                    }
                    else
                    {
                        _devicesText = devices.Count + " " + L.Get("S1669");
                        StringBuilder note = new StringBuilder();
                        int limit = Math.Min(devices.Count, 5);
                        for (int i = 0; i < limit; i++)
                        {
                            if (note.Length > 0) note.Append("；");
                            note.Append(devices[i][0]).Append("（").Append(devices[i][1]).Append("）");
                        }
                        if (devices.Count > limit) note.Append(" " + L.Get("S1670"));
                        _devicesNote = note.ToString();
                    }

                    LoadProcesses();
                },
                err =>
                {
                    _devicesText = L.Get("S1671");
                    _devicesNote = FirstLine(err);
                    LoadProcesses();
                });
        }

        /// <summary>
        /// adb devices -l 的代表性状态词；只有「序列号 + 状态」这种结构才算一台设备，
        /// 避免命令行回显、错误提示之类的噪声被算进连接数。
        /// </summary>
        private static readonly HashSet<string> DeviceStates = new HashSet<string>(
            new[]
            {
                "device", "offline", "unauthorized", "authorizing", "connecting",
                "recovery", "sideload", "bootloader", "host", "rescue", "no", "unknown"
            },
            StringComparer.OrdinalIgnoreCase);

        /// <summary>解析一行 devices 输出，成功时给出序列号与状态（-l 的附加字段忽略）。</summary>
        private static bool TryParseDeviceLine(string line, out string serial, out string state)
        {
            serial = null;
            state = null;

            string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return false;

            string candidate = parts[0];
            // 序列号不含引号、盘符与目录分隔符；回显里的 adb.exe 路径全都带，
            // 即便代码页不一致导致文本对不上，也不会被当成设备
            if (candidate.IndexOf('"') >= 0 || candidate.IndexOf('\\') >= 0
                || candidate.IndexOf('>') >= 0 || candidate.IndexOf(':') == 1)
            {
                return false;
            }

            if (!DeviceStates.Contains(parts[1])) return false;

            serial = candidate;
            state = parts[1];
            return true;
        }

        private void LoadProcesses()
        {
            // 任务计划里没有 adb 进程时 tasklist 会以非零码退出并输出提示，这里按 0 处理
            Run("tasklist /FI \"IMAGENAME eq adb.exe\" /FO CSV /NH",
                result =>
                {
                    int count = 0;
                    foreach (string raw in SplitLines(result))
                    {
                        string line = raw.Trim();
                        if (line.StartsWith("\"adb.exe\"", StringComparison.OrdinalIgnoreCase)) count++;
                    }

                    _processText = count == 0 ? L.Get("S1672") : count + " " + L.Get("S1673");
                    _processNote = count == 0
                        ? L.Get("S1674")
                        : L.Get("S1675");
                    LoadPort(count);
                },
                err =>
                {
                    _processText = L.Get("S1672");
                    _processNote = L.Get("S2564");
                    LoadPort(0);
                });
        }

        private void LoadPort(int processCount)
        {
            Run("netstat -ano | findstr \":5037\"",
                result =>
                {
                    string pid = null;
                    foreach (string raw in SplitLines(result))
                    {
                        string line = raw.Trim();
                        if (line.IndexOf("LISTENING", StringComparison.OrdinalIgnoreCase) < 0) continue;

                        string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length > 0) pid = parts[parts.Length - 1];
                        break;
                    }

                    if (string.IsNullOrEmpty(pid))
                    {
                        _portText = L.Get("S1676");
                        _portNote = processCount > 0
                            ? L.Get("S1677")
                            : L.Get("S1678");
                    }
                    else
                    {
                        _portText = L.Get("S1679") + " " + pid + "）";
                        _portNote = L.Get("S1680");
                    }

                    LoadSystemAdb();
                },
                err =>
                {
                    // findstr 找不到匹配时以非零码退出，属于正常的「没有监听记录」
                    _portText = L.Get("S1676");
                    _portNote = L.Get("S1681");
                    LoadSystemAdb();
                });
        }

        private void LoadSystemAdb()
        {
            Run("where adb",
                result =>
                {
                    string first = null;
                    foreach (string raw in SplitLines(result))
                    {
                        string line = raw.Trim();
                        if (line.Length == 0) continue;
                        first = line;
                        break;
                    }

                    if (string.IsNullOrEmpty(first))
                    {
                        _systemAdbText = L.Get("S1682");
                        _systemAdbNote = L.Get("S1683");
                    }
                    else
                    {
                        _systemAdbText = TrimOuterQuotes(first);
                        _systemAdbNote = SamePath(first, _adbPathDisplay)
                            ? L.Get("S1684")
                            : L.Get("S1685");
                    }

                    FinishLoad();
                },
                err =>
                {
                    _systemAdbText = L.Get("S1682");
                    _systemAdbNote = L.Get("S1683");
                    FinishLoad();
                });
        }

        private void FinishLoad()
        {
            _busy = false;
            refreshButton.IsEnabled = true;
            restartButton.IsEnabled = true;

            _rows.Clear();
            _rows.Add(Row(L.Get("S1686"), _adbPathDisplay, _versionNote, NormalBrush));
            _rows.Add(Row(L.Get("S0206"), _versionText, null, NormalBrush));
            _rows.Add(Row(L.Get("S1687"), _processText, _processNote,
                _processText.StartsWith("0", StringComparison.Ordinal) ? WarnBrush : OkBrush));
            _rows.Add(Row(L.Get("S1688"), _portText, _portNote,
                _portText.StartsWith("正在监听", StringComparison.Ordinal) ? OkBrush : WarnBrush));
            _rows.Add(Row(L.Get("S1689"), _devicesText, _devicesNote,
                _devicesText.StartsWith("未发现", StringComparison.Ordinal) ? WarnBrush : OkBrush));
            _rows.Add(Row(L.Get("S1690"), _systemAdbText, _systemAdbNote, NormalBrush));

            updatedText.Text = L.Get("S1691") + " " + DateTime.Now.ToString("HH:mm:ss");
            SetStatus(L.Get("S1692"), NormalBrush);
        }

        private static AdbStatusRow Row(string label, string value, string note, Brush brush)
        {
            return new AdbStatusRow
            {
                Label = label,
                Value = string.IsNullOrWhiteSpace(value) ? "—" : value.Trim(),
                Note = note,
                ValueBrush = brush ?? NormalBrush
            };
        }

        /// <summary>读取中的占位行：结构与结果一致，刷新时不会跳布局。</summary>
        private void ShowPlaceholder()
        {
            _rows.Clear();
            string[] labels = { L.Get("S1686"), L.Get("S0206"), L.Get("S1687"), L.Get("S1688"), L.Get("S1689"), L.Get("S1690") };
            foreach (string label in labels)
            {
                _rows.Add(Row(label, L.Get("S1380"), null, NormalBrush));
            }
        }

        private void Run(string command, Action<string> ok, Action<string> fail)
        {
            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { command },
                result => ok(result ?? string.Empty),
                err =>
                {
                    fail(err ?? string.Empty);
                    return true;
                });
        }

        private void Refresh_Click(object sender, RoutedEventArgs e)
        {
            LoadAsync();
        }

        private void Restart_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;

            if (!Dialogs.Confirm(
                L.Get("S1693"),
                L.Get("S0199"), this, L.Get("S1694"), icon: MessageBoxImage.Warning))
            {
                return;
            }

            _busy = true;
            refreshButton.IsEnabled = false;
            restartButton.IsEnabled = false;
            SetStatus(L.Get("S1695"), NormalBrush);

            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { _adbPath + " kill-server", _adbPath + " start-server" },
                result =>
                {
                    SetStatus(L.Get("S1696"), OkBrush);
                    // 留一点时间让新服务把 5037 端口和进程起好，立刻读会拿到旧状态
                    DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
                    timer.Tick += (s, tickArgs) =>
                    {
                        timer.Stop();
                        _busy = false;
                        LoadAsync();
                    };
                    timer.Start();
                },
                err =>
                {
                    _busy = false;
                    refreshButton.IsEnabled = true;
                    restartButton.IsEnabled = true;
                    SetStatus(L.Get("S1697") + FirstLine(err), ErrorBrush);
                    return true;
                });
        }

        private void Copy_Click(object sender, RoutedEventArgs e)
        {
            if (_rows.Count == 0)
            {
                SetStatus(L.Get("S1698"), ErrorBrush);
                return;
            }

            StringBuilder text = new StringBuilder();
            text.AppendLine(L.Get("S0194"));
            text.AppendLine(L.Get("S1699") + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            text.AppendLine(new string('-', 40));
            foreach (AdbStatusRow row in _rows)
            {
                text.Append(row.Label).Append("：").AppendLine(row.Value ?? "—");
                if (row.HasNote) text.Append(L.Get("S1700")).AppendLine(row.Note);
            }

            try
            {
                Clipboard.SetText(text.ToString());
                SetStatus(L.Get("S1701"), OkBrush);
            }
            catch (Exception ex)
            {
                SetStatus(L.Get("S1462") + ex.Message, ErrorBrush);
            }
        }

        private void SetStatus(string text, Brush brush)
        {
            statusText.Text = text ?? string.Empty;
            statusText.Foreground = brush ?? NormalBrush;
        }

        private static string[] SplitLines(string text)
        {
            return string.IsNullOrEmpty(text)
                ? new string[0]
                : text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static string FirstLine(string text)
        {
            string[] lines = SplitLines(text);
            if (lines.Length == 0) return L.Get("S0916");

            string line = lines[0].Trim();
            return line.Length > 200 ? line.Substring(0, 200) : line;
        }

        /// <summary>去掉路径最外层的一对双引号：命令拼接需要引号，展示与比较时不需要。</summary>
        private static string TrimOuterQuotes(string path)
        {
            string value = (path ?? string.Empty).Trim();
            if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
            {
                value = value.Substring(1, value.Length - 2);
            }
            return value;
        }

        private static bool SamePath(string left, string right)
        {
            left = TrimOuterQuotes(left);
            right = TrimOuterQuotes(right);

            try
            {
                return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
            }
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;

            try { DragMove(); }
            catch { }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape) return;

            e.Handled = true;
            Close();
        }

        private void closeButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private static Brush CreateBrush(byte r, byte g, byte b)
        {
            SolidColorBrush brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }
}
