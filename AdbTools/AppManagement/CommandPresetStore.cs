using System;
using System.Collections.Generic;
using System.Text;

using AdbTools.Common;

namespace AdbTools
{
    /// <summary>
    /// 命令台窗口的自定义常用命令，保存在全局配置 AppSettings 的 COMMAND_PRESETS 键里。
    /// 每条由「名称 / 执行方式 / 命令」三段组成；命令里可能有换行、逗号与制表符，
    /// 因此整条先按 UTF-8 编码再 Base64，多条之间用逗号拼接，读取时逐段还原，互不干扰。
    /// </summary>
    internal static class CommandPresetStore
    {
        private const string ConfigKey = "COMMAND_PRESETS";

        /// <summary>一条自定义命令：方式取 shell / adb / raw，无法识别时按 shell 处理。</summary>
        internal sealed class Entry
        {
            public string Name { get; set; }
            public string Mode { get; set; }
            public string Command { get; set; }
        }

        /// <summary>读回全部自定义命令；单条损坏只跳过那一条，不影响其它记录。</summary>
        public static List<Entry> Load()
        {
            List<Entry> entries = new List<Entry>();
            string stored = Globals.AppSettings.GetKeyValue(ConfigKey);
            if (string.IsNullOrWhiteSpace(stored)) return entries;

            int skipped = 0;
            foreach (string part in stored.Split(','))
            {
                if (string.IsNullOrWhiteSpace(part)) continue;

                string decoded;
                try
                {
                    decoded = Encoding.UTF8.GetString(Convert.FromBase64String(part.Trim()));
                }
                catch (Exception)
                {
                    skipped++;
                    continue;
                }

                string[] columns = decoded.Split('\t');
                if (columns.Length < 3)
                {
                    skipped++;
                    continue;
                }

                string command = columns[2];
                if (command.Trim().Length == 0)
                {
                    skipped++;
                    continue;
                }

                string name = columns[0].Trim();
                if (name.Length == 0) name = FirstLine(command);

                entries.Add(new Entry { Name = name, Mode = columns[1], Command = command });
            }

            // 配置被手工改坏或版本不兼容时，在全局日志里留一条可追溯的记录
            if (skipped > 0)
            {
                AppLog.Write("自定义指令配置有 {0} 条无法解析，已跳过", skipped);
            }

            return entries;
        }

        /// <summary>
        /// 整体覆盖保存：先拼成一条字符串再写配置，避免逐条写入把文件反复保存。
        /// 返回 false 表示写盘失败（全局日志已记录），调用方需要给出提示。
        /// </summary>
        public static bool Save(IEnumerable<Entry> entries)
        {
            StringBuilder builder = new StringBuilder();
            if (entries != null)
            {
                foreach (Entry entry in entries)
                {
                    if (entry == null || string.IsNullOrWhiteSpace(entry.Command)) continue;

                    // 名称里的制表符会破坏分段，统一换成空格
                    string raw = (entry.Name ?? string.Empty).Replace('\t', ' ')
                        + "\t" + (string.IsNullOrWhiteSpace(entry.Mode) ? "shell" : entry.Mode)
                        + "\t" + entry.Command;

                    if (builder.Length > 0) builder.Append(',');
                    builder.Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(raw)));
                }
            }

            return Globals.AppSettings.UpdateAppConfig(ConfigKey, builder.ToString());
        }

        /// <summary>没填名称时用命令首行代替，太长就截断，菜单里不至于挤成一片。</summary>
        private static string FirstLine(string text)
        {
            foreach (string line in (text ?? string.Empty).Split(new[] { '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                return trimmed.Length > 20 ? trimmed.Substring(0, 20) : trimmed;
            }
            return L.Get("S0995");
        }
    }
}
