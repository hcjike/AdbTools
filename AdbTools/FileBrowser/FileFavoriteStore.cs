using System;
using System.Collections.Generic;
using System.Data.SQLite;

using AdbTools.Common;

namespace AdbTools.FileBrowser
{
    /// <summary>当前设备上收藏的一个位置：文件夹本身，或某个文件所在的目录与文件名。</summary>
    internal sealed class FileFavoriteEntry
    {
        public string Path;
        public bool IsDirectory;
    }

    /// <summary>
    /// 文件管理收藏夹的数据库读写。收藏按设备键隔离，设备键与应用缓存一致，
    /// 同一台设备通过 USB / IP / 无线连接时共用同一份收藏。
    /// </summary>
    internal static class FileFavoriteStore
    {
        public static List<FileFavoriteEntry> Load(string deviceKey)
        {
            var result = new List<FileFavoriteEntry>();
            if (string.IsNullOrEmpty(deviceKey)) return result;

            try
            {
                using (SQLiteConnection connection = AppStore.OpenConnection())
                {
                    if (connection == null) return result;

                    using (SQLiteCommand command = connection.CreateCommand())
                    {
                        command.CommandText =
                            "SELECT path, is_directory FROM file_favorite " +
                            "WHERE device_key = @d ORDER BY created_at ASC, path ASC;";
                        command.Parameters.AddWithValue("@d", AppDeviceKey.Normalize(deviceKey));

                        using (SQLiteDataReader reader = command.ExecuteReader())
                        {
                            while (reader.Read())
                            {
                                string path = reader.IsDBNull(0) ? null : reader.GetString(0);
                                if (string.IsNullOrEmpty(path)) continue;

                                result.Add(new FileFavoriteEntry
                                {
                                    Path = path,
                                    IsDirectory = !reader.IsDBNull(1) && reader.GetInt32(1) != 0
                                });
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("读取文件收藏夹失败：{0}", ex.Message);
            }
            return result;
        }

        public static bool Add(string deviceKey, string path, bool isDirectory)
        {
            if (string.IsNullOrEmpty(deviceKey) || string.IsNullOrEmpty(path)) return false;

            try
            {
                using (SQLiteConnection connection = AppStore.OpenConnection())
                {
                    if (connection == null) return false;

                    using (SQLiteCommand command = connection.CreateCommand())
                    {
                        command.CommandText =
                            "INSERT OR IGNORE INTO file_favorite(device_key, path, is_directory, created_at) " +
                            "VALUES(@d, @p, @dir, @t);";
                        command.Parameters.AddWithValue("@d", AppDeviceKey.Normalize(deviceKey));
                        command.Parameters.AddWithValue("@p", path);
                        command.Parameters.AddWithValue("@dir", isDirectory ? 1 : 0);
                        command.Parameters.AddWithValue("@t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                        command.ExecuteNonQuery();
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("保存文件收藏失败：{0}", ex.Message);
                return false;
            }
        }

        public static bool Remove(string deviceKey, string path)
        {
            if (string.IsNullOrEmpty(deviceKey) || string.IsNullOrEmpty(path)) return false;

            try
            {
                using (SQLiteConnection connection = AppStore.OpenConnection())
                {
                    if (connection == null) return false;

                    using (SQLiteCommand command = connection.CreateCommand())
                    {
                        command.CommandText =
                            "DELETE FROM file_favorite WHERE device_key = @d AND path = @p;";
                        command.Parameters.AddWithValue("@d", AppDeviceKey.Normalize(deviceKey));
                        command.Parameters.AddWithValue("@p", path);
                        command.ExecuteNonQuery();
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("移除文件收藏失败：{0}", ex.Message);
                return false;
            }
        }
    }
}
