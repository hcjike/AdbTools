using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using AdbTools.bean;

namespace AdbTools.FileBrowser
{
    /// <summary>
    /// 发送文件到目标设备时的轻型文件夹选择器：只浏览内部存储、SD 卡与 U 盘下的目录，
    /// 并探测当前目录是否可写。关闭后通过 <see cref="SelectedPath"/> 取回选中的目标文件夹；
    /// 取消时为 null。
    /// </summary>
    internal sealed partial class FolderPickerWindow : Window
    {
        private static readonly Brush NormalStatusBrush = CreateBrush(0x6B, 0x72, 0x80);
        private static readonly Brush WarningStatusBrush = CreateBrush(0xB4, 0x53, 0x09);
        private static readonly Brush ErrorStatusBrush = CreateBrush(0xB9, 0x1C, 0x1C);

        // 存储位置行：与文件管理位置菜单一致的配色
        private static readonly Brush LocationActiveRowBrush = CreateBrush(0xEA, 0xF3, 0xFF);
        private static readonly Brush LocationBadgeIdleBrush = CreateBrush(0xEA, 0xF3, 0xFF);
        private static readonly Brush LocationAccentBrush = CreateBrush(0x2A, 0x9F, 0xFF);
        private static readonly Brush LocationSubtitleBrush = CreateBrush(0x6B, 0x72, 0x80);
        private static readonly Brush LocationWritableTagBrush = CreateBrush(0xEC, 0xFD, 0xF5);
        private static readonly Brush LocationWritableTextBrush = CreateBrush(0x05, 0x96, 0x69);
        private static readonly Brush LocationReadOnlyTagBrush = CreateBrush(0xFF, 0xF7, 0xED);
        private static readonly Brush LocationReadOnlyTextBrush = CreateBrush(0xB4, 0x53, 0x09);

        private readonly DeviceFileService _service;
        private readonly string _sourceDeviceName;
        private readonly int _itemCount;
        private readonly List<StorageRoot> _roots = new List<StorageRoot>();
        private Dictionary<string, bool> _rootWritable;
        private string _currentPath = "/sdcard";
        private bool _busy;
        private bool _closed;
        private bool _currentWritable;
        private int _generation;

        /// <summary>标题栏设备徽标的数据源（设备类型图标与 ROOT 角标）。</summary>
        public Device DeviceBadge { get; set; }

        /// <summary>用户确认的目标文件夹；取消或关闭时为 null。</summary>
        public string SelectedPath { get; private set; }

        public FolderPickerWindow(string adbPath, string serial, string deviceName, Device device = null,
            string sourceDeviceName = null, int itemCount = 0)
        {
            InitializeComponent();
            DeviceBadge = device;
            deviceText.Text = string.IsNullOrEmpty(deviceName) ? serial : deviceName;
            _sourceDeviceName = string.IsNullOrEmpty(sourceDeviceName) ? L.Get("S0706") : sourceDeviceName;
            _itemCount = itemCount;
            _service = new DeviceFileService(adbPath, serial);
        }

        private static Brush CreateBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            LoadRoots();
        }

        private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            _closed = true;
            Interlocked.Increment(ref _generation);
            _service.Cancel();
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left) DragMove();
        }

        private void closeButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void cancelButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void selectButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || !_currentWritable) return;
            if (!ConfirmSendDestination(_currentPath)) return;
            SelectedPath = _currentPath;
            DialogResult = true;
            Close();
        }

        private void selectChosenButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            DeviceFileEntry entry = dirsList.SelectedItem as DeviceFileEntry;
            if (entry == null || string.IsNullOrEmpty(entry.FullPath))
            {
                SetStatus(L.Get("S0707"), WarningStatusBrush);
                return;
            }

            string path = entry.FullPath;
            int gen = _generation;
            SetBusy(true, L.Get("S0708"));
            StartBackground(() =>
            {
                string probeError;
                Dictionary<string, bool> writable = _service.ProbeWritablePaths(
                    new List<string> { path }, out probeError);
                bool probeResult;
                bool probed = writable.TryGetValue(path, out probeResult);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed || gen != _generation) return;
                    SetBusy(false, null);
                    if (probed && !probeResult)
                    {
                        SetStatus(L.Get("S0709"), WarningStatusBrush);
                        return;
                    }
                    if (!ConfirmSendDestination(path)) return;
                    SelectedPath = path;
                    DialogResult = true;
                    Close();
                }));
            });
        }

        /// <summary>发送前的二次确认：选择器保持打开，只有确认通过才返回 true 并关闭执行。</summary>
        private bool ConfirmSendDestination(string targetFolder)
        {
            string targetName = string.IsNullOrEmpty(deviceText.Text) ? L.Get("S0710") : deviceText.Text;
            string plainText = L.Get("S0711") + " " + _itemCount + " " + L.Get("S0712") + _sourceDeviceName + L.Get("S0713")
                + targetName + L.Get("S0714") + targetFolder + L.Get("S0715");

            return Dialogs.Confirm(inlines =>
            {
                inlines.Add(DialogText.Normal(" " + L.Get("S0711")));
                inlines.Add(DialogText.Strong(_itemCount + L.Get("S0716")));
                inlines.Add(DialogText.Normal(L.Get("S0717")));
                inlines.Add(DialogText.Strong(_sourceDeviceName));
                inlines.Add(DialogText.Normal(L.Get("S0713")));
                inlines.Add(DialogText.Strong(targetName));
                inlines.Add(DialogText.Normal(L.Get("S0714")));
                inlines.Add(DialogText.Line());
                inlines.Add(DialogText.Line());
                inlines.Add(new Run(targetFolder)
                {
                    Foreground = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)),
                    FontWeight = FontWeights.SemiBold
                });
                inlines.Add(DialogText.Line());
                inlines.Add(DialogText.Line());
                inlines.Add(DialogText.Muted(L.Get("S0718")));
            }, plainText, L.Get("S0719"), this, L.Get("S0720"), icon: MessageBoxImage.Question);
        }

        private void locationButton_Click(object sender, RoutedEventArgs e)
        {
            BuildRootsMenu();
            locationPopup.IsOpen = true;
        }

        private void dirsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateButtons();
        }

        private void upButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            string parent = ParentPath(_currentPath);
            if (parent != _currentPath) NavigateTo(parent);
        }

        private void refreshButton_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            LoadDirectory(_currentPath);
        }

        private void dirsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (_busy) return;
            DeviceFileEntry entry = dirsList.SelectedItem as DeviceFileEntry;
            if (entry != null && !string.IsNullOrEmpty(entry.FullPath))
            {
                NavigateTo(entry.FullPath);
            }
        }

        private void LoadRoots()
        {
            int gen = Interlocked.Increment(ref _generation);
            SetBusy(true, L.Get("S0721"));

            StartBackground(() =>
            {
                string error;
                List<StorageRoot> roots = _service.ListStorageRoots(out error);
                roots = roots.FindAll(o => o.Kind == StorageRootKind.Internal
                    || o.Kind == StorageRootKind.SdCard
                    || o.Kind == StorageRootKind.UsbDrive
                    || o.Kind == StorageRootKind.External);
                if (roots.Count == 0)
                {
                    roots.Add(new StorageRoot
                    {
                        Kind = StorageRootKind.Internal,
                        Path = "/sdcard",
                        DisplayName = L.Get("S0722"),
                        Detail = "/sdcard"
                    });
                }

                // 只对根目录批量探测一次写权限，供左侧位置行的「读写 / 只读」标签使用
                List<string> probePaths = roots.ConvertAll(o => o.Path);
                string probeError;
                Dictionary<string, bool> rootWritable = _service.ProbeWritablePaths(probePaths, out probeError);

                string loadError = error;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed || gen != _generation) return;
                    _roots.Clear();
                    _roots.AddRange(roots);
                    _rootWritable = rootWritable;
                    BuildRootsMenu();
                    if (!string.IsNullOrEmpty(loadError))
                        SetStatus(L.Get("S0723") + loadError, WarningStatusBrush);
                    NavigateTo(roots[0].Path);
                }));
            });
        }

        /// <summary>按文件管理位置菜单的样式重建下拉存储位置项。</summary>
        private void BuildRootsMenu()
        {
            locationMenuPanel.Children.Clear();
            Style itemStyle = TryFindResource("PickerLocationMenuItemStyle") as Style;
            Geometry storageIcon = TryFindResource("IconNavStorage") as Geometry;
            Geometry usbIcon = TryFindResource("IconNavUsb") as Geometry;

            foreach (StorageRoot root in _roots)
            {
                StorageRoot target = root;
                bool active = IsUnderRoot(_currentPath, target.Path);
                bool canWrite;
                bool? writable = _rootWritable != null && _rootWritable.TryGetValue(target.Path, out canWrite)
                    ? (bool?)canWrite : null;

                Button item = new Button
                {
                    Style = itemStyle,
                    Background = active ? LocationActiveRowBrush : Brushes.Transparent,
                    ToolTip = target.Detail,
                    Margin = new Thickness(0, 0, 0, 3)
                };
                item.Click += (s, e) =>
                {
                    locationPopup.IsOpen = false;
                    if (_busy) return;
                    NavigateTo(target.Path);
                };
                item.Content = BuildRootItemContent(target, active, writable,
                    target.Kind == StorageRootKind.UsbDrive ? usbIcon : storageIcon);
                locationMenuPanel.Children.Add(item);
            }
        }

        /// <summary>
        /// 位置菜单里的一行：左侧圆角图标块，中间标题与路径副标题，
        /// 右侧读写 / 只读标签，当前项末尾再加对号。
        /// </summary>
        private FrameworkElement BuildRootItemContent(StorageRoot root, bool active, bool? writable, Geometry icon)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var badge = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(7),
                Background = active ? LocationAccentBrush : LocationBadgeIdleBrush,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            badge.Child = new Path
            {
                Data = icon,
                Width = 15,
                Height = 15,
                Stretch = Stretch.Uniform,
                Fill = Brushes.Transparent,
                Stroke = active ? Brushes.White : LocationAccentBrush,
                StrokeThickness = 1.4,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            row.Children.Add(badge);

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock
            {
                Text = root.DisplayName,
                FontSize = 12.5,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            text.Children.Add(new TextBlock
            {
                Text = root.Detail,
                FontSize = 11,
                Foreground = LocationSubtitleBrush,
                Margin = new Thickness(0, 1, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(text, 1);
            row.Children.Add(text);

            if (writable.HasValue)
            {
                bool canWrite = writable.Value;
                var tag = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 1.5, 6, 1.5),
                    Background = canWrite ? LocationWritableTagBrush : LocationReadOnlyTagBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 0, 0),
                    Child = new TextBlock
                    {
                        Text = canWrite ? L.Get("S0724") : L.Get("S0725"),
                        FontSize = 10.5,
                        Foreground = canWrite ? LocationWritableTextBrush : LocationReadOnlyTextBrush
                    }
                };
                Grid.SetColumn(tag, 2);
                row.Children.Add(tag);
            }

            if (active)
            {
                var check = new TextBlock
                {
                    Text = "✓",
                    FontSize = 13,
                    Foreground = LocationAccentBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 2, 0)
                };
                Grid.SetColumn(check, 3);
                row.Children.Add(check);
            }
            return row;
        }

        private void NavigateTo(string path)
        {
            _currentPath = NormalizePath(path);
            pathText.Text = _currentPath;
            BuildRootsMenu();
            LoadDirectory(_currentPath);
        }

        private void LoadDirectory(string path)
        {
            int gen = Interlocked.Increment(ref _generation);
            SetBusy(true, L.Get("S0726"));

            StartBackground(() =>
            {
                string error;
                List<DeviceFileEntry> entries = _service.List(path, out error);
                List<DeviceFileEntry> dirs = entries.FindAll(o => o.IsDirectory && !o.IsLink);

                string probeError;
                Dictionary<string, bool> writable = _service.ProbeWritablePaths(
                    new List<string> { path }, out probeError);
                bool probeResult;
                bool probed = writable.TryGetValue(path, out probeResult);

                string listError = error;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closed || gen != _generation) return;
                    dirsList.ItemsSource = dirs;
                    // 探测命令失败时按未知处理，允许选择，由后续传输给出具体错误
                    _currentWritable = !probed || probeResult;
                    SetBusy(false, null);

                    bool hasError = !string.IsNullOrEmpty(listError) && dirs.Count == 0;
                    // 目录为空或读取失败时在列表区域中央给出醒目空提示
                    emptyHint.Visibility = dirs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                    emptyHintText.Text = hasError ? L.Get("S0671") : L.Get("S0170");
                    emptyHintText.Foreground = hasError ? ErrorStatusBrush : new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF));

                    if (hasError)
                    {
                        SetStatus(L.Get("S0727") + listError, ErrorStatusBrush);
                    }
                    else if (!_currentWritable)
                    {
                        SetStatus(L.Get("S0728"), WarningStatusBrush);
                    }
                    else
                    {
                        SetStatus(dirs.Count > 0 ? L.Get("S0729") + " " + dirs.Count + " " + L.Get("S0730") : L.Get("S0731"),
                            NormalStatusBrush);
                    }
                }));
            });
        }

        private void SetBusy(bool busy, string text)
        {
            _busy = busy;
            if (busy) emptyHint.Visibility = Visibility.Collapsed;
            UpdateButtons();
            if (text != null) SetStatus(text, NormalStatusBrush);
        }

        private void UpdateButtons()
        {
            upButton.IsEnabled = !_busy && !IsRootPath(_currentPath) && _currentPath != "/";
            refreshButton.IsEnabled = !_busy;
            dirsList.IsEnabled = !_busy;
            selectButton.IsEnabled = !_busy && _currentWritable;
            selectChosenButton.IsEnabled = !_busy && dirsList.SelectedItem != null;

            currentTargetText.Text = _currentPath;
            currentTargetText.Foreground = _currentWritable
                ? new SolidColorBrush(Color.FromRgb(0x1E, 0x40, 0xAF))
                : WarningStatusBrush;
            DeviceFileEntry chosen = dirsList.SelectedItem as DeviceFileEntry;
            chosenTargetText.Text = chosen != null && !string.IsNullOrEmpty(chosen.FullPath)
                ? chosen.FullPath
                : L.Get("S0732");
        }

        private void SetStatus(string text, Brush brush)
        {
            if (_closed) return;
            statusText.Text = text;
            statusText.Foreground = brush;
        }

        private bool IsRootPath(string path)
        {
            return _roots.Exists(o => string.Equals(o.Path, path, StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsUnderRoot(string path, string root)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(root)) return false;
            string p = NormalizePath(path);
            string r = NormalizePath(root);
            return string.Equals(p, r, StringComparison.OrdinalIgnoreCase)
                || p.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return "/";
            string trimmed = path.Trim().TrimEnd('/');
            return trimmed.Length == 0 ? "/" : trimmed;
        }

        private static string ParentPath(string path)
        {
            string trimmed = NormalizePath(path);
            if (trimmed == "/") return "/";
            int slash = trimmed.LastIndexOf('/');
            if (slash <= 0) return "/";
            return trimmed.Substring(0, slash);
        }

        private void StartBackground(Action work)
        {
            var thread = new Thread(() =>
            {
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_closed) return;
                        SetBusy(false, null);
                        SetStatus(L.Get("S1481") + ex.Message, ErrorStatusBrush);
                    }));
                }
            })
            {
                IsBackground = true,
                Name = "folder-picker"
            };
            thread.Start();
        }
    }
}
