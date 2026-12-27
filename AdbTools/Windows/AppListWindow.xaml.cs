using AdbTools.bean;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

using AdbTools;
using AdbTools.Common;

namespace AdbTools.Windows
{
    /// <summary>
    /// 应用列表：一次性拿到设备上的全部应用，按行提供启动、停用/启用、卸载等操作，
    /// 取代原来"先看包名列表、再手动输入包名执行命令"的方式。
    /// </summary>
    public partial class AppListWindow : Window
    {
        private static readonly Brush OkBrush = CreateBrush(0x05, 0x96, 0x69);
        private static readonly Brush ErrorBrush = CreateBrush(0xDC, 0x26, 0x26);
        private static readonly Brush NormalBrush = CreateBrush(0x4B, 0x55, 0x63);

        private readonly ObservableCollection<AppInfo> _apps = new ObservableCollection<AppInfo>();
        private readonly ICollectionView _view;
        private readonly DispatcherTimer _statusTimer = new DispatcherTimer();
        private readonly DispatcherTimer _actionTipTimer = new DispatcherTimer();

        private AppLabelResolver _resolver;
        private string _deviceKey;
        private bool _deviceKeyUsable;
        private int _deviceKeyAttempts;
        private int _listAttempts;
        private bool _loading;
        private bool _resolveStoppedByUser;
        private int _filterIndex;
        private int _debugLoadGeneration;
        private int _sizeLoadGeneration;
        private bool _batchBusy;
        private bool _closed;

        /// <summary>安装目录 → 该目录下的应用，split 包与 lib 都算在同一个目录里。</summary>
        private Dictionary<string, List<AppInfo>> _apkDirMap;

        /// <summary>包名 → 应用，用于把外部数据与内部数据的 du 结果映射回列表行。</summary>
        private Dictionary<string, AppInfo> _appsByPackage;

        /// <summary>排序是否倒序；字段与方向分开选择，任何字段都能正序或倒序。</summary>
        private bool _sortDescending;
        private bool _batchCancelled;

        /// <summary>本次批量导出 APK 的目标目录，一次选择后整批复用。</summary>
        private string _exportFolder;
        private bool _syncingSelection;
        private ScrollViewer _dragScroller;
        private double _dragStartX;
        private double _dragStartOffset;
        private bool _draggingBadge;

        private enum AppAction
        {
            Toggle,
            Disable,
            Enable,
            Restore,
            Uninstall,
            ForceStop,
            ClearData,
            Export
        }

        private enum AppExportOutcome
        {
            Success,
            Failed,
            Skipped
        }

        private sealed class AppActionPlan
        {
            public AppInfo App;
            public AppAction Action;
            public string Name;
            public string Command;
            public Func<string, string> CheckFailure;
            public Action<AppInfo> OnSuccess;
            public int TimeoutSeconds;
            public bool PauseResolving;
        }

        public string AdbPath { get; set; }

        public Device DeviceInfo { get; set; }

        public AppListWindow()
        {
            InitializeComponent();

            // 无边框窗口：统一自绘圆角/阴影/边缘缩放，最大化限制在系统工作区
            CustomWindowHelper.EnableCustomChrome(this, chromeRoot, chromeContent, titleBar,
                enableResize: true, shadowMargin: 16, cornerRadius: 10);
            CustomWindowHelper.EnableTitleBarDrag(this, titleBar);
            CustomWindowHelper.EnableMinimize(this, windowMinButton);
            CustomWindowHelper.EnableMaximize(this, windowMaxButton, maximizeIcon, restoreIcon);
            CustomWindowHelper.EnableClose(this, windowCloseButton);

            _view = CollectionViewSource.GetDefaultView(_apps);
            _view.Filter = FilterApp;
            appList.ItemsSource = _view;

            _statusTimer.Interval = TimeSpan.FromSeconds(6);
            _statusTimer.Tick += StatusTimer_Tick;

            _actionTipTimer.Interval = TimeSpan.FromSeconds(5);
            _actionTipTimer.Tick += (s, e) =>
            {
                _actionTipTimer.Stop();
                actionTip.Visibility = Visibility.Collapsed;
            };

            searchHint.Visibility = Visibility.Visible;
            UpdateSortDirectionUi();
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            if (DeviceInfo != null)
            {
                string name = string.IsNullOrEmpty(DeviceInfo.ShowDeviceName)
                    ? DeviceInfo.DeviceMark
                    : DeviceInfo.ShowDeviceName;
                Title = string.IsNullOrEmpty(name) ? L.Get("S0251") : L.Get("S0871") + " " + name;
                deviceText.Text = name;
            }

            LoadApps();
        }

        private void Window_Closed(object sender, EventArgs e)
        {
            _statusTimer.Stop();
            _actionTipTimer.Stop();
            _batchCancelled = true;
            _closed = true;
            // 让还在排队的体积批次读到新代号后直接停止，不在设备上继续跑
            _sizeLoadGeneration++;
            if (_resolver != null)
            {
                _resolver.Stop();
                _resolver = null;
            }
        }

        // ------------------------------------------------------------ 读取列表

        private void Refresh_Click(object sender, RoutedEventArgs e)
        {
            LoadApps();
        }

        private void LoadApps()
        {
            if (_loading || DeviceInfo == null)
            {
                return;
            }

            _loading = true;
            SetLoading(true, L.Get("S0309"));
            SetStatus(L.Get("S0309"), NormalBrush, false);
            progressText.Text = string.Empty;

            // 已拿到硬件序列号时直接复用，省一次 adb 调用；
            // 回退成连接序列号的情况不固化，下次刷新会重新尝试拿硬件序列号
            if (_deviceKeyUsable && !string.IsNullOrEmpty(_deviceKey))
            {
                LoadPackageList();
                return;
            }

            ResolveDeviceKey();
        }

        /// <summary>
        /// 取设备键。设备列表刷新时已顺带读回硬件序列号，可直接使用；
        /// 没有时再发命令，adb 冷启动偶尔拿不到输出会退化成连接序列号，
        /// 这种情况延迟重试一次，避免缓存键漂移、列表也读不出来。
        /// </summary>
        private void ResolveDeviceKey()
        {
            string cached = DeviceInfo == null ? null : DeviceInfo.HardwareKey;
            if (!string.IsNullOrEmpty(cached))
            {
                ApplyDeviceKey(cached, true);
                return;
            }

            AppDeviceKey.ResolveAsync(AdbPath, DeviceInfo.SerialArg, DeviceInfo.DeviceMark,
                key => ApplyDeviceKey(key, false));
        }

        /// <summary>写入设备键并开始加载列表。fromDeviceList 表示值已在设备列表阶段取到，无需重试。</summary>
        private void ApplyDeviceKey(string key, bool fromDeviceList)
        {
            _deviceKey = key;
            _deviceKeyUsable = fromDeviceList || key != AppDeviceKey.Normalize(DeviceInfo.DeviceMark);

            if (!_deviceKeyUsable && _deviceKeyAttempts++ < 1)
            {
                RetryLater(ResolveDeviceKey);
                return;
            }

            _deviceKeyAttempts = 0;
            LoadPackageList();
        }

        /// <summary>延迟 400ms 重试（adb 刚拉起时首条命令容易拿不到输出）。</summary>
        private void RetryLater(Action action)
        {
            DispatcherTimer retry = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            retry.Tick += (s, e) =>
            {
                retry.Stop();
                action();
            };
            retry.Start();
        }

        /// <summary>
        /// 三条查询分开执行：单条命令更稳，失败时也能各自降级。
        /// -u 表示连同"已卸载但安装文件还在"的应用一起列出；老系统不支持时自动退回。
        /// </summary>
        private void LoadPackageList(bool includeUninstalled = true)
        {
            string tail = includeUninstalled
                ? "shell pm list packages -f -u"
                : "shell pm list packages -f";

            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { Command(tail) },
                all =>
                {
                    _listAttempts = 0;
                    LoadSystemFlags(all);
                },
                err =>
                {
                    if (includeUninstalled)
                    {
                        // 少数系统不支持 -u：退回只列已安装的应用
                        RetryLater(() => LoadPackageList(false));
                        return true;
                    }

                    // adb 刚拉起时首条命令可能拿不到输出：重试一次再报错
                    if (_listAttempts++ < 1)
                    {
                        RetryLater(() => LoadPackageList(false));
                        return true;
                    }

                    _listAttempts = 0;
                    FinishLoad(L.Get("S0872") + FirstLine(err));
                    return true;
                });
        }

        private void LoadSystemFlags(string allOutput)
        {
            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { Command("shell pm list packages -s") },
                system => LoadDisabledFlags(allOutput, system),
                err =>
                {
                    // 读不到系统应用标记时按第三方处理，列表仍可用
                    LoadDisabledFlags(allOutput, null);
                    return true;
                });
        }

        private void LoadDisabledFlags(string allOutput, string systemOutput)
        {
            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { Command("shell pm list packages -d") },
                disabled => LoadInstalledPackages(allOutput, systemOutput, disabled, null),
                err =>
                {
                    LoadInstalledPackages(allOutput, systemOutput, null,
                        L.Get("S0873"));
                    return true;
                });
        }

        /// <summary>
        /// 取"仅已安装"的包名集合：上面的 -f -u 会带出已卸载的包，需要用这个集合区分。
        /// 读不到时按"全部已安装"处理，列表仍可用，只是不显示已卸载状态。
        /// </summary>
        private void LoadInstalledPackages(string allOutput, string systemOutput, string disabledOutput,
            string warning)
        {
            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { Command("shell pm list packages") },
                installed =>
                {
                    BuildApps(allOutput, systemOutput, disabledOutput, installed,
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    FinishLoad(warning);
                    StartDebugLoad();
                },
                err =>
                {
                    BuildApps(allOutput, systemOutput, disabledOutput, null,
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    FinishLoad(warning);
                    StartDebugLoad();
                    return true;
                });
        }

        /// <summary>
        /// Debug 标记改为列表显示后再异步回填：设备端先 grep 掉无关输出（约 3MB → 15KB），
        /// 列表不必等 dumpsys 跑完；序号用于丢弃连续刷新时的旧请求结果。
        /// 不使用缓存，每次刷新都重新读取；失败时只是标签不显示，列表不受影响。
        /// </summary>
        private void StartDebugLoad()
        {
            int generation = ++_debugLoadGeneration;
            // 整段必须加双引号，否则 cmd.exe 会把管道当成本地管道（Windows 没有 grep）
            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { Command("shell \"dumpsys package | grep -E 'Package \\[|DEBUGGABLE'\"") },
                output =>
                {
                    // 个别设备的 toybox 不支持 grep -E：退回全量输出，本地解析一样可用
                    if (string.IsNullOrWhiteSpace(output))
                    {
                        CmdExecutor.ExecuteCommandAndReturnAsync(
                            new[] { Command("shell dumpsys package") },
                            full => ApplyDebugFlags(full, generation),
                            err => { return true; });
                        return;
                    }
                    ApplyDebugFlags(output, generation);
                },
                err => { return true; });
        }

        private void ApplyDebugFlags(string output, int generation)
        {
            if (generation != _debugLoadGeneration) return;

            HashSet<string> debugPackages = ParseDebugPackages(output);
            foreach (AppInfo app in _apps)
            {
                app.IsDebug = debugPackages.Contains(app.PackageName);
            }
            _view.Refresh();
        }

        /// <summary>解析 dumpsys package：Package [包名] 开一个包块，块内 flags 含 DEBUGGABLE 即打标。</summary>
        private static HashSet<string> ParseDebugPackages(string output)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(output)) return result;

            const string marker = "Package [";
            string current = null;
            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                int open = line.IndexOf(marker, StringComparison.Ordinal);
                if (open >= 0)
                {
                    int close = line.IndexOf(']', open + marker.Length);
                    current = close > open + marker.Length
                        ? line.Substring(open + marker.Length, close - open - marker.Length).Trim()
                        : null;
                    continue;
                }

                if (current != null && line.IndexOf("DEBUGGABLE", StringComparison.Ordinal) >= 0)
                {
                    result.Add(current);
                }
            }
            return result;
        }

        /// <summary>
        /// 异步回填占用：安装目录 → 外部数据 → 有 root 时的内部数据，分三层累加。
        /// 安装目录用 du 一次算完整目录，split 包与 lib 都包含在内；
        /// 非 root 设备读不到 /data/data，能算到的只有安装目录与外部数据。
        /// </summary>
        private void StartSizeLoad()
        {
            int generation = ++_sizeLoadGeneration;

            _apkDirMap = new Dictionary<string, List<AppInfo>>(StringComparer.OrdinalIgnoreCase);
            _appsByPackage = new Dictionary<string, AppInfo>(StringComparer.OrdinalIgnoreCase);

            foreach (AppInfo app in _apps)
            {
                if (!string.IsNullOrWhiteSpace(app.PackageName)
                    && !_appsByPackage.ContainsKey(app.PackageName))
                {
                    _appsByPackage[app.PackageName] = app;
                }

                if (string.IsNullOrWhiteSpace(app.ApkPath)) continue;

                string dir = DeviceDirectory(app.ApkPath);
                if (dir.Length == 0) continue;

                List<AppInfo> owners;
                if (!_apkDirMap.TryGetValue(dir, out owners))
                {
                    owners = new List<AppInfo>();
                    _apkDirMap[dir] = owners;
                }
                owners.Add(app);
            }

            if (_apkDirMap.Count == 0)
            {
                LoadExternalSizes(generation);
                return;
            }

            LoadApkSizeBatch(_apkDirMap.Keys.ToArray(), 0, generation);
        }

        private void LoadApkSizeBatch(string[] dirs, int start, int generation)
        {
            if (_closed || generation != _sizeLoadGeneration) return;

            if (start >= dirs.Length)
            {
                // 安装目录读完后继续算外部数据
                LoadExternalSizes(generation);
                return;
            }

            List<string> batch = new List<string>();
            int length = 0;
            int index = start;
            while (index < dirs.Length)
            {
                string quoted = "\"" + dirs[index] + "\"";
                if (batch.Count > 0 && length + quoted.Length + 1 > 6000) break;
                batch.Add(quoted);
                length += quoted.Length + 1;
                index++;
            }

            // 2>nul 只吞掉本机 adb 的 stderr：个别路径读不到时 du 仍会把其余大小打到 stdout，
            // 不能因为一条 "No such file" 把整批结果丢掉
            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { Command("shell du -sk " + string.Join(" ", batch)) + " 2>nul" },
                result =>
                {
                    ApplyApkSizes(result, generation);
                    LoadApkSizeBatch(dirs, index, generation);
                },
                err =>
                {
                    // 该批读不到就跳过，继续下一批；整体最多多花几次短命令
                    LoadApkSizeBatch(dirs, index, generation);
                    return true;
                },
                60);
        }

        /// <summary>解析 du -sk 输出：每行「KB 路径」，安装目录的结果按目录映射回应用。</summary>
        private void ApplyApkSizes(string output, int generation)
        {
            if (_closed || generation != _sizeLoadGeneration || string.IsNullOrWhiteSpace(output)) return;
            if (_apkDirMap == null) return;

            foreach (KeyValuePair<string, long> pair in ParseDuOutput(output))
            {
                List<AppInfo> owners;
                if (!_apkDirMap.TryGetValue(pair.Key, out owners)) continue;

                foreach (AppInfo app in owners)
                {
                    app.AddSize(pair.Value);
                }
            }
        }

        /// <summary>
        /// 外部数据：/sdcard/Android/data/包名。一次 du 通配所有目录，
        /// 不用逐个应用执行，shell 用户通常有读取权限，个别机型受限时自然读不到。
        /// </summary>
        private void LoadExternalSizes(int generation)
        {
            if (_closed || generation != _sizeLoadGeneration) return;

            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { Command("shell \"du -sk /sdcard/Android/data/* 2>/dev/null\"") },
                result =>
                {
                    ApplyPackageSizes(result, generation);
                    LoadInternalSizes(generation);
                },
                err =>
                {
                    LoadInternalSizes(generation);
                    return true;
                },
                90);
        }

        /// <summary>
        /// 内部数据：/data/data/包名。只有 adb 以 root 运行时才读得到，
        /// 先用 id 确认 uid=0，避免在普通设备上白跑一条注定失败的 du。
        /// </summary>
        private void LoadInternalSizes(int generation)
        {
            if (_closed || generation != _sizeLoadGeneration) return;

            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { Command("shell id") },
                result =>
                {
                    if (!string.IsNullOrEmpty(result)
                        && result.IndexOf("uid=0(", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        LoadRootDataSizes(generation);
                    }
                    else
                    {
                        FinishSizeLoad(generation);
                    }
                },
                err =>
                {
                    FinishSizeLoad(generation);
                    return true;
                },
                20);
        }

        private void LoadRootDataSizes(int generation)
        {
            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { Command("shell \"du -sk /data/data/* 2>/dev/null\"") },
                result =>
                {
                    ApplyPackageSizes(result, generation);
                    FinishSizeLoad(generation);
                },
                err =>
                {
                    FinishSizeLoad(generation);
                    return true;
                },
                120);
        }

        /// <summary>把「/路径/包名」形式的结果按最后一级目录名映射回应用。</summary>
        private void ApplyPackageSizes(string output, int generation)
        {
            if (_closed || generation != _sizeLoadGeneration || string.IsNullOrWhiteSpace(output)) return;
            if (_appsByPackage == null) return;

            foreach (KeyValuePair<string, long> pair in ParseDuOutput(output))
            {
                string path = pair.Key.TrimEnd('/');
                int slash = path.LastIndexOf('/');
                string package = slash < 0 ? path : path.Substring(slash + 1);
                if (package.Length == 0) continue;

                AppInfo app;
                if (_appsByPackage.TryGetValue(package, out app))
                {
                    app.AddSize(pair.Value);
                }
            }
        }

        private void FinishSizeLoad(int generation)
        {
            if (_closed || generation != _sizeLoadGeneration) return;

            _apkDirMap = null;
            _appsByPackage = null;

            // 占用排序下新值会改变顺序，全部读完后重排一次
            if (sortBox != null && sortBox.SelectedIndex == 3)
            {
                _view.Refresh();
            }
        }

        /// <summary>解析 du -sk 的输出为「路径 → 字节数」。</summary>
        private static Dictionary<string, long> ParseDuOutput(string output)
        {
            Dictionary<string, long> sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(output)) return sizes;

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                int split = line.IndexOf('\t');
                if (split <= 0) split = line.IndexOf(' ');
                if (split <= 0) continue;

                long kb;
                if (!long.TryParse(line.Substring(0, split).Trim(), out kb) || kb < 0) continue;

                string path = line.Substring(split + 1).Trim().Trim('"');
                if (path.Length > 0) sizes[path] = kb * 1024;
            }

            return sizes;
        }

        /// <summary>取设备路径的父目录；Windows 的 Path 不认 /，这里自己按分隔符切。</summary>
        private static string DeviceDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;

            string trimmed = path.TrimEnd('/');
            int slash = trimmed.LastIndexOf('/');
            return slash <= 0 ? string.Empty : trimmed.Substring(0, slash);
        }

        /// <summary>把查询结果组装成列表：包名、APK 路径、系统应用、停用状态、是否已卸载、Debug 标记。</summary>
        private void BuildApps(string allOutput, string systemOutput, string disabledOutput,
            string installedOutput, HashSet<string> debugPackages)
        {
            HashSet<string> system = ParsePackageNames(systemOutput);
            HashSet<string> disabled = ParsePackageNames(disabledOutput);

            // 读不到已安装集合时视为全部已安装，避免误标"已卸载"
            HashSet<string> installed = string.IsNullOrEmpty(installedOutput)
                ? null
                : ParsePackageNames(installedOutput);

            if (_resolver != null)
            {
                _resolver.Stop();
                _resolver = null;
            }

            // 排序：第三方在前（常处理），其次系统应用，已卸载的排最后
            List<KeyValuePair<string, string>> entries = ParsePackagePaths(allOutput)
                .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(x => installed != null && !installed.Contains(x.Key) ? 2 : 0)
                .ThenBy(x => system.Contains(x.Key) ? 1 : 0)
                .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // 一次 IN 查询把该设备已缓存的名称、版本、解析状态、服务标记与图标全部取回，避免逐条查库
            Dictionary<string, string> cachedLabels =
                AppLabelStore.GetLabels(_deviceKey, entries.Select(x => x.Key));
            Dictionary<string, string> cachedVersions =
                AppLabelStore.GetVersions(_deviceKey, entries.Select(x => x.Key));
            Dictionary<string, bool> cachedServices =
                AppLabelStore.GetServices(_deviceKey, entries.Select(x => x.Key));
            HashSet<string> resolvedNames =
                AppLabelStore.GetResolvedNames(_deviceKey, entries.Select(x => x.Key));
            Dictionary<string, ImageSource> cachedIcons =
                AppIconStore.GetIcons(_deviceKey, entries.Select(x => x.Key));
            HashSet<string> failedIcons =
                AppLabelStore.GetIconFailed(_deviceKey, entries.Select(x => x.Key));

            // 清掉这台设备上已经卸载/不再出现的包的缓存行与无人引用的图标，
            // 有删除时再压缩数据库，避免库文件只增不减
            int pruned = AppLabelStore.PruneMissing(_deviceKey, entries.Select(x => x.Key));
            int orphanIcons = AppIconStore.CleanupOrphans();
            if (pruned > 0 || orphanIcons > 0)
            {
                AppStore.Compact();
            }

            // 打开列表即视为这台设备的应用缓存最近被使用，供启动时的过期清理判断保留期限
            if (entries.Count > 0)
            {
                AppLabelStore.TouchDevice(_deviceKey);
            }

            _apps.Clear();
            foreach (KeyValuePair<string, string> entry in entries)
            {
                // pm list packages -s 只列"已安装"的系统应用，卸载后会缺失；
                // APK 位于系统分区同样是预装应用的证据，两者取或
                bool isSystem = system.Contains(entry.Key) || IsSystemPartitionPath(entry.Value);

                // 出现在 -u 列表里、但不在"已安装"集合中：说明已从手机上移除
                bool isUninstalled = installed != null && !installed.Contains(entry.Key);

                // 只有系统预装的安装文件还在，install-existing 才能装回来；
                // 第三方应用是完整卸载（APK 已删除），列出来也只能恢复失败，直接跳过
                if (isUninstalled && !isSystem)
                {
                    continue;
                }

                AppInfo app = new AppInfo
                {
                    PackageName = entry.Key,
                    ApkPath = entry.Value,
                    IsSystem = isSystem,
                    IsDisabled = disabled.Contains(entry.Key),
                    IsUninstalled = isUninstalled,
                    IsDebug = debugPackages != null && debugPackages.Contains(entry.Key)
                };

                string cached;
                if (cachedLabels.TryGetValue(entry.Key, out cached) && !string.IsNullOrEmpty(cached))
                {
                    app.DisplayName = cached;
                    app.FromCache = true;
                }

                string cachedVersion;
                if (cachedVersions.TryGetValue(entry.Key, out cachedVersion))
                {
                    app.VersionName = cachedVersion;
                }

                // 名称已解析（含"确定无名称"）：下次不再列入待解析队列，避免反复拉 arsc
                if (resolvedNames.Contains(entry.Key))
                {
                    app.NameResolved = true;
                }

                // 系统服务标记按包名复用（包名唯一），命中即立即显示，不必等后台解析 manifest
                bool cachedService;
                if (cachedServices.TryGetValue(entry.Key, out cachedService))
                {
                    app.IsService = cachedService;
                }

                // 已缓存的图标直接用；没有则显示默认 Android 图标，等后台解析补齐
                ImageSource icon;
                bool hasCachedIcon = cachedIcons.TryGetValue(entry.Key, out icon) && icon != null;
                if (hasCachedIcon)
                {
                    app.Icon = icon;
                }
                app.IconSettled = hasCachedIcon || failedIcons.Contains(entry.Key);

                _apps.Add(app);
            }
        }

        private void FinishLoad(string warning)
        {
            _loading = false;
            _resolveStoppedByUser = false;
            SetLoading(false, null);
            _view.Refresh();
            UpdateEmptyHint();
            UpdateCounts();

            if (_apps.Count == 0)
            {
                SetStatus(string.IsNullOrEmpty(warning) ? L.Get("S1795") : warning, ErrorBrush);
                return;
            }

            StartResolving();
            ApplySort();
            StartSizeLoad();

            if (!string.IsNullOrEmpty(warning))
            {
                SetStatus(warning, ErrorBrush);
            }
            else
            {
                SetStatus(L.Get("S0729") + " " + _apps.Count + " " + L.Get("S1796"), NormalBrush);
            }
        }

        /// <summary>解析 “pm list packages -f” 的输出：package:&lt;apk路径&gt;=&lt;包名&gt;。</summary>
        private static List<KeyValuePair<string, string>> ParsePackagePaths(string output)
        {
            List<KeyValuePair<string, string>> entries = new List<KeyValuePair<string, string>>();
            foreach (string line in PackageLines(output))
            {
                string payload = line.Substring("package:".Length).Trim();
                // 路径里也可能带 '='（如 ~~pOVA56k9...== ），所以从右侧切
                int split = payload.LastIndexOf('=');
                if (split <= 0 || split >= payload.Length - 1)
                {
                    continue;
                }

                string path = payload.Substring(0, split).Trim();
                string package = payload.Substring(split + 1).Trim();
                if (path.Length == 0 || package.Length == 0)
                {
                    continue;
                }

                entries.Add(new KeyValuePair<string, string>(package, path));
            }
            return entries;
        }

        /// <summary>
        /// APK 是否位于系统只读分区：这类文件不随卸载被删除，install-existing 能装回来；
        /// 第三方应用装在 /data/app，完整卸载后文件已删，恢复会失败。
        /// </summary>
        private static bool IsSystemPartitionPath(string apkPath)
        {
            if (string.IsNullOrEmpty(apkPath))
            {
                return false;
            }

            string[] roots =
            {
                "/system/", "/system_ext/", "/product/", "/vendor/",
                "/odm/", "/oem/", "/apex/", "/my_"
            };

            foreach (string root in roots)
            {
                if (apkPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>解析 “pm list packages -s/-d” 的输出：每行 package:&lt;包名&gt;。</summary>
        private static HashSet<string> ParsePackageNames(string output)
        {
            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in PackageLines(output))
            {
                string payload = line.Substring("package:".Length).Trim();
                if (payload.Length > 0)
                {
                    names.Add(payload);
                }
            }
            return names;
        }

        /// <summary>只留 package: 开头的行，过滤 cmd.exe 的回显与提示符。</summary>
        private static IEnumerable<string> PackageLines(string output)
        {
            if (string.IsNullOrEmpty(output))
            {
                yield break;
            }

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.StartsWith("package:", StringComparison.OrdinalIgnoreCase))
                {
                    yield return line;
                }
            }
        }

        // ------------------------------------------------------------ 应用名解析

        private void StartResolving()
        {
            // 已卸载的应用不参与自动解析：先恢复才有意义，避免白拉几百 MB 资源
            // 版本首次引入时旧缓存没有该列，VersionName 为 null 的应用也解析一次（写入后不再重复）
            List<AppInfo> pending = _apps
                .Where(a => !a.IsUninstalled
                    && (!a.NameResolved || a.VersionName == null || !a.IconSettled))
                .ToList();
            if (pending.Count == 0)
            {
                progressText.Text = string.Empty;
                stopResolveButton.Visibility = Visibility.Collapsed;
                return;
            }

            // 每个应用要读两次 APK，单次几十到几百毫秒，多开几个并发才能在有几百个应用时快速填满
            _resolver = new AppLabelResolver(AdbPath, DeviceInfo.SerialArg, _deviceKey, Dispatcher,
                message => SetStatus(message, NormalBrush), 6);
            _resolver.ItemResolved += Resolver_ItemResolved;
            _resolver.ItemIconResolved += Resolver_IconResolved;
            _resolver.Aborted += Resolver_Aborted;

            progressText.Text = L.Get("S2565") + pending.Count;
            stopResolveButton.Visibility = Visibility.Visible;
            _resolver.Start(pending);
        }

        private void Resolver_ItemResolved(AppInfo app, string label, string version, int done, int total)
        {
            if (!string.IsNullOrEmpty(label))
            {
                app.DisplayName = label;
            }

            if (version != null)
            {
                app.VersionName = version;
            }

            // 系统服务标记是异步回填的：状态栏计数实时刷新；“系统应用/系统服务”的筛选结果随之变化
            if (app.IsService)
            {
                UpdateCounts();
                if (_filterIndex == 2 || _filterIndex == 4)
                {
                    _view.Refresh();
                }
            }

            if (done >= total)
            {
                progressText.Text = string.Empty;
                stopResolveButton.Visibility = Visibility.Collapsed;
            }
            else
            {
                progressText.Text = L.Get("S1797") + " " + done + "/" + total;
            }
        }

        private void Resolver_IconResolved(AppInfo app)
        {
            ImageSource image = AppIconStore.GetIcon(_deviceKey, app.PackageName);
            if (image != null)
            {
                app.Icon = image;
                app.IconSettled = true;
            }
        }

        private void Resolver_Aborted(string message)
        {
            progressText.Text = string.Empty;
            stopResolveButton.Visibility = Visibility.Collapsed;
            SetStatus(message, ErrorBrush);
        }

        /// <summary>手动停止名称解析：已解析的保留并已写入缓存，未解析的继续显示包名。</summary>
        private void StopResolve_Click(object sender, RoutedEventArgs e)
        {
            if (_resolver == null) return;

            _resolveStoppedByUser = true;
            SuspendResolving();
            progressText.Text = string.Empty;
            SetStatus(L.Get("S1798"), NormalBrush);
        }

        private void ReResolveName(AppInfo app)
        {
            ReResolveNames(new[] { app });
        }

        private void ReResolveNames(IEnumerable<AppInfo> apps)
        {
            AppInfo[] targets = apps.Where(a => a != null && !a.IsBusy).Distinct().ToArray();
            if (targets.Length == 0) return;

            foreach (AppInfo app in targets)
            {
                app.DisplayName = null;
                app.IsBusy = true;
            }

            int concurrency = Math.Min(6, Math.Max(1, targets.Length));
            // 手动重新解析要连图标一起重取：普通解析遇到缓存会直接跳过取图，
            // 应用换过图标后一直显示旧图，就是因为缓存键只有设备加包名，看不到版本变化
            AppLabelResolver resolver = new AppLabelResolver(AdbPath, DeviceInfo.SerialArg, _deviceKey, Dispatcher,
                message => SetStatus(message, NormalBrush), concurrency, forceRefresh: true);

            resolver.ItemIconResolved += Resolver_IconResolved;
            resolver.ItemResolved += (target, label, version, done, total) =>
            {
                target.IsBusy = false;
                if (!string.IsNullOrEmpty(label))
                {
                    target.DisplayName = label;
                    SetStatus(L.Get("S1799") + label + "（" + done + "/" + total + "）", OkBrush);
                }
                else
                {
                    SetStatus(L.Get("S1800") + target.PackageName + "（" + done + "/" + total + "）", ErrorBrush);
                }
            };

            resolver.Start(targets);
        }

        // ------------------------------------------------------------ 行内操作

        /// <summary>
        /// 统一的操作确认：系统应用 / 系统服务会先提示风险并使用警告图标，
        /// 普通应用只显示操作说明。返回 true 表示用户确认继续。
        /// </summary>
        private bool ConfirmAction(AppInfo app, string title, string normal, string risk,
            MessageBoxImage normalIcon = MessageBoxImage.Question)
        {
            bool sensitive = app != null && (app.IsSystem || app.IsService);
            MessageBoxImage icon = sensitive ? MessageBoxImage.Warning : normalIcon;

            // 主按钮文案直接用操作名（“确认卸载” → “卸载”），危险操作显示红色
            string confirmText = !string.IsNullOrEmpty(title)
                && title.StartsWith("确认", StringComparison.Ordinal)
                ? title.Substring(2)
                : L.Get("S0010");

            return Dialogs.Confirm(BuildConfirmText(app, normal, risk), title, this,
                confirmText, danger: normalIcon == MessageBoxImage.Warning, icon: icon);
        }

        /// <summary>
        /// 构造确认文案：系统应用 / 系统服务先说明身份与风险，再写操作本身；
        /// 普通应用只有操作说明。拆成静态方法便于单独验证文案。
        /// </summary>
        internal static string BuildConfirmText(AppInfo app, string normal, string risk)
        {
            if (app == null || (!app.IsSystem && !app.IsService))
            {
                return normal ?? string.Empty;
            }

            StringBuilder text = new StringBuilder();
            text.AppendLine(app.IsService
                ? L.Get("S1801") + app.Title + L.Get("S1802")
                : L.Get("S1801") + app.Title + L.Get("S1803"));
            text.AppendLine(risk);
            text.AppendLine();
            text.Append(normal);
            return text.ToString();
        }

        private void ToggleApp_Click(object sender, RoutedEventArgs e)
        {
            AppInfo app = GetApp(sender);
            if (app == null) return;

            SelectOnly(app);
            ExecuteActions(new[] { app }, AppAction.Toggle);
        }

        private void UninstallApp_Click(object sender, RoutedEventArgs e)
        {
            AppInfo app = GetApp(sender);
            if (app == null) return;

            SelectOnly(app);
            ExecuteActions(new[] { app }, AppAction.Uninstall);
        }

        private void More_Click(object sender, RoutedEventArgs e)
        {
            Button button = sender as Button;
            AppInfo app = button == null ? null : button.DataContext as AppInfo;
            if (app == null) return;

            SelectOnly(app);

            Style itemStyle = TryFindResource("UserMenuItemStyle") as Style;
            ContextMenu menu = new ContextMenu();

            menu.Items.Add(CreateMenuItem(L.Get("S1804"), itemStyle, () => OpenAppDetail(app), "IconInfo"));
            menu.Items.Add(CreateMenuItem(L.Get("S1805"), itemStyle, () => OpenApp(app), "IconPlay"));
            menu.Items.Add(CreateMenuItem(L.Get("S1806"), itemStyle, () => OpenSystemSettings(app), "IconGear"));
            menu.Items.Add(CreateMenuItem(L.Get("S0278"), itemStyle, () => ClearData(app), "IconEraser"));
            menu.Items.Add(CreateMenuItem(L.Get("S0280"), itemStyle, () => ForceStop(app), "IconStop"));
            menu.Items.Add(new Separator());
            menu.Items.Add(CreateMenuItem(L.Get("S1807"), itemStyle, () => CopyText(app.PackageName, L.Get("S1387")), "IconCopy"));
            menu.Items.Add(CreateMenuItem(L.Get("S1808"), itemStyle, () => CopyText(app.ApkPath, L.Get("S1809")), "IconCopy"));
            menu.Items.Add(CreateMenuItem(L.Get("S1810"), itemStyle, () => CopyAppInfo(app), "IconCopy"));
            menu.Items.Add(new Separator());
            menu.Items.Add(CreateMenuItem(L.Get("S0282"), itemStyle, () => ExportApk(app), "IconDownload"));
            menu.Items.Add(CreateMenuItem(L.Get("S1811"), itemStyle, () => LaunchTimed(app), "IconPulse"));
            menu.Items.Add(CreateMenuItem(L.Get("S0124"), itemStyle, () => ReResolveName(app), "IconSearch"));

            menu.PlacementTarget = button;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }

        /// <summary>
        /// 应用详情与权限：解析 dumpsys package 展示版本、SDK、路径与标记，
        /// 运行时权限可以直接授予或撤销。窗口按设备与包名各留一个。
        /// </summary>
        private void OpenAppDetail(AppInfo app)
        {
            if (app == null || DeviceInfo == null) return;

            string deviceKey = string.IsNullOrEmpty(_deviceKey) ? DeviceInfo.DeviceMark : _deviceKey;
            AppDetailWindow.ShowSingle(new AppDetailWindow(
                AdbPath, DeviceInfo.SerialArg, DeviceInfo.ShowDeviceName, deviceKey, app));
        }

        /// <summary>
        /// 打开应用：只解析 LAUNCHER 组件后正常启动，不 force-stop、不测速。
        /// 「启动并测速」会先结束进程做冷启动，日常打开应用反而用不上这个窗口。
        /// </summary>
        private void OpenApp(AppInfo app)
        {
            if (app == null) return;

            if (app.IsUninstalled)
            {
                SetStatus(L.Get("S1812"), ErrorBrush);
                ShowActionTip(L.Get("S1813"), false);
                return;
            }

            SetStatus(L.Get("S1814"), NormalBrush, false);
            CmdExecutor.ExecuteCommandAndReturnAsync(
                Command("shell cmd package resolve-activity --brief -c android.intent.category.LAUNCHER "
                    + app.PackageName),
                result =>
                {
                    string component = FindLauncherComponent(result);
                    if (component == null)
                    {
                        SetStatus(L.Get("S1815"), ErrorBrush);
                        ShowActionTip(L.Get("S1816"), false);
                        return;
                    }

                    LaunchComponent(app, component);
                },
                err =>
                {
                    string reason = FirstMeaningfulLine(err);
                    SetStatus(L.Get("S1817") + reason, ErrorBrush);
                    ShowActionTip(L.Get("S1817") + reason, false);
                    return true;
                });
        }

        private void LaunchComponent(AppInfo app, string component)
        {
            SetStatus(L.Get("S1818") + " " + app.Title + "…", NormalBrush, false);
            CmdExecutor.ExecuteCommandAndReturnAsync(
                Command("shell am start -n " + component),
                result =>
                {
                    if (LooksLikeFailure(result))
                    {
                        string reason = FirstMeaningfulLine(result);
                        SetStatus(L.Get("S1819") + reason, ErrorBrush);
                        ShowActionTip(L.Get("S1819") + reason, false);
                        return;
                    }

                    SetStatus(L.Get("S1157") + " " + app.Title, OkBrush);
                    ShowActionTip(L.Get("S1157") + app.Title, true);
                },
                err =>
                {
                    // 应用已经在前台时部分 ROM 把 am 的 Warning 写到 stderr，界面确实已经切过去
                    if (IsDeliveredWarningOnly(err))
                    {
                        SetStatus(L.Get("S1157") + " " + app.Title, OkBrush);
                        ShowActionTip(L.Get("S1157") + app.Title, true);
                        return true;
                    }

                    string reason = FirstMeaningfulLine(err);
                    SetStatus(L.Get("S1819") + reason, ErrorBrush);
                    ShowActionTip(L.Get("S1819") + reason, false);
                    return true;
                });
        }

        /// <summary>
        /// 打开系统设置页：跳到该应用在系统设置里的详情页，特殊权限、存储、通知等入口都在那里。
        /// 个别定制 ROM 没有这个 Activity，失败时把设备返回的原因直接显示出来。
        /// </summary>
        private void OpenSystemSettings(AppInfo app)
        {
            if (app == null || string.IsNullOrWhiteSpace(app.PackageName)) return;

            SetStatus(L.Get("S1820"), NormalBrush, false);
            CmdExecutor.ExecuteCommandAndReturnAsync(
                Command("shell am start -a android.settings.APPLICATION_DETAILS_SETTINGS -d package:"
                    + app.PackageName),
                result =>
                {
                    if (LooksLikeFailure(result))
                    {
                        string reason = FirstMeaningfulLine(result);
                        SetStatus(L.Get("S1821") + reason, ErrorBrush);
                        ShowActionTip(L.Get("S1821") + reason, false);
                        return;
                    }

                    SetStatus(L.Get("S1822"), OkBrush);
                    ShowActionTip(L.Get("S1823"), true);
                },
                err =>
                {
                    if (IsDeliveredWarningOnly(err))
                    {
                        SetStatus(L.Get("S1822"), OkBrush);
                        ShowActionTip(L.Get("S1823"), true);
                        return true;
                    }

                    string reason = FirstMeaningfulLine(err);
                    SetStatus(L.Get("S1821") + reason, ErrorBrush);
                    ShowActionTip(L.Get("S1821") + reason, false);
                    return true;
                });
        }

        /// <summary>复制一份可读的应用信息：名称、包名、版本、归属、状态与 APK 路径。</summary>
        private void CopyAppInfo(AppInfo app)
        {
            if (app == null) return;

            StringBuilder text = new StringBuilder();
            text.AppendLine(L.Get("S1824") + app.Title);
            text.AppendLine(L.Get("S1825") + app.PackageName);
            text.AppendLine(L.Get("S1826") + (app.HasVersion ? app.VersionName : L.Get("S1412")));
            text.AppendLine(L.Get("S1827") + app.TypeText);
            text.AppendLine(L.Get("S1521") + app.StatusText);
            text.AppendLine("Debug：" + (app.IsDebug ? L.Get("S1393") : L.Get("S1394")));
            text.AppendLine(L.Get("S1828") + (string.IsNullOrWhiteSpace(app.ApkPath) ? L.Get("S1412") : app.ApkPath));
            text.AppendLine(L.Get("S1829") + (app.HasSize ? app.SizeText : L.Get("S1412")));

            CopyText(text.ToString().TrimEnd(), L.Get("S1830"));
        }

        /// <summary>am / pm 的失败信息写在 stdout 里，只挑首行用于状态与提示。</summary>
        private static bool LooksLikeFailure(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return false;

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0 || IsDeliveredWarning(line)) continue;

                if (line.IndexOf("Error", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("Exception", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 应用已经在前台、或同一个 task 被带到最前时，am 只回一行 Warning 说明没有新建实例，
        /// 屏幕上确实已经切到该应用，不能当成打开失败。
        /// </summary>
        private static bool IsDeliveredWarning(string line)
        {
            if (line == null || line.IndexOf("Activity not started", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return false;
            }

            return line.IndexOf("delivered to currently running top-most instance",
                       StringComparison.OrdinalIgnoreCase) >= 0
                || line.IndexOf("task has been brought to the front", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>整段输出只有上面那类 Warning，用于 stderr 通道的判定。</summary>
        private static bool IsDeliveredWarningOnly(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;

            bool found = false;
            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (!IsDeliveredWarning(line)) return false;
                found = true;
            }

            return found;
        }

        private void ForceStop(AppInfo app)
        {
            ExecuteActions(new[] { app }, AppAction.ForceStop);
        }

        /// <summary>清除全部数据：会连同缓存一起删除，不可撤销。</summary>
        private void ClearData(AppInfo app)
        {
            ExecuteActions(new[] { app }, AppAction.ClearData);
        }

        private void CopyText(string text, string name)
        {
            try
            {
                Clipboard.SetText(text ?? string.Empty);
                SetStatus(L.Get("S1214") + name, OkBrush);
                ShowActionTip(L.Get("S1214") + name, true);
            }
            catch (Exception)
            {
                SetStatus(L.Get("S0112") + name + L.Get("S0203"), ErrorBrush);
                ShowActionTip(L.Get("S0112") + name + L.Get("S0203"), false);
            }
        }

        /// <summary>单行菜单入口：按单个应用走统一的导出流程，同样有进度显示。</summary>
        private void ExportApk(AppInfo app)
        {
            if (app == null) return;
            ExportApks(new[] { app });
        }

        /// <summary>
        /// 导出 APK：选择一次目标文件夹，把选中应用的安装包逐个 pull 到本地。
        /// 单个与多个共用同一流程，状态栏显示「导出 APK 2/5 · 应用名」。
        /// split 应用会先用 pm path 取回全部分片并打包为 .apks，导出后可被安装列表直接识别。
        /// </summary>
        private void ExportApks(IEnumerable<AppInfo> apps)
        {
            if (_batchBusy || apps == null) return;

            AppInfo[] targets = apps.Where(a => a != null).Distinct().ToArray();
            if (targets.Length == 0)
            {
                SetStatus(L.Get("S1831"), ErrorBrush);
                return;
            }

            if (!targets.Any(a => !string.IsNullOrWhiteSpace(a.ApkPath)))
            {
                SetStatus(L.Get("S1832"), ErrorBrush);
                ShowActionTip(L.Get("S1833"), false);
                return;
            }

            string folder;
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog())
            {
                dialog.Description = targets.Length > 1
                    ? L.Get("S1834") + " " + targets.Length + " " + L.Get("S1835")
                    : L.Get("S1836");
                dialog.ShowNewFolderButton = true;
                if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
                folder = dialog.SelectedPath;
            }

            if (string.IsNullOrWhiteSpace(folder)) return;

            _exportFolder = folder;
            ExecuteActions(targets, AppAction.Export);
        }

        private static bool IsExportedApkValid(string path)
        {
            try
            {
                return System.IO.File.Exists(path) && new System.IO.FileInfo(path).Length > 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 导出一个应用：先查 pm path 取全部安装包路径，单包导出 .apk，
        /// split 应用把 base 与各个 split 一并打包成 .apks，避免只拿到 base.apk 无法回装。
        /// </summary>
        private void ExportAppAsync(AppInfo app, int index, int total, Action<AppExportOutcome, string> done)
        {
            if (app == null)
            {
                done(AppExportOutcome.Failed, L.Get("S1837"));
                return;
            }

            string package = (app.PackageName ?? string.Empty).Trim();
            if (package.Length == 0)
            {
                done(AppExportOutcome.Failed, L.Get("S1838"));
                return;
            }

            if (string.IsNullOrWhiteSpace(_exportFolder))
            {
                done(AppExportOutcome.Failed, L.Get("S1839"));
                return;
            }

            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { Command("shell pm path " + package) },
                result =>
                {
                    List<string> paths = ParsePmPaths(result);
                    if (paths.Count == 0 && !string.IsNullOrWhiteSpace(app.ApkPath))
                    {
                        paths.Add(app.ApkPath.Trim());
                    }

                    if (paths.Count == 0)
                    {
                        done(AppExportOutcome.Failed, DescribePmPathFailure(result));
                        return;
                    }

                    BeginExportPaths(app, package, paths, index, total, done);
                },
                err =>
                {
                    if (!string.IsNullOrWhiteSpace(app.ApkPath))
                    {
                        BeginExportPaths(app, package, new List<string> { app.ApkPath.Trim() }, index, total, done);
                    }
                    else
                    {
                        done(AppExportOutcome.Failed, L.Get("S1840") + FirstLine(err));
                    }
                    return true;
                },
                30);
        }

        private void BeginExportPaths(AppInfo app, string package, List<string> paths, int index, int total,
            Action<AppExportOutcome, string> done)
        {
            string baseName = SafeExportFileName(package);
            string title = app.Title;

            if (paths.Count <= 1)
            {
                string destination = Path.Combine(_exportFolder, baseName + ".apk");
                ExportSingleApkAsync(paths[0], destination, index, total, title, done);
                return;
            }

            string archivePath = Path.Combine(_exportFolder, baseName + ".apks");
            ExportSplitApksAsync(paths, archivePath, index, total, title, done);
        }

        private static List<string> ParsePmPaths(string output)
        {
            var paths = new List<string>();
            if (string.IsNullOrWhiteSpace(output)) return paths;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                const string prefix = "package:";
                if (!line.StartsWith(prefix, StringComparison.Ordinal)) continue;

                string path = line.Substring(prefix.Length).Trim();
                if (path.Length == 0 || !seen.Add(path)) continue;
                paths.Add(path);
            }
            return paths;
        }

        private static string DescribePmPathFailure(string result)
        {
            string line = FirstMeaningfulLine(result);
            if (string.IsNullOrWhiteSpace(line) || line == "未知错误")
            {
                return L.Get("S1841");
            }
            return L.Get("S1840") + line;
        }

        private static string SafeExportFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "app";

            foreach (char c in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(c, '_');
            }
            name = name.Trim().TrimEnd('.');
            return name.Length == 0 ? "app" : name;
        }

        private static string SafeApkEntryName(string remotePath, int fallbackIndex)
        {
            string normalized = (remotePath ?? string.Empty).Replace('\\', '/');
            int slash = normalized.LastIndexOf('/');
            string name = slash >= 0 ? normalized.Substring(slash + 1) : normalized;
            if (string.IsNullOrWhiteSpace(name)) name = "split-" + fallbackIndex + ".apk";

            foreach (char c in Path.GetInvalidFileNameChars())
            {
                name = name.Replace(c, '_');
            }
            if (!name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)) name += ".apk";
            return name;
        }

        private void UpdateExportProgress(int index, int total, string title, string detail)
        {
            if (_closed) return;

            string text = L.Get("S0282") + " " + (index + 1) + "/" + total;
            if (!string.IsNullOrWhiteSpace(title)) text += " · " + title;
            if (!string.IsNullOrWhiteSpace(detail)) text += " " + detail;
            progressText.Text = text;
        }

        private void ExportSingleApkAsync(string remotePath, string destination, int index, int total, string title,
            Action<AppExportOutcome, string> done)
        {
            UpdateExportProgress(index, total, title, null);

            try
            {
                if (File.Exists(destination)) File.Delete(destination);
            }
            catch (Exception ex)
            {
                done(AppExportOutcome.Failed, L.Get("S1842") + ex.Message);
                return;
            }

            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { Command("pull \"" + remotePath + "\" \"" + destination + "\"") },
                result =>
                {
                    if (IsExportedApkValid(destination))
                    {
                        done(AppExportOutcome.Success, null);
                        return;
                    }

                    TryDeleteFile(destination);
                    string detail = string.IsNullOrWhiteSpace(result)
                        ? L.Get("S1843")
                        : FirstMeaningfulLine(result);
                    done(AppExportOutcome.Failed, detail);
                },
                err =>
                {
                    // adb pull 可能边输出进度边写 stderr，以文件是否落盘为准
                    if (IsExportedApkValid(destination))
                    {
                        done(AppExportOutcome.Success, null);
                    }
                    else
                    {
                        TryDeleteFile(destination);
                        done(AppExportOutcome.Failed,
                            string.IsNullOrWhiteSpace(err) ? L.Get("S1844") : FirstLine(err));
                    }
                    return true;
                },
                600);
        }

        private void ExportSplitApksAsync(List<string> remotePaths, string archivePath, int index, int total,
            string title, Action<AppExportOutcome, string> done)
        {
            string tempDir = Path.Combine(Globals.CacheDirectory, "apk-export-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tempDir);
                if (File.Exists(archivePath)) File.Delete(archivePath);
            }
            catch (Exception ex)
            {
                TryDeleteDirectory(tempDir);
                done(AppExportOutcome.Failed, L.Get("S1845") + ex.Message);
                return;
            }

            var files = new List<KeyValuePair<string, string>>();
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < remotePaths.Count; i++)
            {
                string name = SafeApkEntryName(remotePaths[i], i + 1);
                string unique = name;
                int suffix = 2;
                while (!usedNames.Add(unique))
                {
                    unique = Path.GetFileNameWithoutExtension(name) + "-" + suffix
                        + Path.GetExtension(name);
                    suffix++;
                }
                files.Add(new KeyValuePair<string, string>(remotePaths[i], Path.Combine(tempDir, unique)));
            }

            Action<int> pullNext = null;
            pullNext = i =>
            {
                if (_batchCancelled || _closed)
                {
                    TryDeleteDirectory(tempDir);
                    done(AppExportOutcome.Skipped, null);
                    return;
                }

                if (i >= files.Count)
                {
                    CreateApksArchiveAsync(archivePath, files, tempDir, index, total, title, done);
                    return;
                }

                UpdateExportProgress(index, total, title, L.Get("S1846") + " " + (i + 1) + "/" + files.Count);
                string remote = files[i].Key;
                string local = files[i].Value;
                string entryName = Path.GetFileName(local);

                CmdExecutor.ExecuteCommandAndReturnAsync(
                    new[] { Command("pull \"" + remote + "\" \"" + local + "\"") },
                    result =>
                    {
                        if (!IsExportedApkValid(local))
                        {
                            TryDeleteDirectory(tempDir);
                            string detail = string.IsNullOrWhiteSpace(result)
                                ? L.Get("S1843")
                                : FirstMeaningfulLine(result);
                            done(AppExportOutcome.Failed, L.Get("S1846") + " " + entryName + " " + L.Get("S1847") + detail);
                            return;
                        }
                        pullNext(i + 1);
                    },
                    err =>
                    {
                        if (IsExportedApkValid(local))
                        {
                            pullNext(i + 1);
                        }
                        else
                        {
                            TryDeleteDirectory(tempDir);
                            done(AppExportOutcome.Failed,
                                L.Get("S1846") + " " + entryName + " " + L.Get("S1847") + FirstLine(err));
                        }
                        return true;
                    },
                    600);
            };

            pullNext(0);
        }

        private void CreateApksArchiveAsync(string archivePath, List<KeyValuePair<string, string>> files,
            string tempDir, int index, int total, string title, Action<AppExportOutcome, string> done)
        {
            if (_batchCancelled || _closed)
            {
                TryDeleteDirectory(tempDir);
                done(AppExportOutcome.Skipped, null);
                return;
            }

            UpdateExportProgress(index, total, title, L.Get("S1848") + " " + files.Count + " " + L.Get("S1849"));
            string partialPath = archivePath + ".part";

            Task.Run(() =>
            {
                string error = null;
                try
                {
                    using (var fs = new FileStream(partialPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                    using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
                    {
                        foreach (var file in files)
                        {
                            string entryName = Path.GetFileName(file.Value);
                            ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
                            using (Stream output = entry.Open())
                            using (var input = new FileStream(file.Value, FileMode.Open, FileAccess.Read, FileShare.Read))
                            {
                                input.CopyTo(output);
                            }
                        }
                    }

                    if (!IsExportedApkValid(partialPath))
                    {
                        throw new IOException("压缩包未生成有效文件");
                    }
                    if (File.Exists(archivePath)) File.Delete(archivePath);
                    File.Move(partialPath, archivePath);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    TryDeleteFile(partialPath);
                }
                finally
                {
                    TryDeleteDirectory(tempDir);
                }

                try
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (_closed) return;
                        if (error != null)
                        {
                            done(AppExportOutcome.Failed, L.Get("S2566") + error);
                        }
                        else
                        {
                            done(AppExportOutcome.Success, null);
                        }
                    }));
                }
                catch
                {
                    // 窗口关闭后 Dispatcher 已停止，临时目录已经清理，无需再回调界面
                }
            });
        }

        private static void TryDeleteFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static void TryDeleteDirectory(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
        }

        /// <summary>
        /// 启动并测速：先解析 LAUNCHER 组件，再停止应用并重新启动一次，
        /// 把 TotalTime / WaitTime / 启动方式展示出来。会真的拉起应用，属于用户主动操作。
        /// </summary>
        private void LaunchTimed(AppInfo app)
        {
            if (app == null) return;

            SetStatus(L.Get("S1814"), NormalBrush, false);
            CmdExecutor.ExecuteCommandAndReturnAsync(
                Command("shell cmd package resolve-activity --brief -c android.intent.category.LAUNCHER "
                    + app.PackageName),
                result =>
                {
                    string component = FindLauncherComponent(result);
                    if (component == null)
                    {
                        SetStatus(L.Get("S1815"), ErrorBrush);
                        ShowActionTip(L.Get("S1816"), false);
                        return;
                    }

                    StopAndLaunchTimed(app, component);
                },
                err =>
                {
                    string reason = FirstMeaningfulLine(err);
                    SetStatus(L.Get("S1817") + reason, ErrorBrush);
                    ShowActionTip(L.Get("S1817") + reason, false);
                    return true;
                });
        }

        private void StopAndLaunchTimed(AppInfo app, string component)
        {
            SetStatus(L.Get("S1850"), NormalBrush, false);
            CmdExecutor.ExecuteCommandAndReturnAsync(
                Command("shell am force-stop \"" + app.PackageName + "\""),
                result => StartTimed(app, component),
                err =>
                {
                    StartTimed(app, component);
                    return true;
                });
        }

        private void StartTimed(AppInfo app, string component)
        {
            SetStatus(L.Get("S1851"), NormalBrush, false);
            CmdExecutor.ExecuteCommandAndReturnAsync(
                Command("shell am start -W -n " + component),
                launchResult =>
                {
                    int total = ExtractNumber(launchResult, "TotalTime:");
                    int wait = ExtractNumber(launchResult, "WaitTime:");
                    bool started = launchResult.IndexOf("Status: ok", StringComparison.OrdinalIgnoreCase) >= 0
                        || total > 0
                        || wait > 0;
                    if (!started)
                    {
                        string reason = FirstMeaningfulLine(launchResult);
                        SetStatus(L.Get("S1852") + reason, ErrorBrush);
                        ShowActionTip(L.Get("S1852") + reason, false);
                        return;
                    }

                    string state = ExtractWord(launchResult, "LaunchState:");
                    StringBuilder text = new StringBuilder();
                    text.AppendLine(L.Get("S1824") + DescribeAppLabel(app.PackageName));
                    text.AppendLine(L.Get("S1853") + component);
                    if (!string.IsNullOrEmpty(state))
                    {
                        text.AppendLine(L.Get("S1854") + DescribeLaunchState(state));
                    }
                    text.AppendLine(total > 0
                        ? "TotalTime：" + total + " " + L.Get("S1855")
                        : L.Get("S1856"));
                    text.AppendLine(wait > 0
                        ? "WaitTime：" + wait + " " + L.Get("S1857")
                        : L.Get("S1858"));

                    SetStatus(total > 0 ? L.Get("S1859") + " " + total + " ms" : L.Get("S1860"), OkBrush);
                    Dialogs.Show(text.ToString().TrimEnd(), L.Get("S1861"),
                        MessageBoxImage.Information, this);
                },
                err =>
                {
                    string reason = FirstMeaningfulLine(err);
                    SetStatus(L.Get("S1852") + reason, ErrorBrush);
                    ShowActionTip(L.Get("S1852") + reason, false);
                    return true;
                });
        }

        /// <summary>从缓存里取应用名，取不到就用包名。</summary>
        private string DescribeAppLabel(string packageName)
        {
            try
            {
                Dictionary<string, string> labels = AppLabelStore.GetLabels(_deviceKey, new[] { packageName });
                string label;
                if (labels.TryGetValue(packageName, out label) && !string.IsNullOrWhiteSpace(label))
                {
                    return label;
                }
            }
            catch (Exception)
            {
                // 取不到名称不影响测速结果
            }
            return packageName;
        }

        /// <summary>解析 resolve-activity 的输出：最后一行形如 com.pkg/.MainActivity。</summary>
        private static string FindLauncherComponent(string output)
        {
            if (string.IsNullOrWhiteSpace(output)) return null;

            string found = null;
            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.IndexOf('/') < 0) continue;
                if (line.IndexOf(' ') >= 0) continue;
                if (!line.Contains(".")) continue;

                found = line;
            }
            return found;
        }

        /// <summary>取「关键字 数字」里的数字，取不到返回 0。</summary>
        private static int ExtractNumber(string text, string key)
        {
            if (string.IsNullOrEmpty(text)) return 0;

            int index = text.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return 0;

            int start = index + key.Length;
            while (start < text.Length && (text[start] == ' ' || text[start] == '\t')) start++;

            int end = start;
            while (end < text.Length && char.IsDigit(text[end])) end++;

            int value;
            return end > start && int.TryParse(text.Substring(start, end - start), out value) ? value : 0;
        }

        /// <summary>取「关键字 单词」里的单词，取不到返回 null。</summary>
        private static string ExtractWord(string text, string key)
        {
            if (string.IsNullOrEmpty(text)) return null;

            int index = text.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return null;

            int start = index + key.Length;
            while (start < text.Length && (text[start] == ' ' || text[start] == '\t')) start++;

            int end = start;
            while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;

            return end > start ? text.Substring(start, end - start).Trim() : null;
        }

        private static string DescribeLaunchState(string state)
        {
            switch ((state ?? string.Empty).Trim().ToUpperInvariant())
            {
                case "COLD": return L.Get("S1862");
                case "WARM": return L.Get("S1863");
                case "HOT": return L.Get("S1864");
                default: return state;
            }
        }

        /// <summary>挑一行适合放进提示的错误信息。</summary>
        private static string FirstMeaningfulLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return L.Get("S0916");

            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                return line.Length > 160 ? line.Substring(0, 160) : line;
            }
            return text.Trim();
        }

        /// <summary>单条/多选统一执行入口：顺序执行、逐条更新行状态、最后汇总结果。</summary>
        private void ExecuteActions(IEnumerable<AppInfo> apps, AppAction action)
        {
            if (_batchBusy || apps == null) return;

            AppInfo[] targets = apps.Where(a => a != null && !a.IsBusy).Distinct().ToArray();
            if (targets.Length == 0)
            {
                SetStatus(apps.Any(a => a != null)
                    ? L.Get("S1865")
                    : L.Get("S1831"), ErrorBrush);
                return;
            }

            // 导出不需要二次确认：选好目标文件夹本身就是明确意图
            if (action != AppAction.Export && !ConfirmTargets(targets, action)) return;

            _batchBusy = true;
            _batchCancelled = false;
            SetBatchBusy(true);

            bool pauseResolving = action == AppAction.ClearData || action == AppAction.Export;
            if (pauseResolving) SuspendResolving();

            var failures = new List<string>();
            int successCount = 0;
            int skippedCount = 0;
            string actionName = ActionName(action);
            progressText.Text = actionName + " 0/" + targets.Length;

            Action finish = () =>
            {
                _batchBusy = false;
                SetBatchBusy(false);
                if (pauseResolving) ResumeResolving();

                _view.Refresh();
                UpdateEmptyHint();
                UpdateCounts();
                UpdateSelectionText();
                progressText.Text = string.Empty;

                string summary = actionName + L.Get("S1866") + " " + successCount
                    + L.Get("S1194") + failures.Count
                    + (skippedCount > 0 ? L.Get("S1867") + skippedCount : "");
                if (action == AppAction.Export && !string.IsNullOrEmpty(_exportFolder))
                {
                    summary += L.Get("S1868") + " " + _exportFolder;
                }
                if (failures.Count > 0)
                {
                    summary += L.Get("S1869") + string.Join("；", failures);
                    SetStatus(summary, ErrorBrush, false);
                    ShowActionTip(actionName + L.Get("S1866") + " " + successCount
                        + L.Get("S1194") + failures.Count
                        + (skippedCount > 0 ? L.Get("S1867") + skippedCount : ""), false);
                    if (!_batchCancelled)
                    {
                        Dialogs.Show(summary, L.Get("S1870"), MessageBoxImage.Warning, this);
                    }
                }
                else
                {
                    SetStatus(summary, OkBrush);
                    ShowActionTip(summary, true);
                }
            };

            Action<int> runNext = null;
            runNext = index =>
            {
                if (_batchCancelled || index >= targets.Length)
                {
                    finish();
                    return;
                }

                AppInfo app = targets[index];
                if (app.IsBusy)
                {
                    skippedCount++;
                    runNext(index + 1);
                    return;
                }

                if (action == AppAction.Export)
                {
                    app.IsBusy = true;
                    progressText.Text = L.Get("S0282") + " " + (index + 1) + "/" + targets.Length + " · " + app.Title;
                    ExportAppAsync(app, index, targets.Length, (outcome, failure) =>
                    {
                        app.IsBusy = false;
                        if (_closed) return;

                        if (outcome == AppExportOutcome.Success)
                        {
                            successCount++;
                        }
                        else if (outcome == AppExportOutcome.Skipped)
                        {
                            skippedCount++;
                        }
                        else
                        {
                            failures.Add(app.Title + "：" + (string.IsNullOrWhiteSpace(failure) ? L.Get("S1844") : failure));
                        }
                        runNext(index + 1);
                    });
                    return;
                }

                AppActionPlan plan = BuildPlan(app, action);
                if (plan == null)
                {
                    skippedCount++;
                    runNext(index + 1);
                    return;
                }

                app.IsBusy = true;
                progressText.Text = plan.Name + " " + (index + 1) + "/" + targets.Length;

                CmdExecutor.ExecuteCommandAndReturnAsync(new[] { plan.Command },
                    result =>
                    {
                        app.IsBusy = false;
                        string failure = plan.CheckFailure == null ? null : plan.CheckFailure(result);
                        if (failure != null)
                        {
                            failures.Add(app.Title + "：" + failure);
                        }
                        else
                        {
                            successCount++;
                            if (plan.OnSuccess != null) plan.OnSuccess(app);
                        }
                        runNext(index + 1);
                    },
                    err =>
                    {
                        app.IsBusy = false;
                        if (err != null && err.IndexOf("命令执行超时", StringComparison.Ordinal) >= 0)
                        {
                            failures.Add(app.Title + L.Get("S1871"));
                        }
                        else
                        {
                            failures.Add(app.Title + "：" + FirstLine(err));
                        }
                        runNext(index + 1);
                        return true;
                    },
                    plan.TimeoutSeconds);
            };

            runNext(0);
        }

        private AppActionPlan BuildPlan(AppInfo app, AppAction action)
        {
            if ((action == AppAction.Disable || action == AppAction.Enable) && app.IsUninstalled)
            {
                return null;
            }

            AppAction effective = action == AppAction.Toggle && app.IsUninstalled
                ? AppAction.Restore
                : action;

            switch (effective)
            {
                case AppAction.Toggle:
                case AppAction.Disable:
                case AppAction.Enable:
                {
                    bool disable = action == AppAction.Disable
                        || (action == AppAction.Toggle && !app.IsDisabled);
                    return new AppActionPlan
                    {
                        App = app,
                        Action = effective,
                        Name = disable ? L.Get("S0272") : L.Get("S0274"),
                        Command = disable
                            ? Command("shell pm disable-user --user 0 " + app.PackageName)
                            : Command("shell pm enable " + app.PackageName),
                        CheckFailure = CheckPmFailure,
                        TimeoutSeconds = 60,
                        OnSuccess = a => a.IsDisabled = disable
                    };
                }
                case AppAction.Restore:
                    return new AppActionPlan
                    {
                        App = app,
                        Action = effective,
                        Name = L.Get("S0961"),
                        Command = Command("shell pm install-existing --user 0 " + app.PackageName),
                        CheckFailure = RestoreFailure,
                        TimeoutSeconds = 60,
                        OnSuccess = a =>
                        {
                            a.IsUninstalled = false;
                            a.IsDisabled = false;
                        }
                    };
                case AppAction.Uninstall:
                    return new AppActionPlan
                    {
                        App = app,
                        Action = effective,
                        Name = L.Get("S0276"),
                        Command = app.IsSystem
                            ? Command("shell pm uninstall --user 0 " + app.PackageName)
                            : Command("uninstall " + app.PackageName),
                        CheckFailure = CheckPmFailure,
                        TimeoutSeconds = 60,
                        OnSuccess = a => _apps.Remove(a)
                    };
                case AppAction.ForceStop:
                    return new AppActionPlan
                    {
                        App = app,
                        Action = effective,
                        Name = L.Get("S0280"),
                        Command = Command("shell am force-stop " + app.PackageName),
                        CheckFailure = CheckPmFailure,
                        TimeoutSeconds = 60
                    };
                case AppAction.ClearData:
                    return new AppActionPlan
                    {
                        App = app,
                        Action = effective,
                        Name = L.Get("S0278"),
                        Command = Command("shell pm clear " + app.PackageName),
                        CheckFailure = CheckPmFailure,
                        TimeoutSeconds = 180,
                        PauseResolving = true
                    };
            }
            return null;
        }

        private static string RestoreFailure(string result)
        {
            string failure = CheckPmFailure(result);
            if (failure == null) return null;

            if (failure.IndexOf("unknown", StringComparison.OrdinalIgnoreCase) >= 0
                || failure.IndexOf("usage", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return L.Get("S1872");
            }
            if (failure.IndexOf("doesn't exist", StringComparison.OrdinalIgnoreCase) >= 0
                || failure.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0
                || failure.IndexOf("no such", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return L.Get("S1873");
            }
            return failure;
        }

        private static string ActionName(AppAction action)
        {
            switch (action)
            {
                case AppAction.Disable: return L.Get("S0272");
                case AppAction.Enable: return L.Get("S0274");
                case AppAction.Restore: return L.Get("S0961");
                case AppAction.Uninstall: return L.Get("S0276");
                case AppAction.ForceStop: return L.Get("S0280");
                case AppAction.ClearData: return L.Get("S0278");
                case AppAction.Export: return L.Get("S0282");
                default: return L.Get("S2567");
            }
        }

        private bool ConfirmTargets(AppInfo[] targets, AppAction action)
        {
            if (targets.Length == 1) return ConfirmSingle(targets[0], action);

            string name = ActionName(action);
            bool sensitive = targets.Any(a => a.IsSystem || a.IsService);
            string text = L.Get("S1874") + " " + targets.Length + " " + L.Get("S1875") + name + L.Get("S2592") + "?\r\n";
            text += sensitive
                ? L.Get("S1876")
                : L.Get("S1877");
            if (action == AppAction.Uninstall || action == AppAction.ClearData)
            {
                text += L.Get("S1878");
            }

            bool danger = action == AppAction.Uninstall || action == AppAction.ClearData;
            return Dialogs.Confirm(text, name, this, name, danger: danger,
                icon: sensitive ? MessageBoxImage.Warning : MessageBoxImage.Question);
        }

        private bool ConfirmSingle(AppInfo app, AppAction action)
        {
            if (action == AppAction.Toggle && app.IsUninstalled) action = AppAction.Restore;

            switch (action)
            {
                case AppAction.Disable:
                    return ConfirmAction(app, L.Get("S1879"),
                        L.Get("S1880"),
                        L.Get("S1881"));
                case AppAction.Enable:
                    return ConfirmAction(app, L.Get("S1882"),
                        L.Get("S1883"),
                        L.Get("S1884"));
                case AppAction.Restore:
                    return ConfirmAction(app, L.Get("S1885"),
                        L.Get("S1886"),
                        L.Get("S1887"));
                case AppAction.Uninstall:
                    return ConfirmAction(app, L.Get("S1888"),
                        app.IsSystem
                            ? L.Get("S1889") +
                              L.Get("S1890") +
                              L.Get("S1891")
                            : L.Get("S1892"),
                        L.Get("S1893"),
                        MessageBoxImage.Warning);
                case AppAction.ForceStop:
                    return ConfirmAction(app, L.Get("S1894"),
                        L.Get("S1895"),
                        L.Get("S1896"));
                case AppAction.ClearData:
                    return ConfirmAction(app, L.Get("S1897"),
                        L.Get("S1898"),
                        L.Get("S1899"),
                        MessageBoxImage.Warning);
                default:
                    bool disable = !app.IsDisabled;
                    return ConfirmAction(app,
                        disable ? L.Get("S1879") : L.Get("S1882"),
                        disable
                            ? L.Get("S1880")
                            : L.Get("S1883"),
                        disable
                            ? L.Get("S1881")
                            : L.Get("S1884"));
            }
        }

        private void SetBatchBusy(bool busy)
        {
            stopBatchButton.IsEnabled = true;
            stopBatchButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            foreach (UIElement child in selectionButtonPanel.Children)
            {
                child.IsEnabled = !busy;
            }
            foreach (UIElement child in batchButtonPanel.Children)
            {
                child.IsEnabled = !busy;
            }
            refreshButton.IsEnabled = !busy && !_loading;
        }

        private AppInfo[] GetSelectedApps()
        {
            return _apps.Where(a => a != null && a.IsSelected).ToArray();
        }

        private void UpdateSelectionText()
        {
            AppInfo[] visibleApps = _view == null
                ? new AppInfo[0]
                : _view.Cast<AppInfo>().ToArray();
            bool allVisibleSelected = visibleApps.Length > 0 && visibleApps.All(a => a.IsSelected);
            // 三态复选：全选打勾、部分选中显示短横、未选为空框，与安装列表一致
            bool anyVisibleSelected = visibleApps.Any(a => a.IsSelected);
            selectAllCheck.IsChecked = !anyVisibleSelected ? false : (allVisibleSelected ? true : (bool?)null);
            selectionText.Text = L.Get("S1291") + " " + GetSelectedApps().Length + " " + L.Get("S0704");
        }

        private void Selection_Changed(object sender, RoutedEventArgs e)
        {
            UpdateSelectionText();
        }

        private void AppItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // 普通单击不改变选择；Ctrl / Shift 多选、复选框和行内按钮保持原行为
            if (Keyboard.Modifiers != ModifierKeys.None) return;

            DependencyObject source = e.OriginalSource as DependencyObject;
            if (FindAncestor<CheckBox>(source) != null || FindAncestor<ButtonBase>(source) != null) return;

            e.Handled = true;
        }

        private static T FindAncestor<T>(DependencyObject element) where T : DependencyObject
        {
            while (element != null)
            {
                if (element is T match) return match;

                // Run 等文本内容元素不是 Visual，不能用 VisualTreeHelper 往上找
                element = element is Visual
                    ? VisualTreeHelper.GetParent(element)
                    : LogicalTreeHelper.GetParent(element);
            }
            return null;
        }

        private void AppList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingSelection) return;

            _syncingSelection = true;
            foreach (AppInfo app in e.RemovedItems.OfType<AppInfo>())
            {
                app.IsSelected = false;
            }
            foreach (AppInfo app in e.AddedItems.OfType<AppInfo>())
            {
                app.IsSelected = true;
            }
            _syncingSelection = false;
            UpdateSelectionText();
        }

        private void SyncListSelectionFromModel()
        {
            _syncingSelection = true;
            appList.SelectedItems.Clear();
            foreach (AppInfo app in _view)
            {
                if (app.IsSelected) appList.SelectedItems.Add(app);
            }
            _syncingSelection = false;
        }

        /// <summary>单行操作前调用：只保留目标项选中，避免批量状态和当前操作对象混淆。</summary>
        private void SelectOnly(AppInfo target)
        {
            if (_batchBusy || target == null) return;

            foreach (AppInfo app in _apps) app.IsSelected = ReferenceEquals(app, target);
            SyncListSelectionFromModel();
            UpdateSelectionText();
        }

        private void SelectAll_Click(object sender, RoutedEventArgs e)
        {
            if (_batchBusy) return;

            AppInfo[] visibleApps = _view.Cast<AppInfo>().ToArray();
            bool select = visibleApps.Length > 0 && !visibleApps.All(a => a.IsSelected);
            foreach (AppInfo app in visibleApps) app.IsSelected = select;
            SyncListSelectionFromModel();
            UpdateSelectionText();
        }

        private void SelectionCheckBox_Click(object sender, RoutedEventArgs e)
        {
            CheckBox box = sender as CheckBox;
            AppInfo app = box == null ? null : box.DataContext as AppInfo;
            if (app == null) return;

            _syncingSelection = true;
            if (app.IsSelected)
            {
                if (!appList.SelectedItems.Contains(app)) appList.SelectedItems.Add(app);
            }
            else if (appList.SelectedItems.Contains(app))
            {
                appList.SelectedItems.Remove(app);
            }
            _syncingSelection = false;
            UpdateSelectionText();
        }

        private void BatchDisable_Click(object sender, RoutedEventArgs e)
        {
            ExecuteActions(GetSelectedApps(), AppAction.Disable);
        }

        private void BatchEnable_Click(object sender, RoutedEventArgs e)
        {
            ExecuteActions(GetSelectedApps(), AppAction.Enable);
        }

        private void BatchUninstall_Click(object sender, RoutedEventArgs e)
        {
            ExecuteActions(GetSelectedApps(), AppAction.Uninstall);
        }

        private void BatchForceStop_Click(object sender, RoutedEventArgs e)
        {
            ExecuteActions(GetSelectedApps(), AppAction.ForceStop);
        }

        private void BatchClearData_Click(object sender, RoutedEventArgs e)
        {
            ExecuteActions(GetSelectedApps(), AppAction.ClearData);
        }

        private void BatchExport_Click(object sender, RoutedEventArgs e)
        {
            ExportApks(GetSelectedApps());
        }

        private void BatchReResolve_Click(object sender, RoutedEventArgs e)
        {
            if (_batchBusy) return;

            AppInfo[] targets = GetSelectedApps();
            if (targets.Length == 0)
            {
                SetStatus(L.Get("S1831"), ErrorBrush);
                return;
            }

            ReResolveNames(targets);
            SetStatus(L.Get("S1900") + " " + targets.Length + " " + L.Get("S1901"), NormalBrush, false);
        }

        private void StopBatch_Click(object sender, RoutedEventArgs e)
        {
            if (!_batchBusy) return;

            _batchCancelled = true;
            stopBatchButton.IsEnabled = false;
            SetStatus(L.Get("S1902"), NormalBrush, false);
        }

        /// <summary>
        /// 暂停应用名解析。清理命令要扫描并删除大量数据，
        /// 解析器同时在后台拉几百个 APK 会明显拖慢它，也容易让用户以为卡死。
        /// </summary>
        private void SuspendResolving()
        {
            stopResolveButton.Visibility = Visibility.Collapsed;
            if (_resolver == null) return;
            _resolver.Stop();
            _resolver = null;
        }

        /// <summary>操作结束后恢复解析：只补齐还没拿到名称的项。</summary>
        private void ResumeResolving()
        {
            if (_apps.Count == 0 || _resolveStoppedByUser) return;

            if (_apps.Any(a => string.IsNullOrEmpty(a.DisplayName)))
            {
                StartResolving();
            }
            else
            {
                progressText.Text = string.Empty;
            }
        }

        // ------------------------------------------------------------ 辅助

        /// <summary>
        /// 列表项的 PreviewMouseLeftButtonDown 会把普通点击标记为已处理，
        /// 这里用 handledEventsToo 注册，才能在徽标区拿到按下事件启动拖拽。
        /// </summary>
        private void BadgeScroller_Loaded(object sender, RoutedEventArgs e)
        {
            ScrollViewer scroller = sender as ScrollViewer;
            if (scroller == null) return;

            scroller.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent,
                new MouseButtonEventHandler(BadgeScroller_PreviewMouseLeftButtonDown), true);
        }

        private void BadgeScroller_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            ScrollViewer scroller = sender as ScrollViewer;
            if (scroller == null || scroller.ScrollableWidth <= 0) return;

            _dragScroller = scroller;
            _dragStartX = e.GetPosition(scroller).X;
            _dragStartOffset = scroller.HorizontalOffset;
            _draggingBadge = false;
            scroller.CaptureMouse();
            e.Handled = true;
        }

        private void BadgeScroller_MouseMove(object sender, MouseEventArgs e)
        {
            ScrollViewer scroller = _dragScroller;
            if (scroller == null || !scroller.IsMouseCaptured) return;

            double delta = e.GetPosition(scroller).X - _dragStartX;
            if (!_draggingBadge && Math.Abs(delta) < 3) return;

            _draggingBadge = true;
            double target = _dragStartOffset - delta;
            scroller.ScrollToHorizontalOffset(Math.Max(0, Math.Min(target, scroller.ScrollableWidth)));
            e.Handled = true;
        }

        private void BadgeScroller_MouseUp(object sender, MouseButtonEventArgs e)
        {
            ScrollViewer scroller = sender as ScrollViewer;
            if (scroller == null) return;

            bool wasDragging = _draggingBadge;
            if (scroller.IsMouseCaptured) scroller.ReleaseMouseCapture();
            if (_dragScroller == scroller)
            {
                _dragScroller = null;
                _draggingBadge = false;
            }
            if (wasDragging) e.Handled = true;
        }

        private void BadgeScroller_LostMouseCapture(object sender, MouseEventArgs e)
        {
            _dragScroller = null;
            _draggingBadge = false;
        }

        private string Command(string tail)
        {
            return AdbPath + " -s " + DeviceInfo.SerialArg + " " + tail;
        }

        private static AppInfo GetApp(object sender)
        {
            FrameworkElement element = sender as FrameworkElement;
            return element == null ? null : element.DataContext as AppInfo;
        }

        private static MenuItem CreateMenuItem(string header, Style style, Action action, string iconKey = null)
        {
            MenuItem item = new MenuItem { Header = header };
            if (style != null) item.Style = style;
            // 图标与其它菜单同源（ControlStyle.xaml 里的几何资源），风格保持一致
            MenuIcon.SetIcon(item, iconKey);
            item.Click += (s, e) => action();
            return item;
        }

        /// <summary>识别 pm/am 命令在 stdout 里返回的失败信息（它们不走 stderr）。</summary>
        private static string CheckPmFailure(string result)
        {
            if (string.IsNullOrWhiteSpace(result)) return null;

            foreach (string raw in result.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.StartsWith("Failure", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("Failed", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("Error:", StringComparison.OrdinalIgnoreCase)
                    || line.StartsWith("Exception", StringComparison.OrdinalIgnoreCase)
                    || (line.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0
                        && line.IndexOf("package", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    return line.Length > 200 ? line.Substring(0, 200) : line;
                }
            }

            return null;
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return L.Get("S0916");
            }

            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                return line.Length > 200 ? line.Substring(0, 200) : line;
            }

            return L.Get("S0916");
        }

        // ------------------------------------------------------------ 过滤与状态

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            searchHint.Visibility = string.IsNullOrEmpty(searchBox.Text) ? Visibility.Visible : Visibility.Collapsed;
            RefreshView();
        }

        private void FilterBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ComboBoxItem item = filterBox.SelectedItem as ComboBoxItem;
            int value;
            _filterIndex = item != null && item.Tag != null && int.TryParse(item.Tag.ToString(), out value) ? value : 0;
            RefreshView();
        }

        private void SortBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (sortBox == null) return;

            // 换字段时给一个合适的方向：名称与包名默认正序，占用大小默认倒序
            if (sortBox.SelectedIndex == 3) _sortDescending = true;
            else if (sortBox.SelectedIndex > 0) _sortDescending = false;

            UpdateSortDirectionUi();
            ApplySort();
        }

        private void SortDirection_Click(object sender, RoutedEventArgs e)
        {
            if (sortBox == null || sortBox.SelectedIndex == 0) return;

            _sortDescending = !_sortDescending;
            UpdateSortDirectionUi();
            ApplySort();
        }

        /// <summary>方向按钮只在选了具体字段时可用，箭头与提示跟随当前方向。</summary>
        private void UpdateSortDirectionUi()
        {
            if (sortDirectionButton == null || sortDirectionText == null || sortBox == null) return;

            bool enabled = sortBox.SelectedIndex > 0;
            sortDirectionButton.IsEnabled = enabled;
            sortDirectionText.Text = _sortDescending ? "↓" : "↑";
            sortDirectionButton.ToolTip = enabled
                ? (_sortDescending ? L.Get("S1903") : L.Get("S1904"))
                : L.Get("S2568");
        }

        /// <summary>
        /// 排序只改视图，不动 _apps 的原始顺序：默认项清空排序规则后回到
        /// 「第三方在前、系统应用其次、已卸载最后」的读取顺序。
        /// 体积排序时未读到体积的行值为 -1，升序会排在最前、降序会沉到最后。
        /// </summary>
        private void ApplySort()
        {
            if (_view == null || sortBox == null) return;

            int index = sortBox.SelectedIndex;
            ListSortDirection direction = _sortDescending
                ? ListSortDirection.Descending
                : ListSortDirection.Ascending;

            using (_view.DeferRefresh())
            {
                _view.SortDescriptions.Clear();
                switch (index)
                {
                    case 1:
                        _view.SortDescriptions.Add(new SortDescription("Title", direction));
                        break;
                    case 2:
                        _view.SortDescriptions.Add(new SortDescription("PackageName", direction));
                        break;
                    case 3:
                        _view.SortDescriptions.Add(new SortDescription("SizeBytes", direction));
                        break;
                }
            }

            UpdateEmptyHint();
        }

        private void RefreshView()
        {
            if (_view == null) return;
            _view.Refresh();
            UpdateEmptyHint();
            UpdateCounts();
        }

        private bool FilterApp(object item)
        {
            AppInfo app = item as AppInfo;
            if (app == null) return false;

            // “系统应用”只看应用级别（有桌面入口、非常驻），系统服务单独在“系统服务”里看
            if (_filterIndex == 1 && app.IsSystem) return false;
            if (_filterIndex == 2 && (!app.IsSystem || app.IsService)) return false;
            if (_filterIndex == 3 && !app.IsDisabled) return false;
            if (_filterIndex == 4 && !app.IsService) return false;
            if (_filterIndex == 5 && !app.IsUninstalled) return false;
            if (_filterIndex == 6 && !app.IsDebug) return false;

            string key = searchBox == null ? null : searchBox.Text;
            if (string.IsNullOrWhiteSpace(key)) return true;

            key = key.Trim();
            if (app.PackageName.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return !string.IsNullOrEmpty(app.DisplayName)
                && app.DisplayName.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void UpdateEmptyHint()
        {
            bool empty = _view == null || _view.IsEmpty;
            emptyHint.Visibility = empty && _apps.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdateCounts()
        {
            if (_apps.Count == 0)
            {
                statusText.Text = L.Get("S1905");
                statusText.Foreground = NormalBrush;
                return;
            }

            int system = 0;
            int disabled = 0;
            int service = 0;
            int uninstalled = 0;
            foreach (AppInfo app in _apps)
            {
                // 系统服务单独计数，不计入“系统应用”，保证 第三方 + 系统 + 系统服务 = 总数
                if (app.IsService)
                {
                    service++;
                }
                else if (app.IsSystem)
                {
                    system++;
                }

                if (app.IsDisabled) disabled++;
                if (app.IsUninstalled) uninstalled++;
            }

            string text = string.Format(L.Get("S1906"),
                _apps.Count, _apps.Count - system - service, system, service, disabled, uninstalled);

            int visible = 0;
            foreach (object item in _view)
            {
                visible++;
            }
            if (visible != _apps.Count)
            {
                text += " " + L.Get("S1907") + " " + visible;
            }

            statusText.Text = text;
            statusText.Foreground = NormalBrush;
            UpdateSelectionText();
        }

        private void SetStatus(string text, Brush brush, bool temporary = true)
        {
            statusText.Text = text;
            statusText.Foreground = brush;

            _statusTimer.Stop();
            if (temporary)
            {
                _statusTimer.Start();
            }
        }

        /// <summary>在列表下方显示操作结果提示，5 秒后自动隐藏；新的提示会覆盖旧的。</summary>
        private void ShowActionTip(string text, bool success)
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            actionTipText.Text = text;
            // 成功走主题蓝底白字；失败翻成白底深红字，浅色红字压在蓝底上对比太低会发虚
            actionTip.Background = success
                ? (Brush)FindResource("TipToastBackground")
                : Brushes.White;
            actionTipText.Foreground = success
                ? Brushes.White
                : new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C));
            actionTip.Visibility = Visibility.Visible;

            _actionTipTimer.Stop();
            _actionTipTimer.Start();
        }

        private void StatusTimer_Tick(object sender, EventArgs e)
        {
            _statusTimer.Stop();
            UpdateCounts();
        }

        private void SetLoading(bool loading, string text)
        {
            loadingMask.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
            if (!string.IsNullOrEmpty(text)) loadingText.Text = text;
            refreshButton.IsEnabled = !loading;
        }

        private static Brush CreateBrush(byte r, byte g, byte b)
        {
            SolidColorBrush brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }

    /// <summary>把父容器实际宽度按比例换算成 MaxWidth，用于应用名上限随窗口缩放。</summary>
    internal sealed class RatioConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            double ratio;
            if (!(value is double) || !(parameter is string)
                || !double.TryParse((string)parameter, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out ratio))
            {
                return Binding.DoNothing;
            }

            double width = (double)value;
            return width > 0 ? width * ratio : 0.0;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return Binding.DoNothing;
        }
    }
}
