using System;
using System.Configuration;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace AdbToolsInstaller
{
    /// <summary>
    /// 安装器/卸载器本地化：支持跟随系统及界面内即时切换简/繁/英，并与主程序共用
    /// %APPDATA%\AdbTools\AdbTools.config 中的 LANGUAGE 配置。
    /// 两个程序集共享同一份 XAML 资源字典（相对 pack URI）。
    /// </summary>
    internal static class InstallerLocalization
    {
        [DllImport("kernel32.dll")]
        private static extern int GetUserDefaultUILanguage();

        internal const string Auto = "auto";
        internal const string ZhCn = "zh-CN";
        internal const string ZhTw = "zh-TW";
        internal const string EnUs = "en-US";

        private static ResourceDictionary _active;

        /// <summary>用户选择的语言项，可能是 auto，与主程序 LANGUAGE 配置一致。</summary>
        internal static string SelectedLanguage { get; private set; } = Auto;

        /// <summary>当前实际生效的语言代码：zh-CN / zh-TW / en-US。</summary>
        internal static string Language { get; private set; } = ZhCn;

        /// <summary>语言切换后触发，供窗口刷新 C# 动态文案。</summary>
        internal static event Action Changed;

        /// <summary>启动时读取主程序配置中的 LANGUAGE；未设置时默认跟随系统。</summary>
        internal static void Initialize()
        {
            SetLanguage(ReadConfiguredLanguage());
        }

        /// <summary>
        /// 立即切换界面语言并刷新动态资源。code 可以是 auto、具体语言代码或系统文化名；
        /// auto 按当前系统 UI 文化解析出简 / 繁 / 英，与主程序 LocalizationManager 一致。
        /// </summary>
        internal static bool SetLanguage(string code)
        {
            string selection = Normalize(code);
            string culture = ResolveEffectiveCulture(selection);
            SelectedLanguage = selection;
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
        /// 读取主程序配置中的 LANGUAGE 项，返回 auto 或具体语言代码；
        /// 文件不存在、键缺失或值无法识别时返回 auto，与主程序默认值一致。
        /// </summary>
        internal static string ReadConfiguredLanguage()
        {
            try
            {
                string path = MainConfigPath();
                if (!File.Exists(path)) return Auto;

                Configuration config = ConfigurationManager.OpenMappedExeConfiguration(
                    new ExeConfigurationFileMap { ExeConfigFilename = path }, ConfigurationUserLevel.None);
                return Normalize(config.AppSettings.Settings["LANGUAGE"]?.Value);
            }
            catch (Exception)
            {
                return Auto;
            }
        }

        /// <summary>安装完成后把用户选择的语言项写入主程序配置，auto 同样保存（保留其它配置项）。</summary>
        internal static void WriteToMainAppConfig(string selection, string installPath = null)
        {
            string language = Normalize(selection);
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
                    config.AppSettings.Settings.Add("LANGUAGE", language);
                }
                else
                {
                    config.AppSettings.Settings["LANGUAGE"].Value = language;
                }
                config.Save(ConfigurationSaveMode.Modified);
            }
            catch (Exception)
            {
                // 配置写入失败不影响本次安装
            }
        }

        private static string Normalize(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return Auto;
            string value = code.Trim();
            if (string.Equals(value, Auto, StringComparison.OrdinalIgnoreCase)) return Auto;
            if (value.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            {
                return IsTraditional(value) ? ZhTw : ZhCn;
            }
            if (value.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            {
                return EnUs;
            }
            return Auto;
        }

        /// <summary>auto 时按系统 UI 语言解析出具体语言，英文与繁体优先，无法识别时回退简体中文。</summary>
        private static string ResolveEffectiveCulture(string selection)
        {
            if (!string.Equals(selection, Auto, StringComparison.OrdinalIgnoreCase)) return selection;

            string culture = ResolveFromCulture(CultureInfo.CurrentUICulture)
                ?? ResolveFromCulture(CultureInfo.InstalledUICulture);

            if (culture != null) return culture;

            try
            {
                culture = ResolveFromCulture(new CultureInfo(GetUserDefaultUILanguage()));
                if (culture != null) return culture;
            }
            catch (ArgumentException) { }

            return ZhCn;
        }

        private static string ResolveFromCulture(CultureInfo ui)
        {
            while (ui != null && !string.Equals(ui.Name, string.Empty, StringComparison.Ordinal))
            {
                if (ui.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
                {
                    return IsTraditional(ui.Name) ? ZhTw : ZhCn;
                }
                if (ui.Name.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                {
                    return EnUs;
                }
                ui = ui.Parent;
            }
            return null;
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
                || code.IndexOf("Hant", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("CHT", StringComparison.OrdinalIgnoreCase) >= 0;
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
