using AdbTools.Common;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace AdbTools.Windows
{
    /// <summary>
    /// 一次读取的设备状态快照：系统版本、电池、存储、内存、处理器、网络与屏幕参数。
    /// 全部来自只读命令，不申请 root。
    /// </summary>
    public sealed class DeviceInfoSnapshot
    {
        public string Brand { get; set; }
        public string Model { get; set; }
        public string Manufacturer { get; set; }
        public string AndroidVersion { get; set; }
        public string SdkVersion { get; set; }
        public string SecurityPatch { get; set; }
        public string Abi { get; set; }
        public string Serial { get; set; }
        public string BuildId { get; set; }
        public string Uptime { get; set; }

        /// <summary>当前前台 Activity（包名/类名）。</summary>
        public string ForegroundActivity { get; set; }

        public string BatteryLevel { get; set; }
        public string BatteryStatus { get; set; }
        public string BatteryPower { get; set; }
        public string BatteryTemperature { get; set; }
        public string BatteryVoltage { get; set; }
        public string BatteryHealth { get; set; }

        /// <summary>电池健康度（当前满电容量 / 设计容量），设备不给设计容量时为空。</summary>
        public string BatteryHealthPercent { get; set; }

        /// <summary>当前满电容量，形如「2946 mAh」；来自 sysfs，拿不到时用充电计数估算。</summary>
        public string BatteryCapacity { get; set; }

        /// <summary>满电容量是否为「充电计数 ÷ 电量百分比」估算出来的。</summary>
        public bool BatteryCapacityEstimated { get; set; }

        /// <summary>设计容量，形如「2940 mAh」；设备未提供时为空。</summary>
        public string BatteryDesign { get; set; }

        /// <summary>
        /// 电量计上报的容量是否可疑：设计容量比满电容量少一个数量级时置位，
        /// 说明固件里的电池 profile 写错了，上报容量可能明显小于实际容量。
        /// </summary>
        public bool BatteryCapacitySuspect { get; set; }

        public string StorageTotal { get; set; }
        public string StorageFree { get; set; }
        public string StorageUsed { get; set; }
        public string StoragePercent { get; set; }

        public string MemoryTotal { get; set; }
        public string MemoryFree { get; set; }
        public string MemoryPercent { get; set; }

        public string CpuCores { get; set; }
        public string CpuModel { get; set; }

        /// <summary>CPU 使用率，形如「12%」；两次 /proc/stat 采样差值算出。</summary>
        public string CpuUsage { get; set; }

        /// <summary>各硬件温度，按 CPU / GPU / 内存 / SoC 等标签整理，取同类传感器最高值。</summary>
        public List<TempReading> Temperatures { get; set; } = new List<TempReading>();

        /// <summary>一条硬件温度读数。</summary>
        public sealed class TempReading
        {
            public string Label { get; set; }
            public string Value { get; set; }
        }

        public string NetworkInterface { get; set; }
        public string IpAddress { get; set; }

        public string ScreenSize { get; set; }
        public string ScreenDensity { get; set; }
        public string Brightness { get; set; }
        public string ScreenTimeout { get; set; }
        public string AutoRotate { get; set; }

        /// <summary>
        /// 拼出读取全部信息的单条 shell 命令：
        /// 取值项用独立标记，避免某个属性为空时后续取值错位；多行输出集中在 BAT/MEM/DISK/CPU/IP/WM/THERM 段落里。
        /// 慢项（温度）排在最后，功率低的设备上能让前面的字段先返回。
        /// </summary>
        public static string BuildCommand(string adbPath, string serialArg)
        {
            const string script =
                "echo @@B; getprop ro.product.brand"
                + "; echo @@D; getprop ro.product.model"
                + "; echo @@N; getprop ro.product.manufacturer"
                + "; echo @@R; getprop ro.build.version.release"
                + "; echo @@S; getprop ro.build.version.sdk"
                + "; echo @@P; getprop ro.build.version.security_patch"
                + "; echo @@A; getprop ro.product.cpu.abi"
                + "; echo @@I; getprop ro.serialno"
                + "; echo @@U; getprop ro.build.display.id"
                + "; echo @@T; cat /proc/uptime"
                + "; echo @@BR; settings get system screen_brightness"
                + "; echo @@BM; settings get system screen_brightness_mode"
                + "; echo @@TO; settings get system screen_off_timeout"
                + "; echo @@AR; settings get system accelerometer_rotation"
                // 不用 grep -m 1：grep 提前退出会让 dumpsys 写管道时收到 SIGPIPE（Broken pipe），
                //  stderr 被当成读取失败；过滤出全部匹配行后由 ParseForeground 取第一条即可。
                + "; echo @@ACT; dumpsys activity activities | grep mResumedActivity"
                + "; echo @@BAT; dumpsys battery"
                + "; echo @@BATF; cat /sys/class/power_supply/battery/charge_full 2>/dev/null"
                + " || cat /sys/class/power_supply/bms/charge_full 2>/dev/null"
                + "; echo @@BATD; cat /sys/class/power_supply/battery/charge_full_design 2>/dev/null"
                + " || cat /sys/class/power_supply/bms/charge_full_design 2>/dev/null"
                + "; echo @@MEM; cat /proc/meminfo"
                + "; echo @@DISK; df -k /data"
                + "; echo @@CPU; cat /proc/cpuinfo"
                // 采样间隔 0.15 秒：够 jiffies（10ms）分辨出占用比例，又省掉一半固定等待
                + "; echo @@CPUSTAT; head -1 /proc/stat; sleep 0.15; head -1 /proc/stat"
                + "; echo @@IP; ip -f inet addr show"
                + "; echo @@WM; wm size; wm density"
                // 温度放最后：thermal_zone 多的设备这一项最慢，不能拖住前面的字段。
                // 用一次 grep 批量读全部 zone，别在 for 循环里对每个 zone 起两次子 shell
                // （94 个 zone 的循环要 2.4 秒，批量读只要约 0.1 秒）。
                + "; echo @@THERM; grep -H . /sys/class/thermal/thermal_zone*/type /sys/class/thermal/thermal_zone*/temp 2>/dev/null"
                // 普通 shell 读不到 sysfs 时（部分机型限制权限）退回 dumpsys thermalservice；
                // 不用 { } 分组，cmd 转发参数时会破坏大括号
                + "; [ -r /sys/class/thermal/thermal_zone0/temp ] || echo @@THS"
                + "; [ -r /sys/class/thermal/thermal_zone0/temp ] || dumpsys thermalservice";

            return adbPath + " -s " + serialArg + " shell \"" + script + "\"";
        }

        /// <summary>解析上面那条命令的输出；缺项保持 null，界面显示「未知」。</summary>
        public static DeviceInfoSnapshot Parse(string output)
        {
            // 与流式解析共用同一套段落处理，避免两条路径各写一份、改一边忘一边
            LiveParser live = new LiveParser();
            live.Feed(output);
            live.Finish();
            return live.Value;
        }

        /// <summary>
        /// 增量解析器：边收命令输出边更新快照，每收完一个段落（@@XXX 到下一个标记之间）就回传段落名，
        /// 窗口据此一段一段把卡片填出来，不必等整条命令跑完。
        /// </summary>
        public sealed class LiveParser
        {
            private readonly DeviceInfoSnapshot _value = new DeviceInfoSnapshot();
            private readonly Dictionary<string, string> _simple = new Dictionary<string, string>(StringComparer.Ordinal);
            private readonly Dictionary<string, StringBuilder> _multi = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);

            /// <summary>还没遇到换行的半行内容，分段回调可能随机切断一行。</summary>
            private readonly StringBuilder _pendingLine = new StringBuilder();

            private string _section;

            /// <summary>当前累积到的快照，未到达的字段保持 null。</summary>
            public DeviceInfoSnapshot Value
            {
                get { return _value; }
            }

            /// <summary>喂入一段输出，返回这段里刚收完的段落名（按收完顺序）。</summary>
            public List<string> Feed(string chunk)
            {
                List<string> completed = new List<string>();
                if (string.IsNullOrEmpty(chunk))
                {
                    return completed;
                }

                int start = 0;
                for (int i = 0; i < chunk.Length; i++)
                {
                    if (chunk[i] != '\n')
                    {
                        continue;
                    }

                    _pendingLine.Append(chunk, start, i - start);
                    string line = _pendingLine.ToString();
                    _pendingLine.Clear();
                    start = i + 1;
                    HandleLine(line.TrimEnd('\r'), completed);
                }

                if (start < chunk.Length)
                {
                    _pendingLine.Append(chunk, start, chunk.Length - start);
                }

                return completed;
            }

            /// <summary>命令结束：把最后一段也收掉，返回它的段落名。</summary>
            public List<string> Finish()
            {
                List<string> completed = new List<string>();

                // 最后一行可能没有换行结尾
                if (_pendingLine.Length > 0)
                {
                    string line = _pendingLine.ToString();
                    _pendingLine.Clear();
                    HandleLine(line.TrimEnd('\r'), completed);
                }

                CompleteSection(completed);
                return completed;
            }

            private void HandleLine(string raw, List<string> completed)
            {
                string line = raw.TrimEnd();
                if (line.Length == 0)
                {
                    return;
                }

                if (line.StartsWith("@@", StringComparison.Ordinal))
                {
                    // 命令回显行里含 shell 与多个标记，不能当成分段标记
                    if (line.IndexOf("shell", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return;
                    }

                    // 见到新标记说明上一段收完了
                    CompleteSection(completed);

                    string section = line.Substring(2).Trim();
                    _section = section;
                    if (!IsValueSection(section) && !_multi.ContainsKey(section))
                    {
                        _multi[section] = new StringBuilder();
                    }
                    return;
                }

                if (_section == null)
                {
                    return;
                }

                if (IsValueSection(_section))
                {
                    _simple[_section] = line.Trim();
                    return;
                }

                StringBuilder buffer;
                if (_multi.TryGetValue(_section, out buffer))
                {
                    buffer.AppendLine(line);
                }
            }

            private void CompleteSection(List<string> completed)
            {
                if (_section == null)
                {
                    return;
                }

                string section = _section;
                _section = null;
                ApplySection(_value, section, _simple, _multi);
                completed.Add(section);
            }
        }

        /// <summary>把某一个段落的数据落到快照上；重复调用是安全的（用于补齐后到的依赖项）。</summary>
        private static void ApplySection(DeviceInfoSnapshot value, string section,
            Dictionary<string, string> simple, Dictionary<string, StringBuilder> multi)
        {
            switch (section)
            {
                case "B":
                    value.Brand = Get(simple, "B");
                    break;
                case "D":
                    value.Model = Get(simple, "D");
                    break;
                case "N":
                    value.Manufacturer = Get(simple, "N");
                    break;
                case "R":
                    value.AndroidVersion = Get(simple, "R");
                    break;
                case "S":
                    value.SdkVersion = Get(simple, "S");
                    break;
                case "P":
                    value.SecurityPatch = Get(simple, "P");
                    break;
                case "A":
                    value.Abi = Get(simple, "A");
                    break;
                case "I":
                    value.Serial = Get(simple, "I");
                    break;
                case "U":
                    value.BuildId = Get(simple, "U");
                    break;
                case "T":
                    value.Uptime = FormatUptime(Get(simple, "T"));
                    break;
                case "BR":
                case "BM":
                    value.Brightness = FormatBrightness(Get(simple, "BR"), Get(simple, "BM"));
                    break;
                case "TO":
                    value.ScreenTimeout = FormatTimeout(Get(simple, "TO"));
                    break;
                case "AR":
                    value.AutoRotate = FormatToggle(Get(simple, "AR"), "已开启", "已锁定");
                    break;
                case "ACT":
                    value.ForegroundActivity = ParseForeground(Text(multi, "ACT"));
                    break;
                case "BAT":
                case "BATF":
                case "BATD":
                    // 健康度要等 BATF/BATD 到了才能算，三个段落都走同一次解析
                    ParseBattery(value, Text(multi, "BAT"), Get(simple, "BATF"), Get(simple, "BATD"));
                    break;
                case "MEM":
                    ParseMemory(value, Text(multi, "MEM"));
                    break;
                case "DISK":
                    ParseStorage(value, Text(multi, "DISK"));
                    break;
                case "CPU":
                    ParseCpu(value, Text(multi, "CPU"));
                    break;
                case "CPUSTAT":
                    ParseCpuUsage(value, Text(multi, "CPUSTAT"));
                    break;
                case "THERM":
                case "THS":
                    ParseThermal(value, Text(multi, "THERM"), Text(multi, "THS"));
                    break;
                case "IP":
                    ParseNetwork(value, Text(multi, "IP"));
                    break;
                case "WM":
                    ParseDisplay(value, Text(multi, "WM"));
                    break;
            }
        }

        /// <summary>取值型分段：内容只有一行。</summary>
        private static bool IsValueSection(string section)
        {
            switch (section)
            {
                case "B":
                case "D":
                case "N":
                case "R":
                case "S":
                case "P":
                case "A":
                case "I":
                case "U":
                case "T":
                case "BR":
                case "BM":
                case "TO":
                case "AR":
                case "BATF":
                case "BATD":
                    return true;
                default:
                    return false;
            }
        }

        private static string Get(Dictionary<string, string> values, string key)
        {
            string text;
            if (!values.TryGetValue(key, out text) || string.IsNullOrWhiteSpace(text))
            {
                return null;
            }
            if (text.Equals("unknown", StringComparison.OrdinalIgnoreCase) || text.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            return text;
        }

        private static string Text(Dictionary<string, StringBuilder> values, string key)
        {
            StringBuilder buffer;
            return values.TryGetValue(key, out buffer) ? buffer.ToString() : string.Empty;
        }

        /// <summary>
        /// 从 mResumedActivity 行里取出「包名/类名」：
        /// 形如 <c>mResumedActivity: ActivityRecord{8f8f u0 com.tencent.mm/.ui.LauncherUI t123}</c>，
        /// 取第一个含斜杠与点的 token，并去掉结尾的大括号。
        /// </summary>
        private static string ParseForeground(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;

            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line.IndexOf("mResumedActivity", StringComparison.Ordinal) < 0) continue;

                foreach (string token in line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (token.IndexOf('/') < 0 || token.IndexOf('.') < 0) continue;
                    if (token.StartsWith("ActivityRecord", StringComparison.Ordinal)) continue;

                    return token.TrimEnd('}');
                }
            }
            return null;
        }

        private static void ParseBattery(DeviceInfoSnapshot value, string text, string chargeFullText, string chargeDesignText)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            int level = -1;
            int scale = 100;
            string status = null;
            string health = null;
            string voltage = null;
            string temperature = null;
            long counter = 0;
            bool ac = false, usb = false, wireless = false;

            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                string key = line.Substring(0, colon).Trim();
                string item = line.Substring(colon + 1).Trim();

                switch (key)
                {
                    case "level": int.TryParse(item, out level); break;
                    case "scale": int.TryParse(item, out scale); break;
                    case "status": status = item; break;
                    case "health": health = item; break;
                    case "voltage": voltage = item; break;
                    case "temperature": temperature = item; break;
                    case "Charge counter": long.TryParse(item, out counter); break;
                    case "AC powered": ac = item.Equals("true", StringComparison.OrdinalIgnoreCase); break;
                    case "USB powered": usb = item.Equals("true", StringComparison.OrdinalIgnoreCase); break;
                    case "Wireless powered": wireless = item.Equals("true", StringComparison.OrdinalIgnoreCase); break;
                }
            }

            if (level >= 0)
            {
                int percent = scale > 0 ? level * 100 / scale : level;
                value.BatteryLevel = percent.ToString(CultureInfo.InvariantCulture) + "%";
            }

            value.BatteryStatus = DescribeBatteryStatus(status);
            value.BatteryHealth = DescribeBatteryHealth(health);

            List<string> powers = new List<string>();
            if (usb) powers.Add("USB");
            if (ac) powers.Add("电源适配器");
            if (wireless) powers.Add("无线充电");
            value.BatteryPower = powers.Count == 0 ? "未接电源" : string.Join(" + ", powers) + " 供电";

            int millivolts;
            if (int.TryParse(voltage, out millivolts) && millivolts > 0)
            {
                value.BatteryVoltage = (millivolts / 1000.0).ToString("0.00", CultureInfo.InvariantCulture) + " V";
            }

            int tenths;
            if (int.TryParse(temperature, out tenths))
            {
                value.BatteryTemperature = (tenths / 10.0).ToString("0.0", CultureInfo.InvariantCulture) + " ℃";
            }

            long full = ParseMicro(chargeFullText);
            long designRaw = ParseMicro(chargeDesignText);
            long design = NormalizeDesign(designRaw);

            bool estimated;
            value.BatteryCapacity = DescribeCapacity(full, counter, level, scale, out estimated);
            value.BatteryCapacityEstimated = estimated;
            value.BatteryDesign = FormatMilliAmpHours(design / 1000);
            value.BatteryCapacitySuspect = designRaw > 0 && designRaw < MinPlausibleDesignMicro;
            value.BatteryHealthPercent = DescribeHealthPercent(full, design);
        }

        /// <summary>设计容量低于该值（µAh，即 500 mAh）视为固件少打了一个数量级。</summary>
        private const long MinPlausibleDesignMicro = 500000;

        /// <summary>
        /// 少数机型把设计容量少打了一个数量级（实测 294000 µAh ≈ 294 mAh，现实中不存在这种电池），
        /// 低于 500 mAh 时按 ×10 修正，避免算出 1000% 的健康度。
        /// </summary>
        private static long NormalizeDesign(long designMicro)
        {
            if (designMicro <= 0)
            {
                return 0;
            }

            return designMicro < MinPlausibleDesignMicro ? designMicro * 10 : designMicro;
        }

        /// <summary>
        /// 满电容量：sysfs 的 charge_full 单位是 µAh；读不到（SELinux 拦截）时
        /// 用「充电计数 ÷ 电量百分比」估算，并用 estimated 标记，界面上显示成「估算」标签。
        /// </summary>
        private static string DescribeCapacity(long fullMicro, long counter, int level, int scale, out bool estimated)
        {
            estimated = false;

            if (fullMicro > 0)
            {
                return FormatMilliAmpHours(fullMicro / 1000);
            }

            if (counter > 0 && level > 0)
            {
                long full = (long)Math.Round(counter * (double)Math.Max(1, scale) / level);
                if (full > 0)
                {
                    estimated = true;
                    return FormatMilliAmpHours(full / 1000);
                }
            }

            return null;
        }

        private static string FormatMilliAmpHours(long milliampHours)
        {
            return milliampHours > 0
                ? milliampHours.ToString(CultureInfo.InvariantCulture) + " mAh"
                : null;
        }

        /// <summary>
        /// 健康度 = 当前满电容量 / 设计容量。
        /// 只认 50% ~ 130% 这个区间：有的机型 charge_full_design 差一个数量级
        /// （实测 2946000 / 294000 会算出 1002%），这种明显不可信的值直接不显示。
        /// </summary>
        private static string DescribeHealthPercent(long full, long design)
        {
            if (full <= 0 || design <= 0)
            {
                return null;
            }

            double percent = full * 100.0 / design;
            if (percent < 50 || percent > 130)
            {
                return null;
            }

            return Math.Round(percent).ToString("0", CultureInfo.InvariantCulture) + "%";
        }

        private static long ParseMicro(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return 0;
            }

            long value;
            return long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value > 0
                ? value
                : 0;
        }

        private static string DescribeBatteryStatus(string status)
        {
            switch ((status ?? string.Empty).Trim())
            {
                case "1": return "未知";
                case "2": return "充电中";
                case "3": return "放电中";
                case "4": return "未充电";
                case "5": return "已充满";
                default: return null;
            }
        }

        private static string DescribeBatteryHealth(string health)
        {
            switch ((health ?? string.Empty).Trim())
            {
                case "1": return "未知";
                case "2": return "良好";
                case "3": return "过热";
                case "4": return "损坏";
                case "5": return "过压";
                case "6": return "故障";
                case "7": return "过冷";
                default: return null;
            }
        }

        private static void ParseMemory(DeviceInfoSnapshot value, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            long total = 0, free = 0, available = 0;
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                string key = line.Substring(0, colon).Trim();
                string rest = line.Substring(colon + 1).Trim();
                string[] parts = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                long kilobytes;
                if (parts.Length == 0 || !long.TryParse(parts[0], out kilobytes))
                {
                    continue;
                }

                switch (key)
                {
                    case "MemTotal": total = kilobytes; break;
                    case "MemFree": free = kilobytes; break;
                    case "MemAvailable": available = kilobytes; break;
                }
            }

            if (total <= 0)
            {
                return;
            }

            // 老内核没有 MemAvailable，用 MemFree 兜底
            long usable = available > 0 ? available : free;
            value.MemoryTotal = FormatSize(total * 1024);
            value.MemoryFree = FormatSize(usable * 1024) + " 可用";
            value.MemoryPercent = ((total - usable) * 100 / total).ToString(CultureInfo.InvariantCulture) + "%";
        }

        private static void ParseStorage(DeviceInfoSnapshot value, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            // df -k 输出：Filesystem 1K-blocks Used Available Use% Mounted on
            string[] lines = text.Split('\n');
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string line = lines[i].Trim();
                if (!line.StartsWith("/", StringComparison.Ordinal))
                {
                    continue;
                }

                string[] parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                long total, used, free;
                if (parts.Length < 4
                    || !long.TryParse(parts[1], out total)
                    || !long.TryParse(parts[2], out used)
                    || !long.TryParse(parts[3], out free)
                    || total <= 0)
                {
                    continue;
                }

                value.StorageTotal = FormatSize(total * 1024);
                value.StorageFree = FormatSize(free * 1024) + " 可用";
                value.StorageUsed = FormatSize(used * 1024) + " 已用";
                value.StoragePercent = (used * 100 / total).ToString(CultureInfo.InvariantCulture) + "%";
                return;
            }
        }

        private static void ParseCpu(DeviceInfoSnapshot value, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            int cores = 0;
            string hardware = null;
            string model = null;

            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("processor", StringComparison.OrdinalIgnoreCase))
                {
                    cores++;
                    continue;
                }

                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                string key = line.Substring(0, colon).Trim();
                string item = line.Substring(colon + 1).Trim();
                if (item.Length == 0)
                {
                    continue;
                }

                if (key.Equals("Hardware", StringComparison.OrdinalIgnoreCase))
                {
                    hardware = item;
                }
                else if (key.Equals("model name", StringComparison.OrdinalIgnoreCase))
                {
                    model = item;
                }
            }

            value.CpuCores = cores > 0 ? cores + " 核" : null;
            value.CpuModel = model ?? hardware;
        }

        /// <summary>
        /// CPU 使用率：取 /proc/stat 聚合行（cpu + user/nice/system/idle/iowait/...）两次采样，
        /// 用差值算「非空闲占比」。只采到一次（sleep 不支持等）就不显示。
        /// </summary>
        private static void ParseCpuUsage(DeviceInfoSnapshot value, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            List<long[]> samples = new List<long[]>();
            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                // 只要聚合行「cpu  xxx」，cpu0 / cpu1 这些分行跳过
                if (line.Length < 5 || !line.StartsWith("cpu", StringComparison.Ordinal) || line[3] != ' ')
                {
                    continue;
                }

                string[] parts = line.Substring(3).Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 4)
                {
                    continue;
                }

                long[] fields = new long[parts.Length];
                bool parsed = true;
                for (int i = 0; i < parts.Length; i++)
                {
                    if (!long.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out fields[i]))
                    {
                        parsed = false;
                        break;
                    }
                }

                if (parsed)
                {
                    samples.Add(fields);
                }
            }

            if (samples.Count < 2)
            {
                return;
            }

            long[] before = samples[0];
            long[] after = samples[1];
            int count = Math.Min(before.Length, after.Length);

            long totalDelta = 0;
            long idleDelta = 0;
            for (int i = 0; i < count; i++)
            {
                long delta = after[i] - before[i];
                if (delta < 0)
                {
                    continue;
                }

                totalDelta += delta;
                // 第 4、5 个字段分别是 idle 和 iowait，都算空闲
                if (i == 3 || i == 4)
                {
                    idleDelta += delta;
                }
            }

            if (totalDelta <= 0)
            {
                return;
            }

            double busy = (totalDelta - idleDelta) * 100.0 / totalDelta;
            busy = Math.Max(0, Math.Min(100, busy));
            value.CpuUsage = Math.Round(busy).ToString("0", CultureInfo.InvariantCulture) + "%";
        }

        /// <summary>
        /// 硬件温度：优先读 /sys/class/thermal/thermal_zone*（按名称归类到 CPU / GPU / 内存 / SoC，
        /// 同类取最高值），读不到时退回 dumpsys thermalservice。
        /// </summary>
        private static void ParseThermal(DeviceInfoSnapshot value, string zoneText, string serviceText)
        {
            value.Temperatures.Clear();

            // 标签 → 同类传感器的最高温度，顺序按标签首次出现的先后保留
            List<string> order = new List<string>();
            Dictionary<string, double> peaks = new Dictionary<string, double>(StringComparer.Ordinal);

            ParseThermalZones(zoneText, order, peaks);
            if (peaks.Count == 0)
            {
                ParseThermalService(serviceText, order, peaks);
            }

            foreach (string label in order)
            {
                value.Temperatures.Add(new TempReading
                {
                    Label = label,
                    Value = FormatTemp(peaks[label])
                });
            }
        }

        /// <summary>
        /// 解析 <c>grep -H . thermal_zone*/type thermal_zone*/temp</c> 的输出，形如
        /// <c>/sys/class/thermal/thermal_zone0/temp:32400</c>，按 zone 路径把 type 和 temp 配起来。
        /// </summary>
        private static void ParseThermalZones(string text, List<string> order, Dictionary<string, double> peaks)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            // zone 路径 → 文件内容；两轮读取按 zone 顺序配对（grep 先输出全部 type，再输出全部 temp）
            Dictionary<string, string> types = new Dictionary<string, string>(StringComparer.Ordinal);
            Dictionary<string, string> temps = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                string path = line.Substring(0, colon);
                string content = line.Substring(colon + 1).Trim();
                if (path.EndsWith("/type", StringComparison.Ordinal))
                {
                    types[path] = content;
                }
                else if (path.EndsWith("/temp", StringComparison.Ordinal))
                {
                    temps[path] = content;
                }
            }

            foreach (KeyValuePair<string, string> pair in types)
            {
                if (string.IsNullOrWhiteSpace(pair.Value))
                {
                    continue;
                }

                string tempPath = pair.Key.Substring(0, pair.Key.Length - "/type".Length) + "/temp";
                string tempText;
                double celsius;
                if (!temps.TryGetValue(tempPath, out tempText) || !TryCelsius(tempText, out celsius))
                {
                    continue;
                }

                AddPeak(order, peaks, ThermalLabel(pair.Value.ToLowerInvariant()), celsius);
            }
        }

        /// <summary>
        /// 兜底解析 dumpsys thermalservice，取 HAL 段形如
        /// <c>Temperature{mValue=26.111, mType=0, mName=CPU, mStatus=0}</c> 的实时温度。
        /// </summary>
        private static void ParseThermalService(string text, List<string> order, Dictionary<string, double> peaks)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            // 优先「Current temperatures from HAL」；没有这段再退回缓存值
            int start = text.IndexOf("Current temperatures from HAL", StringComparison.Ordinal);
            if (start < 0)
            {
                start = text.IndexOf("Cached temperatures", StringComparison.Ordinal);
            }
            if (start < 0)
            {
                return;
            }

            foreach (string raw in text.Substring(start).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int nameAt = raw.IndexOf("mName=", StringComparison.Ordinal);
                int valueAt = raw.IndexOf("mValue=", StringComparison.Ordinal);
                if (nameAt < 0 || valueAt < 0)
                {
                    continue;
                }

                string name = Field(raw, nameAt + "mName=".Length);
                string rawValue = Field(raw, valueAt + "mValue=".Length);

                double celsius;
                if (string.IsNullOrEmpty(name) || !TryCelsius(rawValue, out celsius))
                {
                    continue;
                }

                AddPeak(order, peaks, ThermalServiceLabel(name.ToUpperInvariant()), celsius);
            }
        }

        /// <summary>取等号后面到下一个逗号（或右大括号）之间的内容。</summary>
        private static string Field(string line, int start)
        {
            int end = line.IndexOf(',', start);
            if (end < 0)
            {
                end = line.Length;
            }

            return line.Substring(start, end - start).Trim().TrimEnd('}');
        }

        /// <summary>记录一个温度：同一标签只留最高值，标签首次出现时记下顺序。</summary>
        private static void AddPeak(List<string> order, Dictionary<string, double> peaks, string label, double celsius)
        {
            if (label == null)
            {
                return;
            }

            double peak;
            if (peaks.TryGetValue(label, out peak))
            {
                peaks[label] = Math.Max(peak, celsius);
            }
            else
            {
                order.Add(label);
                peaks[label] = celsius;
            }
        }

        /// <summary>
        /// 解析温度数值：多数设备是毫摄氏度，个别直接给摄氏度，按数量级区分；
        /// 明显不合理的值（未初始化、传感器异常）视为读取失败。
        /// </summary>
        private static bool TryCelsius(string text, out double celsius)
        {
            celsius = 0;
            if (!double.TryParse((text ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out celsius))
            {
                return false;
            }

            if (celsius > 1000)
            {
                celsius /= 1000.0;
            }

            return celsius > 0 && celsius <= 150;
        }

        /// <summary>把 thermal_zone 的名称归类成界面标签，认不出的传感器忽略。</summary>
        private static string ThermalLabel(string type)
        {
            if (type.Contains("cpu") || type.Contains("apc") || type.Contains("tscpu"))
            {
                return "CPU";
            }

            if (type.Contains("gpu"))
            {
                return "GPU";
            }

            if (type.Contains("ddr") || type.Contains("mem") || type.Contains("ufs"))
            {
                return "内存";
            }

            if (type.Contains("soc") || type.Contains("aoss") || type.Contains("pmic") || type.Contains("board"))
            {
                return "SoC";
            }

            return null;
        }

        /// <summary>把 thermalservice 的传感器名换成界面标签，认不出的原样显示。</summary>
        private static string ThermalServiceLabel(string name)
        {
            switch (name)
            {
                case "CPU":
                case "GPU":
                case "NPU":
                    return name;
                case "BATTERY":
                    return "电池";
                case "SKIN":
                    return "外壳";
                case "DISPLAY":
                    return "屏幕";
                case "POWER_AMPLIFIER":
                    return "功放";
                default:
                    return string.IsNullOrWhiteSpace(name) ? null : name;
            }
        }

        private static string FormatTemp(double? celsius)
        {
            return celsius.HasValue
                ? celsius.Value.ToString("0.0", CultureInfo.InvariantCulture) + " ℃"
                : null;
        }

        private static void ParseNetwork(DeviceInfoSnapshot value, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            string current = null;
            List<KeyValuePair<string, string>> found = new List<KeyValuePair<string, string>>();

            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                // 网卡行形如「2: wlan0: <BROADCAST,MULTICAST,UP> mtu 1500」
                int colon = line.IndexOf(':');
                if (colon > 0 && line.IndexOf("inet ", StringComparison.Ordinal) < 0)
                {
                    string[] parts = line.Split(':');
                    if (parts.Length >= 2)
                    {
                        current = parts[1].Trim();
                    }
                    continue;
                }

                int inet = line.IndexOf("inet ", StringComparison.Ordinal);
                if (inet < 0)
                {
                    continue;
                }

                string address = line.Substring(inet + 5).Trim();
                int space = address.IndexOf(' ');
                if (space > 0)
                {
                    address = address.Substring(0, space);
                }

                int slash = address.IndexOf('/');
                if (slash > 0)
                {
                    address = address.Substring(0, slash);
                }

                if (address.StartsWith("127.", StringComparison.Ordinal) || address.Length == 0)
                {
                    continue;
                }

                found.Add(new KeyValuePair<string, string>(current, address));
            }

            if (found.Count == 0)
            {
                return;
            }

            foreach (string prefix in new[] { "wlan", "eth", "ap", "rmnet" })
            {
                foreach (KeyValuePair<string, string> item in found)
                {
                    if (!string.IsNullOrEmpty(item.Key)
                        && item.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        value.NetworkInterface = item.Key;
                        value.IpAddress = item.Value;
                        return;
                    }
                }
            }

            value.NetworkInterface = found[0].Key;
            value.IpAddress = found[0].Value;
        }

        private static void ParseDisplay(DeviceInfoSnapshot value, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            string physicalSize = null, overrideSize = null;
            string physicalDensity = null, overrideDensity = null;

            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                string key = line.Substring(0, colon).Trim();
                string item = line.Substring(colon + 1).Trim();
                if (item.Length == 0)
                {
                    continue;
                }

                switch (key)
                {
                    case "Physical size": physicalSize = item; break;
                    case "Override size": overrideSize = item; break;
                    case "Physical density": physicalDensity = item; break;
                    case "Override density": overrideDensity = item; break;
                }
            }

            value.ScreenSize = DescribeSize(string.IsNullOrEmpty(overrideSize) ? physicalSize : overrideSize);
            value.ScreenDensity = DescribeDensity(string.IsNullOrEmpty(overrideDensity) ? physicalDensity : overrideDensity);
        }

        private static string DescribeSize(string size)
        {
            if (string.IsNullOrWhiteSpace(size))
            {
                return null;
            }

            string[] parts = size.Split(new[] { 'x', 'X' });
            return parts.Length == 2 ? parts[0].Trim() + " × " + parts[1].Trim() : size.Trim();
        }

        private static string DescribeDensity(string density)
        {
            int value;
            if (!int.TryParse(density, out value) || value <= 0)
            {
                return null;
            }
            return value + " dpi";
        }

        private static string FormatBrightness(string brightness, string mode)
        {
            int level;
            if (!int.TryParse(brightness, out level) || level < 0)
            {
                return null;
            }

            // 255 是绝大多数设备的亮度上限，按百分比展示更直观
            int percent = level * 100 / 255;
            if (percent > 100) percent = 100;

            bool auto = (mode ?? string.Empty).Trim() == "1";
            return percent + "%（" + (auto ? "自动" : "手动") + "）";
        }

        private static string FormatTimeout(string timeout)
        {
            long milliseconds;
            if (!long.TryParse(timeout, out milliseconds) || milliseconds < 0)
            {
                return null;
            }
            if (milliseconds == int.MaxValue || milliseconds >= 2147483647L)
            {
                return "永不熄屏";
            }

            long seconds = milliseconds / 1000;
            if (seconds < 60)
            {
                return seconds + " 秒";
            }
            long minutes = seconds / 60;
            if (minutes < 60)
            {
                return minutes + " 分钟";
            }
            return minutes / 60 + " 小时 " + minutes % 60 + " 分钟";
        }

        private static string FormatToggle(string value, string onText, string offText)
        {
            string text = (value ?? string.Empty).Trim();
            if (text == "1") return onText;
            if (text == "0") return offText;
            return null;
        }

        private static string FormatUptime(string uptime)
        {
            if (string.IsNullOrWhiteSpace(uptime))
            {
                return null;
            }

            string first = uptime.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)[0];
            double seconds;
            if (!double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds) || seconds < 0)
            {
                return null;
            }

            TimeSpan span = TimeSpan.FromSeconds(seconds);
            if (span.TotalDays >= 1)
            {
                return (int)span.TotalDays + " 天 " + span.Hours + " 小时 " + span.Minutes + " 分钟";
            }
            if (span.TotalHours >= 1)
            {
                return span.Hours + " 小时 " + span.Minutes + " 分钟";
            }
            return Math.Max(1, span.Minutes) + " 分钟";
        }

        private static string FormatSize(double bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            int index = 0;
            double size = bytes;
            while (size >= 1024 && index < units.Length - 1)
            {
                size /= 1024;
                index++;
            }

            string format = size >= 100 || index == 0 ? "0" : size >= 10 ? "0.0" : "0.00";
            return size.ToString(format, CultureInfo.InvariantCulture) + " " + units[index];
        }
    }

    /// <summary>
    /// 设备信息窗口：只读展示系统版本、电池、存储、内存、处理器、网络与屏幕参数，
    /// 独立非模态窗口，同一台设备只保留一个，可以随时刷新。
    /// </summary>
    public partial class DeviceInfoWindow : Window
    {
        private static readonly Brush LabelBrush = CreateBrush(0x37, 0x41, 0x51);
        private static readonly Brush ValueBrush = CreateBrush(0x11, 0x18, 0x27);
        private static readonly Brush TitleBrush = CreateBrush(0x1F, 0x29, 0x37);
        private static readonly Brush HintBrush = CreateBrush(0x4B, 0x55, 0x63);
        private static readonly Brush ErrorBrush = CreateBrush(0xDC, 0x26, 0x26);
        private static readonly Brush CardBorderBrush = CreateBrush(0xE7, 0xEA, 0xF0);
        private static readonly Brush DividerBrush = CreateBrush(0xF1, 0xF3, 0xF6);
        private static readonly Brush TrackBrush = CreateBrush(0xEC, 0xEF, 0xF4);

        // 每个分区一个主色，用在标题色条、进度条和关键数值上
        private static readonly Brush AccentBlue = CreateBrush(0x25, 0x63, 0xEB);
        private static readonly Brush AccentGreen = CreateBrush(0x05, 0x96, 0x69);
        private static readonly Brush AccentAmber = CreateBrush(0xD9, 0x77, 0x06);
        private static readonly Brush AccentPurple = CreateBrush(0x7C, 0x3A, 0xED);
        private static readonly Brush AccentSky = CreateBrush(0x02, 0x84, 0xC7);
        private static readonly Brush AccentRose = CreateBrush(0xDB, 0x27, 0x77);

        private static readonly Brush ChipBlueBg = CreateBrush(0xEF, 0xF4, 0xFF);
        private static readonly Brush ChipGreenBg = CreateBrush(0xEC, 0xFD, 0xF5);
        private static readonly Brush ChipSkyBg = CreateBrush(0xEC, 0xFB, 0xFF);
        private static readonly Brush ChipPurpleBg = CreateBrush(0xF5, 0xF3, 0xFF);
        private static readonly Brush ChipAmberBg = CreateBrush(0xFF, 0xF7, 0xED);
        private static readonly Brush ChipRoseBg = CreateBrush(0xFD, 0xF2, 0xF8);

        private static readonly Brush AccentTeal = CreateBrush(0x0D, 0x94, 0x88);
        private static readonly Brush ChipTealBg = CreateBrush(0xF0, 0xFD, 0xFA);

        /// <summary>取值旁边的小标签默认配色：淡灰底 + 灰字，不抢数值的注意力。</summary>
        private static readonly Brush TagBackground = CreateBrush(0xF1, 0xF5, 0xF9);
        private static readonly Brush TagForeground = CreateBrush(0x64, 0x74, 0x8B);

        private static readonly Brush AccentCoral = CreateBrush(0xEA, 0x58, 0x0C);
        private static readonly Brush ChipCoralBg = CreateBrush(0xFF, 0xF3, 0xE8);

        // 分区图标的线描路径，统一画在 24×24 画布上，显示时缩放到 14×14
        private const string IconDevice =
            "M8,2.5 H16 A1.5,1.5 0 0 1 17.5,4 V20 A1.5,1.5 0 0 1 16,21.5 H8 A1.5,1.5 0 0 1 6.5,20 V4 A1.5,1.5 0 0 1 8,2.5 Z M10.5,19 H13.5";

        private const string IconBattery =
            "M3.5,8 H17 A1.5,1.5 0 0 1 18.5,9.5 V14.5 A1.5,1.5 0 0 1 17,16 H3.5 A1.5,1.5 0 0 1 2,14.5 V9.5 "
            + "A1.5,1.5 0 0 1 3.5,8 Z M21,10.6 V13.4 M5.4,10.4 V13.6";

        private const string IconStorage =
            "M4,6 C4,4.9 7.6,4 12,4 C16.4,4 20,4.9 20,6 C20,7.1 16.4,8 12,8 C7.6,8 4,7.1 4,6 Z "
            + "M4,6 V18 C4,19.1 7.6,20 12,20 C16.4,20 20,19.1 20,18 V6 "
            + "M4,12 C4,13.1 7.6,14 12,14 C16.4,14 20,13.1 20,12";

        private const string IconThermo =
            "M12,4 A2,2 0 0 1 14,6 V13.5 A3.5,3.5 0 1 1 10,13.5 V6 A2,2 0 0 1 12,4 Z M12,9 V15";

        private const string IconMemory =
            "M3.5,7.5 H20.5 V15 H3.5 Z M7,15 V18.5 M10.3,15 V18.5 M13.7,15 V18.5 M17,15 V18.5 M6.5,10.8 H17.5";

        private const string IconCpu =
            "M7,7 H17 V17 H7 Z M10.5,10.5 H13.5 V13.5 H10.5 Z M12,3.5 V7 M12,17 V20.5 "
            + "M3.5,12 H7 M17,12 H20.5";

        private const string IconNetwork =
            "M3.2,8.8 C8,4.4 16,4.4 20.8,8.8 M6.6,12.4 C10,9.3 14,9.3 17.4,12.4 "
            + "M9.8,15.8 C11,14.7 13,14.7 14.2,15.8 M12,18.9 V19.5";

        private const string IconScreen =
            "M3.5,5 H20.5 V16 H3.5 Z M9,20 H15 M12,16 V20";

        private const string IconGauge =
            "M3.5,17 A8.5,8.5 0 1 1 20.5,17 M12,17 L16.2,11.2";

        private readonly string _adbPath;
        private readonly string _serial;
        private readonly string _deviceName;
        private readonly string _deviceKey;
        private readonly StringBuilder _plainText = new StringBuilder();

        /// <summary>流式填充阶段丢弃复制文本（填充顺序和卡片顺序不一致），结束后整体重建。</summary>
        private readonly StringBuilder _plainDiscard = new StringBuilder();
        private bool _plainMuted;

        private bool _loading;

        /// <summary>命令报错但已有部分数据时，暂存错误文本，等收尾回调一起显示。</summary>
        private string _pendingError;

        /// <summary>读取令牌：刷新/重开窗口后，旧的流式回调凭令牌自动失效。</summary>
        private int _loadToken;

        /// <summary>每张卡片的行容器，流式填充时按段落复用。</summary>
        private readonly Dictionary<string, StackPanel> _cardBodies = new Dictionary<string, StackPanel>(StringComparer.Ordinal);

        /// <summary>已经填过内容的卡片，避免重复构建。</summary>
        private readonly HashSet<string> _filledCards = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>已经收完的段落名。</summary>
        private readonly HashSet<string> _seenSections = new HashSet<string>(StringComparer.Ordinal);

        private bool _heroFilled;
        private bool _overviewFilled;

        /// <summary>各卡片依赖的段落：全部到齐才填，避免显示半截内容。</summary>
        private static readonly string[] DeviceSections = { "B", "D", "N", "R", "S", "P", "A", "I", "U", "T", "ACT" };
        private static readonly string[] CpuSections = { "CPU" };
        private static readonly string[] MemorySections = { "MEM" };
        private static readonly string[] NetworkSections = { "IP" };
        private static readonly string[] BatterySections = { "BAT", "BATF", "BATD" };
        private static readonly string[] StorageSections = { "DISK" };
        private static readonly string[] ScreenSections = { "WM", "BR", "BM", "TO", "AR" };
        private static readonly string[] HeroSections = { "B", "D", "R", "S", "IP", "BAT" };
        private static readonly string[] OverviewSections = { "BAT", "MEM", "DISK", "CPU", "CPUSTAT" };

        /// <summary>写复制文本用的目标：静音时写到丢弃区，界面上看不出来。</summary>
        private StringBuilder Plain
        {
            get { return _plainMuted ? _plainDiscard : _plainText; }
        }

        /// <summary>读取中的旋转动画；数据回来后停掉，避免后台空转。</summary>
        private RotateTransform _spinnerSpin;

        private static readonly Dictionary<string, DeviceInfoWindow> openWindows =
            new Dictionary<string, DeviceInfoWindow>();

        public DeviceInfoWindow(string adbPath, string serial, string deviceName, string deviceKey)
        {
            InitializeComponent();

            _adbPath = adbPath;
            _serial = serial;
            _deviceName = string.IsNullOrWhiteSpace(deviceName) ? serial : deviceName;
            _deviceKey = string.IsNullOrEmpty(deviceKey) ? serial : deviceKey;

            string name = _deviceName;
            subtitleText.Text = name;
            Title = "设备信息 - " + name;
        }

        /// <summary>
        /// 以非模态方式打开：同一台设备只保留一个窗口，重复打开时刷新已有窗口并带到前台。
        /// </summary>
        public static void ShowSingle(DeviceInfoWindow window)
        {
            if (window == null)
            {
                return;
            }

            string key = window._deviceKey ?? "unknown";

            DeviceInfoWindow previous;
            if (openWindows.TryGetValue(key, out previous) && previous != null && previous.IsVisible)
            {
                BringToFront(previous);
                previous.Reload();
                return;
            }

            if (previous != null)
            {
                openWindows.Remove(key);
            }

            openWindows[key] = window;
            window.Closed += (s, e) =>
            {
                // 关窗后丢弃还在路上的流式回调
                window._loadToken++;

                DeviceInfoWindow current;
                if (openWindows.TryGetValue(key, out current) && ReferenceEquals(current, window))
                {
                    openWindows.Remove(key);
                }
            };

            window.Show();
        }

        private static void BringToFront(Window window)
        {
            if (window.WindowState == WindowState.Minimized)
            {
                window.WindowState = WindowState.Normal;
            }

            window.Activate();
            window.Topmost = true;
            window.Topmost = false;
            window.Focus();
        }

        /// <summary>关闭所有已打开的设备信息窗口（主界面退出时调用）。</summary>
        public static void CloseOpen()
        {
            if (openWindows.Count == 0)
            {
                return;
            }

            List<DeviceInfoWindow> windows = new List<DeviceInfoWindow>(openWindows.Values);
            openWindows.Clear();

            foreach (DeviceInfoWindow window in windows)
            {
                try { window.Close(); } catch { }
            }
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            FitToWorkArea();
            LoadAsync();
        }

        /// <summary>
        /// 按屏幕可用区域收敛窗口尺寸：窗口高度改为固定值，
        /// 内容过多只在内部滚动，数据加载后不会再被撑出屏幕。
        /// </summary>
        private void FitToWorkArea()
        {
            Rect area = SystemParameters.WorkArea;
            double maxWidth = Math.Max(560, area.Width - 48);
            double maxHeight = Math.Max(400, area.Height - 48);

            Width = Math.Min(Width, maxWidth);
            MaxHeight = maxHeight;
            Height = Math.Min(Height, maxHeight);

            Top = Math.Max(area.Top + 16, Math.Min(Top, area.Bottom - Height - 16));
            Left = Math.Max(area.Left + 16, Math.Min(Left, area.Right - Width - 16));
        }

        private void Reload()
        {
            LoadAsync();
        }

        /// <summary>
        /// 流式读取：先画出卡片骨架，命令输出一段就填一段，不必等整条命令跑完。
        /// 读取期间禁用刷新，避免重复发命令。
        /// </summary>
        private void LoadAsync()
        {
            if (_loading)
            {
                return;
            }

            _loading = true;
            _pendingError = null;
            refreshButton.IsEnabled = false;
            statusText.ClearValue(TextBlock.ForegroundProperty);
            statusText.Text = "正在读取…";

            RenderSkeleton();

            // 每次读取换一个令牌：已关闭/已刷新的窗口收到的旧回调直接丢弃
            int token = ++_loadToken;
            DeviceInfoSnapshot.LiveParser live = new DeviceInfoSnapshot.LiveParser();

            CmdExecutor.ExecuteCommandStreamingAsync(
                new[] { DeviceInfoSnapshot.BuildCommand(_adbPath, Globals.QuoteSerial(_serial)) },
                chunk =>
                {
                    if (token != _loadToken)
                    {
                        return;
                    }

                    ApplyLiveChunk(live, chunk);
                },
                result =>
                {
                    if (token != _loadToken)
                    {
                        return;
                    }

                    live.Finish();
                    FinishLoad(live.Value);
                },
                err =>
                {
                    if (token != _loadToken)
                    {
                        return true;
                    }

                    // 已有段落到达说明命令只是中途某个子命令报错（如 dumpsys 断管），
                    // 不能把前面读到的数据全丢掉。暂存错误并返回 false，
                    // 让成功回调照常收尾，再显示「部分读取失败」；完全没有数据才走全失败界面。
                    if (_seenSections.Count > 0)
                    {
                        _pendingError = err.Trim();
                        return false;
                    }

                    _loading = false;
                    refreshButton.IsEnabled = true;
                    statusText.Foreground = ErrorBrush;
                    statusText.Text = "读取失败";

                    _plainMuted = false;
                    _plainText.Clear();
                    _plainText.AppendLine("读取设备信息失败：");
                    _plainText.Append(err.Trim());

                    RenderHint("读取设备信息失败，请确认设备仍然连接后点「刷新」重试。\r\n" + FirstLine(err), ErrorBrush);
                    copyButton.IsEnabled = true;
                    return true;
                },
                20);
        }

        /// <summary>
        /// 命令结束：补齐流式过程中没来得及填的卡片，并重建复制文本。
        /// 界面不整体重画，避免刚看到的内容被刷一遍、滚动位置被顶回顶部。
        /// </summary>
        private void FinishLoad(DeviceInfoSnapshot info)
        {
            _loading = false;
            refreshButton.IsEnabled = true;

            FillAllCards(info);
            BuildPlainText(info);

            string error = _pendingError;
            _pendingError = null;
            if (string.IsNullOrWhiteSpace(error))
            {
                partialWarning.Visibility = Visibility.Collapsed;
                statusText.ClearValue(TextBlock.ForegroundProperty);
                statusText.Text = string.Empty;
            }
            else
            {
                partialWarningText.Text = "部分信息读取失败：" + FirstLine(error)
                    + "。已显示读到的数据，可点「刷新」重试。";
                partialWarning.Visibility = Visibility.Visible;
                statusText.Foreground = ErrorBrush;
                statusText.Text = "部分信息读取失败";

                _plainText.AppendLine();
                _plainText.AppendLine("部分信息读取失败：");
                _plainText.AppendLine(error);
            }

            copyButton.IsEnabled = true;
        }

        /// <summary>把还没填的卡片按最终数据补上（设备中途断开时可能有段落没到齐）。</summary>
        private void FillAllCards(DeviceInfoSnapshot info)
        {
            if (!_heroFilled)
            {
                FillHero(info);
                _heroFilled = true;
            }

            if (!_overviewFilled)
            {
                BuildOverview(info);
                _overviewFilled = true;
            }

            FillCardOnce("device", true, body => FillDeviceCard(body, info));
            FillCardOnce("cpu", true, body => FillCpuCard(body, info));
            FillCardOnce("memory", true, body => FillMemoryCard(body, info));
            FillCardOnce("network", true, body => FillNetworkCard(body, info));
            FillCardOnce("battery", true, body => FillBatteryCard(body, info));
            FillCardOnce("storage", true, body => FillStorageCard(body, info));
            FillCardOnce("screen", true, body => FillScreenCard(body, info));
            FillCardOnce("thermal", true, body => FillThermalCard(body, info));
        }

        /// <summary>
        /// 按卡片显示顺序重跑一遍填充，只为了得到顺序正确的复制文本：
        /// 流式填充是数据到哪填哪，和卡片顺序不一致，所以这里统一重建。
        /// </summary>
        private void BuildPlainText(DeviceInfoSnapshot info)
        {
            _plainMuted = false;

            _plainText.Clear();
            _plainText.AppendLine("设备信息");
            _plainText.AppendLine("设备：" + subtitleText.Text);
            _plainText.AppendLine(new string('-', 40));

            // BuildOverview 会把 CPU / 内存 / 存储 / 电量四项写进复制文本
            BuildOverview(info);

            StackPanel scratch = new StackPanel();
            FillDeviceCard(AddCard(scratch, "设备", AccentBlue, ChipBlueBg, IconDevice), info);
            FillCpuCard(AddCard(scratch, "处理器", AccentPurple, ChipPurpleBg, IconCpu), info);
            FillMemoryCard(AddCard(scratch, "内存", AccentTeal, ChipTealBg, IconMemory), info);
            FillNetworkCard(AddCard(scratch, "网络", AccentSky, ChipSkyBg, IconNetwork), info);
            FillBatteryCard(AddCard(scratch, "电池", AccentGreen, ChipGreenBg, IconBattery), info);
            FillThermalCard(AddCard(scratch, "硬件温度", AccentCoral, ChipCoralBg, IconThermo), info);
            FillStorageCard(AddCard(scratch, "存储", AccentAmber, ChipAmberBg, IconStorage), info);
            FillScreenCard(AddCard(scratch, "屏幕", AccentRose, ChipRoseBg, IconScreen), info);
        }

        /// <summary>
        /// 先按最终布局把卡片壳全部画出来（每张先显示「读取中…」），
        /// 数据到达后再逐个填充，卡片位置不会因为到达顺序不同而跳动。
        /// </summary>
        private void RenderSkeleton()
        {
            StopSpinner();
            hintPanel.Visibility = Visibility.Collapsed;
            partialWarning.Visibility = Visibility.Collapsed;
            cardsGrid.Visibility = Visibility.Visible;
            copyButton.IsEnabled = false;

            leftColumn.Children.Clear();
            rightColumn.Children.Clear();

            _cardBodies.Clear();
            _filledCards.Clear();
            _seenSections.Clear();
            _heroFilled = false;
            _overviewFilled = false;

            // 填充顺序与卡片顺序不一致，复制文本留到命令结束后整体重建
            _plainMuted = true;
            _plainDiscard.Clear();

            // 顶部先用已知的设备名和空指标占位：数据到达后只是填内容，
            // 不会把下面的卡片整块顶下去
            heroCard.Visibility = Visibility.Visible;
            heroInitial.Text = string.IsNullOrEmpty(_deviceName) ? "?" : _deviceName.Substring(0, 1).ToUpperInvariant();
            heroTitle.Text = _deviceName;
            heroChips.Children.Clear();
            BuildOverview(new DeviceInfoSnapshot());

            AddPendingCard("device", AddCard(leftColumn, "设备", AccentBlue, ChipBlueBg, IconDevice));
            AddPendingCard("cpu", AddCard(leftColumn, "处理器", AccentPurple, ChipPurpleBg, IconCpu));
            AddPendingCard("memory", AddCard(leftColumn, "内存", AccentTeal, ChipTealBg, IconMemory));
            AddPendingCard("network", AddCard(leftColumn, "网络", AccentSky, ChipSkyBg, IconNetwork));
            AddPendingCard("battery", AddCard(rightColumn, "电池", AccentGreen, ChipGreenBg, IconBattery));
            AddPendingCard("thermal", AddCard(rightColumn, "硬件温度", AccentCoral, ChipCoralBg, IconThermo));
            AddPendingCard("storage", AddCard(rightColumn, "存储", AccentAmber, ChipAmberBg, IconStorage));
            AddPendingCard("screen", AddCard(rightColumn, "屏幕", AccentRose, ChipRoseBg, IconScreen));
        }

        private void AddPendingCard(string key, StackPanel body)
        {
            _cardBodies[key] = body;
            body.Children.Add(new TextBlock
            {
                Text = "读取中…",
                Foreground = HintBrush,
                FontSize = 12.5
            });
        }

        /// <summary>收到一段输出：先解析，再把依赖已经齐了的分区填出来。</summary>
        private void ApplyLiveChunk(DeviceInfoSnapshot.LiveParser live, string chunk)
        {
            foreach (string section in live.Feed(chunk))
            {
                _seenSections.Add(section);
            }

            DeviceInfoSnapshot info = live.Value;

            if (!_heroFilled && AllSeen(HeroSections))
            {
                FillHero(info);
                _heroFilled = true;
            }

            if (!_overviewFilled && AllSeen(OverviewSections))
            {
                BuildOverview(info);
                _overviewFilled = true;
            }

            FillCardOnce("device", AllSeen(DeviceSections), body => FillDeviceCard(body, info));
            FillCardOnce("cpu", AllSeen(CpuSections), body => FillCpuCard(body, info));
            FillCardOnce("memory", AllSeen(MemorySections), body => FillMemoryCard(body, info));
            FillCardOnce("network", AllSeen(NetworkSections), body => FillNetworkCard(body, info));
            FillCardOnce("battery", AllSeen(BatterySections), body => FillBatteryCard(body, info));
            FillCardOnce("storage", AllSeen(StorageSections), body => FillStorageCard(body, info));
            FillCardOnce("screen", AllSeen(ScreenSections), body => FillScreenCard(body, info));

            // 温度有读数就填；读不到时等 thermalservice 兜底段落，或者命令结束时再填「未知」
            FillCardOnce("thermal",
                _seenSections.Contains("THERM")
                    && (info.Temperatures.Count > 0 || _seenSections.Contains("THS")),
                body => FillThermalCard(body, info));
        }

        /// <summary>条件满足且没填过时才构建行；重复调用直接忽略。</summary>
        private void FillCardOnce(string key, bool ready, Action<StackPanel> fill)
        {
            if (!ready || _filledCards.Contains(key))
            {
                return;
            }

            StackPanel body;
            if (!_cardBodies.TryGetValue(key, out body))
            {
                return;
            }

            body.Children.Clear();
            fill(body);
            _filledCards.Add(key);
        }

        private bool AllSeen(string[] sections)
        {
            foreach (string section in sections)
            {
                if (!_seenSections.Contains(section))
                {
                    return false;
                }
            }

            return true;
        }

        private void FillDeviceCard(StackPanel body, DeviceInfoSnapshot info)
        {
            AddRow(body, "品牌", info.Brand);
            AddRow(body, "厂商", info.Manufacturer);
            AddRow(body, "型号", info.Model);
            AddRow(body, "系统版本", Join(info.AndroidVersion, string.IsNullOrEmpty(info.SdkVersion) ? null : "SDK " + info.SdkVersion));
            AddRow(body, "安全补丁", info.SecurityPatch);
            AddRow(body, "构建号", info.BuildId);
            AddRow(body, "CPU 架构", info.Abi);
            AddRow(body, "序列号", info.Serial);
            AddRow(body, "已运行", info.Uptime);
            AddRow(body, "前台应用", info.ForegroundActivity);
        }

        private void FillBatteryCard(StackPanel body, DeviceInfoSnapshot info)
        {
            AddRow(body, "状态", info.BatteryStatus);
            AddRow(body, "供电", info.BatteryPower);

            // 算得出健康度就显示百分比；算不出来直接拿系统给的「良好 / 过热…」兜底，不解释原因
            bool healthKnown = !string.IsNullOrWhiteSpace(info.BatteryHealthPercent);
            if (healthKnown)
            {
                AddRow(body, "健康", info.BatteryHealth);
            }

            AddRow(body, "健康度",
                healthKnown ? info.BatteryHealthPercent : info.BatteryHealth,
                null,
                healthKnown ? AccentGreen : null);
            // 容量只能从设备电量计拿，来源与可信度做成标签，悬停看细节
            string design = string.IsNullOrWhiteSpace(info.BatteryDesign) ? null : "设计容量 " + info.BatteryDesign;
            AddRow(body, "容量", info.BatteryCapacity, design, null, BatteryCapacityTags(info));
            AddRow(body, "温度", info.BatteryTemperature);
            AddRow(body, "电压", info.BatteryVoltage);
        }

        /// <summary>容量值旁边的小标签：估算 / 设备上报 / 固件数据可疑，各自带悬停说明。</summary>
        private static List<RowTag> BatteryCapacityTags(DeviceInfoSnapshot info)
        {
            List<RowTag> tags = new List<RowTag>();
            if (string.IsNullOrWhiteSpace(info.BatteryCapacity))
            {
                return tags;
            }

            if (info.BatteryCapacityEstimated)
            {
                tags.Add(new RowTag
                {
                    Text = "估算",
                    Tip = "设备没有提供 charge_full，这里用「充电计数 ÷ 电量百分比」反推的满电容量，"
                        + "会随电量、温度波动，仅供参考。",
                    Foreground = AccentSky,
                    Background = ChipSkyBg
                });
            }
            else
            {
                tags.Add(new RowTag
                {
                    Text = "设备上报",
                    Tip = "容量取自设备电量计（/sys/class/power_supply/battery/charge_full），"
                        + "是设备自己认定的满电容量，不一定等于电池规格书上的标称容量。",
                    Foreground = TagForeground,
                    Background = TagBackground
                });
            }

            if (info.BatteryCapacitySuspect)
            {
                tags.Add(new RowTag
                {
                    Text = "固件数据可疑",
                    Tip = "设备上报的 charge_full_design 比 charge_full 少一个数量级"
                        + "（例如 294000 对 2946000 µAh），说明固件里的电池配置有误，"
                        + "上报容量可能明显小于电池的真实容量。",
                    Foreground = AccentAmber,
                    Background = ChipAmberBg
                });
            }

            return tags;
        }

        private void FillThermalCard(StackPanel body, DeviceInfoSnapshot info)
        {
            // 温度来自 /sys/class/thermal 或 thermalservice，同类传感器取最高值，只列设备实际有的类别
            if (info.Temperatures.Count == 0)
            {
                AddRow(body, "读数", null);
                return;
            }

            foreach (DeviceInfoSnapshot.TempReading reading in info.Temperatures)
            {
                AddRow(body, reading.Label, reading.Value);
            }
        }

        private void FillStorageCard(StackPanel body, DeviceInfoSnapshot info)
        {
            AddRow(body, "总容量", info.StorageTotal);
            AddRow(body, "已占用", info.StorageUsed);
            AddRow(body, "剩余", info.StorageFree);
        }

        private void FillCpuCard(StackPanel body, DeviceInfoSnapshot info)
        {
            AddRow(body, "核心数", info.CpuCores);
            AddRow(body, "型号", info.CpuModel);
        }

        private void FillMemoryCard(StackPanel body, DeviceInfoSnapshot info)
        {
            AddRow(body, "总量", info.MemoryTotal);
            AddRow(body, "可用", info.MemoryFree);
        }

        private void FillNetworkCard(StackPanel body, DeviceInfoSnapshot info)
        {
            AddRow(body, "IP 地址", info.IpAddress, null, AccentSky);
            AddRow(body, "网卡", info.NetworkInterface);
        }

        private void FillScreenCard(StackPanel body, DeviceInfoSnapshot info)
        {
            AddRow(body, "分辨率", info.ScreenSize);
            AddRow(body, "密度", info.ScreenDensity);
            AddMeterRow(body, "亮度",
                string.IsNullOrWhiteSpace(info.Brightness) ? null : "亮度 " + info.Brightness,
                null,
                ParsePercent(info.Brightness), AccentRose);
            AddRow(body, "自动旋转", info.AutoRotate);
            AddRow(body, "休眠时间", info.ScreenTimeout);
        }

        /// <summary>关键指标卡：电量 / 存储 / 内存三栏居中，各带百分比与进度条。</summary>
        private void BuildOverview(DeviceInfoSnapshot info)
        {
            overviewHost.Visibility = Visibility.Visible;
            overviewHost.Children.Clear();

            StackPanel body = AddCard(overviewHost, "关键指标", AccentBlue, ChipBlueBg, IconGauge);

            Grid row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            for (int i = 0; i < 4; i++)
            {
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                if (i < 3)
                {
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
                }
            }

            // 顺序：CPU、内存、存储、电量
            AddGauge(row, 0, "CPU", info.CpuUsage,
                Join(info.CpuCores, info.CpuModel), AccentPurple);
            AddGauge(row, 2, "内存", info.MemoryPercent,
                Join(info.MemoryTotal == null ? null : "共 " + info.MemoryTotal, info.MemoryFree), AccentBlue);
            AddGauge(row, 4, "存储", info.StoragePercent,
                Join(info.StorageUsed, info.StorageFree), AccentAmber);
            AddGauge(row, 6, "电量", info.BatteryLevel,
                Join(info.BatteryStatus, info.BatteryPower), AccentGreen);

            foreach (int column in new[] { 1, 3, 5 })
            {
                Border divider = new Border
                {
                    Width = 1,
                    Background = DividerBrush,
                    Margin = new Thickness(0, 8, 0, 10)
                };
                Grid.SetColumn(divider, column);
                row.Children.Add(divider);
            }

            body.Children.Add(row);

            Plain.Append("CPU 使用率：").AppendLine(Fallback(info.CpuUsage));
            Plain.Append("内存占用：").AppendLine(Fallback(info.MemoryPercent));
            Plain.Append("存储占用：").AppendLine(Fallback(info.StoragePercent));
            Plain.Append("电量：").AppendLine(Fallback(info.BatteryLevel));
        }

        /// <summary>一栏居中指标：环形进度（百分比写在环心）+ 名称 + 明细。</summary>
        private static void AddGauge(Grid host, int column, string label, string percentText, string detail, Brush accent)
        {
            double percent = ParsePercent(percentText);
            bool known = !string.IsNullOrWhiteSpace(percentText);

            Grid ring = new Grid
            {
                Width = 78,
                Height = 78,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            // 底环
            ring.Children.Add(new Ellipse
            {
                Width = RingSize,
                Height = RingSize,
                Stroke = TrackBrush,
                StrokeThickness = RingThickness,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });

            if (known && percent > 0)
            {
                ring.Children.Add(CreateRingArc(percent, accent));
            }

            // 环心的百分比
            ring.Children.Add(new TextBlock
            {
                Text = known ? percentText : "—",
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                Foreground = accent,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });

            StackPanel tile = new StackPanel
            {
                Width = 150,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(4, 2, 4, 4)
            };
            tile.Children.Add(ring);

            tile.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                FontWeight = FontWeights.Bold,
                Foreground = TitleBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 8, 0, 0)
            });

            if (!string.IsNullOrWhiteSpace(detail))
            {
                tile.Children.Add(new TextBlock
                {
                    Text = detail,
                    FontSize = 11,
                    Foreground = HintBrush,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 4, 0, 0)
                });
            }

            Grid.SetColumn(tile, column);
            host.Children.Add(tile);
        }

        /// <summary>环的外径与线宽，加粗后 64px 的环看起来更饱满。</summary>
        private const double RingSize = 64;
        private const double RingThickness = 7;

        /// <summary>
        /// 按百分比画一段圆弧：从 12 点方向顺时针走到对应角度，线端圆角。
        /// 超过半圈时拆成两段小弧，避免大弧标志在端点接近重合时把弧甩到另一侧。
        /// 100% 直接画整圈。
        /// </summary>
        private static FrameworkElement CreateRingArc(double percent, Brush accent)
        {
            if (percent >= 99.5)
            {
                return new Ellipse
                {
                    Width = RingSize,
                    Height = RingSize,
                    Stroke = accent,
                    StrokeThickness = RingThickness,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
            }

            const double center = 39;          // 78 画布的中心
            const double radius = RingSize / 2;

            double sweep = Math.Max(1, Math.Min(359.5, percent * 3.6));

            double endAngle = -90 + sweep;
            Point start = PointOnRing(center, radius, -90);
            Point end = PointOnRing(center, radius, endAngle);

            string data;
            if (sweep <= 180)
            {
                data = string.Format(CultureInfo.InvariantCulture,
                    "M{0:0.###},{1:0.###} A{2:0.###},{2:0.###} 0 0 1 {3:0.###},{4:0.###}",
                    start.X, start.Y, radius, end.X, end.Y);
            }
            else
            {
                Point mid = PointOnRing(center, radius, -90 + sweep / 2);
                data = string.Format(CultureInfo.InvariantCulture,
                    "M{0:0.###},{1:0.###} A{2:0.###},{2:0.###} 0 0 1 {3:0.###},{4:0.###} "
                    + "A{2:0.###},{2:0.###} 0 0 1 {5:0.###},{6:0.###}",
                    start.X, start.Y, radius, mid.X, mid.Y, end.X, end.Y);
            }

            return new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(data),
                Stroke = accent,
                StrokeThickness = RingThickness,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
        }

        /// <summary>环上某个角度（0° = 3 点方向，顺时针为正）对应的坐标。</summary>
        private static Point PointOnRing(double center, double radius, double degrees)
        {
            double radians = degrees * Math.PI / 180;
            return new Point(
                center + radius * Math.Cos(radians),
                center + radius * Math.Sin(radians));
        }

        /// <summary>顶部概览：型号大字 + 系统 / 网络 / 电量 / 核心数胶囊。</summary>
        private void FillHero(DeviceInfoSnapshot info)
        {
            heroCard.Visibility = Visibility.Visible;

            string brand = FirstNonEmpty(info.Brand, info.Manufacturer);
            heroInitial.Text = string.IsNullOrEmpty(brand) ? "?" : brand.Substring(0, 1).ToUpperInvariant();
            heroTitle.Text = FirstNonEmpty(info.Model, brand, "未知设备");

            heroChips.Children.Clear();
            AddChip(heroChips, Join(
                string.IsNullOrEmpty(info.AndroidVersion) ? null : "Android " + info.AndroidVersion,
                string.IsNullOrEmpty(info.SdkVersion) ? null : "SDK " + info.SdkVersion),
                AccentBlue, ChipBlueBg);
            AddChip(heroChips, info.IpAddress, AccentSky, ChipSkyBg);
            AddChip(heroChips,
                string.IsNullOrWhiteSpace(info.BatteryLevel) ? null : "电量 " + info.BatteryLevel,
                AccentGreen, ChipGreenBg);
            AddChip(heroChips, info.CpuCores, AccentPurple, ChipPurpleBg);
        }

        private static void AddChip(Panel host, string text, Brush foreground, Brush background)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            host.Children.Add(new Border
            {
                Background = background,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 2, 7, 3),
                Margin = new Thickness(0, 0, 6, 3),
                Child = new TextBlock { Text = text, FontSize = 11.5, Foreground = foreground }
            });
        }

        /// <summary>
        /// 添加一张分区卡片：标题左侧是主题色圆角图标（线描），下方细分隔线，返回用于追加行的容器。
        /// 卡片放进指定列，视觉顺序与复制文本顺序都由调用顺序决定。
        /// </summary>
        private StackPanel AddCard(StackPanel host, string title, Brush accent, Brush accentSoft, string iconData)
        {
            StackPanel body = new StackPanel();

            StackPanel head = new StackPanel { Orientation = Orientation.Horizontal };
            head.Children.Add(new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(7),
                Background = accentSoft,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse(iconData),
                    Stroke = accent,
                    StrokeThickness = 1.6,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    Width = 14,
                    Height = 14,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            });
            head.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = TitleBrush,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            });

            StackPanel root = new StackPanel();
            root.Children.Add(head);
            root.Children.Add(new Border
            {
                Height = 1,
                Background = DividerBrush,
                Margin = new Thickness(0, 10, 0, 10)
            });
            root.Children.Add(body);

            host.Children.Add(new Border
            {
                Background = Brushes.White,
                BorderBrush = CardBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(13, 11, 13, 5),
                Margin = new Thickness(0, 0, 0, 12),
                SnapsToDevicePixels = true,
                // 极轻的投影让卡片从浅灰底色上浮起来
                Effect = new DropShadowEffect
                {
                    BlurRadius = 10,
                    ShadowDepth = 1,
                    Direction = 270,
                    Color = Color.FromRgb(0x1F, 0x29, 0x37),
                    Opacity = 0.06
                },
                Child = root
            });

            Plain.AppendLine();
            Plain.AppendLine("【" + title + "】");
            return body;
        }

        /// <summary>一行两列：左标签、右取值；取值过长自动换行，第二行可放灰色补充说明，取值右侧可挂小标签。</summary>
        private void AddRow(StackPanel body, string label, string value, string extra = null, Brush accent = null,
            IList<RowTag> tags = null)
        {
            string text = string.IsNullOrWhiteSpace(value) ? "未知" : value;

            TextBlock valueBlock = new TextBlock
            {
                Text = text,
                Foreground = string.IsNullOrWhiteSpace(value) ? HintBrush : (accent ?? ValueBrush),
                FontSize = 12.5,
                FontWeight = string.IsNullOrWhiteSpace(value) ? FontWeights.Normal : FontWeights.Medium,
                TextWrapping = TextWrapping.Wrap,
                ToolTip = text.Length > 16 ? text : null
            };

            StackPanel valuePanel = new StackPanel();
            if (tags != null && tags.Count > 0)
            {
                // 数值和标签同一行，标签放不下时整块换到下一行
                WrapPanel line = new WrapPanel { Orientation = Orientation.Horizontal };
                line.Children.Add(valueBlock);
                foreach (RowTag tag in tags)
                {
                    if (!string.IsNullOrWhiteSpace(tag.Text))
                    {
                        line.Children.Add(CreateTag(tag));
                    }
                }

                valuePanel.Children.Add(line);
            }
            else
            {
                valuePanel.Children.Add(valueBlock);
            }

            if (!string.IsNullOrWhiteSpace(extra))
            {
                valuePanel.Children.Add(new TextBlock
                {
                    Text = extra,
                    Foreground = HintBrush,
                    FontSize = 11.5,
                    Margin = new Thickness(0, 2, 0, 0),
                    TextWrapping = TextWrapping.Wrap
                });
            }

            AddRowShell(body, label, valuePanel);

            Plain.Append(label).Append("：").Append(text);
            if (!string.IsNullOrWhiteSpace(extra))
            {
                Plain.Append(" / ").Append(extra);
            }

            if (tags != null)
            {
                foreach (RowTag tag in tags)
                {
                    if (!string.IsNullOrWhiteSpace(tag.Text))
                    {
                        Plain.Append(" / ").Append(tag.Text);
                    }
                }
            }

            Plain.AppendLine();
        }

        /// <summary>取值旁边的小标签：文字 + 悬停说明 + 配色。</summary>
        private sealed class RowTag
        {
            public string Text { get; set; }
            public string Tip { get; set; }
            public Brush Foreground { get; set; }
            public Brush Background { get; set; }
        }

        /// <summary>画一个小标签胶囊；悬停显示细节说明，长文案给足停留时间。</summary>
        private static Border CreateTag(RowTag tag)
        {
            Border chip = new Border
            {
                Background = tag.Background ?? TagBackground,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 2),
                Margin = new Thickness(6, 1, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = tag.Text,
                    FontSize = 10.5,
                    Foreground = tag.Foreground ?? TagForeground
                }
            };

            if (!string.IsNullOrWhiteSpace(tag.Tip))
            {
                chip.ToolTip = tag.Tip;
                ToolTipService.SetShowDuration(chip, 20000);
                ToolTipService.SetInitialShowDelay(chip, 350);
            }

            return chip;
        }

        /// <summary>带占用比例的数值行：大字百分比 + 灰色明细 + 细进度条。</summary>
        private void AddMeterRow(StackPanel body, string label, string headline, string detail, double percent, Brush accent)
        {
            string text = string.IsNullOrWhiteSpace(headline) ? "未知" : headline;

            StackPanel valuePanel = new StackPanel();
            valuePanel.Children.Add(new TextBlock
            {
                Text = text,
                Foreground = ValueBrush,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });

            if (!string.IsNullOrWhiteSpace(detail))
            {
                valuePanel.Children.Add(new TextBlock
                {
                    Text = detail,
                    Foreground = HintBrush,
                    FontSize = 11.5,
                    Margin = new Thickness(0, 2, 0, 0),
                    TextWrapping = TextWrapping.Wrap
                });
            }

            if (percent > 0)
            {
                valuePanel.Children.Add(CreateMeter(percent, accent));
            }

            AddRowShell(body, label, valuePanel);

            Plain.Append(label).Append("：").Append(text);
            if (!string.IsNullOrWhiteSpace(detail))
            {
                Plain.Append(" / ").Append(detail);
            }
            Plain.AppendLine();
        }

        private void AddRowShell(StackPanel body, string label, FrameworkElement valueContent)
        {
            Grid row = new Grid { Margin = new Thickness(0, 0, 0, 7) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            TextBlock labelBlock = new TextBlock
            {
                Text = label,
                Foreground = LabelBrush,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 1, 0, 0)
            };
            Grid.SetColumn(labelBlock, 0);
            row.Children.Add(labelBlock);

            Grid.SetColumn(valueContent, 1);
            row.Children.Add(valueContent);
            body.Children.Add(row);
        }

        /// <summary>细进度条：用两段星号列切分，填充比例固定，不受布局宽度影响。</summary>
        private static Grid CreateMeter(double percent, Brush accent)
        {
            double filled = Math.Max(2, Math.Min(100, percent));

            Grid track = new Grid { Height = 5, Margin = new Thickness(0, 7, 0, 1) };
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(filled, GridUnitType.Star) });
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100 - filled, GridUnitType.Star) });

            Border background = new Border { Background = TrackBrush, CornerRadius = new CornerRadius(3) };
            Grid.SetColumnSpan(background, 2);

            Border fill = new Border { Background = accent, CornerRadius = new CornerRadius(3) };
            Grid.SetColumn(fill, 0);

            track.Children.Add(background);
            track.Children.Add(fill);
            return track;
        }

        private void RenderHint(string text, Brush brush)
        {
            StopSpinner();

            heroCard.Visibility = Visibility.Collapsed;
            overviewHost.Visibility = Visibility.Collapsed;
            overviewHost.Children.Clear();
            partialWarning.Visibility = Visibility.Collapsed;
            cardsGrid.Visibility = Visibility.Collapsed;
            leftColumn.Children.Clear();
            rightColumn.Children.Clear();

            bool error = ReferenceEquals(brush, ErrorBrush);

            hintPanel.Visibility = Visibility.Visible;
            hintPanel.Children.Clear();

            // 圆标：读取中是转动的环形进度，失败时是一个红点感叹号
            FrameworkElement badge = error ? CreateErrorBadge() : CreateSpinner();
            badge.HorizontalAlignment = HorizontalAlignment.Center;
            badge.Margin = new Thickness(0, 0, 0, 14);
            hintPanel.Children.Add(badge);

            hintPanel.Children.Add(new TextBlock
            {
                Text = text,
                Foreground = brush,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                LineHeight = 20
            });

            copyButton.IsEnabled = false;
        }

        /// <summary>环形进度：浅灰底环 + 蓝色四分之一弧，整体绕中心匀速旋转。</summary>
        private FrameworkElement CreateSpinner()
        {
            // 只用一个旋转中心：RotateTransform 的 (17,17)。
            // 如果再叠加 RenderTransformOrigin，两个轴心会叠加成 (34,34)，
            // 视觉上就变成绕着右下角画圈了。
            Grid host = new Grid
            {
                Width = 34,
                Height = 34
            };

            host.Children.Add(new Ellipse
            {
                Width = 28,
                Height = 28,
                Stroke = CreateBrush(0xE5, 0xE7, 0xEB),
                StrokeThickness = 3,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });

            host.Children.Add(new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M17,3 A14,14 0 0 1 31,17"),
                Stroke = AccentBlue,
                StrokeThickness = 3,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            });

            RotateTransform spin = new RotateTransform(0, 17, 17);
            host.RenderTransform = spin;

            spin.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation
            {
                From = 0,
                To = 360,
                Duration = TimeSpan.FromMilliseconds(900),
                RepeatBehavior = RepeatBehavior.Forever
            });

            _spinnerSpin = spin;
            return host;
        }

        /// <summary>读取失败时的静态标记，和读取中的环形进度区分开。</summary>
        private FrameworkElement CreateErrorBadge()
        {
            return new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(18),
                Background = CreateBrush(0xFE, 0xE2, 0xE2),
                Child = new TextBlock
                {
                    Text = "!",
                    FontSize = 17,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = ErrorBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }

        /// <summary>数据已经画出来了，停掉读取中的旋转动画。</summary>
        private void StopSpinner()
        {
            if (_spinnerSpin == null)
            {
                return;
            }

            _spinnerSpin.BeginAnimation(RotateTransform.AngleProperty, null);
            _spinnerSpin = null;
        }

        private static string Join(string first, string second)
        {
            if (string.IsNullOrWhiteSpace(first)) return string.IsNullOrWhiteSpace(second) ? null : second;
            if (string.IsNullOrWhiteSpace(second)) return first;
            return first + " · " + second;
        }

        private static string Fallback(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? "未知" : value;
        }

        private static string FirstNonEmpty(params string[] values)
        {
            foreach (string value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }
            return null;
        }

        /// <summary>从「62%」这类文本里取整数百分比，取不到返回 0（此时不画进度条）。</summary>
        private static double ParsePercent(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return 0;
            }

            double value = 0;
            bool any = false;
            foreach (char c in text)
            {
                if (c >= '0' && c <= '9')
                {
                    value = value * 10 + (c - '0');
                    any = true;
                }
                else if (any)
                {
                    break;
                }
            }

            if (!any)
            {
                return 0;
            }
            return Math.Max(0, Math.Min(100, value));
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "未知错误";
            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return lines.Length == 0 ? text.Trim() : lines[0].Trim();
        }

        private static Brush CreateBrush(byte r, byte g, byte b)
        {
            SolidColorBrush brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed)
            {
                return;
            }

            try
            {
                DragMove();
            }
            catch
            {
                // 鼠标已经松开时 DragMove 会抛异常，忽略
            }
        }

        private void refreshButton_Click(object sender, RoutedEventArgs e)
        {
            LoadAsync();
        }

        private void copyButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(_plainText.ToString());
                statusText.Text = "已复制";
            }
            catch (Exception)
            {
                statusText.Text = "复制失败";
            }
        }

        private void closeButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
                return;
            }

            if (e.Key == Key.F5)
            {
                e.Handled = true;
                LoadAsync();
            }
        }
    }
}
