using System;
using System.ComponentModel;
using System.Windows.Media;

using AdbTools.Common;
using AdbTools.Windows;

namespace AdbTools.bean
{
    public class Device : INotifyPropertyChanged
    {
        /// <summary>
        /// 品牌型号未读取到时列表显示的默认名称
        /// </summary>
        public const string UnknownName = "unknown";

        private static readonly Brush WifiBrush = CreateBrush(0x10, 0xB9, 0x81);
        private static readonly Brush UsbBrush = CreateBrush(0xF5, 0x9E, 0x0B);

        public string DeviceMark { get; set; }

        public string DeviceBrand { get; set; }

        public string DeviceModel { get; set; }

        /// <summary>
        /// 硬件序列号（ro.serialno，取不到时用 ro.boot.serialno）。
        /// 同一台手机用 USB / IP / 无线连接时相同，用于按设备去重与缓存；
        /// 读取随品牌型号一起完成，打开应用列表时可直接使用，不必再发命令。
        /// </summary>
        public string HardwareKey { get; set; }

        private int _sdkVersion;

        /// <summary>
        /// 系统 SDK 版本（ro.build.version.sdk，如 Android 7.0 为 24）。
        /// 随品牌型号一起读取，用于安装前校验 APK 的最低 SDK 要求；0 表示未取到。
        /// </summary>
        public int SdkVersion
        {
            get { return _sdkVersion; }
            set
            {
                if (_sdkVersion == value) return;
                _sdkVersion = value;
                OnPropertyChanged(nameof(SdkVersion));
                OnPropertyChanged(nameof(SdkText));
            }
        }

        /// <summary>设备卡片上的 SDK 徽标文案。</summary>
        public string SdkText
        {
            get { return _sdkVersion > 0 ? "SDK " + _sdkVersion : null; }
        }

        /// <summary>序列号是否已尝试读取过：失败时不反复查询，避免定时刷新持续发命令。</summary>
        private bool _keyQueried;

        /// <summary>设备形态是否已尝试判定过：判定不出时不再重复查询。</summary>
        private bool _kindQueried;

        private DeviceKind _kind = DeviceKind.Phone;

        /// <summary>
        /// 设备形态：手机 / 平板 / TV。首次读设备信息时随品牌型号一起判定，
        /// 判不出来的一律按手机显示，不影响其它功能。
        /// </summary>
        public DeviceKind Kind
        {
            get { return _kind; }
            private set
            {
                if (_kind == value) return;
                _kind = value;
                OnPropertyChanged(nameof(Kind));
                OnPropertyChanged(nameof(KindIconKey));
            }
        }

        /// <summary>托盘菜单里的设备图标资源键，与主界面列表共用同一套几何。</summary>
        public string KindIconKey
        {
            get
            {
                switch (_kind)
                {
                    case DeviceKind.Tablet: return "IconDeviceTablet";
                    case DeviceKind.Tv: return "IconDeviceTv";
                    default: return "IconDevicePhone";
                }
            }
        }

        public bool IsWifiConnect { get; set; }

        public string ShowDeviceName { get; set; }

        /// <summary>adb -s 参数用的、带双引号的序列号，避免序列号含空格（mDNS/TLS 设备）时命令被截断。</summary>
        public string SerialArg => Globals.QuoteSerial(DeviceMark);

        public string ConnectWay { get; set; }

        public Brush ConnectWayColor { get; set; }

        public string DeviceInfo { get; set; }

        /// <summary>
        /// 第二行（序列号）是否显示：与首行内容相同时隐藏，避免重复
        /// </summary>
        public bool DeviceMarkVisible { get; set; }


        /// <summary>
        /// 刷新设备信息（品牌、型号、硬件序列号、系统版本与设备形态缺失时才查询，
        /// 查询为异步，完成后自动更新界面）
        /// </summary>
        public void Refresh()
        {
            UpdateShow();

            bool needBrand = string.IsNullOrWhiteSpace(DeviceBrand);
            bool needModel = string.IsNullOrWhiteSpace(DeviceModel);
            // 序列号只查一次：个别设备取不到时不反复尝试，避免定时刷新持续发命令
            bool needKey = string.IsNullOrWhiteSpace(HardwareKey) && !_keyQueried;
            bool needSdk = SdkVersion <= 0;
            bool needKind = !_kindQueried;

            if (needBrand || needModel || needKey || needSdk || needKind)
            {
                QueryDeviceProps(needBrand, needModel, needKey, needSdk, needKind);
            }
        }

        /// <summary>
        /// 一次取回品牌、型号、硬件序列号、系统 SDK 与设备形态：都合并在同一条 shell 命令里，
        /// 比分开查省几次 adb 往返。输出用 @@B / @@M / @@S / @@K / @@V / @@C / @@Z / @@W 分段，
        /// 某个属性为空时也不会张冠李戴。
        /// </summary>
        private void QueryDeviceProps(bool needBrand, bool needModel, bool needKey, bool needSdk, bool needKind)
        {
            if (needKey)
            {
                _keyQueried = true;
            }
            if (needKind)
            {
                _kindQueried = true;
            }

            // 形态判定：先取系统自报的 characteristics（tv / tablet），
            // 再取 wm size 与 wm density 作为平板判定的兜底，都不额外增加 adb 往返
            string command = MainWindow.adbPath + " -s " + SerialArg
                + " shell \"echo @@B; getprop ro.product.brand; echo @@M; getprop ro.product.model"
                + "; echo @@S; getprop ro.serialno; echo @@K; getprop ro.boot.serialno"
                + "; echo @@V; getprop ro.build.version.sdk"
                + "; echo @@C; getprop ro.build.characteristics"
                + "; echo @@Z; wm size; echo @@W; wm density\"";

            CmdExecutor.ExecuteCommandAndReturnAsync(new[] { command }, result =>
            {
                // 回调已在UI线程，可直接更新；解析失败时保留原值，避免名字被清空
                DeviceProps props = new DeviceProps();
                ParseDeviceProps(result, props);

                bool changed = false;
                if (needBrand && !string.IsNullOrWhiteSpace(props.Brand))
                {
                    DeviceBrand = props.Brand;
                    changed = true;
                }
                if (needModel && !string.IsNullOrWhiteSpace(props.Model))
                {
                    DeviceModel = props.Model;
                    changed = true;
                }

                if (needKey)
                {
                    string key = PickHardwareKey(props.Serial, props.BootSerial);
                    if (key != null)
                    {
                        HardwareKey = key;
                    }
                }

                if (needSdk && props.Sdk > 0)
                {
                    SdkVersion = props.Sdk;
                }

                if (needKind)
                {
                    Kind = DetectKind(props.Characteristics, props.ScreenWidth, props.ScreenHeight, props.Density);
                    changed = true;
                }

                if (changed)
                {
                    UpdateShow();
                }
            },
            err => true, 15);
        }

        /// <summary>硬件序列号优先取 ro.serialno，其次 ro.boot.serialno；占位值与错误文本都跳过。</summary>
        private static string PickHardwareKey(string serial, string bootSerial)
        {
            if (AppDeviceKey.IsUsable(serial))
            {
                return AppDeviceKey.Normalize(serial);
            }
            if (AppDeviceKey.IsUsable(bootSerial))
            {
                return AppDeviceKey.Normalize(bootSerial);
            }
            return null;
        }

        /// <summary>一条 shell 命令取回的全部设备属性，解析结果先落在实例上再逐项采用。</summary>
        private sealed class DeviceProps
        {
            public string Brand;
            public string Model;
            public string Serial;
            public string BootSerial;
            public int Sdk;
            public string Characteristics;
            public int ScreenWidth;
            public int ScreenHeight;
            public int Density;
        }

        /// <summary>
        /// 解析 "echo @@B; getprop brand; echo @@M; getprop model; echo @@S; ..." 的输出：
        /// 跳过命令回显行，按分段标记取值，各段取最后一个有效行。
        /// </summary>
        private static void ParseDeviceProps(string result, DeviceProps props)
        {
            if (string.IsNullOrEmpty(result))
            {
                return;
            }

            string section = null;
            foreach (string raw in result.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;

                // 命令回显行里同时含 shell 与 getprop，不能当成分段标记
                if (line.IndexOf("shell", StringComparison.OrdinalIgnoreCase) >= 0
                    && line.IndexOf("getprop", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    continue;
                }

                if (line == "@@B") { section = "b"; continue; }
                if (line == "@@M") { section = "m"; continue; }
                if (line == "@@S") { section = "s"; continue; }
                if (line == "@@K") { section = "k"; continue; }
                if (line == "@@V") { section = "v"; continue; }
                if (line == "@@C") { section = "c"; continue; }
                if (line == "@@Z") { section = "z"; continue; }
                if (line == "@@W") { section = "w"; continue; }

                // 提示符行与 adb 错误信息都不是属性值
                if (line.Contains(">") || LooksLikeError(line)) continue;

                if (section == "b") props.Brand = line;
                else if (section == "m") props.Model = line;
                else if (section == "s") props.Serial = line;
                else if (section == "k") props.BootSerial = line;
                else if (section == "v")
                {
                    int value;
                    if (int.TryParse(line, out value)) props.Sdk = value;
                }
                else if (section == "c") props.Characteristics = line;
                else if (section == "z")
                {
                    // wm size 可能连打 Physical / Override 两行，取第一行物理尺寸
                    int width;
                    int height;
                    if (props.ScreenWidth == 0 && TryParseScreenSize(line, out width, out height))
                    {
                        props.ScreenWidth = width;
                        props.ScreenHeight = height;
                    }
                }
                else if (section == "w")
                {
                    if (props.Density == 0) props.Density = ParseDensity(line);
                }
            }
        }

        /// <summary>
        /// 判定设备形态：先看系统自报的 ro.build.characteristics（tv / tablet），
        /// 没有明确声明时再按最小宽度 600dp 的官方口径，用 wm size 与 wm density 区分平板和手机。
        /// 都判不出来的一律按手机处理，图标退回手机轮廓。
        /// </summary>
        private static DeviceKind DetectKind(string characteristics, int width, int height, int density)
        {
            if (HasCharacteristic(characteristics, "tv")) return DeviceKind.Tv;
            if (HasCharacteristic(characteristics, "tablet")) return DeviceKind.Tablet;

            if (width > 0 && height > 0 && density > 0)
            {
                double smallestWidthDp = Math.Min(width, height) * 160.0 / density;
                if (smallestWidthDp >= 600)
                {
                    return DeviceKind.Tablet;
                }
            }
            return DeviceKind.Phone;
        }

        /// <summary>ro.build.characteristics 是逗号分隔的标记串，按整词比较避免误命中。</summary>
        private static bool HasCharacteristic(string characteristics, string value)
        {
            if (string.IsNullOrEmpty(characteristics)) return false;

            foreach (string token in characteristics.Split(','))
            {
                if (string.Equals(token.Trim(), value, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>解析 wm size 的 "Physical size: 1080x2400" 形式。</summary>
        private static bool TryParseScreenSize(string value, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (string.IsNullOrEmpty(value)) return false;

            int colon = value.IndexOf(':');
            string text = colon >= 0 ? value.Substring(colon + 1) : value;
            string[] parts = text.Trim().Split('x');
            if (parts.Length != 2) return false;

            return int.TryParse(parts[0].Trim(), out width)
                && int.TryParse(parts[1].Trim(), out height)
                && width > 0 && height > 0;
        }

        /// <summary>解析 wm density 的 "Physical density: 420" 形式，取不到时返回 0。</summary>
        private static int ParseDensity(string value)
        {
            if (string.IsNullOrEmpty(value)) return 0;

            int colon = value.IndexOf(':');
            string text = colon >= 0 ? value.Substring(colon + 1) : value;
            int density;
            return int.TryParse(text.Trim(), out density) ? density : 0;
        }

        /// <summary>
        /// 设备掉线或未授权时，adb 会把错误写进输出（如 "adb.exe: device 'xxx' not found"），
        /// 这类文本不能当作属性值，否则设备名会变成错误信息。
        /// </summary>
        private static bool LooksLikeError(string value)
        {
            return value.IndexOf("adb.exe:", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("not found", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf("unauthorized", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void UpdateShow()
        {
            string info = $"{DeviceBrand} {DeviceModel}".Trim();
            // 品牌型号未取到时先显示默认名称，读取完成后由QueryProp回调再次刷新
            DeviceInfo = string.IsNullOrEmpty(info) ? UnknownName : info;
            // 两行内容相同时隐藏第二行，避免重复显示
            DeviceMarkVisible = !string.Equals(DeviceInfo, DeviceMark, StringComparison.Ordinal);

            ConnectWay = IsWifiConnect ? "WiFi" : "USB";
            ConnectWayColor = IsWifiConnect ? WifiBrush : UsbBrush;

            // 各部分之间用「·」连接：品牌型号 · 连接方式 (序列号)
            ShowDeviceName = DeviceMarkVisible
                ? $"{DeviceInfo} · {ConnectWay} ({DeviceMark})".Trim()
                : $"{DeviceInfo} · {ConnectWay}".Trim();
            OnPropertyChanged(string.Empty);
        }


        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged(string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        private static Brush CreateBrush(byte r, byte g, byte b)
        {
            SolidColorBrush brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }

    /// <summary>
    /// 设备形态：设备列表与托盘按它挑选手机 / 平板 / TV 图标，连接方式仍由颜色区分。
    /// </summary>
    public enum DeviceKind
    {
        /// <summary>手机，也是判定不出形态时的默认值。</summary>
        Phone,

        /// <summary>平板：系统声明 tablet，或最小宽度达到 600dp。</summary>
        Tablet,

        /// <summary>TV：系统声明 tv 的电视与 Android TV 设备。</summary>
        Tv
    }
}
