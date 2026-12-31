using System;
using System.Collections.Generic;
using System.Configuration;
using System.IO;
using System.Linq;
using System.Net;

using AdbTools;

namespace AdbTools.Common
{
    /// <summary>
    /// 全局配置与公共工具
    /// </summary>
    public static class Globals
    {
        /// <summary>
        /// 判断源字符串是否包含任意一个子串
        /// </summary>
        public static bool ContainsAny(string source, params string[] substrings)
        {
            return substrings.Any(substring => source.Contains(substring));
        }

        /// <summary>常见 adb 安装错误的可读说明；未命中的错误保持原文。</summary>
        private static readonly Dictionary<string, string> InstallErrorMessages =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "INSTALL_FAILED_ALREADY_EXISTS", L.Get("S1010") },
                { "INSTALL_FAILED_DUPLICATE_PACKAGE", L.Get("S1011") },
                { "INSTALL_FAILED_INVALID_APK", L.Get("S1012") },
                { "INSTALL_FAILED_INVALID_URI", L.Get("S1013") },
                { "INSTALL_FAILED_INSUFFICIENT_STORAGE", L.Get("S1014") },
                { "INSTALL_FAILED_NO_MATCHING_ABIS", L.Get("S1015") },
                { "INSTALL_FAILED_CPU_ABI_INCOMPATIBLE", L.Get("S1015") },
                { "INSTALL_FAILED_UPDATE_INCOMPATIBLE", L.Get("S1016") },
                { "INSTALL_FAILED_SHARED_USER_INCOMPATIBLE", L.Get("S1017") },
                { "INSTALL_FAILED_PERMISSION_MODEL_DOWNGRADE", L.Get("S1018") },
                { "INSTALL_FAILED_VERSION_DOWNGRADE", L.Get("S1019") },
                { "INSTALL_FAILED_OLDER_SDK", L.Get("S1020") },
                { "INSTALL_FAILED_NEWER_SDK", L.Get("S1021") },
                { "INSTALL_FAILED_TEST_ONLY", L.Get("S1022") },
                { "INSTALL_FAILED_ABORTED", L.Get("S1023") },
                { "INSTALL_FAILED_USER_RESTRICTED", L.Get("S2548") },
                { "INSTALL_FAILED_VERIFICATION_FAILURE", L.Get("S1024") },
                { "INSTALL_FAILED_VERIFICATION_TIMEOUT", L.Get("S1025") },
                { "INSTALL_FAILED_MISSING_SHARED_LIBRARY", L.Get("S1026") },
                { "INSTALL_FAILED_MISSING_FEATURE", L.Get("S1027") },
                { "INSTALL_FAILED_CONFLICTING_PROVIDER", L.Get("S1028") },
                { "INSTALL_FAILED_PACKAGE_CHANGED", L.Get("S1029") },
                { "INSTALL_FAILED_UID_CHANGED", L.Get("S1030") },
                { "INSTALL_FAILED_DEXOPT", L.Get("S1031") },
                { "INSTALL_FAILED_CONTAINER_ERROR", L.Get("S1032") },
                { "INSTALL_FAILED_INVALID_INSTALL_LOCATION", L.Get("S1033") },
                { "INSTALL_FAILED_MEDIA_UNAVAILABLE", L.Get("S1034") },
                { "INSTALL_FAILED_INTERNAL_ERROR", L.Get("S1035") },
                { "INSTALL_FAILED_NO_SIGNATURE", L.Get("S1036") },
                { "INSTALL_PARSE_FAILED_NO_CERTIFICATES", L.Get("S1036") },
                { "INSTALL_PARSE_FAILED_INCONSISTENT_CERTIFICATES", L.Get("S1037") },
                { "INSTALL_PARSE_FAILED_MANIFEST_MALFORMED", L.Get("S1038") },
                { "INSTALL_PARSE_FAILED_NOT_APK", L.Get("S1039") }
            };

        /// <summary>
        /// 把 adb 安装错误压成一句可读说明；已知错误给出中文解释并保留错误码，未知错误显示原文。
        /// </summary>
        public static string DescribeInstallError(string error)
        {
            if (string.IsNullOrWhiteSpace(error)) return L.Get("S0916");

            string upper = error.ToUpperInvariant();

            if (upper.Contains("DEVICE OFFLINE") || upper.Contains("ERROR: CLOSED"))
            {
                return L.Get("S1040");
            }
            if (upper.Contains("命令执行超时"))
            {
                return L.Get("S1041");
            }
            if (upper.Contains("PERMISSION DENIED"))
            {
                return L.Get("S2549");
            }

            string code = ExtractInstallErrorCode(error);
            if (!string.IsNullOrEmpty(code))
            {
                string message;
                if (InstallErrorMessages.TryGetValue(code, out message))
                {
                    return message + "（" + code + "）";
                }
            }

            foreach (KeyValuePair<string, string> pair in InstallErrorMessages)
            {
                if (upper.Contains(pair.Key))
                {
                    return pair.Value + "（" + pair.Key + "）";
                }
            }

            return FirstLine(error);
        }

        private static string ExtractInstallErrorCode(string error)
        {
            const string marker = "Failure [";
            int index = error.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return null;

            int start = index + marker.Length;
            int end = error.IndexOf(']', start);
            if (end <= start) end = error.Length;

            string inner = error.Substring(start, end - start).Trim();
            int split = inner.IndexOfAny(new[] { ' ', ':', '\r', '\n' });
            return split > 0 ? inner.Substring(0, split).Trim() : inner;
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return L.Get("S0916");

            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return lines.Length == 0 ? L.Get("S0916") : lines[0].Trim();
        }

        /// <summary>
        /// 把设备序列号包裹成 adb -s 参数可用的形式：含空格（如 mDNS/TLS 连接名
        /// `adb-xxxx._adb-tls-connect._tcp`）时用双引号括起，避免命令被空格截断；
        /// 序列号内若含双引号则转义为 ""（cmd 规则）。
        /// </summary>
        public static string QuoteSerial(string serial)
        {
            if (string.IsNullOrEmpty(serial)) return "\"\"";
            return "\"" + serial.Replace("\"", "\"\"") + "\"";
        }

        /// <summary>
        /// 校验是否为合法的设备连接地址（IP、IP:端口，或 mDNS 服务名）
        /// </summary>
        public static bool IsValidIPEndPoint(string ipPort)
        {
            if (string.IsNullOrEmpty(ipPort))
            {
                return false;
            }
            if (ipPort.Contains("._adb-tls-connect._tcp"))
            {
                // mDNS 广播出的服务名，如 adb-XXXX._adb-tls-connect._tcp
                return true;
            }

            string[] parts = ipPort.Split(':');
            if (parts.Length > 2)
            {
                return false;
            }
            if (parts.Length == 1)
            {
                // 仅 IP，使用默认端口
                return IPAddress.TryParse(ipPort, out _);
            }

            return IPAddress.TryParse(parts[0], out _)
                && int.TryParse(parts[1], out int port)
                && port > 0 && port <= 65535;
        }

        /// <summary>
        /// 程序在用户 Roaming 目录下的数据目录（%APPDATA%\AdbTools）。
        /// </summary>
        public static string AppDataDirectory
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "AdbTools");
            }
        }

        /// <summary>
        /// 日志目录（%APPDATA%\AdbTools\logs），不存在时自动创建。
        /// </summary>
        public static string LogDirectory
        {
            get
            {
                string dir = Path.Combine(AppDataDirectory, "logs");
                try
                {
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                }
                catch
                {
                    // 目录不可写时交给调用方处理（写日志本身失败不应影响功能）
                }
                return dir;
            }
        }

        /// <summary>
        /// 拼接日志文件的完整路径。
        /// </summary>
        public static string GetLogFilePath(string fileName)
        {
            return Path.Combine(LogDirectory, fileName);
        }

        /// <summary>
        /// 设备日志导出目录（%APPDATA%\AdbTools\DeviceLogs），与应用运行日志 logs 分开。
        /// 内部按设备名称再分子目录。
        /// </summary>
        public static string DeviceLogsDirectory
        {
            get
            {
                string dir = Path.Combine(AppDataDirectory, "DeviceLogs");
                try
                {
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                }
                catch
                {
                    // 目录不可写时由调用方处理
                }
                return dir;
            }
        }

        /// <summary>
        /// 缓存目录（%APPDATA%\AdbTools\cache）：运行期中间文件、更新安装包、兜底日志等可随时丢弃的数据。
        /// 启动时由 CleanupCacheDirectory 清空，保证不在系统临时目录留东西。
        /// </summary>
        public static string CacheDirectory
        {
            get
            {
                string dir = Path.Combine(AppDataDirectory, "cache");
                try
                {
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                }
                catch
                {
                    // 目录不可写时交给调用方处理
                }
                return dir;
            }
        }

        /// <summary>拼接缓存文件的完整路径。</summary>
        public static string GetCacheFilePath(string fileName)
        {
            return Path.Combine(CacheDirectory, fileName);
        }

        /// <summary>
        /// 清理缓存目录：每次启动和立即清理时调用。这里的文件都允许丢弃，
        /// 删除失败（被占用）时跳过，下次启动再清。
        /// 同时回收系统临时目录里本程序异常退出时残留的传输与拉取临时文件。
        /// </summary>
        public static void CleanupCacheDirectory()
        {
            try
            {
                string dir = Path.Combine(AppDataDirectory, "cache");
                if (Directory.Exists(dir))
                {
                    foreach (string file in Directory.GetFiles(dir))
                    {
                        try { File.Delete(file); } catch { }
                    }
                    foreach (string sub in Directory.GetDirectories(dir))
                    {
                        try { Directory.Delete(sub, true); } catch { }
                    }
                }
            }
            catch
            {
                // 清理失败不影响启动
            }

            CleanupTempResiduals();
        }

        /// <summary>
        /// 回收旧版本留在系统临时目录里的传输临时项。
        /// 现在所有临时文件都写到 cache 目录，这里只用于清理升级前遗留的残留。
        /// </summary>
        private static void CleanupTempResiduals()
        {
            try
            {
                string temp = Path.GetTempPath();
                if (string.IsNullOrEmpty(temp) || !Directory.Exists(temp)) return;

                string[] prefixes = { "AdbTools-SendToDevice-", ".adbtools_tmp_" };
                foreach (string entry in Directory.GetDirectories(temp))
                {
                    string name = Path.GetFileName(entry);
                    foreach (string prefix in prefixes)
                    {
                        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                        try { Directory.Delete(entry, true); } catch { }
                        break;
                    }
                }
                foreach (string file in Directory.GetFiles(temp, ".adbtools_tmp_*"))
                {
                    try { File.Delete(file); } catch { }
                }
            }
            catch
            {
                // 清理失败不影响启动
            }
        }

        /// <summary>
        /// Config配置文件读取
        /// </summary>
        public static class AppSettings
        {
            private const string DEFAULT_GITHUB_PROXY = "https://ghfast.top/";

            /// <summary>
            /// 配置文件路径：当前登录用户的 Roaming 专属目录（%APPDATA%\AdbTools\AdbTools.config）。
            /// 不放在 exe 同目录，避免安装目录只读、程序更新被覆盖导致配置丢失；
            /// 用 Roaming 可在同域多台机器间随账户漫游，保留配置
            /// </summary>
            private static readonly string ConfigFilePath =
                Path.Combine(AppDataDirectory, "AdbTools.config");

            private static Configuration _config;

            private static string _LAST_DEVICE_ADDRESS;
            private static List<string> _DEVICE_ADDRESS_HISTORY;
            private static string _GITHUB_PROXY;
            private static string _UPDATE_SOURCE;
            private static string _REFRESH_INTERVAL;
            private static string _DEVICE_INFO_REFRESH_INTERVAL;
            private static string _CLOSE_TO_TRAY;
            private static string _TRAY_TIP_SHOWN;
            private static string _NOTIFY_DEVICE_CHANGE;
            private static string _NOTIFY_INSTALL_RESULT;
            private static string _NOTIFY_REMOTE_DISCONNECT;
            private static string _NOTIFY_PAIR_RESULT;
            private static string _NOTIFY_SILENT_START;
            private static string _FILE_SORT_KEY;
            private static string _FILE_SORT_ASC;
            private static string _LOG_WRAP_LINES;
            private static string _LOG_BUFFER_SIZE_KB;
            private static string _REMOTE_CLIPBOARD_SYNC;
            private static string _WINDOW_TOPMOST;
            private static string _COMMAND_TIMEOUT_SECONDS;
            private static string _APP_CACHE_RETENTION_DAYS;
            private static string _LANGUAGE;

            /// <summary>配置读取失败只记一次日志，避免每次取值都刷同一条。</summary>
            private static bool _readErrorLogged;

            /// <summary>
            /// 最近连接的设备地址
            /// </summary>
            public static string LAST_DEVICE_ADDRESS
            {
                get => GetString(ref _LAST_DEVICE_ADDRESS, "LAST_DEVICE_ADDRESS", "");
                set => SetValue("LAST_DEVICE_ADDRESS", value, v => _LAST_DEVICE_ADDRESS = v);
            }

            /// <summary>
            /// 设备连接地址历史记录
            /// </summary>
            public static List<string> DEVICE_ADDRESS_HISTORY
            {
                get
                {
                    if (_DEVICE_ADDRESS_HISTORY == null)
                    {
                        string value = GetKeyValue("DEVICE_ADDRESS_HISTORY");
                        _DEVICE_ADDRESS_HISTORY = string.IsNullOrWhiteSpace(value)
                            ? new List<string>()
                            : new List<string>(value.Split(','));
                    }
                    return _DEVICE_ADDRESS_HISTORY;
                }
                set => SetValue("DEVICE_ADDRESS_HISTORY", string.Join(",", value), v => _DEVICE_ADDRESS_HISTORY = value);
            }

            /// <summary>
            /// GitHub 下载代理前缀
            /// </summary>
            public static string GITHUB_PROXY
            {
                get => GetString(ref _GITHUB_PROXY, "GITHUB_PROXY", DEFAULT_GITHUB_PROXY);
                set => SetValue("GITHUB_PROXY", value, v => _GITHUB_PROXY = v);
            }

            /// <summary>
            /// 配置文件中是否已设置 GitHub 代理
            /// </summary>
            public static bool IS_GITHUB_PROXY => GetKeyValue("GITHUB_PROXY") != null;

            /// <summary>更新源取值：自建 Gitea 镜像站（默认）。</summary>
            public const string UPDATE_SOURCE_GITEA = "gitea";

            /// <summary>更新源取值：GitHub 官方仓库。</summary>
            public const string UPDATE_SOURCE_GITHUB = "github";

            /// <summary>
            /// 检查更新 / 下载更新使用的发布源：gitea（默认，自建镜像站）或 github。
            /// 配置被手工改坏时一律回到默认的 gitea，避免检查更新直接失效。
            /// </summary>
            public static string UPDATE_SOURCE
            {
                get
                {
                    string value = GetString(ref _UPDATE_SOURCE, "UPDATE_SOURCE", UPDATE_SOURCE_GITEA);
                    return IsGithubSource(value) ? UPDATE_SOURCE_GITHUB : UPDATE_SOURCE_GITEA;
                }
                set => SetValue("UPDATE_SOURCE",
                    IsGithubSource(value) ? UPDATE_SOURCE_GITHUB : UPDATE_SOURCE_GITEA,
                    v => _UPDATE_SOURCE = v);
            }

            /// <summary>当前是否使用 GitHub 官方仓库作为更新源。</summary>
            public static bool IS_GITHUB_UPDATE_SOURCE => UPDATE_SOURCE == UPDATE_SOURCE_GITHUB;

            private static bool IsGithubSource(string value)
            {
                return value != null
                    && string.Equals(value.Trim(), UPDATE_SOURCE_GITHUB, StringComparison.OrdinalIgnoreCase);
            }

            /// <summary>
            /// 设备列表定时刷新间隔（秒），0 表示关闭；默认关闭
            /// </summary>
            public static int REFRESH_INTERVAL
            {
                get
                {
                    string value = GetString(ref _REFRESH_INTERVAL, "REFRESH_INTERVAL", "0");
                    return int.TryParse(value, out int seconds) && seconds > 0 ? seconds : 0;
                }
                set => SetValue("REFRESH_INTERVAL", value.ToString(), v => _REFRESH_INTERVAL = v);
            }

            /// <summary>
            /// 设备信息窗口的定时刷新间隔（秒），0 表示不刷新；默认 3 秒，下次打开沿用
            /// </summary>
            public static int DEVICE_INFO_REFRESH_INTERVAL
            {
                get
                {
                    string value = GetString(ref _DEVICE_INFO_REFRESH_INTERVAL, "DEVICE_INFO_REFRESH_INTERVAL", "3");
                    int seconds;
                    if (!int.TryParse(value, out seconds))
                    {
                        return 3;
                    }

                    // 只认下拉框里有的档位，配置被手工改坏时回到默认值
                    bool valid = seconds == 0 || seconds == 3 || seconds == 5 || seconds == 10
                        || seconds == 15 || seconds == 30 || seconds == 60;
                    return valid ? seconds : 3;
                }
                set => SetValue("DEVICE_INFO_REFRESH_INTERVAL", value.ToString(),
                    v => _DEVICE_INFO_REFRESH_INTERVAL = v);
            }

            /// <summary>
            /// 命令台窗口的命令超时时间（秒），默认 60；所有窗口共用一份，下次打开沿用。
            /// 配置被手工改坏时回到默认值。
            /// </summary>
            public static int COMMAND_TIMEOUT_SECONDS
            {
                get
                {
                    string value = GetString(ref _COMMAND_TIMEOUT_SECONDS, "COMMAND_TIMEOUT_SECONDS", "60");
                    int seconds;
                    if (!int.TryParse(value, out seconds)) return 60;

                    // 只认下拉框里有的档位
                    bool valid = seconds == 10 || seconds == 30 || seconds == 60
                        || seconds == 120 || seconds == 300;
                    return valid ? seconds : 60;
                }
                set => SetValue("COMMAND_TIMEOUT_SECONDS", value.ToString(),
                    v => _COMMAND_TIMEOUT_SECONDS = v);
            }

            /// <summary>
            /// 关闭主窗口时最小化到系统托盘（默认开启）。
            /// 关闭后点窗口的 × 等同于退出程序（仍会二次确认）。
            /// </summary>
            public static bool CLOSE_TO_TRAY
            {
                get => GetBool(ref _CLOSE_TO_TRAY, "CLOSE_TO_TRAY", true);
                set => SetValue("CLOSE_TO_TRAY", value ? "true" : "false", v => _CLOSE_TO_TRAY = v);
            }

            /// <summary>
            /// 是否已经提示过“程序已最小化到托盘”，只提示一次
            /// </summary>
            public static bool TRAY_TIP_SHOWN
            {
                get => GetBool(ref _TRAY_TIP_SHOWN, "TRAY_TIP_SHOWN", false);
                set => SetValue("TRAY_TIP_SHOWN", value ? "true" : "false", v => _TRAY_TIP_SHOWN = v);
            }

            /// <summary>
            /// 设备连接/断开时是否弹托盘通知（默认开启）
            /// </summary>
            public static bool NOTIFY_DEVICE_CHANGE
            {
                get => GetBool(ref _NOTIFY_DEVICE_CHANGE, "NOTIFY_DEVICE_CHANGE", true);
                set => SetValue("NOTIFY_DEVICE_CHANGE", value ? "true" : "false", v => _NOTIFY_DEVICE_CHANGE = v);
            }

            /// <summary>
            /// 应用安装成功/失败时是否弹托盘通知（默认开启）
            /// </summary>
            public static bool NOTIFY_INSTALL_RESULT
            {
                get => GetBool(ref _NOTIFY_INSTALL_RESULT, "NOTIFY_INSTALL_RESULT", true);
                set => SetValue("NOTIFY_INSTALL_RESULT", value ? "true" : "false", v => _NOTIFY_INSTALL_RESULT = v);
            }

            /// <summary>
            /// 设备掉线导致远程控制中断时是否弹托盘通知（默认开启）
            /// </summary>
            public static bool NOTIFY_REMOTE_DISCONNECT
            {
                get => GetBool(ref _NOTIFY_REMOTE_DISCONNECT, "NOTIFY_REMOTE_DISCONNECT", true);
                set => SetValue("NOTIFY_REMOTE_DISCONNECT", value ? "true" : "false", v => _NOTIFY_REMOTE_DISCONNECT = v);
            }

            /// <summary>
            /// 无线配对成功时是否发系统通知（默认开启）。
            /// 关闭或通知发不出去时都不再提醒：配对结果以设备列表为准。
            /// </summary>
            public static bool NOTIFY_PAIR_RESULT
            {
                get => GetBool(ref _NOTIFY_PAIR_RESULT, "NOTIFY_PAIR_RESULT", true);
                set => SetValue("NOTIFY_PAIR_RESULT", value ? "true" : "false", v => _NOTIFY_PAIR_RESULT = v);
            }

            /// <summary>
            /// 以「静默启动」方式开机自动运行时，是否发系统通知告知程序已在后台运行（默认开启）。
            /// 手动启动（不带 --silent）时不提示。
            /// </summary>
            public static bool NOTIFY_SILENT_START
            {
                get => GetBool(ref _NOTIFY_SILENT_START, "NOTIFY_SILENT_START", true);
                set => SetValue("NOTIFY_SILENT_START", value ? "true" : "false", v => _NOTIFY_SILENT_START = v);
            }

            /// <summary>
            /// 文件管理列表的排序列：name / type / size / time / permissions，下次打开沿用
            /// </summary>
            public static string FILE_SORT_KEY
            {
                get => GetString(ref _FILE_SORT_KEY, "FILE_SORT_KEY", "name");
                set => SetValue("FILE_SORT_KEY", value, v => _FILE_SORT_KEY = v);
            }

            /// <summary>
            /// 文件管理列表是否升序（默认升序），下次打开沿用
            /// </summary>
            public static bool FILE_SORT_ASC
            {
                get => GetBool(ref _FILE_SORT_ASC, "FILE_SORT_ASC", true);
                set => SetValue("FILE_SORT_ASC", value ? "true" : "false", v => _FILE_SORT_ASC = v);
            }

            /// <summary>
            /// 设备日志窗口是否自动换行（默认关闭），下次打开沿用
            /// </summary>
            public static bool LOG_WRAP_LINES
            {
                get => GetBool(ref _LOG_WRAP_LINES, "LOG_WRAP_LINES", false);
                set => SetValue("LOG_WRAP_LINES", value ? "true" : "false", v => _LOG_WRAP_LINES = v);
            }

            /// <summary>
            /// 设备日志窗口的循环缓冲大小（KB）：默认 512，最大 1024；
            /// 只认 256/512/1024 档位，配置被手工改坏或超出范围时回到 512。
            /// 窗口同时有 5000 行硬上限，避免短行把文档撑得过大。
            /// </summary>
            public static int LOG_BUFFER_SIZE_KB
            {
                get
                {
                    string value = GetString(ref _LOG_BUFFER_SIZE_KB, "LOG_BUFFER_SIZE_KB", "512");
                    int kb;
                    if (!int.TryParse(value, out kb)) return 512;
                    return IsValidLogBufferSizeKb(kb) ? kb : 512;
                }
                set
                {
                    if (!IsValidLogBufferSizeKb(value)) return;
                    SetValue("LOG_BUFFER_SIZE_KB", value.ToString(), v => _LOG_BUFFER_SIZE_KB = v);
                }
            }

            /// <summary>合法的实时日志缓冲大小档位（KB）</summary>
            public static bool IsValidLogBufferSizeKb(int kb)
            {
                return kb == 256 || kb == 512 || kb == 1024;
            }

            /// <summary>
            /// 远程控制时是否把设备复制的文本同步到电脑剪贴板（默认开启），下次打开沿用
            /// </summary>
            public static bool REMOTE_CLIPBOARD_SYNC
            {
                get => GetBool(ref _REMOTE_CLIPBOARD_SYNC, "REMOTE_CLIPBOARD_SYNC", true);
                set => SetValue("REMOTE_CLIPBOARD_SYNC", value ? "true" : "false", v => _REMOTE_CLIPBOARD_SYNC = v);
            }

            /// <summary>
            /// 主窗口是否始终置顶（默认关闭），下次启动沿用
            /// </summary>
            public static bool WINDOW_TOPMOST
            {
                get => GetBool(ref _WINDOW_TOPMOST, "WINDOW_TOPMOST", false);
                set => SetValue("WINDOW_TOPMOST", value ? "true" : "false", v => _WINDOW_TOPMOST = v);
            }

            /// <summary>
            /// 应用数据库缓存的保留期限（天）：启动时清理超过该天数未使用的设备应用与图标缓存。
            /// 默认 90 天；只认设置菜单里的档位，配置被手工改坏时回到 90。
            /// </summary>
            public static int APP_CACHE_RETENTION_DAYS
            {
                get
                {
                    string value = GetString(ref _APP_CACHE_RETENTION_DAYS, "APP_CACHE_RETENTION_DAYS", "90");
                    int days;
                    if (!int.TryParse(value, out days)) return 90;
                    return IsValidAppCacheRetentionDays(days) ? days : 90;
                }
                set => SetValue("APP_CACHE_RETENTION_DAYS", value.ToString(),
                    v => _APP_CACHE_RETENTION_DAYS = v);
            }

            /// <summary>
            /// 界面语言：auto（跟随系统，默认）/ zh-CN / zh-TW / en-US，下次启动沿用。
            /// </summary>
            public static string LANGUAGE
            {
                get => GetString(ref _LANGUAGE, "LANGUAGE", "auto");
                set => SetValue("LANGUAGE", value, v => _LANGUAGE = v);
            }

            /// <summary>合法的缓存保留期限档位（天）</summary>
            public static bool IsValidAppCacheRetentionDays(int days)
            {
                return days == 1 || days == 3 || days == 7 || days == 15 || days == 30
                    || days == 60 || days == 90 || days == 180;
            }

            /// <summary>
            /// 获取配置的值
            /// </summary>
            /// <param name="key">key</param>
            /// <returns>读取错误时为null</returns>
            public static string GetKeyValue(string key)
            {
                try
                {
                    KeyValueConfigurationElement element = GetConfig().AppSettings.Settings[key];
                    return element?.Value;
                }
                catch (Exception ex)
                {
                    // 全局日志里留一条，便于排查配置文件损坏或被占用；只记一次避免刷屏
                    if (!_readErrorLogged)
                    {
                        _readErrorLogged = true;
                        AppLog.Write("读取全局配置失败：{0}", ex.Message);
                    }
                    return null;
                }
            }

            /// <summary>
            /// 在用户目录的配置文件中appSettings配置节增加或修改一对键、值对。
            /// 写失败时写入全局日志并返回 false，调用方可以据此提示用户。
            /// </summary>
            /// <returns>true 表示已写入磁盘；false 表示失败（配置未生效）</returns>
            public static bool UpdateAppConfig(string key, string value)
            {
                try
                {
                    Configuration config = GetConfig();
                    // 目标目录可能不存在（首次保存），先创建，否则Save会失败
                    string directory = Path.GetDirectoryName(ConfigFilePath);
                    if (!Directory.Exists(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }
                    KeyValueConfigurationElement element = config.AppSettings.Settings[key];
                    if (element == null)
                    {
                        config.AppSettings.Settings.Add(key, value);
                    }
                    else
                    {
                        element.Value = value;
                    }
                    config.Save(ConfigurationSaveMode.Modified);
                    return true;
                }
                catch (Exception ex)
                {
                    AppLog.Write("写入全局配置失败[{0}]：{1}", key, ex.Message);
                    return false;
                }
            }

            /// <summary>
            /// 获取配置对象（懒加载；首次使用时将旧版 exe 目录下的配置迁移过来）
            /// </summary>
            private static Configuration GetConfig()
            {
                if (_config == null)
                {
                    MigrateFromExeConfigIfNeeded();
                    _config = ConfigurationManager.OpenMappedExeConfiguration(
                        new ExeConfigurationFileMap { ExeConfigFilename = ConfigFilePath },
                        ConfigurationUserLevel.None);
                }
                return _config;
            }

            /// <summary>
            /// 旧版配置写在 exe 同目录的 *.exe.config 中，首次启动时迁移到用户目录，保留历史记录
            /// </summary>
            private static void MigrateFromExeConfigIfNeeded()
            {
                if (File.Exists(ConfigFilePath))
                {
                    return;
                }
                try
                {
                    Configuration oldConfig = ConfigurationManager.OpenExeConfiguration(ConfigurationUserLevel.None);
                    if (oldConfig.AppSettings.Settings.Count == 0)
                    {
                        // 没有旧配置，无需迁移
                        return;
                    }

                    string directory = Path.GetDirectoryName(ConfigFilePath);
                    if (!Directory.Exists(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    Configuration newConfig = ConfigurationManager.OpenMappedExeConfiguration(
                        new ExeConfigurationFileMap { ExeConfigFilename = ConfigFilePath },
                        ConfigurationUserLevel.None);
                    foreach (KeyValueConfigurationElement setting in oldConfig.AppSettings.Settings)
                    {
                        newConfig.AppSettings.Settings.Add(setting.Key, setting.Value);
                    }
                    newConfig.Save(ConfigurationSaveMode.Modified);
                }
                catch (Exception)
                {
                    // 迁移失败不影响使用，按无配置启动
                }
            }

            /// <summary>
            /// 读取字符串配置，带缓存与默认值
            /// </summary>
            private static string GetString(ref string cache, string key, string defaultValue)
            {
                if (cache == null)
                {
                    cache = GetKeyValue(key) ?? defaultValue;
                }
                return cache;
            }

            /// <summary>读取布尔配置，无法解析时用默认值</summary>
            private static bool GetBool(ref string cache, string key, bool defaultValue)
            {
                string value = GetString(ref cache, key, null);
                if (string.IsNullOrEmpty(value))
                {
                    cache = defaultValue ? "true" : "false";
                    return defaultValue;
                }
                if (bool.TryParse(value, out bool parsed))
                {
                    return parsed;
                }
                return defaultValue;
            }

            /// <summary>
            /// 写入配置并更新缓存
            /// </summary>
            private static void SetValue(string key, string value, Action<string> updateCache)
            {
                UpdateAppConfig(key, value);
                updateCache(value);
            }
        }

        /// <summary>
        /// 拖放/添加 APK 的数量上限：路径枚举开销低，APK 解析开销高，两者分开限制。
        /// </summary>
        public static class DropLimits
        {
            /// <summary>一次拖放最多枚举的文件数（只做路径枚举和文件名判断，开销极低）。</summary>
            public const int MaxFileCount = 5000;

            /// <summary>安装列表最多容纳的 APK 数（每个都要打开 zip 解析清单与图标）。</summary>
            public const int MaxApkCount = 500;
        }
    }
}
