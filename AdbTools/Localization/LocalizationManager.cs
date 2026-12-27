using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows;

namespace AdbTools.Localization
{
    /// <summary>
    /// 多语言资源管理：维护简/繁/英三份 XAML 资源字典，支持运行时即时切换。
    /// XAML 使用 {DynamicResource Sxxxx} 绑定，切换语言后自动刷新；
    /// C# 通过 <see cref="Get"/> / <see cref="Format"/> 获取文案，并可订阅 <see cref="LanguageChanged"/>。
    /// </summary>
    public static class LocalizationManager
    {
        public const string Auto = "auto";
        public const string ZhCn = "zh-CN";
        public const string ZhTw = "zh-TW";
        public const string EnUs = "en-US";

        private const string DictionaryUriFormat =
            "pack://application:,,,/AdbTools;component/resource/Lang/Strings.{0}.xaml";

        private static readonly Dictionary<string, ResourceDictionary> LoadedDictionaries =
            new Dictionary<string, ResourceDictionary>(StringComparer.OrdinalIgnoreCase);

        private static ResourceDictionary _activeDictionary;

        /// <summary>用户配置中的语言选择（可能为 auto）。</summary>
        public static string LanguageCode { get; private set; } = Auto;

        /// <summary>实际生效的语言文化代码：zh-CN / zh-TW / en-US。</summary>
        public static string EffectiveCulture { get; private set; } = ZhCn;

        /// <summary>语言切换后触发（已切回 UI 线程时）。</summary>
        public static event Action LanguageChanged;

        /// <summary>支持手动选择的语言列表（显示名按当前语言派生）。</summary>
        public static readonly string[] SupportedCultures = { ZhCn, ZhTw, EnUs };

        /// <summary>启动时调用：读取配置并加载对应语言字典。</summary>
        public static void Initialize()
        {
            LanguageCode = Normalize(Common.Globals.AppSettings.LANGUAGE);
            ApplyCulture(ResolveEffectiveCulture(LanguageCode));
        }

        /// <summary>
        /// 切换语言并写入用户配置。code 为 auto 时跟随系统语言。
        /// 返回是否成功切换。
        /// </summary>
        public static bool SetLanguage(string code)
        {
            string normalized = Normalize(code);
            string culture = ResolveEffectiveCulture(normalized);

            try
            {
                Common.Globals.AppSettings.LANGUAGE = normalized;
            }
            catch (Exception)
            {
                // 配置写入失败时仍允许本次会话内切换
            }

            LanguageCode = normalized;
            ApplyCulture(culture);
            return true;
        }

        /// <summary>取当前语言的文案；缺失时回退简体中文，再缺失时返回 key 本身。</summary>
        public static string Get(string key)
        {
            if (string.IsNullOrEmpty(key)) return string.Empty;

            ResourceDictionary dict = _activeDictionary;
            if (dict != null && dict.Contains(key))
            {
                return dict[key] as string ?? key;
            }

            ResourceDictionary fallback = GetDictionary(ZhCn);
            if (fallback != null && fallback.Contains(key))
            {
                return fallback[key] as string ?? key;
            }

            return key;
        }

        /// <summary>取文案并做 string.Format 格式化。</summary>
        public static string Format(string key, params object[] args)
        {
            string value = Get(key);
            try
            {
                return args == null || args.Length == 0 ? value : string.Format(value, args);
            }
            catch (FormatException)
            {
                return value;
            }
        }

        private static string Normalize(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return Auto;
            if (string.Equals(code, Auto, StringComparison.OrdinalIgnoreCase)) return Auto;
            if (code.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            {
                return IsTraditional(code) ? ZhTw : ZhCn;
            }
            return EnUs;
        }

        private static bool IsTraditional(string code)
        {
            if (string.IsNullOrEmpty(code)) return false;
            return code.IndexOf("TW", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("HK", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("MO", StringComparison.OrdinalIgnoreCase) >= 0
                || code.IndexOf("Hant", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string ResolveEffectiveCulture(string code)
        {
            if (!string.Equals(code, Auto, StringComparison.OrdinalIgnoreCase))
            {
                return code;
            }

            CultureInfo ui = CultureInfo.CurrentUICulture;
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
            return ZhCn;
        }

        private static void ApplyCulture(string culture)
        {
            EffectiveCulture = culture;

            Application app = Application.Current;
            if (app != null)
            {
                ResourceDictionary dict = GetDictionary(culture);
                if (dict != null)
                {
                    if (_activeDictionary != null && app.Resources.MergedDictionaries.Contains(_activeDictionary))
                    {
                        app.Resources.MergedDictionaries.Remove(_activeDictionary);
                    }
                    app.Resources.MergedDictionaries.Add(dict);
                    _activeDictionary = dict;
                }

                // 只改 UI 文化（供资源查找与系统控件），保持 CurrentCulture 不变，
                // 避免影响 adb 输出解析、日志与数值格式化等既有逻辑。
                try
                {
                    CultureInfo ci = new CultureInfo(culture);
                    Thread.CurrentThread.CurrentUICulture = ci;
                    CultureInfo.DefaultThreadCurrentUICulture = ci;
                }
                catch (CultureNotFoundException)
                {
                }
            }

            Action handler = LanguageChanged;
            if (handler != null)
            {
                try { handler(); } catch (Exception) { }
            }
        }

        private static ResourceDictionary GetDictionary(string culture)
        {
            ResourceDictionary cached;
            if (LoadedDictionaries.TryGetValue(culture, out cached))
            {
                return cached;
            }

            try
            {
                var dict = new ResourceDictionary
                {
                    Source = new Uri(string.Format(DictionaryUriFormat, culture), UriKind.Absolute)
                };
                LoadedDictionaries[culture] = dict;
                return dict;
            }
            catch (Exception ex)
            {
                AppLog.Write("加载语言资源失败[{0}]：{1}", culture, ex.Message);
                return null;
            }
        }
    }

}

namespace AdbTools
{
    /// <summary>多语言文案快捷入口：全项目 C# 代码可直接用 L.Get / L.Format。</summary>
    internal static class L
    {
        public static string Get(string key) => Localization.LocalizationManager.Get(key);
        public static string Format(string key, params object[] args) =>
            Localization.LocalizationManager.Format(key, args);

        /// <summary>设备数量单位：中文不区分单复数，英文按数量取 device / devices。</summary>
        public static string DeviceUnit(int count) =>
            Get(count > 1 ? "S2609" : "S0828");
    }
}
