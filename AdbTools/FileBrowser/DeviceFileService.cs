using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

using AdbTools.Common;

namespace AdbTools.FileBrowser
{
    /// <summary>同名冲突的处理方式。</summary>
    internal enum ConflictAction
    {
        /// <summary>覆盖目标。</summary>
        Overwrite,

        /// <summary>跳过，不传输。</summary>
        Skip,

        /// <summary>保留两者：自动生成不重名的新名字。</summary>
        KeepBoth
    }

    /// <summary>单个条目的传输结果。</summary>
    internal enum TransferOutcome
    {
        /// <summary>新增（目标原本没有同名项）。</summary>
        Success,

        /// <summary>覆盖了目标处的同名项。</summary>
        Overwritten,

        /// <summary>保留两者：目标没被覆盖，另存为不重名的新名字。</summary>
        KeptBoth,

        Skipped,
        Failed
    }

    /// <summary>
    /// 一个待传输条目。上传时 <see cref="LocalPath"/> 是源、<see cref="DevicePath"/> 是目标；下载时相反。
    /// </summary>
    internal sealed class TransferEntry
    {
        public bool Upload { get; set; }
        public string LocalPath { get; set; }
        public string DevicePath { get; set; }
        public bool IsDirectory { get; set; }

        /// <summary>
        /// 目标处本来就有同名文件夹。仍按一项计入总数与进度，只是完成汇总里不算「新建」。
        /// </summary>
        public bool TargetExisted { get; set; }
    }

    /// <summary>冲突弹窗需要展示的信息（源与目标两侧的大小、时间）。</summary>
    internal sealed class ConflictInfo
    {
        public bool Upload { get; set; }
        public string SourcePath { get; set; }
        public string TargetPath { get; set; }
        public long SourceSize { get; set; }
        public DateTime SourceModified { get; set; }
        public long TargetSize { get; set; }
        public DateTime TargetModified { get; set; }

        /// <summary>目标处的同名项是目录（类型不一致，只能跳过或保留两者）。</summary>
        public bool TargetIsDirectory { get; set; }

        /// <summary>源与目标都在设备上（复制 / 移动），对话框据此显示设备端到设备端的方向。</summary>
        public bool IsDeviceToDevice { get; set; }

        /// <summary>设备间操作为剪切或粘贴移动，用于对话框文案里的「移动」。</summary>
        public bool IsMove { get; set; }

        /// <summary>源与目标是同一路径，不能提供覆盖自身。</summary>
        public bool SourceEqualsTarget { get; set; }
    }

    /// <summary>
    /// 设备内复制 / 移动的单个条目。
    /// 源与目标都在设备上，各自带有身份：run-as 包名为空表示普通 shell。
    /// </summary>
    internal sealed class DeviceCopyEntry
    {
        public string SourcePath { get; set; }
        public string TargetPath { get; set; }
        public bool IsDirectory { get; set; }
        public bool IsLink { get; set; }
        public string LinkTarget { get; set; }
        public string SourcePackage { get; set; }
        public string TargetPackage { get; set; }
        public bool IsMove { get; set; }

        /// <summary>同一批扫描出的全部条目，根目录改名时需要同步修改子项的目标路径。</summary>
        public List<DeviceCopyEntry> Siblings { get; set; }

        /// <summary>目标处本来就有同名文件夹，合并而不是新建。</summary>
        public bool TargetExisted { get; set; }
    }

    /// <summary>存储根目录的类型，决定界面文案与下拉菜单里的排列顺序。</summary>
    internal enum StorageRootKind
    {
        Internal,
        SdCard,
        UsbDrive,
        External
    }

    /// <summary>可浏览的存储根目录：内部共享存储，或已挂载且 shell 可读的 SD 卡 / U 盘。</summary>
    internal sealed class StorageRoot
    {
        public StorageRootKind Kind { get; set; }

        /// <summary>浏览根路径：内部存储为 /sdcard，外置卷为 /storage/&lt;UUID&gt;。</summary>
        public string Path { get; set; }

        /// <summary>卷标识：外置卷的 UUID，用于区分重名的卷；内部存储为空。</summary>
        public string Id { get; set; }

        /// <summary>下拉菜单里的显示名，如「内部存储」「SD 卡 EVO Plus（1234-ABCD）」「U 盘 VendorCo」。</summary>
        public string DisplayName { get; set; }

        /// <summary>悬停提示：完整路径与文件系统类型。</summary>
        public string Detail { get; set; }
    }

    /// <summary>
    /// 设备端文件操作：列目录（解析 <c>ls -al</c>）、上传、下载、新建目录、重命名、删除。
    /// 所有方法都是阻塞调用，必须放在后台线程执行；传输过程可通过 <see cref="Cancel"/> 中断。
    /// </summary>
    /// <summary>文件夹递归统计结果，大小按逻辑字节与磁盘占用分别记录。</summary>
    public sealed class DeviceTreeStats
    {
        public DeviceTreeStats()
        {
            InaccessiblePaths = new List<string>();
        }

        public long LogicalBytes { get; set; }
        public long DiskBytes { get; set; }
        public int FileCount { get; set; }
        public int DirCount { get; set; }
        public int LinkCount { get; set; }

        /// <summary>统计过程中遇到过无法访问的子项，结果只是可访问部分。</summary>
        public bool Incomplete { get; set; }

        /// <summary>统计失败时的原因；有值时统计值不可用。</summary>
        public string Error { get; set; }

        /// <summary>统计成功但存在无法访问的子项时的提示。</summary>
        public string Warning { get; set; }

        /// <summary>无权限访问的具体路径，供界面悬停展示。</summary>
        public List<string> InaccessiblePaths { get; set; }
    }

    /// <summary>路径所在分区的容量信息，字节为单位。</summary>
    public sealed class DeviceVolumeInfo
    {
        public string Filesystem { get; set; }
        public long TotalBytes { get; set; }
        public long UsedBytes { get; set; }
        public long AvailableBytes { get; set; }
        public string MountPoint { get; set; }
    }

    /// <summary>文件安全与挂载信息：SELinux 上下文、所在挂载点与挂载选项。</summary>
    public sealed class FileSecurityInfo
    {
        public string SelinuxContext { get; set; }
        public string Filesystem { get; set; }
        public string MountPoint { get; set; }
        public string MountOptions { get; set; }
    }

    /// <summary>文件校验和结果；某一种算法取不到时对应字段留空并记录原因。</summary>
    public sealed class FileChecksumResult
    {
        public string Md5 { get; set; }
        public string Sha256 { get; set; }
        public string Md5Error { get; set; }
        public string Sha256Error { get; set; }

        /// <summary>设备端工具不可用时改为本机读取文件内容计算。</summary>
        public bool HostComputed { get; set; }
    }

    internal sealed class DeviceFileService
    {
        private readonly string _adbPath;
        private readonly string _serial;

        /// <summary>当前正在执行的传输进程，取消时直接结束它。</summary>
        private Process _transferProcess;

        /// <summary>当前正在执行的 shell 命令进程；复制粘贴逐条执行，取消时需要能打断它。</summary>
        private Process _shellProcess;

        private volatile bool _cancelled;

        /// <summary>当前正在执行的预览读取进程；与传输进程分开，互不打断。</summary>
        private Process _previewProcess;

        private const int RootModeUnknown = -1;
        private const int RootModeNone = 0;
        private const int RootModeShell = 1;
        private const int RootModeSuCommand = 2;
        private const int RootModeSuUser = 3;

        /// <summary>探测当前可用提权方式的结果缓存：未知先探测，之后全程沿用。</summary>
        private volatile int _rootMode = RootModeUnknown;
        private readonly object _rootModeLock = new object();

        /// <summary>
        /// 以某个应用的身份访问其私有目录（run-as）。为空表示普通 shell。
        /// 设置后所有命令都会加上 run-as 前缀，只能访问该应用自己的数据目录。
        /// </summary>
        public string RunAsPackage { get; set; }

        /// <summary>
        /// 传输进度回调（后台线程调用，调用方自己切回 UI 线程）。
        /// 目前用于应用私有目录的整目录下载：逐文件取回，需要让用户看到进度。
        /// </summary>
        public Action<string> Progress { get; set; }

        /// <summary>
        /// 同名冲突决策回调（后台线程调用，调用方自己切回 UI 线程）。
        /// 未设置时按覆盖处理。
        /// </summary>
        public Func<ConflictInfo, ConflictAction> ResolveConflict { get; set; }

        /// <summary>
        /// 解析 ls -al 的一行：类型 + 权限 + 链接数 + 属主 + 属组 + 大小 + 日期 + 时间 + 名称。
        /// 名称里可能有空格，所以最后一段用贪婪匹配整体取出。
        /// </summary>
        private static readonly Regex ListingLine = new Regex(
            @"^(?<type>[-dlcbps])(?<perm>[rwxsStTlL\-\.\+]{9}\S*)\s+(?<links>\d+)\s+(?<owner>\S+)\s+(?<group>\S+)\s+(?<size>[\d,]+)\s+(?<date>\S+)\s+(?<time>\S+)\s+(?<name>.+)$",
            RegexOptions.Compiled);

        public DeviceFileService(string adbPath, string serial)
        {
            _adbPath = (adbPath ?? string.Empty).Trim('"');
            _serial = serial;
        }

        #region 《列目录》

        /// <summary>
        /// 列出目录内容；失败时返回空列表并通过 <paramref name="error"/> 说明原因。
        /// </summary>
        public List<DeviceFileEntry> List(string path, out string error)
        {
            error = null;
            string target = Normalize(path);

            // 结尾加斜杠：/sdcard 这类符号链接只有带斜杠时才会列出目录内容，而不是打印链接本身
            string lsTarget = target == "/" ? "/" : target + "/";

            string listCommand = "LC_ALL=C " + AsRunAs("ls -al " + Quote(lsTarget));

            // 普通目录先用原始 shell：像 /sdcard 这种无需 root 的目录不必先做 su 探测，
            // TV 上 su 探测或授权等待可能非常慢。只有读失败且像是权限问题时才尝试提权。
            string output = RunShellRaw(listCommand, 15000, out error);
            if (output == null)
            {
                error = ErrorText.Describe(error, L.Get("S0671"));
                return new List<DeviceFileEntry>();
            }

            List<DeviceFileEntry> entries = ParseListing(target, output);
            bool protectedPath = target.StartsWith("/data/", StringComparison.OrdinalIgnoreCase);
            if (entries.Count == 0
                && (LooksLikePermissionFailure(output, error)
                    || (protectedPath && !string.IsNullOrWhiteSpace(error))))
            {
                string elevatedError;
                string elevated = RunElevatedShell(listCommand, 30000, out elevatedError);
                if (elevated != null)
                {
                    output = elevated;
                    error = elevatedError;
                    entries = ParseListing(target, output);
                }
            }

            // 目录里有符号链接时再跑一次 ls -alL：解引用后能判断链接指向目录还是文件，
            // 列表里据此显示「文件夹 + 链接」图标，双击也能直接进入而不必现场再查一次。
            if (entries.Exists(o => o.IsLink))
            {
                string resolveError;
                string resolved = RunShellRaw("LC_ALL=C " + AsRunAs("ls -alL " + Quote(lsTarget)), 15000, out resolveError);
                if (resolved != null) ApplyLinkTargets(entries, resolved);
            }

            if (entries.Count == 0)
            {
                string friendly;
                if (ErrorText.TryDescribe(output, out friendly)) error = friendly;
            }
            return entries;
        }

        /// <summary>原始 shell 的输出是否像是权限不足，需要再试一次提权。</summary>
        private static bool LooksLikePermissionFailure(string output, string error)
        {
            string text = (output ?? string.Empty) + "\n" + (error ?? string.Empty);
            return text.IndexOf("permission denied", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("operation not permitted", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>从 du/find 的英文报错里尽量取出具体路径，取不到返回 null。</summary>
        private static string ExtractInaccessiblePath(string line)
        {
            if (string.IsNullOrEmpty(line)) return null;

            int firstQuote = line.IndexOf('\'');
            int lastQuote = line.LastIndexOf('\'');
            if (firstQuote >= 0 && lastQuote > firstQuote)
                return line.Substring(firstQuote + 1, lastQuote - firstQuote - 1);

            int du = line.IndexOf("du:", StringComparison.OrdinalIgnoreCase);
            string rest = du >= 0 ? line.Substring(du + 3).Trim() : line;
            int marker = rest.IndexOf("cannot access ", StringComparison.OrdinalIgnoreCase);
            if (marker >= 0) rest = rest.Substring(marker + "cannot access ".Length).Trim();

            int colon = rest.LastIndexOf(':');
            if (colon > 0) rest = rest.Substring(0, colon).Trim();
            return string.IsNullOrEmpty(rest) ? null : rest;
        }

        private static List<DeviceFileEntry> ParseListing(string parent, string output)
        {
            var entries = new List<DeviceFileEntry>();

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.TrimEnd();
                if (line.Length == 0) continue;
                if (line.StartsWith("total ", StringComparison.Ordinal)) continue;

                Match match = ListingLine.Match(line);
                if (!match.Success) continue;   // adb 提示、shell 回显等非列表行

                string name = match.Groups["name"].Value;
                bool isLink = match.Groups["type"].Value == "l";
                string linkTarget = null;

                if (isLink)
                {
                    int arrow = name.IndexOf(" -> ", StringComparison.Ordinal);
                    if (arrow > 0)
                    {
                        linkTarget = name.Substring(arrow + 4);
                        name = name.Substring(0, arrow);
                    }
                }

                // '.' 与 '..' 不展示，返回上级用工具栏按钮
                if (name == "." || name == "..") continue;

                long size = 0;
                string sizeText = match.Groups["size"].Value;
                if (sizeText.IndexOf(',') < 0)
                {
                    long.TryParse(sizeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out size);
                }

                int linkCount = 0;
                int.TryParse(match.Groups["links"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out linkCount);

                entries.Add(new DeviceFileEntry
                {
                    Name = name,
                    FullPath = JoinDevicePath(parent, name),
                    IsDirectory = match.Groups["type"].Value == "d",
                    IsLink = isLink,
                    LinkTarget = linkTarget,
                    Size = size,
                    Modified = ParseTime(match.Groups["date"].Value, match.Groups["time"].Value),
                    Permissions = match.Groups["perm"].Value,
                    Owner = match.Groups["owner"].Value,
                    Group = match.Groups["group"].Value,
                    LinkCount = linkCount
                });
            }

            // 文件夹在前，再按名称排序（与资源管理器习惯一致）
            entries.Sort((a, b) =>
            {
                if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
                return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
            });
            return entries;
        }

        /// <summary>
        /// 从 <c>ls -alL</c> 的输出里挑出解引用后为目录的名称，回填到对应的符号链接条目上。
        /// 目标不可访问时 -L 仍会显示为 'l' 且带 ' -> '，这类保持"未知"。
        /// </summary>
        private static void ApplyLinkTargets(List<DeviceFileEntry> entries, string resolvedOutput)
        {
            var directories = new HashSet<string>(StringComparer.Ordinal);
            var resolvedNames = new HashSet<string>(StringComparer.Ordinal);

            foreach (string raw in resolvedOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.TrimEnd();
                if (line.Length == 0 || line.StartsWith("total ", StringComparison.Ordinal)) continue;

                Match match = ListingLine.Match(line);
                if (!match.Success) continue;   // 目标不可访问时是 "?????" 行，解析不出来，保持未知

                string name = match.Groups["name"].Value;
                int arrow = name.IndexOf(" -> ", StringComparison.Ordinal);
                if (arrow > 0) name = name.Substring(0, arrow);

                string type = match.Groups["type"].Value;
                if (type == "d")
                {
                    directories.Add(name);
                }
                else if (type != "l")
                {
                    // -L 后仍是 'l' 说明目标没解析成功（无权限等），这种保持未知
                    resolvedNames.Add(name);
                }
            }

            foreach (DeviceFileEntry entry in entries)
            {
                if (!entry.IsLink) continue;

                if (directories.Contains(entry.Name)) entry.LinkTargetIsDirectory = true;
                else if (resolvedNames.Contains(entry.Name)) entry.LinkTargetIsDirectory = false;
                else entry.LinkTargetIsDirectory = null;   // 目标无权限等，双击时再现场确认
            }
        }

        /// <summary>ls 的时间有两种形态：<c>2024-05-11 10:22</c> 与 <c>May 11 10:22</c>（跨年时带年份）。</summary>
        private static DateTime ParseTime(string date, string time)
        {
            string text = date + " " + time;
            string[] formats =
            {
                "yyyy-MM-dd HH:mm",
                "yyyy-MM-dd HH:mm:ss",
                "MMM d HH:mm",
                "MMM d yyyy",
                "MMM dd HH:mm",
                "MMM dd yyyy"
            };

            DateTime parsed;
            if (DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out parsed))
            {
                // 没写年份的格式按当年处理
                if (parsed.Year == DateTime.MinValue.Year)
                {
                    parsed = new DateTime(DateTime.Now.Year, parsed.Month, parsed.Day,
                        parsed.Hour, parsed.Minute, parsed.Second);
                }
                return parsed;
            }
            return DateTime.MinValue;
        }

        #endregion

        #region 《存储根目录》

        /// <summary>
        /// 枚举可浏览的存储根目录：内部共享存储固定排第一，其后是已挂载且 shell 可读的
        /// SD 卡与 U 盘，同类按显示名排序。从 dumpsys mount 取挂载路径、卷标与设备类型；
        /// 旧系统没有卷清单时退回扫描 /storage。始终至少返回内部存储。
        /// </summary>
        public List<StorageRoot> ListStorageRoots(out string error)
        {
            error = null;
            var roots = new List<StorageRoot>
            {
                new StorageRoot
                {
                    Kind = StorageRootKind.Internal,
                    Path = "/sdcard",
                    DisplayName = L.Get("S0722"),
                    Detail = L.Get("S2550")
                }
            };

            string dumpError;
            // dumpsys mount 不需要 root，避免存储探测再触发 su
            string dump = RunShellRaw("dumpsys mount", 15000, out dumpError);

            List<StorageRoot> external;
            if (string.IsNullOrEmpty(dump) || dump.IndexOf("VolumeInfo{", StringComparison.Ordinal) < 0)
            {
                external = ListExternalRootsFromStorageDir();
            }
            else
            {
                external = ParseMountVolumeRoots(dump);
            }

            external = FilterReadableRoots(external, out error);

            foreach (StorageRoot root in external)
            {
                if (string.Equals(root.Path, "/sdcard", StringComparison.Ordinal)) continue;
                roots.Add(root);
            }

            roots.Sort(CompareStorageRoots);
            DisambiguateRootNames(roots);
            return roots;
        }

        /// <summary>
        /// 解析 dumpsys mount 的卷段：DiskInfo 给出设备类型与标签，VolumeInfo 给出挂载路径、
        /// 状态、文件系统与卷标，只保留已挂载的 PUBLIC 卷。
        /// </summary>
        private static List<StorageRoot> ParseMountVolumeRoots(string dump)
        {
            var diskFlags = new Dictionary<string, string>(StringComparer.Ordinal);
            var diskLabels = new Dictionary<string, string>(StringComparer.Ordinal);
            var roots = new List<StorageRoot>();

            string section = null;
            string currentDisk = null;
            VolumeDump volume = null;

            foreach (string raw in dump.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;

                if (line == "Disks:")
                {
                    section = "disks";
                    currentDisk = null;
                    continue;
                }
                if (line == "Volumes:")
                {
                    section = "volumes";
                    volume = null;
                    continue;
                }
                // 遇到别的段标题（Records、mObbMounts 等）就收尾，后面的内容与卷无关
                if (section != null && line.EndsWith(":", StringComparison.Ordinal)
                    && line.IndexOf('{') < 0 && line.IndexOf('=') < 0)
                {
                    FlushVolume(volume, diskFlags, diskLabels, roots);
                    section = null;
                    volume = null;
                    currentDisk = null;
                    continue;
                }

                if (section == "disks")
                {
                    if (line.StartsWith("DiskInfo{", StringComparison.Ordinal))
                    {
                        int open = line.IndexOf('{');
                        int close = line.IndexOf('}');
                        currentDisk = open >= 0 && close > open
                            ? line.Substring(open + 1, close - open - 1)
                            : null;
                        if (currentDisk != null && !diskFlags.ContainsKey(currentDisk))
                        {
                            diskFlags[currentDisk] = string.Empty;
                            diskLabels[currentDisk] = string.Empty;
                        }
                    }
                    else if (currentDisk != null)
                    {
                        string flags = ReadToken(line, "flags");
                        if (flags.Length > 0) diskFlags[currentDisk] = flags;
                        string label = ReadTail(line, "label");
                        if (label.Length > 0) diskLabels[currentDisk] = label;
                    }
                    continue;
                }

                if (section != "volumes") continue;

                if (line.StartsWith("VolumeInfo{", StringComparison.Ordinal))
                {
                    FlushVolume(volume, diskFlags, diskLabels, roots);
                    volume = new VolumeDump();
                    continue;
                }
                if (volume == null) continue;

                string type = ReadToken(line, "type");
                if (type.Length > 0) volume.Type = type;
                string state = ReadToken(line, "state");
                if (state.Length > 0) volume.State = state;
                string fsType = ReadToken(line, "fsType");
                if (fsType.Length > 0) volume.FsType = fsType;
                string diskId = ReadToken(line, "diskId");
                if (diskId.Length > 0) volume.DiskId = diskId;
                string uuid = ReadToken(line, "fsUuid");
                if (uuid.Length > 0) volume.FsUuid = uuid;
                // 卷标可能带空格，位于行尾，取等号后的剩余内容
                if (line.IndexOf("fsLabel=", StringComparison.Ordinal) >= 0)
                {
                    volume.FsLabel = ReadTail(line, "fsLabel");
                }
                string path = ReadToken(line, "path");
                if (path.StartsWith("/storage/", StringComparison.Ordinal)) volume.Path = path;
            }

            FlushVolume(volume, diskFlags, diskLabels, roots);
            return roots;
        }

        /// <summary>单个 VolumeInfo 块的字段，解析时逐行填充。</summary>
        private sealed class VolumeDump
        {
            public string Type = string.Empty;
            public string State = string.Empty;
            public string FsType = string.Empty;
            public string FsUuid = string.Empty;
            public string FsLabel = string.Empty;
            public string Path = string.Empty;
            public string DiskId = string.Empty;
        }

        /// <summary>把一个 VolumeInfo 块转换成存储根目录；非 PUBLIC、未挂载或路径不在 /storage 下就丢弃。</summary>
        private static void FlushVolume(VolumeDump volume, Dictionary<string, string> diskFlags,
            Dictionary<string, string> diskLabels, List<StorageRoot> roots)
        {
            if (volume == null) return;
            if (!string.Equals(volume.Type, "PUBLIC", StringComparison.OrdinalIgnoreCase)) return;
            if (!string.Equals(volume.State, "MOUNTED", StringComparison.OrdinalIgnoreCase)) return;
            if (volume.Path.Length == 0) return;
            if (volume.Path.IndexOf("emulated", StringComparison.OrdinalIgnoreCase) >= 0) return;

            string uuid = volume.FsUuid;
            if (uuid.Length == 0)
            {
                int slash = volume.Path.LastIndexOf('/');
                uuid = slash >= 0 ? volume.Path.Substring(slash + 1) : volume.Path;
            }

            string flags = string.Empty;
            string diskLabel = string.Empty;
            if (volume.DiskId.Length > 0)
            {
                diskFlags.TryGetValue(volume.DiskId, out flags);
                diskLabels.TryGetValue(volume.DiskId, out diskLabel);
                if (flags == null) flags = string.Empty;
                if (diskLabel == null) diskLabel = string.Empty;
            }

            bool usb = flags.IndexOf("USB", StringComparison.OrdinalIgnoreCase) >= 0;
            StorageRootKind kind = usb ? StorageRootKind.UsbDrive : StorageRootKind.SdCard;
            string prefix = usb ? L.Get("S1047") : L.Get("S1048");

            // 优先用文件系统卷标，没有再用磁盘标签，都没有就落到 UUID
            string name = volume.FsLabel.Length > 0 ? volume.FsLabel
                : diskLabel.Length > 0 ? diskLabel
                : uuid;
            string display = prefix + " " + name;
            if (!string.Equals(name, uuid, StringComparison.OrdinalIgnoreCase))
            {
                display += "（" + uuid + "）";
            }

            roots.Add(new StorageRoot
            {
                Kind = kind,
                Path = volume.Path,
                Id = uuid,
                DisplayName = display,
                Detail = volume.Path
                    + (volume.FsType.Length > 0 ? " · " + volume.FsType : string.Empty)
                    + (uuid.Length > 0 ? " · " + uuid : string.Empty)
            });
        }

        /// <summary>旧系统没有卷清单时，退回列出 /storage 下除 emulated、self 之外的目录。</summary>
        private List<StorageRoot> ListExternalRootsFromStorageDir()
        {
            var roots = new List<StorageRoot>();
            string shellError;
            string output = RunShellRaw("ls -1 /storage", 10000, out shellError);
            if (string.IsNullOrEmpty(output)) return roots;

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string name = raw.Trim();
                if (name.Length == 0) continue;
                if (string.Equals(name, "emulated", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(name, "self", StringComparison.OrdinalIgnoreCase)) continue;

                string path = "/storage/" + name;
                roots.Add(new StorageRoot
                {
                    Kind = StorageRootKind.External,
                    Path = path,
                    Id = name,
                    DisplayName = L.Get("S1049") + " " + name,
                    Detail = path
                });
            }
            return roots;
        }

        /// <summary>逐个确认 shell 能读取并进入卷根目录，读不到的卷不放进菜单。</summary>
        private List<StorageRoot> FilterReadableRoots(List<StorageRoot> candidates, out string error)
        {
            error = null;
            var readable = new List<StorageRoot>();
            if (candidates == null || candidates.Count == 0) return readable;

            var paths = new List<string>();
            foreach (StorageRoot root in candidates) paths.Add(Quote(root.Path));

            // 卷路径同样可能含空格，统一加引号防止 test 按空白拆参数
            string command = "for d in " + string.Join(" ", paths)
                + "; do if [ -r \"$d\" ] && [ -x \"$d\" ]; then echo \"ok:$d\"; fi; done";
            string shellError;
            string output = RunShellRaw(command, 15000, out shellError);
            if (output == null)
            {
                if (!string.IsNullOrEmpty(shellError)) error = shellError;
                return readable;
            }

            var readablePaths = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.StartsWith("ok:", StringComparison.Ordinal))
                {
                    readablePaths[line.Substring(3)] = true;
                }
            }

            foreach (StorageRoot root in candidates)
            {
                if (readablePaths.ContainsKey(root.Path)) readable.Add(root);
            }
            return readable;
        }

        /// <summary>
        /// 逐个探测目录当前能否写入，返回 路径 → 可写。目录用真实写入探测：
        /// 创建探针文件后立即删除，只读挂载分区、SELinux 受限目录与无写权限目录都判为只读，
        /// root 身份同样不例外；命令失败时返回空字典，调用方按未知处理。
        /// </summary>
        public Dictionary<string, bool> ProbeWritablePaths(IList<string> paths, out string error)
        {
            // 位置菜单只判断根目录：按设备当前可用身份真实写探针，root 设备也能正确识别 /
            return ProbeWritablePaths(paths, null, null, out error, true);
        }

        /// <summary>按指定身份（run-as 包名）批量探测写权限，供属性窗口等只读查询使用。</summary>
        public Dictionary<string, bool> ProbeWritablePaths(IList<string> paths, string package, Func<bool> cancelled, out string error, bool elevate = false)
        {
            error = null;
            var result = new Dictionary<string, bool>(StringComparer.Ordinal);
            if (paths == null || paths.Count == 0) return result;

            var quoted = new List<string>();
            var accepted = new List<string>();
            foreach (string path in paths)
            {
                if (string.IsNullOrEmpty(path)) continue;
                if (accepted.Contains(path)) continue;
                accepted.Add(path);
                quoted.Add(Quote(path));
            }
            if (quoted.Count == 0) return result;

            // 不再按 uid=0 直接放行：root 身份下 [ -w ] 对只读挂载分区与 SELinux 受限目录并不代表真能写入，
            // 目录改为真正创建并删除探针文件，失败即判只读
            string raw = BuildWritableProbeScript(quoted);
            string script = AsPackageScript(raw, package);
            if (elevate)
            {
                ResolveRootMode();
                script = Elevate(script);
            }
            string shellError;
            string output = RunShellIsolated(script, 20000, cancelled, out shellError);
            if (output == null)
            {
                if (!string.IsNullOrEmpty(shellError)) error = shellError;
                return result;
            }

            foreach (string rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("w:", StringComparison.Ordinal))
                {
                    result[line.Substring(2)] = true;
                }
                else if (line.StartsWith("r:", StringComparison.Ordinal))
                {
                    result[line.Substring(2)] = false;
                }
            }
            return result;
        }

        /// <summary>内部存储在前，其后依次是 SD 卡、U 盘、未识别的外置卷，同类按显示名与路径排序。</summary>
        private static int CompareStorageRoots(StorageRoot a, StorageRoot b)
        {
            int kind = StorageRootOrder(a.Kind) - StorageRootOrder(b.Kind);
            if (kind != 0) return kind;
            int name = string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
            if (name != 0) return name;
            return string.Compare(a.Path, b.Path, StringComparison.Ordinal);
        }

        private static int StorageRootOrder(StorageRootKind kind)
        {
            switch (kind)
            {
                case StorageRootKind.Internal: return 0;
                case StorageRootKind.SdCard: return 1;
                case StorageRootKind.UsbDrive: return 2;
                default: return 3;
            }
        }

        /// <summary>同名卷在下拉菜单里无法区分，重名时补上各自的卷标识。</summary>
        private static void DisambiguateRootNames(List<StorageRoot> roots)
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (StorageRoot root in roots)
            {
                int count;
                counts.TryGetValue(root.DisplayName, out count);
                counts[root.DisplayName] = count + 1;
            }

            foreach (StorageRoot root in roots)
            {
                int count;
                if (!counts.TryGetValue(root.DisplayName, out count) || count <= 1) continue;
                if (string.IsNullOrEmpty(root.Id)) continue;
                if (root.DisplayName.IndexOf(root.Id, StringComparison.OrdinalIgnoreCase) >= 0) continue;
                root.DisplayName += "（" + root.Id + "）";
            }
        }

        /// <summary>取一行里 key=value 的 token 值，key 必须在行首或空格之后，避免 internalPath 这类后缀误命中。</summary>
        private static string ReadToken(string line, string key)
        {
            if (string.IsNullOrEmpty(line) || string.IsNullOrEmpty(key)) return string.Empty;

            string needle = key + "=";
            int index = 0;
            while (true)
            {
                index = line.IndexOf(needle, index, StringComparison.Ordinal);
                if (index < 0) return string.Empty;
                if (index == 0 || line[index - 1] == ' ') break;
                index += needle.Length;
            }

            int start = index + needle.Length;
            int end = line.IndexOf(' ', start);
            string value = end < 0 ? line.Substring(start) : line.Substring(start, end - start);
            return string.Equals(value, "null", StringComparison.OrdinalIgnoreCase) ? string.Empty : value;
        }

        /// <summary>取行内 key= 之后的全部文本，用于可能带空格的标签；"null" 视为没有。</summary>
        private static string ReadTail(string line, string key)
        {
            if (string.IsNullOrEmpty(line) || string.IsNullOrEmpty(key)) return string.Empty;

            int index = line.IndexOf(key + "=", StringComparison.Ordinal);
            if (index < 0) return string.Empty;
            string value = line.Substring(index + key.Length + 1).Trim();
            return string.Equals(value, "null", StringComparison.OrdinalIgnoreCase) ? string.Empty : value;
        }

        #endregion

        #region 《上传 / 下载》

        /// <summary>
        /// 上传（push）或下载（pull）文件 / 文件夹。adb 自身支持目录递归，这里不需要遍历。
        /// </summary>
        /// <param name="upload">true = 本地到设备，false = 设备到本地</param>
        /// <param name="localPath">本地路径</param>
        /// <param name="devicePath">设备路径</param>
        /// <param name="message">失败原因或取消原因</param>
        public bool Transfer(bool upload, string localPath, string devicePath, out string message)
        {
            message = null;

            // 取消标志由 BeginBatch() 统一重置：这里若重置，逐文件/逐应用循环里
            // 每次调用都会把用户刚发出的取消请求抹掉，取消要等到整批结束才生效。
            if (_cancelled)
            {
                message = L.Get("S1050");
                return false;
            }

            // 应用私有目录与 su 提权后的受保护目录不能走 adb push/pull（那是 adbd 的身份）：
            // 读用 exec-out 以对应身份 cat，写先 push 到 /data/local/tmp 再以对应身份 cp 进目录。
            if (!string.IsNullOrEmpty(RunAsPackage) || HasSuCredential)
            {
                return upload
                    ? UploadAsRunAs(localPath, devicePath, out message)
                    : DownloadAsRunAs(devicePath, localPath, out message);
            }

            return upload
                ? PushRaw(localPath, devicePath, out message)
                : PullRaw(devicePath, localPath, out message);
        }

        /// <summary>直接调用 adb push（本地 → 设备），输出只用来判断成败。</summary>
        private bool PushRaw(string localPath, string devicePath, out string message)
        {
            // adb push 不创建空目录，空文件夹单独 mkdir 落地（run-as 场景由调用方处理）
            if (string.IsNullOrEmpty(RunAsPackage)
                && Directory.Exists(localPath) && IsEmptyLocalDirectory(localPath))
            {
                return Mkdir(devicePath, out message);
            }

            // 注意：push/pull 的参数由 Windows 侧 adb 解析，必须用双引号；
            // 单引号只对设备端 shell 有意义，会变成路径的一部分。
            return RunTransferProcess("push " + HostQuote(localPath) + " " + HostQuote(devicePath), out message);
        }

        /// <summary>本地是否为存在且内容为空的目录。</summary>
        private static bool IsEmptyLocalDirectory(string path)
        {
            try
            {
                foreach (string unused in Directory.EnumerateFileSystemEntries(path))
                {
                    return false;
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 下载（pull）。Windows 侧 adb 无法创建含逗号的本地目录层（会报 "Not a directory"），
        /// 所以先拉到不含逗号的临时路径；若是目录则再移动/合并到最终目标。
        /// </summary>
        private bool PullRaw(string devicePath, string localPath, out string message)
        {
            message = null;

            string trimmed = (localPath ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar);
            string parent = Path.GetDirectoryName(trimmed);
            if (string.IsNullOrEmpty(parent)) parent = Path.GetTempPath();

            string tempRoot = Path.Combine(parent, ".adbtools_tmp_" + Guid.NewGuid().ToString("N"));

            try
            {
                bool isDirectory = IsDirectory(devicePath);

                if (isDirectory)
                {
                    // 目录里有含逗号的名字时，adb 建不出对应的本地目录层
                    // （会报 Not a directory，或静默丢层），直接走逐文件拉取。
                    bool useTreePull = HasCommaInTree(devicePath);

                    if (!useTreePull)
                    {
                        // 整目录拉取一次（大多数名字不含逗号，一次完成最快）。
                        // 源路径加 "/." 表示只拉内容，避免 adb 用「源目录名」额外建一层。
                        string pullSource = devicePath.TrimEnd('/') + "/.";
                        bool fastOk = RunTransferProcess(
                            "pull " + HostQuote(pullSource) + " " + HostQuote(tempRoot), out message)
                            && Directory.Exists(tempRoot);

                        if (!fastOk)
                        {
                            // 意外失败也退回逐文件拉取，避免因个别名字再次失败
                            useTreePull = !_cancelled;
                        }
                    }

                    if (useTreePull)
                    {
                        // 本地目录由我们自己创建（与 Android Studio 的做法一致）
                        TryDeleteDirectory(tempRoot);
                        message = null;
                        if (!PullTree(devicePath, tempRoot, out message))
                        {
                            TryDeleteDirectory(tempRoot);
                            return false;
                        }
                    }
                    else if (_cancelled)
                    {
                        return false;
                    }

                    if (File.Exists(trimmed))
                    {
                        // 目标处是文件，挡住目录创建；文件可覆盖
                        try
                        {
                            File.Delete(trimmed);
                        }
                        catch (Exception ex)
                        {
                            message = L.Get("S1051") + ex.Message;
                            return false;
                        }
                    }

                    if (Directory.Exists(trimmed))
                    {
                        // 目标文件夹已存在：合并覆盖，绝不删除原文件夹
                        MergeDirectory(tempRoot, trimmed);
                    }
                    else
                    {
                        Directory.Move(tempRoot, trimmed);
                    }
                    return true;
                }

                if (!RunTransferProcess("pull " + HostQuote(devicePath) + " " + HostQuote(tempRoot), out message))
                {
                    return false;
                }

                if (File.Exists(tempRoot))
                {
                    if (Directory.Exists(trimmed))
                    {
                        message = L.Get("S1052");
                        return false;
                    }
                    if (File.Exists(trimmed)) File.Delete(trimmed);
                    File.Move(tempRoot, trimmed);
                    return true;
                }

                message = L.Get("S1053");
                return false;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return false;
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
                TryDeleteFile(tempRoot);
            }
        }

        /// <summary>
        /// 目录树里是否有名字带逗号的文件/文件夹。Windows 版 adb 无法创建含逗号的本地目录层，
        /// 这种目录不能整目录 pull，必须逐文件拉取。find 不可用时按「没有」处理，走快速路径。
        /// </summary>
        private bool HasCommaInTree(string deviceDir)
        {
            string error;
            string output = RunShell("cd " + Quote(deviceDir) + " && find . -print", 20000, out error);
            if (string.IsNullOrEmpty(output)) return false;

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length <= 2) continue;   // 只有 "." 本身
                if (line.IndexOf(',') >= 0) return true;
            }
            return false;
        }

        /// <summary>
        /// 逐文件递归拉取（与 Android Studio 一致）：设备目录逐层列出，
        /// 本地目录由 .NET 自己创建，从而绕开 Windows adb 无法创建含逗号目录层的问题。
        /// </summary>
        private bool PullTree(string deviceDir, string localDir, out string message)
        {
            message = null;

            try
            {
                Directory.CreateDirectory(localDir);
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return false;
            }

            string listError;
            List<DeviceFileEntry> entries = List(deviceDir, out listError);
            if (entries.Count == 0 && !string.IsNullOrEmpty(listError))
            {
                message = FirstLine(listError);
                return false;
            }

            foreach (DeviceFileEntry entry in entries)
            {
                if (_cancelled)
                {
                    message = L.Get("S1050");
                    return false;
                }

                string childLocal = Path.Combine(localDir, entry.Name);

                if (entry.IsDirectory)
                {
                    if (!PullTree(entry.FullPath, childLocal, out message)) return false;
                    continue;
                }

                string pullMessage;
                if (!RunTransferProcess("pull " + HostQuote(entry.FullPath) + " " + HostQuote(childLocal),
                        out pullMessage))
                {
                    message = string.IsNullOrWhiteSpace(pullMessage)
                        ? L.Get("S1054") + entry.Name
                        : FirstLine(pullMessage);
                    return false;
                }
            }

            return true;
        }

        /// <summary>递归把 source 的内容合并到 destination：同名文件覆盖，其它保留。</summary>
        private static void MergeDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);

            foreach (string dir in Directory.GetDirectories(source))
            {
                MergeDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
            }
            foreach (string file in Directory.GetFiles(source))
            {
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), true);
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
            }
            catch (Exception)
            {
                // 临时目录清理失败不影响下载结果
            }
        }

        /// <summary>执行一次 adb push / pull，并判断是否成功。</summary>
        private bool RunTransferProcess(string args, out string message)
        {
            message = null;
            try
            {
                using (Process process = new Process { StartInfo = CreateInfo(args) })
                {
                    process.Start();
                    _transferProcess = process;

                    // stderr 必须异步读，否则输出较多时会互相阻塞
                    Task<string> errorTask = process.StandardError.ReadToEndAsync();
                    string output = process.StandardOutput.ReadToEnd();
                    process.WaitForExit();
                    string errorText = errorTask.Result;

                    _transferProcess = null;

                    if (_cancelled)
                    {
                        message = L.Get("S1050");
                        return false;
                    }

                    if (process.ExitCode != 0)
                    {
                        message = ErrorText.Describe(
                            PickError(errorText) ?? PickError(output) ?? FirstLine(errorText) ?? FirstLine(output),
                            L.Get("S1055"));
                        return false;
                    }

                    // adb 个别情况下退出码为 0 但输出里带错误（例如目标只读）；
                    // 不能用简单的 "error" 判断——传输统计行也会写到 stderr。
                    string errorLine = PickError(errorText);
                    if (errorLine != null)
                    {
                        message = ErrorText.Describe(errorLine);
                        return false;
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                _transferProcess = null;
                message = ErrorText.Describe(ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 以应用身份下载：文件直接 cat，目录则逐层遍历、逐个文件取回。
        /// run-as 无法用 adb pull（那是 adbd 的身份），所以目录必须自己走。
        /// </summary>
        private bool DownloadAsRunAs(string devicePath, string localPath, out string message)
        {
            if (IsDirectory(devicePath))
            {
                return DownloadFolderAsRunAs(devicePath, localPath, 0, out message);
            }
            return DownloadFileAsRunAs(devicePath, localPath, out message);
        }

        /// <summary>
        /// 递归下载应用私有目录：列目录 → 建本地目录 → 逐文件 exec-out 取回。
        /// 符号链接指向的目录直接跳过，避免自我循环；层级过深也会停下。
        /// </summary>
        private bool DownloadFolderAsRunAs(string deviceDir, string localDir, int depth, out string message)
        {
            message = null;

            if (_cancelled)
            {
                message = L.Get("S1050");
                return false;
            }

            if (depth > 24)
            {
                message = L.Get("S1056");
                return false;
            }

            try
            {
                Directory.CreateDirectory(localDir);
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return false;
            }

            string listError;
            List<DeviceFileEntry> entries = List(deviceDir, out listError);
            if (entries.Count == 0 && !string.IsNullOrEmpty(listError))
            {
                message = listError;
                return false;
            }

            int done = 0;
            int failed = 0;
            string firstError = null;

            foreach (DeviceFileEntry entry in entries)
            {
                if (_cancelled)
                {
                    message = L.Get("S1050");
                    return false;
                }

                string localTarget = Path.Combine(localDir, entry.Name);

                if (entry.IsDirectory)
                {
                    if (entry.IsLink) continue;   // 指向目录的链接不跟进，防止循环

                    string childError;
                    if (!DownloadFolderAsRunAs(entry.FullPath, localTarget, depth + 1, out childError))
                    {
                        if (_cancelled) { message = L.Get("S1050"); return false; }
                        failed++;
                        if (firstError == null) firstError = entry.Name + "：" + childError;
                    }
                    continue;
                }

                string fileError;
                if (!DownloadFileAsRunAs(entry.FullPath, localTarget, out fileError))
                {
                    if (_cancelled) { message = L.Get("S1050"); return false; }
                    failed++;
                    if (firstError == null) firstError = entry.Name + "：" + fileError;
                }
                else
                {
                    done++;
                    if (done % 5 == 0) NotifyProgress(L.Get("S1057") + " " + done + " " + L.Get("S1058"));
                }
            }

            if (failed > 0)
            {
                message = L.Get("S1059") + failed + " " + L.Get("S1060") + firstError;
                return false;
            }

            NotifyProgress(L.Get("S1057") + " " + done + " " + L.Get("S1061"));
            return true;
        }

        private void NotifyProgress(string text)
        {
            Action<string> callback = Progress;
            if (callback == null) return;
            try { callback(text); } catch { }
        }

        /// <summary>
        /// 以应用身份下载单个文件：<c>adb exec-out run-as pkg cat 文件</c> 直接流式写入本地。
        /// 必须用二进制流，不能走文本解码（数据库、图片会损坏）。
        /// </summary>
        private bool DownloadFileAsRunAs(string devicePath, string localPath, out string message)
        {
            message = null;
            string command = !string.IsNullOrEmpty(RunAsPackage)
                ? "run-as " + RunAsPackage + " cat " + Quote(devicePath)
                : ElevateForPath("cat " + Quote(devicePath), devicePath);

            try
            {
                using (Process process = new Process { StartInfo = CreateInfo("exec-out " + HostQuote(command)) })
                {
                    process.Start();
                    _transferProcess = process;

                    Task<string> errorTask = process.StandardError.ReadToEndAsync();
                    try
                    {
                        using (FileStream stream = File.Create(localPath))
                        {
                            process.StandardOutput.BaseStream.CopyTo(stream);
                        }
                    }
                    catch (Exception ex)
                    {
                        try { if (!process.HasExited) process.Kill(); } catch { }
                        _transferProcess = null;
                        message = ex.Message;
                        return false;
                    }

                    process.WaitForExit();
                    string errorText = errorTask.Result;
                    _transferProcess = null;

                    if (_cancelled)
                    {
                        TryDeleteFile(localPath);
                        message = L.Get("S1050");
                        return false;
                    }

                    string errorLine = PickError(errorText);
                    if (process.ExitCode != 0 || errorLine != null)
                    {
                        TryDeleteFile(localPath);
                        message = ErrorText.Describe(errorLine ?? FirstLine(errorText),
                            L.Get("S1062"));
                        return false;
                    }
                    return true;
                }
            }
            catch (Exception ex)
            {
                _transferProcess = null;
                TryDeleteFile(localPath);
                message = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 以应用身份上传：先 push 到 /data/local/tmp（shell 可写），
        /// 再用 run-as cp 复制进应用目录，最后删掉临时副本。
        /// 这样落地文件的属主是该应用自己，应用能正常读写。
        /// </summary>
        private bool UploadAsRunAs(string localPath, string devicePath, out string message)
        {
            message = null;

            // 空目录无法 push，直接以应用身份创建
            if (Directory.Exists(localPath) && IsEmptyLocalDirectory(localPath))
            {
                return Mkdir(devicePath, out message);
            }

            string temp = "/data/local/tmp/adbtools_" + Guid.NewGuid().ToString("N");
            if (!PushRaw(localPath, temp, out message))
            {
                return false;
            }

            string copyError;
            RunShell(AsRunAs("cp -r " + Quote(temp) + " " + Quote(devicePath)), 60000, out copyError);

            // 临时副本必须清掉，否则 /data/local/tmp 里会越积越多
            RunShell("rm -rf " + Quote(temp), 10000, out _);

            if (!string.IsNullOrWhiteSpace(copyError))
            {
                string line = FirstLine(copyError);
                message = line.IndexOf("Permission denied", StringComparison.OrdinalIgnoreCase) >= 0
                    ? L.Get("S1063")
                    : ErrorText.Describe(line);
                return false;
            }
            return true;
        }

        private static void TryDeleteFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        /// <summary>中断正在进行的传输（杀掉 adb 进程，设备端可能残留半个文件）。</summary>
        public void Cancel()
        {
            _cancelled = true;

            Process transfer = _transferProcess;
            Process shell = _shellProcess;

            try
            {
                if (transfer != null && !transfer.HasExited) transfer.Kill();
            }
            catch
            {
                // 进程已退出
            }

            try
            {
                if (shell != null && !shell.HasExited) shell.Kill();
            }
            catch
            {
                // 进程已退出
            }
        }

        #endregion

        #region 《增删改》

        public bool Mkdir(string path, out string message)
        {
            return RunShellOk(AsRunAs("mkdir -p " + Quote(path)), path, out message);
        }

        /// <summary>重命名：同一目录下 mv 到新名称。</summary>
        public bool Rename(string path, string newName, out string message)
        {
            message = null;
            if (string.IsNullOrEmpty(newName) || newName.IndexOf('/') >= 0)
            {
                message = L.Get("S2551");
                return false;
            }

            string parent = ParentPath(path);
            return RunShellOk(AsRunAs("mv " + Quote(path) + " " + Quote(JoinDevicePath(parent, newName))), path, out message);
        }

        public bool Delete(string path, out string message)
        {
            return RunShellOk(AsRunAs("rm -rf " + Quote(path)), path, out message);
        }

        /// <summary>
        /// 判断是否是目录（用于决定进入还是下载）。
        /// 用 -L 解引用符号链接：/sdcard 这类链接指向目录时要能进入，而不是当成文件下载。
        /// </summary>
        public bool IsDirectory(string path)
        {
            string error;
            string output = RunShellForPath("LC_ALL=C " + AsRunAs("ls -ldL " + Quote(path)), path, RunAsPackage, 8000, out error);
            return output != null && output.TrimStart().StartsWith("d", StringComparison.Ordinal);
        }

        /// <summary>以普通 shell 身份判断目录是否存在，不受 run-as 模式影响，供定位与媒体库刷新使用。</summary>
        public bool IsDirectoryAsShell(string path)
        {
            string error;
            string output = RunShellForPath("LC_ALL=C ls -ldL " + Quote(path), path, null, 8000, out error);
            return output != null && output.TrimStart().StartsWith("d", StringComparison.Ordinal);
        }

        #endregion

        #region 《应用私有数据（run-as）》

        /// <summary>给命令加上 run-as 前缀；不在应用模式时原样返回。</summary>
        private string AsRunAs(string command)
        {
            return AsPackage(command, RunAsPackage);
        }

        /// <summary>按指定身份拼接命令；包名为空表示以普通 shell 执行。</summary>
        private static string AsPackage(string command, string package)
        {
            if (string.IsNullOrEmpty(package)) return command;
            return "run-as " + package + " " + command;
        }

        /// <summary>
        /// 按指定身份拼接复合 shell 脚本。带 ;、|、&& 等多段命令必须用 sh -c 包成一段，
        /// 否则只有第一段以应用身份执行，其余段落回落到普通 shell。
        /// </summary>
        private static string AsPackageScript(string command, string package)
        {
            if (string.IsNullOrEmpty(package)) return command;
            string quoted = (command ?? string.Empty).Replace("'", "'\\''");
            return "run-as " + package + " sh -c '" + quoted + "'";
        }

        /// <summary>
        /// 列出第三方（用户安装）应用包名。<c>pm list packages -3</c> 只返回用户安装的应用，
        /// 系统预装应用（/system、/product 等）不在结果里；界面上要把这一点明确告诉用户。
        /// </summary>
        public List<string> ListThirdPartyPackages(out string error)
        {
            var packages = new List<string>();
            string output = RunShell("pm list packages -3", 20000, out error);
            if (output == null)
            {
                if (string.IsNullOrEmpty(error)) error = L.Get("S1064");
                return packages;
            }

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (!line.StartsWith("package:", StringComparison.Ordinal)) continue;

                string name = line.Substring("package:".Length).Trim();
                if (name.Length > 0) packages.Add(name);
            }
            packages.Sort(StringComparer.OrdinalIgnoreCase);
            return packages;
        }

        /// <summary>列出设备上全部应用包名，含系统预装应用，供按包名定位目录使用。</summary>
        public List<string> ListAllPackages(out string error)
        {
            var packages = new List<string>();
            string output = RunShellRaw("pm list packages", 20000, out error);
            if (output == null)
            {
                if (string.IsNullOrEmpty(error)) error = L.Get("S1064");
                return packages;
            }

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (!line.StartsWith("package:", StringComparison.Ordinal)) continue;
                string name = line.Substring("package:".Length).Trim();
                if (name.Length > 0) packages.Add(name);
            }
            packages.Sort(StringComparer.OrdinalIgnoreCase);
            return packages;
        }

        /// <summary>列出设备上的系统应用包名，供应用信息解析判定系统服务。</summary>
        public List<string> ListSystemPackages(out string error)
        {
            var packages = new List<string>();
            string output = RunShellRaw("pm list packages -s", 20000, out error);
            if (output == null)
            {
                if (string.IsNullOrEmpty(error)) error = L.Get("S1065");
                return packages;
            }

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (!line.StartsWith("package:", StringComparison.Ordinal)) continue;
                string name = line.Substring("package:".Length).Trim();
                if (name.Length > 0) packages.Add(name);
            }
            return packages;
        }

        /// <summary>解析单个应用的 APK 路径，返回 pm path 的全部结果，通常包含 base.apk 与 split。</summary>
        public List<string> ResolvePackageApkPaths(string package, out string error)
        {
            var paths = new List<string>();
            if (string.IsNullOrEmpty(package))
            {
                error = L.Get("S1066");
                return paths;
            }

            string output = RunShellRaw("pm path " + Quote(package), 10000, out error);
            if (output == null)
            {
                if (string.IsNullOrEmpty(error)) error = L.Get("S1067");
                return paths;
            }

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (!line.StartsWith("package:", StringComparison.Ordinal)) continue;
                string path = line.Substring("package:".Length).Trim();
                if (path.Length > 0) paths.Add(path);
            }
            if (paths.Count == 0 && string.IsNullOrEmpty(error))
            {
                error = L.Get("S1068");
            }
            return paths;
        }

        /// <summary>
        /// 当前文件操作是否具备 root 身份：adb shell 自身已是 root，或设备可用 su 提权。
        /// 这种情况下所有应用目录都能直接读，不需要 run-as。
        /// </summary>
        public bool IsShellRoot()
        {
            return ResolveRootMode() != RootModeNone;
        }

        /// <summary>
        /// 探测当前可用的提权方式：shell 自身已是 root 时直接用普通 shell；
        /// 否则依次尝试现代 su -c 与旧版 su 0，结果缓存，整个窗口期间不重复触发授权弹窗。
        /// 探测失败或无 su 时按普通 shell 处理。
        /// </summary>
        private int ResolveRootMode()
        {
            int mode = _rootMode;
            if (mode != RootModeUnknown) return mode;

            lock (_rootModeLock)
            {
                if (_rootMode != RootModeUnknown) return _rootMode;

                string error;

                // 先单独判断 adb shell 自身是否 root。原提交把 id 和 su 放在同一条脚本里，
                // TV 上 su 卡授权时整条脚本超时，RunShellRaw 返回 null，连本来已经是 root 的
                // shell 也被误判成普通权限，第三方私有目录因此消失。
                string idOutput = RunShellRaw("id", 3000, out error);
                if (idOutput != null && idOutput.IndexOf("uid=0(", StringComparison.Ordinal) >= 0)
                {
                    _rootMode = RootModeShell;
                    return RootModeShell;
                }

                const string probe = "echo @@SUC; su -c id 2>/dev/null"
                    + "; echo @@SU0; su 0 id 2>/dev/null"
                    + "; :";
                // 只有 shell 不是 root 时才等 su；后台预热，且给一个较短上限避免 TV 长时间挂起。
                string output = RunShellRaw(probe, 15000, out error);

                bool suCommand = false;
                bool suUser = false;
                if (!string.IsNullOrEmpty(output))
                {
                    string section = null;
                    foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string line = raw.Trim();
                        if (line.Length == 0) continue;

                        // 命令回显行里同时含 shell 与标记，不能当成分段标记
                        if (line.StartsWith("@@", StringComparison.Ordinal)
                            && line.IndexOf("shell", StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            section = line.Substring(2).Trim();
                            continue;
                        }

                        if (line.IndexOf("uid=0(", StringComparison.Ordinal) < 0) continue;

                        if (string.Equals(section, "SUC", StringComparison.OrdinalIgnoreCase)) suCommand = true;
                        else if (string.Equals(section, "SU0", StringComparison.OrdinalIgnoreCase)) suUser = true;
                    }
                }

                int resolved = suCommand ? RootModeSuCommand
                    : suUser ? RootModeSuUser
                        : RootModeNone;
                _rootMode = resolved;
                return resolved;
            }
        }

        /// <summary>是否需要经由 su 包裹命令提权；shell 自身已是 root 时 adb 通道本身就是 root。</summary>
        private bool UsesSu()
        {
            int mode = ResolveRootMode();
            return mode == RootModeSuCommand || mode == RootModeSuUser;
        }

        /// <summary>只读取已缓存结果，不为了普通传输触发 su 探测。</summary>
        private bool HasSuCredential
        {
            get { return _rootMode == RootModeSuCommand || _rootMode == RootModeSuUser; }
        }

        /// <summary>是否已确认当前具备 root 能力；未知时不猜，不触发新探测。</summary>
        public bool IsRootAvailable
        {
            get { return _rootMode != RootModeUnknown && _rootMode != RootModeNone; }
        }

        /// <summary>
        /// 按已缓存的 su 形式包裹命令；不触发探测。
        /// 真正需要 root 的地方先调用 ResolveRootMode()，再由 RunElevatedShell* 执行。
        /// </summary>
        private string Elevate(string command)
        {
            int mode = _rootMode;
            if (mode != RootModeSuCommand && mode != RootModeSuUser) return command;

            string quoted = (command ?? string.Empty).Replace("'", "'\\''");
            return mode == RootModeSuUser
                ? "su 0 sh -c '" + quoted + "'"
                : "su -c '" + quoted + "'";
        }

        /// <summary>只有受保护路径才显式探测并包裹；普通文件保持原始 cat。</summary>
        private string ElevateForPath(string command, string path)
        {
            if (!NeedsElevation(path)) return command;
            ResolveRootMode();
            return Elevate(command);
        }

        /// <summary>
        /// 读取 包名 → APK 路径映射（<c>pm list packages -f</c>）。
        /// 解析应用名与图标需要 APK 路径，输出形如 <c>package:/data/app/~~xx/base.apk=com.foo</c>。
        /// </summary>
        public Dictionary<string, string> ListPackageApkPaths(out string error)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            // pm 不需要 root，用原始 shell，避免为了拿 APK 路径再触发一次 su 探测
            string output = RunShellRaw("pm list packages -f", 20000, out error);
            if (output == null)
            {
                if (string.IsNullOrEmpty(error)) error = L.Get("S1069");
                return map;
            }

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (!line.StartsWith("package:", StringComparison.Ordinal)) continue;

                int separator = line.LastIndexOf('=');
                if (separator <= "package:".Length) continue;

                string path = line.Substring("package:".Length, separator - "package:".Length);
                string package = line.Substring(separator + 1).Trim();
                if (path.Length > 0 && package.Length > 0)
                {
                    map[package] = path;
                }
            }
            return map;
        }

        /// <summary>
        /// 一次性探测一批应用能否用 run-as 访问：在设备端跑一个 for 循环，
        /// 每个包执行一次 <c>run-as pkg id</c>，有 uid 输出即为可访问。
        /// 比“每个包起一个 adb 进程”快得多，也没有多线程并发拉起 adb 的问题。
        /// 返回 包名 → uid 行；不可访问的包不会出现在结果里。
        /// </summary>
        public Dictionary<string, string> ProbeRunAsBatch(IList<string> packages, out string error)
        {
            error = null;
            var accessible = new Dictionary<string, string>(StringComparer.Ordinal);
            if (packages == null || packages.Count == 0) return accessible;

            // 分批执行，避免单条命令过长（adb shell 参数有长度上限）
            const int batchSize = 40;
            for (int start = 0; start < packages.Count; start += batchSize)
            {
                int end = Math.Min(start + batchSize, packages.Count);
                var batch = new List<string>();
                for (int i = start; i < end; i++) batch.Add(packages[i]);

                string command = "for p in " + string.Join(" ", batch)
                    + "; do u=$(run-as $p id 2>/dev/null); echo \"$p|$u\"; done";

                string batchError;
                string output = RunShell(command, 30000, out batchError);
                if (output == null)
                {
                    if (string.IsNullOrEmpty(error)) error = batchError;
                    continue;
                }

                foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int separator = raw.IndexOf('|');
                    if (separator <= 0) continue;

                    string package = raw.Substring(0, separator).Trim();
                    string value = raw.Substring(separator + 1).Trim();

                    // 不可访问时 run-as 会把错误写到 stderr（已被 2>/dev/null 丢掉），$u 为空
                    if (package.Length > 0 && value.StartsWith("uid=", StringComparison.Ordinal))
                    {
                        accessible[package] = value;
                    }
                }
            }
            return accessible;
        }

        #endregion

        #region 《命令执行》

        private bool RunShellOk(string command, string path, out string message)
        {
            string error;
            string output = RunShellForPath(command, path, RunAsPackage, 15000, out error);
            return JudgeShellResult(output, error, out message);
        }

        /// <summary>统一判断 shell 命令成败，并把已知报错翻译成简洁中文，未知报错保留原文。</summary>
        private static bool JudgeShellResult(string output, string error, out string message)
        {
            if (output == null)
            {
                message = ErrorText.Describe(error, L.Get("S1070"));
                return false;
            }

            if (!string.IsNullOrWhiteSpace(error))
            {
                message = ErrorText.Describe(FirstLine(error) ?? error);
                return false;
            }

            string friendly;
            if (ErrorText.TryDescribe(output, out friendly))
            {
                message = friendly;
                return false;
            }

            message = null;
            return true;
        }

        /// <summary>以普通 shell 执行命令，不做提权，也不会触发 root 探测。</summary>
        private string RunShell(string command, int timeoutMs, out string error)
        {
            return RunShellRaw(command, timeoutMs, out error);
        }

        /// <summary>以原始身份执行设备端 shell 命令，不做提权包裹，供提权探测本身使用。</summary>
        private string RunShellRaw(string command, int timeoutMs, out string error)
        {
            error = null;
            try
            {
                string args = "shell \"" + command.Replace("\"", "\\\"") + "\"";
                using (Process process = new Process { StartInfo = CreateInfo(args) })
                {
                    process.Start();
                    _shellProcess = process;

                    try
                    {
                        // 先启动异步读取再等待退出：若 adb / 设备端不关闭 stdout，
                        // 同步 ReadToEnd 会卡住，WaitForExit(timeoutMs) 永远到不了。
                        Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
                        Task<string> errorTask = process.StandardError.ReadToEndAsync();

                        if (!process.WaitForExit(timeoutMs))
                        {
                            try { process.Kill(); } catch { }
                            try { Task.WaitAll(new Task[] { outputTask, errorTask }, 500); } catch { }
                            error = L.Get("S1071");
                            return null;
                        }

                        string output = outputTask.Result;
                        string errorText = errorTask.Result;
                        if (!string.IsNullOrWhiteSpace(errorText)) error = errorText.Trim();
                        return output + errorText;
                    }
                    finally
                    {
                        if (ReferenceEquals(_shellProcess, process)) _shellProcess = null;
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        /// <summary>真正需要 root 的命令：显式探测后用 su 包裹执行。</summary>
        private string RunElevatedShell(string command, int timeoutMs, out string error)
        {
            ResolveRootMode();
            return RunShellRaw(Elevate(command), timeoutMs, out error);
        }

        private string RunElevatedShellIsolated(string command, int timeoutMs, Func<bool> cancelled, out string error)
        {
            ResolveRootMode();
            return RunShellIsolated(Elevate(command), timeoutMs, cancelled, out error);
        }

        /// <summary>普通 shell 读不到、需要 root/su 才能访问的设备路径。</summary>
        private static bool NeedsElevation(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string p = Normalize(path);
            return p.Equals("/data", StringComparison.OrdinalIgnoreCase)
                || p.StartsWith("/data/", StringComparison.OrdinalIgnoreCase)
                || p.Equals("/system", StringComparison.OrdinalIgnoreCase)
                || p.StartsWith("/system/", StringComparison.OrdinalIgnoreCase)
                || p.StartsWith("/vendor/", StringComparison.OrdinalIgnoreCase)
                || p.StartsWith("/root/", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>按路径决定是否提权；run-as 身份由命令自身携带，不再额外 su。</summary>
        private string RunShellForPath(string command, string path, string package, int timeoutMs, out string error)
        {
            if (string.IsNullOrEmpty(package) && NeedsElevation(path))
                return RunElevatedShell(command, timeoutMs, out error);
            return RunShell(command, timeoutMs, out error);
        }

        private string RunShellIsolatedForPath(string command, string path, string package, int timeoutMs,
            Func<bool> cancelled, out string error)
        {
            if (string.IsNullOrEmpty(package) && NeedsElevation(path))
                return RunElevatedShellIsolated(command, timeoutMs, cancelled, out error);
            return RunShellIsolated(command, timeoutMs, cancelled, out error);
        }

        /// <summary>
        /// 执行一条独立的设备端 shell 命令，不占用传输或预览进程，也不改写共享进程字段；
        /// 用于属性窗口这类只读查询。可轮询取消，超时或取消时结束 adb 进程并尽快返回。
        /// </summary>
        private string RunShellIsolated(string command, int timeoutMs, Func<bool> cancelled, out string error)
        {
            error = null;
            try
            {
                string args = "shell \"" + (command ?? string.Empty).Replace("\"", "\\\"") + "\"";
                using (Process process = new Process { StartInfo = CreateInfo(args) })
                {
                    process.Start();
                    Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
                    Task<string> errorTask = process.StandardError.ReadToEndAsync();

                    Stopwatch watch = Stopwatch.StartNew();
                    while (!process.WaitForExit(50))
                    {
                        if (cancelled != null && cancelled())
                        {
                            try { process.Kill(); } catch { }
                            error = L.Get("S1050");
                            return null;
                        }
                        if (watch.ElapsedMilliseconds > timeoutMs)
                        {
                            try { process.Kill(); } catch { }
                            error = L.Get("S1071");
                            return null;
                        }
                    }
                    process.WaitForExit();

                    string output = WaitText(outputTask);
                    string errorText = WaitText(errorTask);
                    if (!string.IsNullOrWhiteSpace(errorText)) error = errorText.Trim();
                    return output + errorText;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        private static string WaitText(Task<string> task)
        {
            try
            {
                return task.Wait(1000) ? task.Result : string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private ProcessStartInfo CreateInfo(string arguments)
        {
            return new ProcessStartInfo(_adbPath, "-s " + Globals.QuoteSerial(_serial) + " " + arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return lines.Length == 0 ? null : lines[0].Trim();
        }

        /// <summary>从输出里挑出真正的错误行（adb 的进度统计也会写到 stderr，不能整段当错误）。</summary>
        private static string PickError(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;

            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;

                if (line.IndexOf("adb: error", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("failed to", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("Permission denied", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("No such file", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("Read-only file system", StringComparison.OrdinalIgnoreCase) >= 0
                    || ErrorText.IsKnownError(line))
                {
                    return line;
                }
            }
            return null;
        }

        /// <summary>Windows 侧 adb 参数用双引号包裹（内部双引号按命令行规则转义）。</summary>
        private static string HostQuote(string path)
        {
            return "\"" + (path ?? string.Empty).Replace("\"", "\\\"") + "\"";
        }

        #endregion

        #region 《预览读取（只取开头，不落盘）》

        /// <summary>
        /// 预览用：以二进制方式取回文件开头的至多 <paramref name="maxBytes"/> 字节。
        /// 读够就结束 adb 进程，所以传输量与上限有关、与文件大小无关，也不写任何本地文件。
        /// 不能走 <see cref="RunShell"/>：那条路按 UTF-8 解文本并把 stderr 拼进输出，图片会直接损坏。
        /// </summary>
        /// <param name="truncated">返回内容是否因达到上限而被截断。</param>
        /// <returns>失败时返回 null，原因放在 <paramref name="error"/>。</returns>
        public byte[] ReadPrefix(string devicePath, int maxBytes, out bool truncated, out string error)
        {
            truncated = false;
            error = null;
            if (maxBytes <= 0) return null;

            // cat 是设备上必然存在的命令；需要应用身份时加 run-as 前缀，su 提权时按 su 包装。
            // 读够字节后由本机主动结束进程，不依赖设备端有没有 head / dd。
            string command = string.IsNullOrEmpty(RunAsPackage)
                ? ElevateForPath("cat " + Quote(devicePath), devicePath)
                : "run-as " + RunAsPackage + " cat " + Quote(devicePath);

            try
            {
                using (Process process = new Process { StartInfo = CreateInfo("exec-out " + HostQuote(command)) })
                {
                    process.Start();
                    _previewProcess = process;

                    byte[] buffer = new byte[maxBytes];
                    int total = 0;

                    try
                    {
                        // 必须读 BaseStream：StandardOutput 会被 StandardOutputEncoding 解成文本
                        Stream stream = process.StandardOutput.BaseStream;
                        while (total < maxBytes)
                        {
                            int read = stream.Read(buffer, total, maxBytes - total);
                            if (read <= 0) break;
                            total += read;
                        }
                    }
                    finally
                    {
                        try { if (!process.HasExited) process.Kill(); } catch { }
                        _previewProcess = null;
                    }

                    try { process.WaitForExit(2000); } catch { }

                    if (total <= 0)
                    {
                        string errorText = string.Empty;
                        try { errorText = process.StandardError.ReadToEnd(); } catch { }
                        error = ErrorText.Describe(FirstLine(errorText), L.Get("S1072"));
                        return null;
                    }

                    if (total < maxBytes)
                    {
                        Array.Resize(ref buffer, total);
                    }
                    else
                    {
                        truncated = true;
                    }
                    return buffer;
                }
            }
            catch (Exception ex)
            {
                _previewProcess = null;
                error = ex.Message;
                return null;
            }
        }

        /// <summary>中断正在进行的预览读取（切换条目、关闭窗口时调用）。</summary>
        public void CancelPreview()
        {
            Process process = _previewProcess;
            if (process == null) return;

            try
            {
                if (!process.HasExited) process.Kill();
            }
            catch
            {
                // 进程已退出
            }
        }

        #endregion

        #region 《校验和》

        /// <summary>
        /// 计算设备文件的 MD5 与 SHA-256。优先在设备端调用 md5sum 与 sha256sum，
        /// 任一算法取不到时改为本机读取文件流计算，兼容没有这些工具的老设备。
        /// 支持 run-as 身份与 root 提权，可通过 cancelled 取消。
        /// </summary>
        public FileChecksumResult ComputeChecksums(string path, string package, Func<bool> cancelled, out string error)
        {
            error = null;
            if (cancelled != null && cancelled())
            {
                error = L.Get("S1050");
                return null;
            }

            string script = "echo @@M; md5sum " + Quote(Normalize(path)) + " 2>&1; "
                + "echo @@S; sha256sum " + Quote(Normalize(path)) + " 2>&1; "
                + "echo @@END";

            string shellError;
            string output = RunShellIsolatedForPath(
                AsPackageScript(script, package), path, package, 600000, cancelled, out shellError);

            if (cancelled != null && cancelled())
            {
                error = L.Get("S1050");
                return null;
            }
            if (output == null)
            {
                error = ErrorText.Describe(shellError, L.Get("S1073"));
                return null;
            }

            FileChecksumResult result = ParseChecksums(output);
            if (!string.IsNullOrEmpty(result.Md5) && !string.IsNullOrEmpty(result.Sha256))
            {
                return result;
            }

            // 设备端没有同时算出两项：可能是老设备缺少工具，也可能是没有读取权限。
            // 用与下载相同的身份在本机流式计算一次，既补齐结果也给出真实原因。
            string hostError;
            FileChecksumResult host = ComputeChecksumsOnHost(path, package, cancelled, out hostError);
            if (host != null) return host;
            if (cancelled != null && cancelled())
            {
                error = L.Get("S1050");
                return null;
            }

            if (!string.IsNullOrEmpty(result.Md5) || !string.IsNullOrEmpty(result.Sha256))
            {
                string problem = hostError ?? FirstChecksumProblem(output) ?? L.Get("S1074");
                if (string.IsNullOrEmpty(result.Md5)) result.Md5Error = problem;
                if (string.IsNullOrEmpty(result.Sha256)) result.Sha256Error = problem;
                return result;
            }

            error = hostError ?? ErrorText.Describe(FirstChecksumProblem(output) ?? L.Get("S1073"), L.Get("S1073"));
            return null;
        }

        /// <summary>解析 md5sum 与 sha256sum 的输出，只认对应节里的 32 位与 64 位十六进制结果。</summary>
        private static FileChecksumResult ParseChecksums(string output)
        {
            var result = new FileChecksumResult();
            string section = null;
            foreach (string raw in (output ?? string.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("@@", StringComparison.Ordinal))
                {
                    section = line;
                    continue;
                }

                string hash = ExtractHashToken(line);
                if (hash == null) continue;
                if (hash.Length == 32 && section == "@@M") result.Md5 = hash;
                else if (hash.Length == 64 && section == "@@S") result.Sha256 = hash;
            }
            return result;
        }

        /// <summary>取行首的纯十六进制 token，GNU md5sum 在转义输出时会在前面加反斜杠。</summary>
        private static string ExtractHashToken(string line)
        {
            string text = line.TrimStart();
            if (text.StartsWith("\\", StringComparison.Ordinal)) text = text.Substring(1);
            int end = 0;
            while (end < text.Length && Uri.IsHexDigit(text[end])) end++;
            if (end != 32 && end != 64) return null;
            if (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] != '*') return null;
            return text.Substring(0, end).ToLowerInvariant();
        }

        private static string FirstChecksumProblem(string output)
        {
            foreach (string raw in (output ?? string.Empty).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("@@", StringComparison.Ordinal)) continue;
                if (ExtractHashToken(line) != null) continue;
                return line;
            }
            return null;
        }

        /// <summary>
        /// 本机流式计算 MD5 与 SHA-256：通过 exec-out 读取二进制内容，同时喂给两个哈希算法。
        /// 不落盘，可取消；取消、超时或读取失败时返回 null 并给出原因。
        /// </summary>
        private FileChecksumResult ComputeChecksumsOnHost(string path, string package, Func<bool> cancelled, out string error)
        {
            error = null;
            string devicePath = Normalize(path);
            string command = !string.IsNullOrEmpty(package)
                ? "run-as " + package + " cat " + Quote(devicePath)
                : ElevateForPath("cat " + Quote(devicePath), devicePath);

            try
            {
                using (Process process = new Process { StartInfo = CreateInfo("exec-out " + HostQuote(command)) })
                {
                    process.Start();
                    Task<string> errorTask = process.StandardError.ReadToEndAsync();
                    byte[] md5Hash;
                    byte[] shaHash;

                    try
                    {
                        using (MD5 md5 = MD5.Create())
                        using (SHA256 sha = SHA256.Create())
                        {
                            byte[] buffer = new byte[81920];
                            Stream stream = process.StandardOutput.BaseStream;
                            while (true)
                            {
                                if (cancelled != null && cancelled())
                                {
                                    try { if (!process.HasExited) process.Kill(); } catch { }
                                    error = L.Get("S1050");
                                    return null;
                                }

                                Task<int> readTask = stream.ReadAsync(buffer, 0, buffer.Length);
                                while (!readTask.Wait(100))
                                {
                                    if (cancelled != null && cancelled())
                                    {
                                        try { if (!process.HasExited) process.Kill(); } catch { }
                                        error = L.Get("S1050");
                                        return null;
                                    }
                                }

                                int read = readTask.Result;
                                if (read <= 0) break;
                                md5.TransformBlock(buffer, 0, read, null, 0);
                                sha.TransformBlock(buffer, 0, read, null, 0);
                            }

                            md5.TransformFinalBlock(new byte[0], 0, 0);
                            sha.TransformFinalBlock(new byte[0], 0, 0);
                            md5Hash = md5.Hash;
                            shaHash = sha.Hash;
                        }
                    }
                    catch (Exception ex)
                    {
                        try { if (!process.HasExited) process.Kill(); } catch { }
                        error = ex.Message;
                        return null;
                    }

                    process.WaitForExit();
                    string errorText = WaitText(errorTask);
                    if (process.ExitCode != 0)
                    {
                        error = ErrorText.Describe(
                            PickError(errorText) ?? FirstLine(errorText), L.Get("S1075"));
                        return null;
                    }
                    if (md5Hash == null || shaHash == null)
                    {
                        error = L.Get("S1073");
                        return null;
                    }

                    return new FileChecksumResult
                    {
                        Md5 = ToHex(md5Hash),
                        Sha256 = ToHex(shaHash),
                        HostComputed = true
                    };
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        private static string ToHex(byte[] bytes)
        {
            var builder = new StringBuilder(bytes.Length * 2);
            foreach (byte value in bytes)
            {
                builder.Append(value.ToString("x2", CultureInfo.InvariantCulture));
            }
            return builder.ToString();
        }

        #endregion

        #region 《媒体库刷新》

        /// <summary>
        /// 让系统媒体库重新扫描选中的共享存储文件或文件夹。
        /// 文件优先调用 MediaProvider 的 scan_file 接口，失败回退到 MEDIA_SCANNER_SCAN_FILE 广播；
        /// 文件夹触发整卷扫描。媒体库入库是异步的，返回成功只表示请求已发送。
        /// </summary>
        public bool RescanMedia(IList<string> paths, out string message)
        {
            message = null;
            if (paths == null || paths.Count == 0)
            {
                message = L.Get("S1076");
                return false;
            }

            var files = new List<string>();
            var folders = new List<string>();
            foreach (string raw in paths)
            {
                string path = Normalize(raw);
                if (IsDirectoryAsShell(path)) folders.Add(path);
                else files.Add(path);
            }

            var script = new StringBuilder();
            if (folders.Count > 0)
            {
                script.Append("content call --uri content://media --method scan_volume --arg external_primary >/dev/null 2>&1 && echo @@OK || echo @@FAIL\n");
            }
            foreach (string file in files)
            {
                script.Append("(content call --uri content://media --method scan_file --arg ")
                    .Append(Quote(file))
                    .Append(" >/dev/null 2>&1 && echo @@OK || { am broadcast -a android.intent.action.MEDIA_SCANNER_SCAN_FILE -d ")
                    .Append(Quote(BuildFileUri(file)))
                    .Append(" >/dev/null 2>&1 && echo @@OK || echo @@FAIL; })\n");
            }
            script.Append("echo @@DONE\n");

            string error;
            string samplePath = files.Count > 0 ? files[0] : folders[0];
            string output = RunShellForPath(script.ToString(), samplePath, null, 60000, out error);
            if (output == null)
            {
                message = string.IsNullOrEmpty(error) ? L.Get("S1077") : error;
                return false;
            }

            int okCount = 0;
            int failCount = 0;
            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line == "@@OK") okCount++;
                else if (line == "@@FAIL") failCount++;
            }
            if (okCount == 0 && failCount > 0)
            {
                message = L.Get("S1078");
                return false;
            }

            var parts = new List<string>();
            if (folders.Count > 0) parts.Add(L.Get("S1079"));
            if (files.Count > 0) parts.Add(L.Get("S1080") + " " + files.Count + " " + L.Get("S1081"));
            message = string.Join("，", parts) + L.Get("S1082");
            if (failCount > 0) message += L.Get("S1083") + failCount + L.Get("S1084");
            return true;
        }

        private static string BuildFileUri(string path)
        {
            string normalized = Normalize(path);
            string[] segments = normalized.Split('/');
            var builder = new StringBuilder("file://");
            for (int i = 0; i < segments.Length; i++)
            {
                if (i > 0) builder.Append('/');
                builder.Append(Uri.EscapeDataString(segments[i]));
            }
            return builder.ToString();
        }

        #endregion

        #region 《应用数据权限修复》

        /// <summary>
        /// 修复应用私有数据目录的属主与权限。root 身份下 chown 回应用 uid，
        /// 并尽量恢复 SELinux 标签；非 root 时仅以 run-as 身份保证属主可读写、目录可进入。
        /// 只修改属主与权限位，不改文件内容，权限策略保持保守。
        /// </summary>
        public bool RepairAppDataPermissions(string package, string path, Func<bool> cancelled, out string message)
        {
            message = null;
            if (string.IsNullOrEmpty(package))
            {
                message = L.Get("S1066");
                return false;
            }
            string target = Normalize(string.IsNullOrEmpty(path) ? "/data/data/" + package : path);
            if (!IsInsideAppDataDirectory(target, package))
            {
                message = L.Get("S1085");
                return false;
            }
            if (cancelled != null && cancelled())
            {
                message = L.Get("S1050");
                return false;
            }

            bool root = ResolveRootMode() != RootModeNone;
            if (root)
            {
                int uid;
                string uidError;
                if (!TryResolveAppUid(package, out uid, out uidError))
                {
                    message = string.IsNullOrEmpty(uidError) ? L.Get("S1086") : uidError;
                    return false;
                }

                string uidText = uid.ToString(CultureInfo.InvariantCulture);
                string command = "chown -R " + uidText + ":" + uidText + " " + Quote(target)
                    + " && chmod -R u+rwX " + Quote(target) + " 2>&1";
                string error;
                string output = RunShellIsolatedForPath(command, target, null, 120000, cancelled, out error);
                if (cancelled != null && cancelled())
                {
                    message = L.Get("S1050");
                    return false;
                }
                if (!JudgeShellResult(output, error, out message))
                {
                    return false;
                }

                // SELinux 标签不影响主流程，存在 restorecon 时尽量恢复，失败也不阻断
                string restoreOut = RunShellIsolatedForPath(
                    "if command -v restorecon >/dev/null 2>&1; then restorecon -R " + Quote(target) + " 2>&1; fi",
                    target, null, 60000, cancelled, out _);
                if (cancelled != null && cancelled())
                {
                    message = L.Get("S1050");
                    return false;
                }
                return true;
            }

            string script = AsPackageScript("chmod -R u+rwX " + Quote(target), package);
            string nonRootError;
            string nonRootOutput = RunShellIsolatedForPath(script, target, package, 120000, cancelled, out nonRootError);
            if (cancelled != null && cancelled())
            {
                message = L.Get("S1050");
                return false;
            }
            if (!JudgeShellResult(nonRootOutput, nonRootError, out message))
            {
                if (string.IsNullOrEmpty(message)
                    || message.IndexOf("run-as", StringComparison.OrdinalIgnoreCase) >= 0
                    || message.IndexOf("权限", StringComparison.Ordinal) >= 0)
                {
                    message = L.Get("S1087");
                }
                return false;
            }
            return true;
        }

        private static bool IsInsideAppDataDirectory(string path, string package)
        {
            string value = Normalize(path);
            string root = "/data/data/" + package;
            string userRoot = "/data/user/0/" + package;
            return string.Equals(value, root, StringComparison.Ordinal)
                || value.StartsWith(root + "/", StringComparison.Ordinal)
                || string.Equals(value, userRoot, StringComparison.Ordinal)
                || value.StartsWith(userRoot + "/", StringComparison.Ordinal);
        }

        /// <summary>解析应用 uid：优先 dumpsys package 的 userId，其次 pm list packages -U，最后尝试 run-as id。</summary>
        private bool TryResolveAppUid(string package, out int uid, out string error)
        {
            uid = -1;
            error = null;
            string shellError;

            string output = RunShellRaw("dumpsys package " + Quote(package), 12000, out shellError);
            if (!string.IsNullOrEmpty(output))
            {
                Match match = Regex.Match(output, @"\buserId=(\d+)");
                int parsed;
                if (match.Success && int.TryParse(match.Groups[1].Value, out parsed) && parsed > 0)
                {
                    uid = parsed;
                    return true;
                }
            }

            output = RunShellRaw("pm list packages -U", 15000, out shellError);
            if (!string.IsNullOrEmpty(output))
            {
                foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string line = raw.Trim();
                    if (!line.StartsWith("package:", StringComparison.Ordinal)) continue;
                    string rest = line.Substring("package:".Length);
                    int space = rest.IndexOf(' ');
                    string name = (space >= 0 ? rest.Substring(0, space) : rest).Trim();
                    if (!string.Equals(name, package, StringComparison.Ordinal)) continue;
                    Match match = Regex.Match(line, @"\buid:(\d+)");
                    int parsed;
                    if (match.Success && int.TryParse(match.Groups[1].Value, out parsed) && parsed > 0)
                    {
                        uid = parsed;
                        return true;
                    }
                }
            }

            output = RunShellRaw(AsPackageScript("id -u", package), 8000, out shellError);
            if (!string.IsNullOrEmpty(output))
            {
                string trimmed = output.Trim();
                int end = 0;
                while (end < trimmed.Length && !char.IsWhiteSpace(trimmed[end])) end++;
                string token = end > 0 ? trimmed.Substring(0, end) : string.Empty;
                int parsed;
                if (int.TryParse(token, out parsed) && parsed > 0)
                {
                    uid = parsed;
                    return true;
                }
            }

            error = L.Get("S1086");
            return false;
        }

        #endregion

        #region 《逐文件传输（扫描 + 冲突询问 + 进度）》

        /// <summary>设备端列表按目录缓存：逐文件传输时不能每个文件都执行一次 ls。</summary>
        private readonly Dictionary<string, Dictionary<string, DeviceFileEntry>> _listingCache =
            new Dictionary<string, Dictionary<string, DeviceFileEntry>>(StringComparer.Ordinal);

        /// <summary>本批尚未落盘、已被重命名占用的目标路径，避免同名项目连续取到同一个新名字。</summary>
        private readonly HashSet<string> _reservedTargets = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>文件夹被跳过后，其下所有子项也直接跳过，避免逐个弹出子文件冲突。</summary>
        private readonly HashSet<string> _skippedTargetPrefixes = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>应用私有目录只能整目录 cp -r，无法逐文件询问冲突，仍走原逻辑。</summary>
        public bool IsRunAsMode
        {
            get { return !string.IsNullOrEmpty(RunAsPackage); }
        }

        /// <summary>一批传输开始前重置状态与目录缓存。</summary>
        public void BeginBatch()
        {
            _cancelled = false;
            _listingCache.Clear();
            _reservedTargets.Clear();
            _skippedTargetPrefixes.Clear();
        }

        /// <summary>
        /// 扫描出这一批要处理的全部条目（目录 + 文件）。
        /// 上传遍历本地，下载用一次 find 取回设备上的所有相对路径。
        /// </summary>
        public List<TransferEntry> Scan(bool upload, string localPath, string devicePath, out string error)
        {
            error = null;
            List<TransferEntry> entries = upload
                ? ScanLocal(localPath, devicePath, out error)
                : ScanDevice(devicePath, localPath, out error);

            foreach (TransferEntry entry in entries)
            {
                entry.Upload = upload;
            }

            // 文件夹总数保持不变：目标处已存在的文件夹照旧按一项计入总数与进度，
            // 这里只把它们标记出来，让完成汇总不要把「本来就有」的算成「新建文件夹」。
            if (upload)
            {
                if (entries.Exists(o => o.IsDirectory))
                {
                    HashSet<string> existing = ListExistingDeviceDirectories(devicePath);
                    foreach (TransferEntry entry in entries)
                    {
                        if (entry.IsDirectory && existing.Contains(entry.DevicePath)) entry.TargetExisted = true;
                    }
                }
            }
            else
            {
                foreach (TransferEntry entry in entries)
                {
                    if (entry.IsDirectory && Directory.Exists(entry.LocalPath)) entry.TargetExisted = true;
                }
            }
            return entries;
        }

        /// <summary>
        /// 用一次 find 取回目标目录树下已存在的文件夹（含根目录本身），避免逐个目录 ls。
        /// 结果只用于标记 <see cref="TransferEntry.TargetExisted"/>，不影响待传条目与总数。
        /// 根目录不存在（或目标处是文件）时返回空集合；老设备没有 find 时同样返回空集合。
        /// </summary>
        private HashSet<string> ListExistingDeviceDirectories(string deviceRoot)
        {
            var dirs = new HashSet<string>(StringComparer.Ordinal);

            string root = Normalize(deviceRoot);
            if (!IsDirectory(root)) return dirs;

            dirs.Add(root);

            string error;
            string output = RunShell("cd " + Quote(root) + " && find . -type d -print", 120000, out error);
            if (string.IsNullOrEmpty(output)) return dirs;

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();

                // 只接受 find 输出的相对路径，shell 报错行一律忽略
                if (!line.StartsWith("./", StringComparison.Ordinal)) continue;

                string relative = line.Substring(2).TrimEnd('/');
                if (relative.Length == 0) continue;   // "." 即根目录本身，已加入

                dirs.Add(JoinDevicePath(root, relative));
            }
            return dirs;
        }

        private static List<TransferEntry> ScanLocal(string localRoot, string deviceRoot, out string error)
        {
            error = null;
            var entries = new List<TransferEntry>();

            if (File.Exists(localRoot))
            {
                entries.Add(new TransferEntry
                {
                    LocalPath = localRoot,
                    DevicePath = deviceRoot,
                    IsDirectory = false
                });
                return entries;
            }

            if (!Directory.Exists(localRoot))
            {
                error = L.Get("S1088");
                return entries;
            }

            entries.Add(new TransferEntry
            {
                LocalPath = localRoot,
                DevicePath = deviceRoot,
                IsDirectory = true
            });
            AddLocalChildren(localRoot, deviceRoot, entries);
            return entries;
        }

        private static void AddLocalChildren(string localDir, string deviceDir, List<TransferEntry> entries)
        {
            string[] files;
            string[] dirs;
            try
            {
                files = Directory.GetFiles(localDir);
                dirs = Directory.GetDirectories(localDir);
            }
            catch (Exception)
            {
                // 无权限等异常目录直接跳过，不影响其它内容
                return;
            }

            foreach (string file in files)
            {
                entries.Add(new TransferEntry
                {
                    LocalPath = file,
                    DevicePath = JoinDevicePath(deviceDir, Path.GetFileName(file)),
                    IsDirectory = false
                });
            }

            foreach (string dir in dirs)
            {
                string childDevice = JoinDevicePath(deviceDir, Path.GetFileName(dir));
                entries.Add(new TransferEntry
                {
                    LocalPath = dir,
                    DevicePath = childDevice,
                    IsDirectory = true
                });
                AddLocalChildren(dir, childDevice, entries);
            }
        }

        private List<TransferEntry> ScanDevice(string deviceRoot, string localRoot, out string error)
        {
            error = null;
            var entries = new List<TransferEntry>();

            string root = Normalize(deviceRoot);
            if (!IsDirectory(root))
            {
                // 单文件：直接下发
                entries.Add(new TransferEntry
                {
                    LocalPath = localRoot,
                    DevicePath = root,
                    IsDirectory = false
                });
                return entries;
            }

            entries.Add(new TransferEntry
            {
                LocalPath = localRoot,
                DevicePath = root,
                IsDirectory = true
            });

            // 一次 find 拿全部路径，比逐目录 ls 快得多；老设备没有 find 时退回递归列目录
            string dirError;
            string dirOutput = RunShell("cd " + Quote(root) + " && find . -type d -print", 120000, out dirError);
            string fileError;
            string fileOutput = RunShell("cd " + Quote(root) + " && find . ! -type d -print", 120000, out fileError);

            // find 不可用的设备会返回 "xxx: find: not found" 这类文本，按有无 "./" 开头的结果判断
            if (!HasFindOutput(dirOutput) && !HasFindOutput(fileOutput))
            {
                ScanDeviceByList(root, localRoot, entries);
                return entries;
            }

            AppendFound(entries, dirOutput, root, localRoot, true);
            AppendFound(entries, fileOutput, root, localRoot, false);
            return entries;
        }

        private static bool HasFindOutput(string output)
        {
            if (string.IsNullOrEmpty(output)) return false;

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (raw.TrimStart().StartsWith("./", StringComparison.Ordinal)) return true;
            }
            return false;
        }

        private static void AppendFound(List<TransferEntry> entries, string output,
            string deviceRoot, string localRoot, bool isDirectory)
        {
            if (string.IsNullOrEmpty(output)) return;

            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();

                // 只接受 find 输出的相对路径，shell 报错行一律忽略
                if (!line.StartsWith("./", StringComparison.Ordinal)) continue;

                string relative = line.Substring(2).TrimEnd('/');
                if (relative.Length == 0) continue;                                 // "." 即根目录本身

                entries.Add(new TransferEntry
                {
                    DevicePath = JoinDevicePath(deviceRoot, relative),
                    LocalPath = Path.Combine(localRoot, relative.Replace('/', Path.DirectorySeparatorChar)),
                    IsDirectory = isDirectory
                });
            }
        }

        private void ScanDeviceByList(string deviceDir, string localDir, List<TransferEntry> entries)
        {
            string error;
            List<DeviceFileEntry> list = List(deviceDir, out error);

            foreach (DeviceFileEntry item in list)
            {
                string childLocal = Path.Combine(localDir, item.Name);

                if (item.IsDirectory)
                {
                    entries.Add(new TransferEntry
                    {
                        DevicePath = item.FullPath,
                        LocalPath = childLocal,
                        IsDirectory = true
                    });
                    ScanDeviceByList(item.FullPath, childLocal, entries);
                }
                else
                {
                    entries.Add(new TransferEntry
                    {
                        DevicePath = item.FullPath,
                        LocalPath = childLocal,
                        IsDirectory = false
                    });
                }
            }
        }

        /// <summary>传一个条目：目录只建目录，文件逐个人工处理冲突。</summary>
        public TransferOutcome TransferFile(TransferEntry entry, out string message)
        {
            message = null;
            try
            {
                return entry.Upload ? PushEntry(entry, out message) : PullEntry(entry, out message);
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return TransferOutcome.Failed;
            }
        }

        private TransferOutcome PushEntry(TransferEntry entry, out string message)
        {
            message = null;

            if (entry.IsDirectory)
            {
                return MkdirRaw(entry.DevicePath, out message)
                    ? TransferOutcome.Success
                    : TransferOutcome.Failed;
            }

            if (_cancelled)
            {
                message = L.Get("S1050");
                return TransferOutcome.Failed;
            }

            bool replaced = false;
            bool keptBoth = false;
            DeviceFileEntry existing = FindDeviceEntry(entry.DevicePath);
            if (existing != null)
            {
                ConflictAction action = AskConflict(new ConflictInfo
                {
                    Upload = true,
                    SourcePath = entry.LocalPath,
                    TargetPath = entry.DevicePath,
                    SourceSize = SafeFileSize(entry.LocalPath),
                    SourceModified = SafeFileTime(entry.LocalPath) ?? DateTime.MinValue,
                    TargetSize = existing.Size,
                    TargetModified = existing.Modified,
                    TargetIsDirectory = existing.IsDirectory
                });

                if (action == ConflictAction.Skip) return TransferOutcome.Skipped;

                if (action == ConflictAction.KeepBoth)
                {
                    keptBoth = true;
                    entry.DevicePath = UniqueDevicePath(entry.DevicePath);
                }
                else
                {
                    replaced = true;
                    if (existing.IsDirectory)
                    {
                        // 类型不同时选择替换：先删掉同名目录再写文件
                        if (!Delete(entry.DevicePath, out message)) return TransferOutcome.Failed;
                    }
                }
            }

            if (!RunTransferProcess("push " + HostQuote(entry.LocalPath) + " " + HostQuote(entry.DevicePath),
                    out message))
            {
                return TransferOutcome.Failed;
            }

            CacheAdd(entry.DevicePath, false, SafeFileSize(entry.LocalPath), SafeFileTime(entry.LocalPath));
            if (keptBoth) return TransferOutcome.KeptBoth;
            return replaced ? TransferOutcome.Overwritten : TransferOutcome.Success;
        }

        private TransferOutcome PullEntry(TransferEntry entry, out string message)
        {
            message = null;

            if (entry.IsDirectory)
            {
                try
                {
                    Directory.CreateDirectory(entry.LocalPath);
                    return TransferOutcome.Success;
                }
                catch (Exception ex)
                {
                    message = ex.Message;
                    return TransferOutcome.Failed;
                }
            }

            if (_cancelled)
            {
                message = L.Get("S1050");
                return TransferOutcome.Failed;
            }

            string parent = Path.GetDirectoryName(entry.LocalPath);
            if (!string.IsNullOrEmpty(parent))
            {
                try
                {
                    Directory.CreateDirectory(parent);
                }
                catch (Exception ex)
                {
                    message = ex.Message;
                    return TransferOutcome.Failed;
                }
            }

            bool replaced = false;
            bool keptBoth = false;
            bool targetIsDirectory = Directory.Exists(entry.LocalPath);
            bool targetIsFile = File.Exists(entry.LocalPath);

            if (targetIsDirectory || targetIsFile)
            {
                DeviceFileEntry source = FindDeviceEntry(entry.DevicePath);
                ConflictAction action = AskConflict(new ConflictInfo
                {
                    Upload = false,
                    SourcePath = entry.DevicePath,
                    TargetPath = entry.LocalPath,
                    SourceSize = source != null ? source.Size : 0,
                    SourceModified = source != null ? source.Modified : DateTime.MinValue,
                    TargetSize = targetIsFile ? SafeFileSize(entry.LocalPath) : 0,
                    TargetModified = targetIsFile ? (SafeFileTime(entry.LocalPath) ?? DateTime.MinValue) : DateTime.MinValue,
                    TargetIsDirectory = targetIsDirectory
                });

                if (action == ConflictAction.Skip) return TransferOutcome.Skipped;

                if (action == ConflictAction.KeepBoth)
                {
                    keptBoth = true;
                    entry.LocalPath = UniqueLocalPath(entry.LocalPath);
                }
                else
                {
                    replaced = true;
                    if (targetIsDirectory)
                    {
                        // 类型不同时选择替换：先删掉同名目录再写文件
                        try
                        {
                            Directory.Delete(entry.LocalPath, true);
                        }
                        catch (Exception ex)
                        {
                            message = L.Get("S1089") + ex.Message;
                            return TransferOutcome.Failed;
                        }
                    }
                }
            }

            if (!RunTransferProcess("pull " + HostQuote(entry.DevicePath) + " " + HostQuote(entry.LocalPath),
                    out message))
            {
                return TransferOutcome.Failed;
            }

            if (keptBoth) return TransferOutcome.KeptBoth;
            return replaced ? TransferOutcome.Overwritten : TransferOutcome.Success;
        }

        private ConflictAction AskConflict(ConflictInfo info)
        {
            Func<ConflictInfo, ConflictAction> resolver = ResolveConflict;
            return resolver != null ? resolver(info) : ConflictAction.Overwrite;
        }

        private bool MkdirRaw(string path, out string message)
        {
            return RunShellOk("mkdir -p " + Quote(path), path, out message);
        }

        private static long SafeFileSize(string path)
        {
            try
            {
                return new FileInfo(path).Length;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static DateTime? SafeFileTime(string path)
        {
            try
            {
                return new FileInfo(path).LastWriteTime;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string DeviceName(string devicePath)
        {
            string value = Normalize(devicePath);
            int index = value.LastIndexOf('/');
            return index < 0 ? value : value.Substring(index + 1);
        }

        private Dictionary<string, DeviceFileEntry> GetListing(string dir)
        {
            Dictionary<string, DeviceFileEntry> map;
            if (_listingCache.TryGetValue(dir, out map)) return map;

            string error;
            List<DeviceFileEntry> list = List(dir, out error);

            map = new Dictionary<string, DeviceFileEntry>(StringComparer.Ordinal);
            foreach (DeviceFileEntry item in list)
            {
                if (!string.IsNullOrEmpty(item.Name) && !map.ContainsKey(item.Name)) map[item.Name] = item;
            }

            _listingCache[dir] = map;
            return map;
        }

        /// <summary>查设备上的同名项；目录列表按目录缓存，一次 ls 复用到底。</summary>
        private DeviceFileEntry FindDeviceEntry(string devicePath)
        {
            string name = DeviceName(devicePath);
            if (string.IsNullOrEmpty(name)) return null;

            Dictionary<string, DeviceFileEntry> map = GetListing(ParentPath(devicePath));
            DeviceFileEntry entry;
            return map.TryGetValue(name, out entry) ? entry : null;
        }

        private void CacheAdd(string devicePath, bool isDirectory, long size, DateTime? modified)
        {
            string name = DeviceName(devicePath);
            if (string.IsNullOrEmpty(name)) return;

            Dictionary<string, DeviceFileEntry> map = GetListing(ParentPath(devicePath));
            map[name] = new DeviceFileEntry
            {
                Name = name,
                FullPath = devicePath,
                IsDirectory = isDirectory,
                Size = size,
                Modified = modified ?? DateTime.MinValue
            };
        }

        /// <summary>生成设备上的不重名路径：name (1).ext / name (2).ext …</summary>
        private string UniqueDevicePath(string devicePath, bool isDirectory = false)
        {
            string parent = ParentPath(devicePath);
            string name = DeviceName(devicePath);
            string baseName = Path.GetFileNameWithoutExtension(name);
            string extension = Path.GetExtension(name);

            for (int i = 1; i < 1000; i++)
            {
                string candidate = JoinDevicePath(parent, baseName + " (" + i + ")" + extension);
                if (FindDeviceEntry(candidate) == null && !_reservedTargets.Contains(candidate))
                {
                    _reservedTargets.Add(candidate);
                    return candidate;
                }
            }

            string fallback = JoinDevicePath(parent,
                baseName + " (" + Guid.NewGuid().ToString("N").Substring(0, 6) + ")" + extension);
            _reservedTargets.Add(fallback);
            return fallback;
        }

        /// <summary>生成本地的不重名路径：name (1).ext / name (2).ext …</summary>
        private static string UniqueLocalPath(string localPath)
        {
            string directory = Path.GetDirectoryName(localPath) ?? string.Empty;
            string name = Path.GetFileName(localPath);
            string baseName = Path.GetFileNameWithoutExtension(name);
            string extension = Path.GetExtension(name);

            for (int i = 1; i < 1000; i++)
            {
                string candidate = Path.Combine(directory, baseName + " (" + i + ")" + extension);
                if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
            }

            return Path.Combine(directory,
                baseName + " (" + Guid.NewGuid().ToString("N").Substring(0, 6) + ")" + extension);
        }

        #endregion

        #region 《设备内复制 / 移动》

        /// <summary>
        /// 扫描设备端一个源条目，展开成复制条目列表，路径对应到目标目录下的同名位置。
        /// 源以 <paramref name="sourcePackage"/> 身份列出，子目录读取失败时整体报错，
        /// 避免剪切时只复制了一部分却把源删掉。
        /// </summary>
        public List<DeviceCopyEntry> ScanCopy(string sourceRoot, bool sourceIsDirectory, bool sourceIsLink,
            string sourceLinkTarget, string targetRoot,
            string sourcePackage, string targetPackage, bool isMove, out string error)
        {
            error = null;
            var entries = new List<DeviceCopyEntry>();
            string root = Normalize(sourceRoot);
            string target = Normalize(targetRoot);

            string savedPackage = RunAsPackage;
            try
            {
                entries.Add(new DeviceCopyEntry
                {
                    SourcePath = root,
                    TargetPath = target,
                    IsDirectory = sourceIsDirectory,
                    IsLink = sourceIsLink,
                    LinkTarget = sourceLinkTarget,
                    SourcePackage = sourcePackage,
                    TargetPackage = targetPackage,
                    IsMove = isMove
                });

                if (sourceIsDirectory)
                {
                    RunAsPackage = sourcePackage;
                    if (!ScanCopyChildren(root, target, sourcePackage, targetPackage, isMove, entries, out error))
                    {
                        entries.Clear();
                    }
                }
            }
            finally
            {
                RunAsPackage = savedPackage;
            }

            foreach (DeviceCopyEntry entry in entries)
            {
                entry.Siblings = entries;
            }
            return entries;
        }

        private bool ScanCopyChildren(string sourceDir, string targetDir,
            string sourcePackage, string targetPackage, bool isMove,
            List<DeviceCopyEntry> entries, out string error)
        {
            error = null;
            string listError;
            List<DeviceFileEntry> list = List(sourceDir, out listError);
            if (!string.IsNullOrEmpty(listError))
            {
                error = listError;
                return false;
            }

            foreach (DeviceFileEntry item in list)
            {
                string childSource = item.FullPath;
                string childTarget = JoinDevicePath(targetDir, item.Name);
                entries.Add(new DeviceCopyEntry
                {
                    SourcePath = childSource,
                    TargetPath = childTarget,
                    IsDirectory = item.IsDirectory,
                    IsLink = item.IsLink,
                    LinkTarget = item.LinkTarget,
                    SourcePackage = sourcePackage,
                    TargetPackage = targetPackage,
                    IsMove = isMove
                });

                // 符号链接本身就是一个条目，不进入它指向的目录递归
                if (!item.IsDirectory) continue;
                if (!ScanCopyChildren(childSource, childTarget, sourcePackage, targetPackage, isMove,
                        entries, out error))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// 处理一个复制条目：目录建目录并与已有目录合并，文件先询问冲突再复制。
        /// 源与目标各自按自已的身份执行，服务当前的 <see cref="RunAsPackage"/> 会原样恢复。
        /// </summary>
        public TransferOutcome CopyEntryDevice(DeviceCopyEntry entry, out string message)
        {
            message = null;
            if (_cancelled)
            {
                message = L.Get("S1050");
                return TransferOutcome.Failed;
            }

            string savedPackage = RunAsPackage;
            try
            {
                if (IsUnderSkippedTarget(entry.TargetPath)) return TransferOutcome.Skipped;

                bool samePath = SamePathAlias(entry.TargetPath, entry.SourcePath);
                bool replaced = false;
                bool keptBoth = false;

                RunAsPackage = entry.TargetPackage;
                DeviceFileEntry existing = FindDeviceEntry(entry.TargetPath);
                if (existing != null)
                {
                    if (entry.IsDirectory && existing.IsDirectory && !samePath)
                    {
                        // 同名的两个文件夹直接合并，不弹窗，与上传时文件夹的处理一致
                        entry.TargetExisted = true;
                        return TransferOutcome.Success;
                    }

                    RunAsPackage = entry.SourcePackage;
                    DeviceFileEntry source = FindDeviceEntry(entry.SourcePath);
                    ConflictAction action = AskConflict(new ConflictInfo
                    {
                        IsDeviceToDevice = true,
                        IsMove = entry.IsMove,
                        SourceEqualsTarget = samePath,
                        SourcePath = entry.SourcePath,
                        TargetPath = entry.TargetPath,
                        SourceSize = source != null ? source.Size : 0,
                        SourceModified = source != null ? source.Modified : DateTime.MinValue,
                        TargetSize = existing.Size,
                        TargetModified = existing.Modified,
                        TargetIsDirectory = existing.IsDirectory
                    });

                    if (action == ConflictAction.Skip
                        || (action == ConflictAction.Overwrite && samePath))
                    {
                        if (entry.IsDirectory) _skippedTargetPrefixes.Add(entry.TargetPath + "/");
                        return TransferOutcome.Skipped;
                    }

                    if (action == ConflictAction.KeepBoth)
                    {
                        keptBoth = true;
                        RunAsPackage = entry.TargetPackage;
                        RenameTargetWithDescendants(entry, UniqueDevicePath(entry.TargetPath, entry.IsDirectory));
                    }
                    else
                    {
                        replaced = true;
                        if (!DeleteAs(entry.TargetPath, entry.TargetPackage, out message))
                        {
                            return TransferOutcome.Failed;
                        }
                    }
                }

                if (entry.IsLink)
                {
                    if (!CreateLinkDevice(entry, out message))
                    {
                        return TransferOutcome.Failed;
                    }
                }
                else if (entry.IsDirectory)
                {
                    if (!MkdirAs(entry.TargetPath, entry.TargetPackage, out message))
                    {
                        return TransferOutcome.Failed;
                    }
                }
                else
                {
                    RunAsPackage = entry.SourcePackage;
                    DeviceFileEntry sourceInfo = FindDeviceEntry(entry.SourcePath);
                    long size = sourceInfo != null ? sourceInfo.Size : 0;
                    if (!CopyFileBetween(entry.SourcePath, entry.SourcePackage,
                            entry.TargetPath, entry.TargetPackage, size, out message))
                    {
                        return TransferOutcome.Failed;
                    }
                }

                RunAsPackage = entry.TargetPackage;
                CacheAdd(entry.TargetPath, entry.IsDirectory, 0, DateTime.Now);
                if (keptBoth) return TransferOutcome.KeptBoth;
                return replaced ? TransferOutcome.Overwritten : TransferOutcome.Success;
            }
            finally
            {
                RunAsPackage = savedPackage;
            }
        }

        /// <summary>
        /// 在设备上复制单个文件：同身份直接 cp；跨 shell 与 run-as 身份时经 /data/local/tmp 中转。
        /// 中转文件由外层 shell 重定向创建并 chmod 644，因为 cp 会保留源文件的 0660 权限与属主，
        /// run-as 目标身份读不动，表现为复制失败并提示没有访问权限。
        /// </summary>
        private bool CopyFileBetween(string source, string sourcePackage, string target, string targetPackage,
            long size, out string message)
        {
            message = null;
            int timeout = CopyTimeoutMs(size);

            if (string.Equals(sourcePackage ?? string.Empty, targetPackage ?? string.Empty, StringComparison.Ordinal))
            {
                return RunShellAsOk("cp " + Quote(source) + " " + Quote(target), targetPackage, timeout, out message, target);
            }

            string temp = "/data/local/tmp/adbtools_" + Guid.NewGuid().ToString("N");
            try
            {
                // 读源以源身份执行，重定向与外层 shell 落盘，临时文件固定 shell 所有、0644
                if (!RunShellAsOk("cat " + Quote(source) + " > " + Quote(temp) + " && chmod 644 " + Quote(temp),
                        sourcePackage, timeout, out message, source))
                {
                    return false;
                }
                return RunShellAsOk("cp " + Quote(temp) + " " + Quote(target),
                    targetPackage, timeout, out message, target);
            }
            finally
            {
                RunShell("rm -f " + Quote(temp), 10000, out _);
            }
        }

        /// <summary>避免把同名文件夹粘贴到它自身时被当成合并目录处理。</summary>
        private bool IsUnderSkippedTarget(string targetPath)
        {
            foreach (string prefix in _skippedTargetPrefixes)
            {
                if (targetPath.StartsWith(prefix, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        private void RenameTargetWithDescendants(DeviceCopyEntry entry, string newTarget)
        {
            string oldTarget = entry.TargetPath;
            entry.TargetPath = newTarget;

            if (!entry.IsDirectory || entry.Siblings == null) return;

            string oldPrefix = oldTarget + "/";
            foreach (DeviceCopyEntry sibling in entry.Siblings)
            {
                if (ReferenceEquals(sibling, entry)) continue;
                if (sibling.TargetPath.StartsWith(oldPrefix, StringComparison.Ordinal))
                {
                    sibling.TargetPath = newTarget + sibling.TargetPath.Substring(oldTarget.Length);
                }
            }
        }

        /// <summary>
        /// 复制符号链接：只读取链接文本并在目标处新建同名链接，不解引用目标内容，
        /// 跨 shell 与应用身份时也不需要经 /data/local/tmp 中转。
        /// </summary>
        private bool CreateLinkDevice(DeviceCopyEntry entry, out string message)
        {
            string linkText = entry.LinkTarget;
            if (string.IsNullOrEmpty(linkText))
            {
                string readError;
                linkText = ReadLinkText(entry.SourcePath, entry.SourcePackage, out readError);
                if (string.IsNullOrEmpty(linkText))
                {
                    message = readError ?? L.Get("S1090");
                    return false;
                }
            }

            return RunShellAsOk("ln -s " + Quote(linkText) + " " + Quote(entry.TargetPath),
                entry.TargetPackage, 20000, out message, entry.TargetPath);
        }

        /// <summary>读取符号链接指向的原始文本；悬空链接同样能读到。</summary>
        private string ReadLinkText(string path, string package, out string error)
        {
            error = null;
            string output = RunShell(AsPackage("readlink " + Quote(path), package), 10000, out error);
            if (!string.IsNullOrWhiteSpace(error))
            {
                error = ErrorText.Describe(FirstLine(error));
                return null;
            }
            if (output == null) return null;

            string value = output.Replace("\r", string.Empty).TrimEnd('\n');
            if (value.Length == 0)
            {
                error = L.Get("S1090");
                return null;
            }
            return value;
        }

        private static int CopyTimeoutMs(long size)
        {
            // 基础给 20 秒，每 MB 再补 0.4 秒，上限 10 分钟
            long extra = Math.Max(0, size) / (1024 * 1024) * 400;
            long total = 20000 + extra;
            if (total > 600000) total = 600000;
            return (int)total;
        }

        /// <summary>
        /// 生成逐个路径的写权限探测脚本：目录真正创建再删除探针文件，非目录条目用 [ -w ] 判定。
        /// 每个路径结果输出 w:路径 或 r:路径，路径展开与回显都加引号以兼容空格与特殊字符。
        /// </summary>
        private static string BuildWritableProbeScript(IList<string> quotedPaths)
        {
            // 探测放在子 shell 里执行，避免个别 shell 把重定向失败当成特殊内建错误直接结束整段脚本
            return "for d in " + string.Join(" ", quotedPaths)
                + "; do if [ -d \"$d\" ]; then t=\"$d/.adbtools_wprobe.$$\"; "
                + "if ( : > \"$t\" ) 2>/dev/null; then rm -f \"$t\"; echo \"w:$d\"; else echo \"r:$d\"; fi; "
                + "else if [ -w \"$d\" ]; then echo \"w:$d\"; else echo \"r:$d\"; fi; fi; done";
        }

        /// <summary>按指定身份执行写命令并统一归纳错误；与 <see cref="RunShellOk"/> 判据一致。</summary>
        private bool RunShellAsOk(string command, string package, int timeoutMs, out string message, string path = null)
        {
            string error;
            string output = RunShellForPath(AsPackage(command, package), path, package, timeoutMs, out error);

            if (_cancelled)
            {
                message = L.Get("S1050");
                return false;
            }
            return JudgeShellResult(output, error, out message);
        }

        private bool MkdirAs(string path, string package, out string message)
        {
            return RunShellAsOk("mkdir -p " + Quote(path), package, 20000, out message, path);
        }

        /// <summary>按指定身份删除，剪切收尾删除源文件时源与目标的身份可能不同。</summary>
        public bool DeleteAs(string path, string package, out string message)
        {
            return RunShellAsOk("rm -rf " + Quote(path), package, 30000, out message, path);
        }

        /// <summary>
        /// 目标目录是否可写，用于粘贴前的预判。判定与位置下拉的可写状态一致：
        /// 目录用真实写入探针测试，root 身份下也只读挂载分区与 SELinux 受限目录同样判为不可写。
        /// </summary>
        public bool CanWritePath(string path, string package)
        {
            string error;
            string command = AsPackageScript(
                BuildWritableProbeScript(new List<string> { Quote(path) }), package);
            string output = RunShellForPath(command, path, package, 10000, out error);
            if (output == null) return false;
            foreach (string rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (rawLine.TrimStart().StartsWith("w:", StringComparison.Ordinal)) return true;
            }
            return false;
        }

        /// <summary>
        /// 递归统计文件夹：逻辑大小、磁盘占用、文件数、子文件夹数、符号链接数。
        /// 按指定身份执行，支持取消；统计过程中遇到无权限子项会标记 Incomplete 并给出 Warning，
        /// 读取根目录本身失败时返回的对象带 Error，error 同步给出原因。
        /// </summary>
        public DeviceTreeStats ScanTree(string path, string package, Func<bool> cancelled, out string error)
        {
            return ScanTree(path, package, cancelled, false, out error);
        }

        private DeviceTreeStats ScanTree(string path, string package, Func<bool> cancelled, bool elevated, out string error)
        {
            error = null;
            string target = QuoteDirectory(path);

            // 先用一次 find 输出类型标记，把原来的 3 次 find 全树遍历合并成 1 次；
            // @@SYNC 探测 find -printf 是否可用，不支持时再回退到原来的 wc -l 脚本。
            string script = "echo @@SYNC; find " + target + " -maxdepth 0 -printf 'Y\\n' 2>/dev/null; "
                + "echo @@SB; du -sb " + target + " 2>&1; "
                + "echo @@SK; du -sk " + target + " 2>&1; "
                + "echo @@CNT; find " + target + " -mindepth 1 "
                + "\\( -type f -printf 'F\\n' -o -type d -printf 'D\\n' -o -type l -printf 'L\\n' \\) 2>/dev/null; "
                + "echo @@END";

            string shellError;
            string output = elevated
                ? RunElevatedShellIsolated(AsPackageScript(script, package), 300000, cancelled, out shellError)
                : RunShellIsolatedForPath(AsPackageScript(script, package), path, package, 300000, cancelled, out shellError);
            var stats = new DeviceTreeStats();
            if (output == null)
            {
                stats.Error = string.IsNullOrEmpty(shellError) ? L.Get("S1091") : shellError;
                error = stats.Error;
                return stats;
            }

            bool hasLogical = false;
            bool hasDisk = false;
            bool printfSupported = false;
            bool hasCnt = false;
            int fileCount = 0;
            int dirCount = 0;
            int linkCount = 0;
            string firstProblem = null;
            string logicalProblem = null;
            string section = null;
            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("@@", StringComparison.Ordinal))
                {
                    section = line;
                    continue;
                }

                switch (section)
                {
                    case "@@SYNC":
                        if (line.IndexOf('Y') >= 0) printfSupported = true;
                        break;
                    case "@@SB":
                    case "@@SK":
                    {
                        string token = line.Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries)[0];
                        long blocks;
                        if (long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out blocks))
                        {
                            if (section == "@@SB")
                            {
                                stats.LogicalBytes = blocks;
                                hasLogical = true;
                            }
                            else
                            {
                                stats.DiskBytes = checked(blocks * 1024);
                                hasDisk = true;
                            }
                        }
                        else
                        {
                            string inaccessiblePath = ExtractInaccessiblePath(line);
                            if (!string.IsNullOrEmpty(inaccessiblePath)
                                && !stats.InaccessiblePaths.Contains(inaccessiblePath))
                            {
                                stats.InaccessiblePaths.Add(inaccessiblePath);
                            }
                            if (LooksLikePermissionFailure(line, null))
                            {
                                if (section == "@@SB")
                                {
                                    if (logicalProblem == null) logicalProblem = line;
                                    if (firstProblem == null) firstProblem = line;
                                }
                                else if (section == "@@SK" && firstProblem == null)
                                {
                                    firstProblem = line;
                                }
                            }
                        }
                        break;
                    }
                    case "@@CNT":
                        hasCnt = true;
                        if (line == "F") fileCount++;
                        else if (line == "D") dirCount++;
                        else if (line == "L") linkCount++;
                        break;
                    case "@@NF":
                    {
                        int count;
                        if (int.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out count)) stats.FileCount = count;
                        break;
                    }
                    case "@@ND":
                    {
                        int count;
                        if (int.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out count)) stats.DirCount = count;
                        break;
                    }
                    case "@@NL":
                    {
                        int count;
                        if (int.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out count)) stats.LinkCount = count;
                        break;
                    }
                }
            }

            if (printfSupported && hasCnt)
            {
                stats.FileCount = fileCount;
                stats.DirCount = dirCount;
                stats.LinkCount = linkCount;
            }
            else
            {
                // 老设备 toybox 不支持 find -printf：回退到 3 次 find | wc -l
                string fallback = "echo @@NF; find " + target + " -mindepth 1 -type f 2>/dev/null | wc -l; "
                    + "echo @@ND; find " + target + " -mindepth 1 -type d 2>/dev/null | wc -l; "
                    + "echo @@NL; find " + target + " -mindepth 1 -type l 2>/dev/null | wc -l; "
                    + "echo @@END";
                string fallbackError;
                string fallbackOutput = RunShellIsolatedForPath(AsPackageScript(fallback, package), path, package, 300000, cancelled, out fallbackError);
                if (fallbackOutput != null)
                {
                    string fallbackSection = null;
                    foreach (string raw in fallbackOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string line = raw.Trim();
                        if (line.StartsWith("@@", StringComparison.Ordinal))
                        {
                            fallbackSection = line;
                            continue;
                        }
                        int count;
                        if (!int.TryParse(line, NumberStyles.Integer, CultureInfo.InvariantCulture, out count)) continue;
                        if (fallbackSection == "@@NF") stats.FileCount = count;
                        else if (fallbackSection == "@@ND") stats.DirCount = count;
                        else if (fallbackSection == "@@NL") stats.LinkCount = count;
                    }
                }
            }

            // 部分设备的 toybox du 不支持 -b：逻辑大小退回用 du -sk 的结果近似，
            // 不再让右侧显示 0 B，也不因此标记“部分统计”。
            if (!hasLogical && hasDisk)
            {
                stats.LogicalBytes = stats.DiskBytes;
                logicalProblem = null;
            }

            if (!hasLogical && !hasDisk)
            {
                stats.Error = ErrorText.Describe(firstProblem ?? logicalProblem ?? L.Get("S1092"), L.Get("S1093"));
                error = stats.Error;
                return stats;
            }
            if (firstProblem != null)
            {
                // 只有普通身份真的撞到权限错误才重试提权；root shell 或普通目录不付这次成本。
                if (!elevated && LooksLikePermissionFailure(firstProblem, null))
                {
                    string elevatedError;
                    DeviceTreeStats elevatedStats = ScanTree(path, package, cancelled, true, out elevatedError);
                    if (elevatedStats != null && elevatedStats.Error == null && !elevatedStats.Incomplete)
                        return elevatedStats;
                }

                stats.Incomplete = true;
                stats.Warning = ErrorText.Describe(firstProblem, L.Get("S1094"));
            }
            return stats;
        }

        /// <summary>查询路径所在分区的容量信息；失败返回 null 并给出原因。</summary>
        public DeviceVolumeInfo QueryVolume(string path, string package, Func<bool> cancelled, out string error)
        {
            error = null;
            string command = AsPackageScript("df -k " + Quote(Normalize(path)) + " 2>&1", package);
            string shellError;
            string output = RunShellIsolatedForPath(command, path, package, 8000, cancelled, out shellError);
            if (output == null)
            {
                error = string.IsNullOrEmpty(shellError) ? L.Get("S1095") : shellError;
                return null;
            }

            string firstError = null;
            DeviceVolumeInfo info = null;
            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 6)
                {
                    if (firstError == null && line.IndexOf("Filesystem", StringComparison.OrdinalIgnoreCase) < 0) firstError = line;
                    continue;
                }

                long blocks, used, available;
                if (long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out blocks)
                    && long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out used)
                    && long.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out available))
                {
                    info = new DeviceVolumeInfo
                    {
                        Filesystem = parts[0],
                        TotalBytes = checked(blocks * 1024),
                        UsedBytes = checked(used * 1024),
                        AvailableBytes = checked(available * 1024),
                        MountPoint = string.Join(" ", parts, 5, parts.Length - 5)
                    };
                }
            }

            if (info == null) error = ErrorText.Describe(firstError ?? L.Get("S1096"), L.Get("S1095"));
            return info;
        }

        /// <summary>
        /// 读取文件的 SELinux 上下文与所在挂载信息。只读操作，支持 run-as 与按需提权，可取消。
        /// 设备输出的格式差异较大，取不到单项时对应字段留空，不影响其它信息。
        /// </summary>
        public FileSecurityInfo QuerySecurityInfo(string path, string package, Func<bool> cancelled, out string error)
        {
            error = null;
            string target = Normalize(path);
            string script = "echo @@CTX; ls -Zd " + Quote(target) + " 2>&1; "
                + "stat -c '%C' " + Quote(target) + " 2>/dev/null; "
                + "echo @@MNT; cat /proc/mounts 2>&1; "
                + "echo @@DF; LC_ALL=C df -k " + Quote(target) + " 2>&1; "
                + "echo @@END";

            string shellError;
            string output = RunShellIsolatedForPath(
                AsPackageScript(script, package), path, package, 15000, cancelled, out shellError);
            if (cancelled != null && cancelled())
            {
                error = L.Get("S1050");
                return null;
            }
            if (output == null)
            {
                error = string.IsNullOrEmpty(shellError) ? L.Get("S1097") : shellError;
                return null;
            }

            var info = new FileSecurityInfo();
            var mountLines = new List<string>();
            string dfMountPoint = null;
            string dfFilesystem = null;
            string section = null;
            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("@@", StringComparison.Ordinal))
                {
                    section = line;
                    continue;
                }

                if (section == "@@CTX")
                {
                    if (string.IsNullOrEmpty(info.SelinuxContext))
                    {
                        info.SelinuxContext = ExtractSelinuxContext(line);
                    }
                }
                else if (section == "@@MNT")
                {
                    mountLines.Add(line);
                }
                else if (section == "@@DF")
                {
                    string[] parts = line.Split(new[] { ' ', '\t' }, 6, StringSplitOptions.RemoveEmptyEntries);
                    long blocks;
                    if (parts.Length >= 6
                        && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out blocks)
                        && !line.StartsWith("Filesystem", StringComparison.OrdinalIgnoreCase))
                    {
                        dfFilesystem = parts[0];
                        dfMountPoint = UnescapeMountPath(parts[5]);
                    }
                }
            }

            if (!string.IsNullOrEmpty(info.SelinuxContext))
            {
                info.SelinuxContext = info.SelinuxContext.Trim();
            }

            var mounts = new List<MountLine>();
            foreach (string line in mountLines)
            {
                MountLine parsed = ParseMountLine(line);
                if (parsed != null) mounts.Add(parsed);
            }

            MountLine match = null;
            if (!string.IsNullOrEmpty(dfMountPoint))
            {
                foreach (MountLine item in mounts)
                {
                    if (string.Equals(item.MountPoint, dfMountPoint, StringComparison.Ordinal))
                    {
                        match = item;
                        break;
                    }
                }
            }
            if (match == null)
            {
                foreach (MountLine item in mounts)
                {
                    if (!IsPathInside(target, item.MountPoint)) continue;
                    if (match == null || item.MountPoint.Length > match.MountPoint.Length) match = item;
                }
            }

            if (match != null)
            {
                info.MountPoint = match.MountPoint;
                info.MountOptions = match.Options;
                info.Filesystem = match.Filesystem;
            }
            else if (!string.IsNullOrEmpty(dfMountPoint))
            {
                info.MountPoint = dfMountPoint;
                info.Filesystem = dfFilesystem;
            }

            if (string.IsNullOrEmpty(info.SelinuxContext) && string.IsNullOrEmpty(info.MountOptions))
            {
                error = L.Get("S1098");
            }
            return info;
        }

        private sealed class MountLine
        {
            public string Filesystem;
            public string MountPoint;
            public string Options;
        }

        private static MountLine ParseMountLine(string line)
        {
            string[] parts = line.Split(new[] { ' ', '\t' }, 6, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4) return null;
            return new MountLine
            {
                Filesystem = UnescapeMountPath(parts[0]),
                MountPoint = UnescapeMountPath(parts[1]),
                Options = parts[3]
            };
        }

        /// <summary>挂载路径里的空格等字符以三位八进制转义，例如 \040。</summary>
        private static string UnescapeMountPath(string value)
        {
            if (string.IsNullOrEmpty(value) || value.IndexOf('\\') < 0) return value;
            return Regex.Replace(value, @"\\([0-7]{3})", m =>
                ((char)Convert.ToInt32(m.Groups[1].Value, 8)).ToString());
        }

        private static bool IsPathInside(string path, string root)
        {
            if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(path)) return false;
            if (root == "/") return path.StartsWith("/", StringComparison.Ordinal);
            string normalizedRoot = root.TrimEnd('/');
            return string.Equals(path, normalizedRoot, StringComparison.Ordinal)
                || path.StartsWith(normalizedRoot + "/", StringComparison.Ordinal);
        }

        /// <summary>从 ls -Z 或 stat -c %C 的输出里挑出 SELinux 上下文 token。</summary>
        private static string ExtractSelinuxContext(string line)
        {
            if (string.IsNullOrEmpty(line)) return null;
            string trimmed = line.Trim();
            if (trimmed.IndexOf(':') != trimmed.LastIndexOf(':')
                && trimmed.IndexOf(' ') < 0
                && trimmed.IndexOf(':') >= 3)
            {
                return trimmed;
            }

            foreach (string token in trimmed.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (token.IndexOf(':') < 0) continue;
                if (token.IndexOf(":object_r:", StringComparison.Ordinal) >= 0
                    || token.IndexOf(":r:", StringComparison.Ordinal) >= 0)
                {
                    return token;
                }
            }
            return null;
        }

        /// <summary>解析符号链接最终指向的完整路径；失败或无结果时返回 null。</summary>
        public string ReadLinkResolved(string path, string package, Func<bool> cancelled, out string error)
        {
            error = null;
            string command = AsPackageScript("readlink -f " + Quote(Normalize(path)) + " 2>/dev/null", package);
            string shellError;
            string output = RunShellIsolatedForPath(command, path, package, 8000, cancelled, out shellError);
            if (output == null)
            {
                if (!string.IsNullOrEmpty(shellError)) error = shellError;
                return null;
            }
            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length > 0) return line;
            }
            return null;
        }

        #endregion

        #region 《路径工具》

        /// <summary>设备路径用单引号包裹，内部单引号按 shell 规则转义。</summary>
        internal static string Quote(string path)
        {
            return "'" + (path ?? string.Empty).Replace("'", "'\\''") + "'";
        }

        /// <summary>
        /// 目录统计专用：保留结尾斜杠，避免 /sdcard 这类符号链接被 du/find 当成链接本身。
        /// </summary>
        private static string QuoteDirectory(string path)
        {
            string value = Normalize(path);
            if (value != "/") value += "/";
            return Quote(value);
        }

        internal static string Normalize(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "/sdcard";
            string value = path.Trim();
            if (value.Length > 1) value = value.TrimEnd('/');
            return value;
        }

        internal static string JoinDevicePath(string parent, string name)
        {
            string basePath = Normalize(parent);
            if (basePath == "/") return "/" + name;
            return basePath + "/" + name;
        }

        /// <summary>把 /sdcard 的等价路径归一到同一写法，只用于路径比较，不改实际执行的命令。</summary>
        internal static string AliasPath(string path)
        {
            string value = Normalize(path);
            const string Emulated = "/storage/emulated/0";
            const string SelfPrimary = "/storage/self/primary";
            const string Sdcard = "/sdcard";

            if (string.Equals(value, Emulated, StringComparison.Ordinal)
                || string.Equals(value, SelfPrimary, StringComparison.Ordinal))
            {
                return Sdcard;
            }
            if (value.StartsWith(Emulated + "/", StringComparison.Ordinal))
            {
                return Sdcard + value.Substring(Emulated.Length);
            }
            if (value.StartsWith(SelfPrimary + "/", StringComparison.Ordinal))
            {
                return Sdcard + value.Substring(SelfPrimary.Length);
            }
            return value;
        }

        internal static bool SamePathAlias(string first, string second)
        {
            return string.Equals(AliasPath(first), AliasPath(second), StringComparison.Ordinal);
        }

        /// <summary>取设备的父目录；已在根目录时返回根目录。</summary>
        internal static string ParentPath(string path)
        {
            string value = Normalize(path);
            if (value == "/") return "/";

            int index = value.LastIndexOf('/');
            if (index <= 0) return "/";
            return value.Substring(0, index);
        }

        /// <summary>把底层报错翻译成简洁中文；未知类型保留原文，供其它窗口复用。</summary>
        public static string DescribeError(string raw, string fallback = null)
        {
            return ErrorText.Describe(raw, fallback);
        }

        #endregion
    }

    /// <summary>
    /// 把设备命令与 adb 的英文报错归到已知错误类型，显示简洁的中文含义；
    /// 匹配不到时原样返回，便于排查未知问题。
    /// </summary>
    internal static class ErrorText
    {
        private static readonly string[,] Rules = new string[,]
        {
            { "unauthorized", L.Get("S1099") },
            { "device offline", L.Get("S1100") },
            { "no devices/emulators found", L.Get("S1101") },
            { "device not found", L.Get("S1101") },
            { "more than one device", L.Get("S1102") },
            { "cannot connect to daemon", L.Get("S1103") },
            { "connection reset", L.Get("S1104") },
            { "broken pipe", L.Get("S1104") },
            { "protocol fault", L.Get("S1104") },
            { "error: closed", L.Get("S1104") },
            { "not debuggable", L.Get("S1105") },
            { "unknown package", L.Get("S1106") },
            { "read-only file system", L.Get("S1107") },
            { "no space left on device", L.Get("S1014") },
            { "disk quota exceeded", L.Get("S1014") },
            { "permission denied", L.Get("S1108") },
            { "operation not permitted", L.Get("S1108") },
            { "no such file or directory", L.Get("S1109") },
            { "no such file", L.Get("S1109") },
            { "does not exist", L.Get("S1109") },
            { "not a directory", L.Get("S1110") },
            { "is a directory", L.Get("S1111") },
            { "directory not empty", L.Get("S1112") },
            { "file exists", L.Get("S1113") },
            { "invalid cross-device link", L.Get("S1114") },
            { "device or resource busy", L.Get("S1115") },
            { "resource busy", L.Get("S1115") },
            { "text file busy", L.Get("S1116") },
            { "too many levels of symbolic links", L.Get("S1117") },
            { "file name too long", L.Get("S1118") },
            { "stale file handle", L.Get("S1119") },
            { "invalid argument", L.Get("S1120") },
            { "input/output error", L.Get("S1121") },
            { "operation not supported", L.Get("S1122") },
            { "function not implemented", L.Get("S1122") },
            { "not implemented", L.Get("S1122") },
            { "too many open files", L.Get("S1123") },
            { "operation timed out", L.Get("S1124") },
            { "timed out", L.Get("S1124") },
            { "命令执行超时", L.Get("S1124") },
            { "command not found", L.Get("S1125") },
            { "applet not found", L.Get("S1125") },
            { ": not found", L.Get("S1125") }
        };

        public static bool TryDescribe(string raw, out string friendly)
        {
            friendly = null;
            if (string.IsNullOrWhiteSpace(raw)) return false;

            for (int i = 0; i < Rules.GetLength(0); i++)
            {
                if (raw.IndexOf(Rules[i, 0], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    friendly = Rules[i, 1];
                    return true;
                }
            }
            return false;
        }

        public static bool IsKnownError(string raw)
        {
            string friendly;
            return TryDescribe(raw, out friendly);
        }

        public static string Describe(string raw, string fallback = null)
        {
            if (string.IsNullOrWhiteSpace(raw)) return fallback;

            string friendly;
            if (TryDescribe(raw, out friendly)) return friendly;
            return raw.Trim();
        }
    }
}
