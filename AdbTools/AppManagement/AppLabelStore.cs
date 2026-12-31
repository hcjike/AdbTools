using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Text;
using System.Threading;
using AdbTools.Common;
using AdbTools.RemoteControl;

namespace AdbTools
{
    /// <summary>启动时清理过期应用缓存的结果。</summary>
    internal sealed class AppCacheCleanupResult
    {
        /// <summary>删除的设备应用缓存行数。</summary>
        public int AppRows { get; set; }

        /// <summary>删除的失去关联的图标数。</summary>
        public int Icons { get; set; }

        public int Total
        {
            get { return AppRows + Icons; }
        }
    }

    /// <summary>
    /// app_label 表（设备 + 包名 → 展示信息）的读写。
    /// 一个包在不同设备上可能名称/图标/服务判定都不同，所以所有查询都带 device_key。
    /// 名称、名称是否已定论、系统服务判定、图标哈希、图标失败标记都放在同一行：
    /// 它们的粒度都是（设备, 包名），拆表只会多一次 JOIN。
    /// </summary>
    internal static class AppLabelStore
    {
        /// <summary>SQLite 单条语句参数上限 999，留出 device_key 后按 400 分批。</summary>
        private const int MaxParametersPerQuery = 400;

        public static string GetLabel(string deviceKey, string packageName)
        {
            if (string.IsNullOrEmpty(packageName))
            {
                return null;
            }

            try
            {
                using (SQLiteConnection connection = AppStore.OpenConnection())
                {
                    if (connection == null) return null;

                    using (SQLiteCommand command = connection.CreateCommand())
                    {
                        command.CommandText =
                            "SELECT label FROM app_label WHERE device_key = @d AND package = @p " +
                            "AND label IS NOT NULL ORDER BY CASE WHEN label_lang = @lang THEN 0 ELSE 1 END LIMIT 1;";
                        command.Parameters.AddWithValue("@d", Key(deviceKey));
                        command.Parameters.AddWithValue("@p", packageName);
                        command.Parameters.AddWithValue("@lang", CurrentLang());
                        return command.ExecuteScalar() as string;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("读取应用名失败：{0}", ex.Message);
                return null;
            }
        }

        /// <summary>批量取名称：列表一次加载几百个包，用 IN 查询避免逐条往返。</summary>
        public static Dictionary<string, string> GetLabels(string deviceKey, IEnumerable<string> packages)
        {
            Dictionary<string, string> labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (packages == null)
            {
                return labels;
            }

            List<string> names = Collect(packages);
            if (names.Count == 0)
            {
                return labels;
            }

            try
            {
                using (SQLiteConnection connection = AppStore.OpenConnection())
                {
                    if (connection == null) return labels;

                    for (int offset = 0; offset < names.Count; offset += MaxParametersPerQuery)
                    {
                        int count = Math.Min(MaxParametersPerQuery, names.Count - offset);
                        using (SQLiteCommand command = connection.CreateCommand())
                        {
                            string lang = CurrentLang();
                            StringBuilder sql = new StringBuilder(
                                "SELECT package, label, label_lang FROM app_label " +
                                "WHERE device_key = @d AND label IS NOT NULL AND package IN (");
                            command.Parameters.AddWithValue("@d", Key(deviceKey));
                            AppendPackages(sql, command, names, offset, count);
                            sql.Append(");");
                            command.CommandText = sql.ToString();

                            using (SQLiteDataReader reader = command.ExecuteReader())
                            {
                                while (reader.Read())
                                {
                                    string package = reader.GetString(0);
                                    string label = reader.GetString(1);
                                    string labelLang = reader.IsDBNull(2) ? null : reader.GetString(2);
                                    string existing;
                                    // 优先当前语言；其它语言的缓存仅作临时显示，随后会按新语言重解析
                                    if (!labels.TryGetValue(package, out existing)
                                        || string.Equals(labelLang, lang, StringComparison.OrdinalIgnoreCase))
                                    {
                                        labels[package] = label;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("批量读取应用名失败：{0}", ex.Message);
            }

            return labels;
        }

        public static void SetLabel(string deviceKey, string packageName, string label)
        {
            if (string.IsNullOrEmpty(packageName) || string.IsNullOrWhiteSpace(label))
            {
                return;
            }

            try
            {
                using (SQLiteConnection connection = AppStore.OpenConnection())
                {
                    if (connection == null) return;

                    using (SQLiteCommand command = connection.CreateCommand())
                    {
                        command.CommandText =
                            "INSERT INTO app_label(device_key, package, label, label_lang, label_resolved, updated_at) " +
                            "VALUES(@d, @p, @l, @lang, 1, @t) " +
                            "ON CONFLICT(device_key, package) DO UPDATE SET " +
                            "label = excluded.label, label_lang = excluded.label_lang, " +
                            "label_resolved = 1, updated_at = excluded.updated_at;";
                        command.Parameters.AddWithValue("@d", Key(deviceKey));
                        command.Parameters.AddWithValue("@p", packageName);
                        command.Parameters.AddWithValue("@l", label.Trim());
                        command.Parameters.AddWithValue("@lang", CurrentLang());
                        command.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                        command.ExecuteNonQuery();
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("写入应用名失败：{0}", ex.Message);
            }
        }

        /// <summary>批量取版本号：只返回已解析到版本的包（NULL 表示还没解析，不出现）。</summary>
        public static Dictionary<string, string> GetVersions(string deviceKey, IEnumerable<string> packages)
        {
            Dictionary<string, string> versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (packages == null)
            {
                return versions;
            }

            List<string> names = Collect(packages);
            if (names.Count == 0)
            {
                return versions;
            }

            try
            {
                using (SQLiteConnection connection = AppStore.OpenConnection())
                {
                    if (connection == null) return versions;

                    for (int offset = 0; offset < names.Count; offset += MaxParametersPerQuery)
                    {
                        int count = Math.Min(MaxParametersPerQuery, names.Count - offset);
                        using (SQLiteCommand command = connection.CreateCommand())
                        {
                            StringBuilder sql = new StringBuilder(
                                "SELECT package, version_name FROM app_label " +
                                "WHERE device_key = @d AND version_name IS NOT NULL AND package IN (");
                            command.Parameters.AddWithValue("@d", Key(deviceKey));
                            AppendPackages(sql, command, names, offset, count);
                            sql.Append(");");
                            command.CommandText = sql.ToString();

                            using (SQLiteDataReader reader = command.ExecuteReader())
                            {
                                while (reader.Read())
                                {
                                    versions[reader.GetString(0)] = reader.GetString(1);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("批量读取应用版本失败：{0}", ex.Message);
            }

            return versions;
        }

        /// <summary>写入版本号；读不到版本时写空串作为"已尝试"标记，避免每次重解析。</summary>
        public static void SetVersion(string deviceKey, string packageName, string version)
        {
            if (string.IsNullOrEmpty(packageName))
            {
                return;
            }

            try
            {
                using (SQLiteConnection connection = AppStore.OpenConnection())
                {
                    if (connection == null) return;

                    using (SQLiteCommand command = connection.CreateCommand())
                    {
                        command.CommandText =
                            "INSERT INTO app_label(device_key, package, version_name, updated_at) " +
                            "VALUES(@d, @p, @v, @t) " +
                            "ON CONFLICT(device_key, package) DO UPDATE SET " +
                            "version_name = excluded.version_name, updated_at = excluded.updated_at;";
                        command.Parameters.AddWithValue("@d", Key(deviceKey));
                        command.Parameters.AddWithValue("@p", packageName);
                        command.Parameters.AddWithValue("@v", version ?? string.Empty);
                        command.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                        command.ExecuteNonQuery();
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("写入应用版本失败：{0}", ex.Message);
            }
        }

        /// <summary>批量取系统服务标记：只返回已判定的包（NULL 表示还没判定，不出现）。</summary>
        public static Dictionary<string, bool> GetServices(string deviceKey, IEnumerable<string> packages)
        {
            Dictionary<string, bool> services = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            if (packages == null)
            {
                return services;
            }

            List<string> names = Collect(packages);
            if (names.Count == 0)
            {
                return services;
            }

            try
            {
                using (SQLiteConnection connection = AppStore.OpenConnection())
                {
                    if (connection == null) return services;

                    for (int offset = 0; offset < names.Count; offset += MaxParametersPerQuery)
                    {
                        int count = Math.Min(MaxParametersPerQuery, names.Count - offset);
                        using (SQLiteCommand command = connection.CreateCommand())
                        {
                            StringBuilder sql = new StringBuilder(
                                "SELECT package, is_service FROM app_label " +
                                "WHERE device_key = @d AND is_service IS NOT NULL AND package IN (");
                            command.Parameters.AddWithValue("@d", Key(deviceKey));
                            AppendPackages(sql, command, names, offset, count);
                            sql.Append(");");
                            command.CommandText = sql.ToString();

                            using (SQLiteDataReader reader = command.ExecuteReader())
                            {
                                while (reader.Read())
                                {
                                    services[reader.GetString(0)] = reader.GetInt64(1) != 0;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("批量读取系统服务标记失败：{0}", ex.Message);
            }

            return services;
        }

        /// <summary>写入系统服务标记；行不存在时其余列取默认值。</summary>
        public static void SetService(string deviceKey, string packageName, bool isService)
        {
            if (string.IsNullOrEmpty(packageName))
            {
                return;
            }

            try
            {
                using (SQLiteConnection connection = AppStore.OpenConnection())
                {
                    if (connection == null) return;

                    using (SQLiteCommand command = connection.CreateCommand())
                    {
                        command.CommandText =
                            "INSERT INTO app_label(device_key, package, is_service, updated_at) VALUES(@d, @p, @s, @t) " +
                            "ON CONFLICT(device_key, package) DO UPDATE SET " +
                            "is_service = excluded.is_service, updated_at = excluded.updated_at;";
                        command.Parameters.AddWithValue("@d", Key(deviceKey));
                        command.Parameters.AddWithValue("@p", packageName);
                        command.Parameters.AddWithValue("@s", isService ? 1 : 0);
                        command.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                        command.ExecuteNonQuery();
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("写入系统服务标记失败：{0}", ex.Message);
            }
        }

        /// <summary>标记"确定无名称"：资源齐全仍读不到名字的系统包，落空标记避免下次再拉 arsc。</summary>
        public static void SetLabelResolved(string deviceKey, string packageName)
        {
            if (string.IsNullOrEmpty(packageName))
            {
                return;
            }

            try
            {
                using (SQLiteConnection connection = AppStore.OpenConnection())
                {
                    if (connection == null) return;

                    using (SQLiteCommand command = connection.CreateCommand())
                    {
                        command.CommandText =
                            "INSERT INTO app_label(device_key, package, label_resolved, updated_at) VALUES(@d, @p, 1, @t) " +
                            "ON CONFLICT(device_key, package) DO UPDATE SET " +
                            "label_resolved = 1, updated_at = excluded.updated_at;";
                        command.Parameters.AddWithValue("@d", Key(deviceKey));
                        command.Parameters.AddWithValue("@p", packageName);
                        command.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                        command.ExecuteNonQuery();
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("写入无名称标记失败：{0}", ex.Message);
            }
        }

        /// <summary>批量取"名称已解析（含确定无名称）"的包名集合，用于跳过重复解析。</summary>
        public static HashSet<string> GetResolvedNames(string deviceKey, IEnumerable<string> packages)
        {
            HashSet<string> resolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (packages == null)
            {
                return resolved;
            }

            List<string> names = Collect(packages);
            if (names.Count == 0)
            {
                return resolved;
            }

            try
            {
                using (SQLiteConnection connection = AppStore.OpenConnection())
                {
                    if (connection == null) return resolved;

                    for (int offset = 0; offset < names.Count; offset += MaxParametersPerQuery)
                    {
                        int count = Math.Min(MaxParametersPerQuery, names.Count - offset);
                        using (SQLiteCommand command = connection.CreateCommand())
                        {
                            StringBuilder sql = new StringBuilder(
                                "SELECT package FROM app_label " +
                                "WHERE device_key = @d AND label_resolved = 1 " +
                                "AND (label IS NULL OR label_lang = @lang) AND package IN (");
                            command.Parameters.AddWithValue("@d", Key(deviceKey));
                            command.Parameters.AddWithValue("@lang", CurrentLang());
                            AppendPackages(sql, command, names, offset, count);
                            sql.Append(");");
                            command.CommandText = sql.ToString();

                            using (SQLiteDataReader reader = command.ExecuteReader())
                            {
                                while (reader.Read())
                                {
                                    resolved.Add(reader.GetString(0));
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("批量读取名称解析状态失败：{0}", ex.Message);
            }

            return resolved;
        }

        /// <summary>批量取"图标已尝试且确定拿不到"的包名集合，用于跳过重复解析。</summary>
        public static HashSet<string> GetIconFailed(string deviceKey, IEnumerable<string> packages)
        {
            HashSet<string> failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (packages == null)
            {
                return failed;
            }

            List<string> names = Collect(packages);
            if (names.Count == 0)
            {
                return failed;
            }

            try
            {
                using (SQLiteConnection connection = AppStore.OpenConnection())
                {
                    if (connection == null) return failed;

                    for (int offset = 0; offset < names.Count; offset += MaxParametersPerQuery)
                    {
                        int count = Math.Min(MaxParametersPerQuery, names.Count - offset);
                        using (SQLiteCommand command = connection.CreateCommand())
                        {
                            StringBuilder sql = new StringBuilder(
                                "SELECT package FROM app_label " +
                                "WHERE device_key = @d AND icon_failed = 1 AND package IN (");
                            command.Parameters.AddWithValue("@d", Key(deviceKey));
                            AppendPackages(sql, command, names, offset, count);
                            sql.Append(");");
                            command.CommandText = sql.ToString();

                            using (SQLiteDataReader reader = command.ExecuteReader())
                            {
                                while (reader.Read())
                                {
                                    failed.Add(reader.GetString(0));
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("批量读取图标失败标记失败：{0}", ex.Message);
            }

            return failed;
        }

        /// <summary>该设备上这个包的图标是否已尝试拉取且失败（避免每次重试）。</summary>
        public static bool IsIconFailed(string deviceKey, string packageName)
        {
            if (string.IsNullOrEmpty(packageName))
            {
                return false;
            }

            try
            {
                using (SQLiteConnection connection = AppStore.OpenConnection())
                {
                    if (connection == null) return false;

                    using (SQLiteCommand command = connection.CreateCommand())
                    {
                        command.CommandText =
                            "SELECT icon_failed FROM app_label WHERE device_key = @d AND package = @p LIMIT 1;";
                        command.Parameters.AddWithValue("@d", Key(deviceKey));
                        command.Parameters.AddWithValue("@p", packageName);
                        object value = command.ExecuteScalar();
                        return value != null && Convert.ToInt64(value) != 0;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("读取图标失败标记失败：{0}", ex.Message);
                return false;
            }
        }

        /// <summary>记录"图标确定拿不到"：无图标声明、路径解析不到或矢量无法渲染。</summary>
        public static void SetIconFailed(string deviceKey, string packageName)
        {
            if (string.IsNullOrEmpty(packageName))
            {
                return;
            }

            try
            {
                using (SQLiteConnection connection = AppStore.OpenConnection())
                {
                    if (connection == null) return;

                    using (SQLiteCommand command = connection.CreateCommand())
                    {
                        command.CommandText =
                            "INSERT INTO app_label(device_key, package, icon_failed, updated_at) VALUES(@d, @p, 1, @t) " +
                            "ON CONFLICT(device_key, package) DO UPDATE SET " +
                            "icon_failed = 1, updated_at = excluded.updated_at;";
                        command.Parameters.AddWithValue("@d", Key(deviceKey));
                        command.Parameters.AddWithValue("@p", packageName);
                        command.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                        command.ExecuteNonQuery();
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("写入图标失败标记失败：{0}", ex.Message);
            }
        }

        /// <summary>
        /// 删除该设备上已不在应用列表里的缓存行（已卸载或不再出现的包），返回删除条数。
        /// 只清理当前设备，不动其它设备的数据；列表为空时视为读取异常，不做删除。
        /// </summary>
        public static int PruneMissing(string deviceKey, IEnumerable<string> keepPackages)
        {
            if (keepPackages == null)
            {
                return 0;
            }

            HashSet<string> keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in keepPackages)
            {
                if (!string.IsNullOrEmpty(name)) keep.Add(name);
            }
            if (keep.Count == 0)
            {
                return 0;
            }

            try
            {
                using (SQLiteConnection connection = AppStore.OpenConnection())
                {
                    if (connection == null) return 0;

                    List<string> missing = new List<string>();
                    using (SQLiteCommand query = connection.CreateCommand())
                    {
                        query.CommandText = "SELECT package FROM app_label WHERE device_key = @d;";
                        query.Parameters.AddWithValue("@d", Key(deviceKey));
                        using (SQLiteDataReader reader = query.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                string package = reader.GetString(0);
                                if (!keep.Contains(package)) missing.Add(package);
                            }
                        }
                    }

                    if (missing.Count == 0)
                    {
                        return 0;
                    }

                    using (SQLiteTransaction transaction = connection.BeginTransaction())
                    {
                        using (SQLiteCommand delete = connection.CreateCommand())
                        {
                            delete.Transaction = transaction;
                            delete.CommandText = "DELETE FROM app_label WHERE device_key = @d AND package = @p;";
                            delete.Parameters.AddWithValue("@d", Key(deviceKey));
                            SQLiteParameter packageParameter = delete.Parameters.Add("@p", System.Data.DbType.String);

                            foreach (string package in missing)
                            {
                                packageParameter.Value = package;
                                delete.ExecuteNonQuery();
                            }
                        }

                        transaction.Commit();
                    }

                    return missing.Count;
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("清理应用缓存行失败：{0}", ex.Message);
                return 0;
            }
        }

        /// <summary>
        /// 标记该设备的应用缓存最近被使用：把该设备所有缓存行的 updated_at 刷成当前时间，
        /// 供启动时的过期清理判断保留期限。打开应用列表时调用。
        /// </summary>
        public static void TouchDevice(string deviceKey)
        {
            try
            {
                using (SQLiteConnection connection = AppStore.OpenConnection())
                {
                    if (connection == null) return;

                    using (SQLiteCommand command = connection.CreateCommand())
                    {
                        command.CommandText =
                            "UPDATE app_label SET updated_at = @t WHERE device_key = @d;";
                        command.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                        command.Parameters.AddWithValue("@d", Key(deviceKey));
                        command.ExecuteNonQuery();
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("更新应用缓存使用时间失败：{0}", ex.Message);
            }
        }

        /// <summary>
        /// 删除 updated_at 早于 cutoff 的缓存行，返回删除条数。
        /// updated_at 为空的旧数据无法判断使用时间，一并清理。
        /// </summary>
        public static int DeleteExpired(long cutoffUnixSeconds)
        {
            try
            {
                using (SQLiteConnection connection = AppStore.OpenConnection())
                {
                    if (connection == null) return 0;

                    using (SQLiteCommand command = connection.CreateCommand())
                    {
                        command.CommandText =
                            "DELETE FROM app_label WHERE updated_at IS NULL OR updated_at < @cutoff;";
                        command.Parameters.AddWithValue("@cutoff", cutoffUnixSeconds);
                        return command.ExecuteNonQuery();
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("删除过期应用缓存失败：{0}", ex.Message);
                return 0;
            }
        }

        /// <summary>
        /// 清理超过保留期限未使用的设备应用缓存：先删过期的 app_label 行，
        /// 再清掉因此失去关联的图标，有删除时压缩数据库。启动时后台调用。
        /// </summary>
        public static AppCacheCleanupResult CleanupExpired(int retentionDays)
        {
            AppCacheCleanupResult result = new AppCacheCleanupResult();
            if (retentionDays <= 0) return result;

            long cutoff = DateTimeOffset.UtcNow.AddDays(-retentionDays).ToUnixTimeSeconds();
            result.AppRows = DeleteExpired(cutoff);
            result.Icons = AppIconStore.CleanupOrphans();
            if (result.AppRows > 0 || result.Icons > 0)
            {
                AppStore.Compact();
                AppLog.Write("清理过期应用缓存：删除 {0} 条应用记录、{1} 个图标",
                    result.AppRows, result.Icons);
            }
            return result;
        }

        /// <summary>
        /// 立即清空所有设备的应用与图标缓存以及运行期缓存文件。
        /// 只清缓存数据，不动收藏夹、窗口尺寸与配置。
        /// </summary>
        public static AppCacheCleanupResult ClearAll()
        {
            AppCacheCleanupResult result = new AppCacheCleanupResult();
            // 先让所有后台解析器失效，再等正在执行的写库语句收尾，避免清完后又被写回
            AppStore.BumpCacheGeneration();
            Thread.Sleep(200);

            try
            {
                using (SQLiteConnection connection = AppStore.OpenConnection())
                {
                    if (connection == null) return result;

                    using (SQLiteCommand command = connection.CreateCommand())
                    {
                        command.CommandText = "DELETE FROM app_label;";
                        result.AppRows = command.ExecuteNonQuery();
                        command.CommandText = "DELETE FROM icon_blob;";
                        result.Icons = command.ExecuteNonQuery();
                    }
                }

                Globals.CleanupCacheDirectory();
                RemoteCaptureStorage.CleanupTempFiles();
                AppStore.Compact();
                AppLog.Write("已立即清理全部缓存：删除 {0} 条应用记录、{1} 个图标",
                    result.AppRows, result.Icons);
            }
            catch (Exception ex)
            {
                AppLog.Write("立即清理全部缓存失败：{0}", ex.Message);
            }
            return result;
        }

        private static List<string> Collect(IEnumerable<string> packages)
        {
            List<string> names = new List<string>();
            foreach (string package in packages)
            {
                if (!string.IsNullOrEmpty(package)) names.Add(package);
            }
            return names;
        }

        private static void AppendPackages(StringBuilder sql, SQLiteCommand command,
            List<string> names, int offset, int count)
        {
            for (int i = 0; i < count; i++)
            {
                if (i > 0) sql.Append(',');
                string name = "@p" + i;
                sql.Append(name);
                command.Parameters.AddWithValue(name, names[offset + i]);
            }
        }

        private static string CurrentLang()
        {
            return Localization.LocalizationManager.EffectiveCulture
                ?? Localization.LocalizationManager.ZhCn;
        }

        private static string Key(string deviceKey)
        {
            return string.IsNullOrWhiteSpace(deviceKey) ? AppDeviceKey.Unknown : deviceKey;
        }
    }
}
