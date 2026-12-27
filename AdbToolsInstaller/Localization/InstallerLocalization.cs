using System;
using System.Configuration;
using System.IO;
using System.Windows;

namespace AdbToolsInstaller
{
    /// <summary>
    /// 安装器/卸载器本地化：支持界面内即时切换简/繁/英，并与主程序共用
    /// %APPDATA%\AdbTools\AdbTools.config 中的 LANGUAGE 配置。
    /// 两个程序集共享同一份 XAML 资源字典（相对 pack URI）。
    /// </summary>
    internal static class InstallerLocalization
    {
        internal const string ZhCn = "zh-CN";
        internal const string ZhTw = "zh-TW";
        internal const string EnUs = "en-US";

        private static readonly string[] Cultures = { ZhCn, ZhTw, EnUs };
        private static ResourceDictionary _active;

        /// <summary>当前生效的语言代码。</summary>
        internal static string Language { get; private set; } = ZhCn;

        /// <summary>语言切换后触发，供窗口刷新 C# 动态文案。</summary>
        internal static event Action Changed;

        /// <summary>启动时读取主程序配置中的 LANGUAGE；读不到默认简体中文。</summary>
        internal static void Initialize()
        {
            SetLanguage(ReadConfiguredLanguage() ?? ZhCn);
        }

        /// <summary>立即切换界面语言并刷新动态资源。</summary>
        internal static bool SetLanguage(string culture)
        {
            if (Array.IndexOf(Cultures, culture) < 0) return false;
            Language = culture;

            Application app = Application.Current;
            if (app != null)
            {
                try
                {
                    var dict = new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/resource/Lang/Strings." + culture + ".xaml", UriKind.Absolute)
                    };
                    if (_active != null && app.Resources.MergedDictionaries.Contains(_active))
                    {
                        app.Resources.MergedDictionaries.Remove(_active);
                    }
                    app.Resources.MergedDictionaries.Add(dict);
                    _active = dict;
                }
                catch (Exception)
                {
                    // 缺字典时维持原有资源
                }
            }

            Action handler = Changed;
            try { handler?.Invoke(); } catch (Exception) { }
            return true;
        }

        /// <summary>
        /// 读取主程序配置中的 LANGUAGE 项（zh-CN / zh-TW / en-US）。
        /// 文件不存在、键缺失或值为 auto 等未明确指定语言时返回 null。
        /// </summary>
        internal static string ReadConfiguredLanguage()
        {
            try
            {
                string path = MainConfigPath();
                if (!File.Exists(path)) return null;

                Configuration config = ConfigurationManager.OpenMappedExeConfiguration(
                    new ExeConfigurationFileMap { ExeConfigFilename = path }, ConfigurationUserLevel.None);
                string value = config.AppSettings.Settings["LANGUAGE"]?.Value;
                if (string.IsNullOrWhiteSpace(value)) return null;
                value = value.Trim();

                if (value.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
                {
                    return IsTraditional(value) ? ZhTw : ZhCn;
                }
                if (value.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                {
                    return EnUs;
                }
                return null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>安装完成后把用户选择的语言写入主程序配置（保留其它配置项）。</summary>
        internal static void WriteToMainAppConfig(string culture, string installPath = null)
        {
            if (Array.IndexOf(Cultures, culture) < 0) return;
            try
            {
                string path = MainConfigPath();
                string dir = Path.GetDirectoryName(path);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                bool configExisted = File.Exists(path);

                Configuration config = ConfigurationManager.OpenMappedExeConfiguration(
                    new ExeConfigurationFileMap { ExeConfigFilename = path }, ConfigurationUserLevel.None);

                // 升级且配置文件尚不存在时：先迁移旧版 exe.config 的项，
                // 否则主程序看到文件已存在会跳过自身迁移，导致历史配置丢失。
                if (!configExisted && !string.IsNullOrEmpty(installPath))
                {
                    string oldExeConfig = Path.Combine(installPath, "AdbTools.exe.config");
                    if (File.Exists(oldExeConfig))
                    {
                        try
                        {
                            Configuration old = ConfigurationManager.OpenMappedExeConfiguration(
                                new ExeConfigurationFileMap { ExeConfigFilename = oldExeConfig },
                                ConfigurationUserLevel.None);
                            foreach (System.Configuration.KeyValueConfigurationElement setting in old.AppSettings.Settings)
                            {
                                if (config.AppSettings.Settings[setting.Key] == null)
                                {
                                    config.AppSettings.Settings.Add(setting.Key, setting.Value);
                                }
                            }
                        }
                        catch (Exception) { }
                    }
                }

                if (config.AppSettings.Settings["LANGUAGE"] == null)
                {
                    config.AppSettings.Settings.Add("LANGUAGE", culture);
                }
                else
                {
                    config.AppSettings.Settings["LANGUAGE"].Value = culture;
                }
                config.Save(ConfigurationSaveMode.Modified);
            }
            catch (Exception)
            {
                // 配置写入失败不影响本次安装
            }
        }

        private static string MainConfigPath()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "AdbTools", "AdbTools.config");
        }

        private static bool IsTraditional(string code)
        {
            return code.IndexOf("TW", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("HK", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("MO", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("Hant", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static string Get(string key)
        {
            if (_active != null && _active.Contains(key))
            {
                return _active[key] as string ?? key;
            }
            return key;
        }
    }

    internal static class L
    {
        public static string Get(string key) => InstallerLocalization.Get(key);
        public static string Format(string key, params object[] args)
        {
            string value = Get(key);
            try { return args == null || args.Length == 0 ? value : string.Format(value, args); }
            catch (FormatException) { return value; }
        }
    }
}
