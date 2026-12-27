using AdbTools.Common;
using AdbTools.bean;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Input;

namespace AdbTools.FileBrowser
{
    /// <summary>一条查找结果：名称取自路径末段，大小与类型来自 ls -ld，取不到时留空。</summary>
    public sealed class SearchResultItem
    {
        public string Name { get; set; }
        public string FullPath { get; set; }
        public string SizeText { get; set; }
        public string TypeText { get; set; }
        public bool IsDirectory { get; set; }

        /// <summary>与文件管理器同一套图标方案，按扩展名与类型归类。</summary>
        public System.Windows.Media.ImageSource Icon { get; set; }

        /// <summary>设备节点、管道这类没有意义的大小不占位，直接收起胶囊。</summary>
        public Visibility SizeVisibility
        {
            get { return string.IsNullOrEmpty(SizeText) ? Visibility.Collapsed : Visibility.Visible; }
        }

        public Visibility TypeVisibility
        {
            get { return string.IsNullOrEmpty(TypeText) ? Visibility.Collapsed : Visibility.Visible; }
        }
    }

    /// <summary>
    /// 查找文件窗口：在设备上递归按名称查找，或统计占用最大的条目。
    /// 只做只读遍历，不改动设备上的文件；双击结果回到文件管理器对应的目录。
    /// </summary>
    public partial class FileSearchWindow : Window
    {
        private static readonly Dictionary<string, FileSearchWindow> openWindows =
            new Dictionary<string, FileSearchWindow>();

        private const int MaxResults = 200;

        private readonly string _adbPath;
        private readonly string _serial;
        private readonly string _deviceKey;
        private readonly Action<string> _navigate;
        private readonly string _startDirectory;

        private bool _busy;

        /// <summary>标题栏设备图标的数据源：设备类型轮廓与 ROOT 角标取自该设备。</summary>
        public Device DeviceBadge { get; set; }

        public FileSearchWindow(string adbPath, string serial, string deviceName,
            string startDirectory, Action<string> navigate, Device device = null)
        {
            InitializeComponent();

            DeviceBadge = device;

            _adbPath = (adbPath ?? string.Empty).Trim('"');
            _serial = serial ?? string.Empty;
            _deviceKey = _serial;
            _startDirectory = string.IsNullOrWhiteSpace(startDirectory) ? "/sdcard" : startDirectory;
            _navigate = navigate;

            Title = string.IsNullOrEmpty(deviceName) ? L.Get("S0148") : L.Get("S0696") + " " + deviceName;
            deviceText.Text = deviceName ?? string.Empty;
        }

        public static void ShowSingle(FileSearchWindow window)
        {
            if (window == null) return;

            FileSearchWindow previous;
            if (openWindows.TryGetValue(window._deviceKey, out previous) && previous != null && previous.IsVisible)
            {
                if (previous.WindowState == WindowState.Minimized)
                {
                    previous.WindowState = WindowState.Normal;
                }
                previous.Activate();
                previous.Topmost = true;
                previous.Topmost = false;
                previous.Focus();
                return;
            }

            if (previous != null) openWindows.Remove(window._deviceKey);

            openWindows[window._deviceKey] = window;
            window.Closed += (s, e) =>
            {
                FileSearchWindow current;
                if (openWindows.TryGetValue(window._deviceKey, out current) && ReferenceEquals(current, window))
                {
                    openWindows.Remove(window._deviceKey);
                }
            };

            window.Show();
        }

        public static void CloseOpen()
        {
            if (openWindows.Count == 0) return;

            List<FileSearchWindow> windows = new List<FileSearchWindow>(openWindows.Values);
            openWindows.Clear();
            foreach (FileSearchWindow window in windows)
            {
                try { window.Close(); } catch { }
            }
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            titleText.Text = L.Get("S0148");
            dirBox.Text = _startDirectory;
            depthBox.SelectedIndex = 1;
            keywordBox.Focus();

            statusText.Text = L.Get("S0697");
            emptyPanel.Visibility = Visibility.Visible;
        }

        private void SearchButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;

            string directory = (dirBox.Text ?? string.Empty).Trim();
            if (directory.Length == 0)
            {
                statusText.Text = L.Get("S0698");
                return;
            }

            string keyword = (keywordBox.Text ?? string.Empty).Trim();
            if (keyword.Length == 0)
            {
                statusText.Text = L.Get("S2561");
                keywordBox.Focus();
                return;
            }

            // 下拉项与层数按顺序对应，新增档位只改这张表
            int[] depths = { 3, 6, 10, 20 };
            int depthIndex = depthBox.SelectedIndex;
            int depth = depthIndex >= 0 && depthIndex < depths.Length ? depths[depthIndex] : 6;

            // 关键字里只允许 * 作为通配符，其余 shell 元字符交给引号包住
            string pattern = "*" + keyword + "*";

            // /sdcard 这类路径本身是符号链接，find 默认不跟随起始链接，
            // 因此拿它当起点会一条都找不到，而下级真实目录可以。
            // 先用 readlink -f 解成真实路径再遍历，设备上没有 readlink 时退回原路径。
            string script = "find $(readlink -f " + QuoteSh(directory)
                + " || echo " + QuoteSh(directory) + ")"
                + " -maxdepth " + depth.ToString(CultureInfo.InvariantCulture)
                + " -iname " + QuoteSh(pattern)
                + " 2>/dev/null | head -" + MaxResults.ToString(CultureInfo.InvariantCulture);

            _busy = true;
            SetBusyState(true);
            statusText.Text = L.Get("S0699");
            resultList.ItemsSource = null;
            emptyPanel.Visibility = Visibility.Collapsed;

            RunShellScript(script,
                result =>
                {
                    List<string> paths = ParseLines(result);
                    if (paths.Count == 0)
                    {
                        _busy = false;
                        SetBusyState(false);
                        statusText.Text = L.Get("S0700");
                        emptyPanel.Visibility = Visibility.Visible;
                        return;
                    }

                    LoadMetadata(paths);
                },
                err =>
                {
                    _busy = false;
                    SetBusyState(false);
                    statusText.Text = L.Get("S0701");
                    Dialogs.Show(L.Get("S0702") + FirstLine(err), L.Get("S0148"), MessageBoxImage.Warning, this);
                });
        }

        /// <summary>
        /// 拿到路径后再补 ls -ld，用一次命令换回类型与大小，避免逐个文件发命令。
        /// 列表只展示前 80 项，按 30 条一批串行补齐，单条命令不会撞上命令行长度上限。
        /// </summary>
        private void LoadMetadata(List<string> paths)
        {
            List<string> visible = paths.Take(80).ToList();
            List<string> lsOutput = new List<string>();

            LoadMetadataPart(paths, visible, lsOutput, 0);
        }

        private void LoadMetadataPart(List<string> all, List<string> visible,
            List<string> lsOutput, int offset)
        {
            if (offset >= visible.Count)
            {
                _busy = false;
                SetBusyState(false);
                resultList.ItemsSource = BuildResults(visible, string.Join("\n", lsOutput.ToArray()));
                statusText.Text = L.Get("S0703") + " " + all.Count + " " + L.Get("S0704")
                    + (all.Count >= MaxResults ? L.Get("S0705") + MaxResults + L.Get("S0704") : string.Empty);
                return;
            }

            // 路径统一用单引号，整段脚本再由一层双引号包住交给 adb，两层不冲突
            List<string> batch = visible.Skip(offset).Take(30).Select(QuoteSh).ToList();
            string script = "ls -ld " + string.Join(" ", batch) + " 2>/dev/null";

            RunShellScript(script,
                result =>
                {
                    lsOutput.Add(result ?? string.Empty);
                    LoadMetadataPart(all, visible, lsOutput, offset + 30);
                },
                err =>
                {
                    // 这一批读不到就跳过，继续下一批，其余项的大小不受影响
                    LoadMetadataPart(all, visible, lsOutput, offset + 30);
                });
        }

        private List<SearchResultItem> BuildResults(List<string> paths, string lsOutput)
        {
            Dictionary<string, SearchResultItem> map =
                new Dictionary<string, SearchResultItem>(StringComparer.Ordinal);

            foreach (string raw in SplitLines(lsOutput))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;

                // ls 输出的路径是原样回显，用来对齐路径与元信息。
                // 必须按行尾匹配：1000#P1000000 是 1000#P1000000.lock 的前缀，
                // 用 IndexOf 会把后者的元信息算到前者头上，后者自己反而没有大小。
                string matched = paths.FirstOrDefault(p =>
                    line.EndsWith(p, StringComparison.Ordinal)
                    || line.IndexOf(p + " -> ", StringComparison.Ordinal) >= 0);
                if (matched == null) continue;

                string[] tokens = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);

                // ls -ld 第一列的首字符就是类型标记：d 目录、l 链接、c/b 设备、s socket、p 管道
                string mode = tokens.Length > 0 ? tokens[0] : string.Empty;
                char kind = mode.Length > 0 ? mode[0] : '-';
                bool isLink = kind == 'l';
                bool isDirectory = kind == 'd';

                string typeText;
                switch (kind)
                {
                    case 'd': typeText = L.Get("S0069"); break;
                    case 'l': typeText = L.Get("S1350"); break;
                    case 'c': typeText = L.Get("S1467"); break;
                    case 'b': typeText = L.Get("S1468"); break;
                    case 's': typeText = "Socket"; break;
                    case 'p': typeText = L.Get("S1469"); break;
                    default: typeText = L.Get("S0694"); break;
                }

                string name = GetName(matched);
                SearchResultItem item = new SearchResultItem
                {
                    Name = name,
                    FullPath = matched,
                    TypeText = typeText,
                    IsDirectory = isDirectory,
                    Icon = FileIcons.Get(name, isDirectory, isLink)
                };

                // 目录、符号链接、设备节点的大小没有参考价值，留空让胶囊收起；
                // 之前固定取第 5 列，设备行第 5 列是「主设备号,」所以一律解析失败
                long size;
                bool isSpecial = isLink || kind == 'c' || kind == 'b' || kind == 's' || kind == 'p';
                if (!isDirectory && !isSpecial
                    && tokens.Length > 4
                    && long.TryParse(tokens[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out size))
                {
                    item.SizeText = FormatSize(size);
                }

                map[matched] = item;
            }

            List<SearchResultItem> results = new List<SearchResultItem>();
            foreach (string path in paths.Take(80))
            {
                SearchResultItem item;
                results.Add(map.TryGetValue(path, out item) ? item : new SearchResultItem
                {
                    Name = GetName(path),
                    FullPath = path,
                    SizeText = string.Empty,
                    TypeText = string.Empty,
                    Icon = FileIcons.Get(GetName(path), false, false)
                });
            }
            return results;
        }

        private void LargeFileButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                statusText.Text = L.Get("S1470");
                return;
            }

            string directory = (dirBox.Text ?? string.Empty).Trim();
            if (directory.Length == 0)
            {
                statusText.Text = L.Get("S0698");
                return;
            }

            // du 和 find 一样不解引用命令行上的符号链接：
            // 直接传 /sdcard 只会统计链接自身那几 KB，必须先解成真实路径再遍历。
            // 只用 -a 这种各版本 toybox 都支持的写法，也不吞 stderr，失败时能显示原因
            string script = "du -a $(readlink -f " + QuoteSh(directory)
                + " || echo " + QuoteSh(directory) + ") | sort -rn | head -100";

            _busy = true;
            SetBusyState(true);
            statusText.Text = L.Get("S1471");
            resultList.ItemsSource = null;
            emptyPanel.Visibility = Visibility.Collapsed;

            RunShellScript(script,
                result =>
                {
                    _busy = false;
                    SetBusyState(false);

                    List<SearchResultItem> items = new List<SearchResultItem>();
                    foreach (string raw in SplitLines(result))
                    {
                        string line = raw.Trim();
                        if (line.Length == 0) continue;

                        // du 输出是「大小 + 制表符 + 路径」，按 tab 或空格切第一个空白即可，
                        // 之前写死找空格，遇到 tab 分隔时整行都被丢掉，列表就空了
                        int sep = -1;
                        for (int i = 0; i < line.Length; i++)
                        {
                            if (line[i] == ' ' || line[i] == '\t')
                            {
                                sep = i;
                                break;
                            }
                        }
                        if (sep <= 0) continue;

                        string sizeText = line.Substring(0, sep);
                        string path = line.Substring(sep + 1).Trim();

                        // 有效行一定是「数字 + 绝对路径」，挡掉其它噪声
                        long kb;
                        if (!long.TryParse(sizeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out kb)) continue;
                        if (!path.StartsWith("/", StringComparison.Ordinal)) continue;

                        string name = GetName(path);
                        items.Add(new SearchResultItem
                        {
                            Name = name,
                            FullPath = path,
                            SizeText = FormatSize(kb * 1024)
                        });
                    }

                    // du 只给占用，判断不了类型。但 -a 会把目录下每个条目都列出来，
                    // 所以只要存在别的项以「它 + /」开头，它就一定是目录
                    foreach (SearchResultItem item in items)
                    {
                        bool isDir = items.Any(other => !ReferenceEquals(other, item)
                            && other.FullPath.StartsWith(item.FullPath + "/", StringComparison.Ordinal));

                        item.IsDirectory = isDir;
                        item.TypeText = isDir ? L.Get("S0069") : L.Get("S0694");
                        item.Icon = FileIcons.Get(item.Name, isDir, false);
                    }

                    // 起始目录自身也占一行，名称只是路径末段（如 0），双击还会跳到它的上级，
                    // 层级最浅的那一项就是它，直接去掉
                    if (items.Count > 0)
                    {
                        int minDepth = items.Min(item => Depth(item.FullPath));
                        items.RemoveAll(item => Depth(item.FullPath) == minDepth);
                    }

                    resultList.ItemsSource = items;
                    emptyPanel.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                    statusText.Text = items.Count == 0 ? L.Get("S1472") : L.Get("S1473") + " " + items.Count + " " + L.Get("S0704");
                },
                err =>
                {
                    _busy = false;
                    SetBusyState(false);
                    statusText.Text = L.Get("S1422");
                    Dialogs.Show(L.Get("S1474") + FirstLine(err)
                        + L.Get("S1475"),
                        L.Get("S0148"), MessageBoxImage.Warning, this);
                },
                240000);
        }

        /// <summary>
        /// 直接启动 adb 执行一段设备端脚本，不经过 cmd：
        /// 脚本里的 | 与 2>/dev/null 交给设备端 sh，不会被 Windows 当成自己的管道与重定向；
        /// 也没有外层 cmd /c 的引号剥离问题，脚本里出现引号不会把参数拆坏。
        /// </summary>
        private void RunShellScript(string script, Action<string> onSuccess, Action<string> onError,
            int timeoutMs = 60000)
        {
            var thread = new System.Threading.Thread(() =>
            {
                string stdout = string.Empty;
                string stderr = string.Empty;

                try
                {
                    ProcessStartInfo psi = new ProcessStartInfo(_adbPath,
                        "-s " + Globals.QuoteSerial(_serial) + " shell \"" + script + "\"")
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
                        process.Start();

                        System.Threading.Tasks.Task<string> outTask = process.StandardOutput.ReadToEndAsync();
                        System.Threading.Tasks.Task<string> errTask = process.StandardError.ReadToEndAsync();

                        if (!process.WaitForExit(timeoutMs))
                        {
                            try { process.Kill(); } catch { }
                            stderr = L.Get("S1476");
                        }
                        else
                        {
                            stdout = outTask.Result ?? string.Empty;
                            stderr = (errTask.Result ?? string.Empty).Trim();
                        }
                    }
                }
                catch (Exception ex)
                {
                    stderr = ex.Message;
                }

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    // 设备端脚本已经用 2>/dev/null 丢掉了 ls 的报错，
                    // 这里还能剩下的是 adb 自己的告警。只要拿到了输出就按成功处理，
                    // 否则一条告警就会把所有大小清空，变成「未能读取大小」
                    if (!string.IsNullOrWhiteSpace(stdout)) onSuccess(stdout);
                    else onError(DeviceFileService.DescribeError(stderr, L.Get("S1477")));
                }));
            })
            {
                IsBackground = true,
                Name = "file-search"
            };

            thread.Start();
        }

        private static string QuoteSh(string text)
        {
            // 单引号包住整段，路径里的单引号用 '\'' 闭合再拼，避免把命令拆断
            return "'" + (text ?? string.Empty).Replace("'", "'\\''") + "'";
        }



        private static List<string> ParseLines(string output)
        {
            List<string> list = new List<string>();
            foreach (string raw in SplitLines(output))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("find:", StringComparison.Ordinal)) continue;
                if (!line.StartsWith("/", StringComparison.Ordinal)) continue;
                list.Add(line);
            }
            return list;
        }

        private static IEnumerable<string> SplitLines(string text)
        {
            if (string.IsNullOrEmpty(text)) return new string[0];
            return text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        }

        private static string GetName(string path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;

            string trimmed = path.TrimEnd('/');
            int slash = trimmed.LastIndexOf('/');
            return slash >= 0 && slash < trimmed.Length - 1 ? trimmed.Substring(slash + 1) : trimmed;
        }

        private static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024L * 1024) return (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB";
            if (bytes < 1024L * 1024 * 1024) return (bytes / 1024.0 / 1024).ToString("0.##", CultureInfo.InvariantCulture) + " MB";
            return (bytes / 1024.0 / 1024 / 1024).ToString("0.##", CultureInfo.InvariantCulture) + " GB";
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return L.Get("S0916");
            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return lines.Length == 0 ? text.Trim() : lines[0].Trim();
        }

        private void SetBusyState(bool busy)
        {
            resultList.IsEnabled = !busy;
            dirBox.IsEnabled = !busy;
            keywordBox.IsEnabled = !busy;
            depthBox.IsEnabled = !busy;
            searchButton.IsEnabled = !busy;
            largeFileButton.IsEnabled = !busy;
        }

        private void ResultList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            LocateSelected();
        }

        private void LocateButton_Click(object sender, RoutedEventArgs e)
        {
            LocateSelected();
        }

        /// <summary>把文件管理器切到结果所在目录，不进入文件本身。</summary>
        private void LocateSelected()
        {
            SearchResultItem item = resultList.SelectedItem as SearchResultItem;
            if (item == null)
            {
                statusText.Text = L.Get("S1478");
                return;
            }

            if (_navigate != null)
            {
                // 目录项直接进去；文件跳到它所在目录，之前一律取上级，
                // 点目录会落到它的父目录上，遇到 /storage/emulated 这种还没权限
                _navigate(item.IsDirectory ? item.FullPath : GetParent(item.FullPath));
            }
        }

        /// <summary>路径层级，用斜杠数量衡量，用来认出 du 输出里的起始目录那一行。</summary>
        private static int Depth(string path)
        {
            int count = 0;
            if (string.IsNullOrEmpty(path)) return count;

            foreach (char ch in path)
            {
                if (ch == '/') count++;
            }

            return count;
        }

        private static string GetParent(string path)
        {
            if (string.IsNullOrEmpty(path)) return "/";

            string trimmed = path.TrimEnd('/');
            int slash = trimmed.LastIndexOf('/');
            if (slash <= 0) return "/";
            return trimmed.Substring(0, slash);
        }

        private void CopyPathButton_Click(object sender, RoutedEventArgs e)
        {
            SearchResultItem item = resultList.SelectedItem as SearchResultItem;
            if (item == null)
            {
                statusText.Text = L.Get("S1478");
                return;
            }

            try
            {
                Clipboard.SetText(item.FullPath);
                statusText.Text = L.Get("S1479");
            }
            catch
            {
                statusText.Text = L.Get("S1480");
            }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && !_busy)
            {
                e.Handled = true;
                Close();
                return;
            }

            if (e.Key == Key.Enter && keywordBox.IsKeyboardFocusWithin)
            {
                e.Handled = true;
                SearchButton_Click(sender, e);
            }
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;

            try { DragMove(); } catch { }
        }

        private void closeButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
