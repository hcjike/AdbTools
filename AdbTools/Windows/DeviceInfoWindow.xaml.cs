using AdbTools.Common;
using AdbTools.bean;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

using Microsoft.Win32;

namespace AdbTools.Windows
{
    /// <summary>设备是否带有电池：证据不足时保持未知，不把读取失败误判成无电池。</summary>
    public enum BatteryPresence
    {
        Unknown,
        Present,
        Absent
    }

    /// <summary>
    /// 一次读取的设备状态快照：系统版本、电池、存储、内存、处理器、网络与屏幕参数。
    /// 读取命令都是只读的；设备已获 root 授权时经 su 提权执行，否则按普通 shell 权限读取。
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

        public string BatteryLevel { get; set; }
        public string BatteryStatus { get; set; }
        public string BatteryPower { get; set; }

        /// <summary>综合 dumpsys、power_supply 节点与电池物理量判定出的电池存在状态。</summary>
        public BatteryPresence BatteryPresenceState { get; set; }

        // 电池存在判定用的原始证据，由 ParseBattery / ParsePower / ParsePowerSupply 填充
        public bool? BatteryDumpsysPresent { get; set; }
        public bool BatteryDumpsysPhysical { get; set; }
        public bool BatteryDumpsysServiceMissing { get; set; }
        public bool BatterySysfsScanOk { get; set; }
        public bool BatterySysfsBatteryNode { get; set; }
        public bool BatterySysfsPresentZero { get; set; }
        public bool BatteryCapacityEvidence { get; set; }

        /// <summary>是否接着外部电源，AC、USB、无线任一为真。</summary>
        public bool BatteryPlugged { get; set; }
        public string BatteryTemperature { get; set; }
        public string BatteryVoltage { get; set; }
        public string BatteryHealth { get; set; }

        /// <summary>电池健康度（当前满电容量 / 设计容量），设备不给设计容量时为空。</summary>
        public string BatteryHealthPercent { get; set; }

        /// <summary>当前满电容量，形如「2946 mAh」；优先取设备电量计，缺失时用系统学习值或充电计数反推。</summary>
        public string BatteryCapacity { get; set; }

        /// <summary>满电容量不是设备电量计直接上报，而是估算或系统学习得到的。</summary>
        public bool BatteryCapacityEstimated { get; set; }

        /// <summary>满电容量取自 dumpsys batterystats 的系统学习值，而不是充电计数反推。</summary>
        public bool BatteryCapacitySystemLearned { get; set; }

        /// <summary>设计容量，形如「2940 mAh」；设备未提供时为空。</summary>
        public string BatteryDesign { get; set; }

        /// <summary>
        /// 电量计上报的容量是否可疑：设计容量比满电容量少一个数量级时置位，
        /// 说明固件里的电池 profile 写错了，上报容量可能明显小于实际容量。
        /// </summary>
        public bool BatteryCapacitySuspect { get; set; }

        /// <summary>本轮是否真正读到了电量计或供电轨的 uevent 文本；用于区分「读取失败」和「设备不支持」。</summary>
        public bool PowerRead { get; set; }

        /// <summary>电池端电压，仅在校验出可靠电流时填充。</summary>
        public string PowerVoltage { get; set; }

        /// <summary>电池电流，带「放电 / 充电」方向；方向未知时只写电流值。</summary>
        public string PowerCurrent { get; set; }

        /// <summary>放电时的整机总功耗，由电池电压 × 电流计算。</summary>
        public string PowerTotal { get; set; }

        /// <summary>充电时的电池输入功率，由电池电压 × 电流计算。</summary>
        public string PowerCharge { get; set; }

        /// <summary>充放电状态未知时的电池侧功率，由电池电压 × 电流计算。</summary>
        public string PowerBattery { get; set; }

        /// <summary>非电池供电轨的输入功率，形如「USB 5.12 V · 0.45 A · 2.30 W」。</summary>
        public string PowerInput { get; set; }

        /// <summary>关键指标圆盘中心的功耗文字，形如「4.75 W」。</summary>
        public string PowerGaugeValue { get; set; }

        /// <summary>关键指标圆盘下方的功耗说明，如「放电中 · 整机功耗」。</summary>
        public string PowerGaugeDetail { get; set; }

        /// <summary>用于绘制功耗圆盘的数值，单位 W；0 表示当前没有可显示的功耗。</summary>
        public double PowerGaugeWatt { get; set; }

        /// <summary>dumpsys battery 的 Charge counter，单位 µAh；设备不提供时为 0。</summary>
        public long ChargeCounter { get; set; }

        /// <summary>/proc/uptime 第一列的秒数，用于计算两次采样的间隔。</summary>
        public double UptimeSeconds { get; set; }

        /// <summary>电池上报电流的幅值，单位 A，方向按电池状态；仅用于功耗可信度校验。</summary>
        public double PowerCurrentAmps { get; set; }

        /// <summary>
        /// 设备上报的电流与电量计数器对不上，疑似固定假值：置位后功耗卡片上显示「疑似固定值」标签，
        /// 悬停说明原因，数据仍展示但提示仅供参考。
        /// </summary>
        public bool PowerSuspect { get; set; }

        /// <summary>功耗卡片是否至少有一项可靠数据可显示。</summary>
        public static bool HasPowerData(DeviceInfoSnapshot info)
        {
            return info != null && (!string.IsNullOrWhiteSpace(info.PowerVoltage)
                || !string.IsNullOrWhiteSpace(info.PowerCurrent)
                || !string.IsNullOrWhiteSpace(info.PowerTotal)
                || !string.IsNullOrWhiteSpace(info.PowerCharge)
                || !string.IsNullOrWhiteSpace(info.PowerBattery)
                || !string.IsNullOrWhiteSpace(info.PowerInput));
        }

        // 功耗可信度校验的基准采样：窗口起点时刻、电量计数与窗口内电流幅值区间
        private bool _powerBaseValid;
        private double _powerBaseUptime;
        private long _powerBaseCounter;
        private double _powerBaseAmps;
        private double _powerMinAmps;
        private double _powerMaxAmps;

        /// <summary>校验窗口：上报电流与电量计数超过这么久（秒）都没变化就判为可疑。</summary>
        private const double PowerCheckMinSeconds = 15;

        /// <summary>
        /// 把上一次快照的采样基准带到新快照：全量刷新会重建快照，带上基准后手动刷新或重新加载
        /// 也能接着上一次的采样做校验；已判定为固定值的结论同样保留到窗口关闭。
        /// </summary>
        public void AdoptPowerBaseline(DeviceInfoSnapshot previous)
        {
            if (previous == null)
            {
                return;
            }

            _powerBaseValid = previous._powerBaseValid;
            _powerBaseUptime = previous._powerBaseUptime;
            _powerBaseCounter = previous._powerBaseCounter;
            _powerBaseAmps = previous._powerBaseAmps;
            _powerMinAmps = previous._powerMinAmps;
            _powerMaxAmps = previous._powerMaxAmps;
            PowerSuspect = previous.PowerSuspect;
        }

        /// <summary>
        /// 用电量计数器与电流波动核对上报值：真实电量计在充电 / 放电时会按电流累积 Charge counter，
        /// 相隔一段时间后计数应变化约「电流 × 时间」。窗口达到 15 秒时，若计数几乎不动、
        /// 窗口内电流读数也没有变化（最大值与最小值之差不超过 1 mA 或均值的 0.2%），
        /// 说明设备上报的是固定假值，标记 PowerSuspect 让界面隐藏功耗。
        /// 至少需要两次采样（定时刷新自动累积）。
        /// </summary>
        public void ValidatePowerCredibility()
        {
            if (PowerSuspect)
            {
                return;
            }

            bool charging = string.Equals(BatteryStatus, "充电中", StringComparison.Ordinal);
            bool discharging = string.Equals(BatteryStatus, "放电中", StringComparison.Ordinal);
            if ((!charging && !discharging) || PowerCurrentAmps < 0.05
                || ChargeCounter <= 0 || UptimeSeconds <= 0)
            {
                // 状态不在充放电或数据缺失时没法比对，丢掉基准下次重新采样
                _powerBaseValid = false;
                return;
            }

            if (!_powerBaseValid)
            {
                _powerBaseValid = true;
                _powerBaseUptime = UptimeSeconds;
                _powerBaseCounter = ChargeCounter;
                _powerBaseAmps = PowerCurrentAmps;
                _powerMinAmps = PowerCurrentAmps;
                _powerMaxAmps = PowerCurrentAmps;
                return;
            }

            if (PowerCurrentAmps < _powerMinAmps) _powerMinAmps = PowerCurrentAmps;
            if (PowerCurrentAmps > _powerMaxAmps) _powerMaxAmps = PowerCurrentAmps;

            double elapsed = UptimeSeconds - _powerBaseUptime;
            if (elapsed < PowerCheckMinSeconds)
            {
                return;
            }

            // 充电时计数应增加、放电时应减少；不到理论变化 10% 视为计数没动
            double expectedUah = PowerCurrentAmps * 1000000.0 * elapsed / 3600.0;
            double progress = charging
                ? ChargeCounter - _powerBaseCounter
                : _powerBaseCounter - ChargeCounter;
            bool stalled = progress < expectedUah * 0.1;

            // 窗口内电流读数始终没变：真实负载 / 充电电流即使稳定也会有少量波动，
            // 与计数不动同时满足才判可疑，降低计数刷新粒度造成的误判
            double tolerance = Math.Max(0.001, PowerCurrentAmps * 0.002);
            bool fixedCurrent = _powerMaxAmps - _powerMinAmps <= tolerance;
            if (stalled && fixedCurrent)
            {
                PowerSuspect = true;
                return;
            }

            // 没判可疑时把当前采样推进为下一轮基准，滚动继续核对
            _powerBaseUptime = UptimeSeconds;
            _powerBaseCounter = ChargeCounter;
            _powerBaseAmps = PowerCurrentAmps;
            _powerMinAmps = PowerCurrentAmps;
            _powerMaxAmps = PowerCurrentAmps;
        }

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

        /// <summary>各核心使用率，形如 cpu0、cpu1…；拿不到分行数据时为空。</summary>
        public List<CpuCoreReading> CpuCoreUsages { get; set; } = new List<CpuCoreReading>();

        /// <summary>一个 CPU 核心的使用率，形如「cpu0 12%」。</summary>
        public sealed class CpuCoreReading
        {
            public string Name { get; set; }
            public string Value { get; set; }
        }

        /// <summary>各核心当前频率，悬停明细里跟在使用率后面显示。</summary>
        public List<CpuFreqReading> CpuFreqs { get; set; } = new List<CpuFreqReading>();

        /// <summary>芯片平台，取 ro.soc.model / ro.board.platform / ro.hardware 中第一个有值的。</summary>
        public string Soc { get; set; }

        /// <summary>内核版本，uname -r。</summary>
        public string KernelVersion { get; set; }

        /// <summary>Bootloader 状态，由 ro.boot.verifiedbootstate 翻译成「已解锁 / 未解锁」。</summary>
        public string BootState { get; set; }

        /// <summary>是否检测到 su。</summary>
        public string RootState { get; set; }

        /// <summary>GPU 型号与 GLES 版本。</summary>
        public string Gpu { get; set; }

        /// <summary>屏幕刷新率，如「120 Hz」。</summary>
        public string RefreshRate { get; set; }

        /// <summary>当前连接的 WiFi 名称。</summary>
        public string WifiSsid { get; set; }

        /// <summary>WiFi 信号、速率与频段，如「-67 dBm · 864 Mbps · 5 GHz」。</summary>
        public string WifiSignal { get; set; }

        /// <summary>温控状态，0 正常，数值越大降频越狠。</summary>
        public string ThermalStatus { get; set; }

        /// <summary>一个 CPU 核心的频率，形如「cpu0 1.80 GHz / 最高 2.84 GHz」。</summary>
        public sealed class CpuFreqReading
        {
            public string Name { get; set; }
            public string Current { get; set; }

            /// <summary>这颗核心的总频率（硬件最高频率）。</summary>
            public string Max { get; set; }
        }

        /// <summary>各硬件温度，按 CPU / GPU / 内存 / SoC 等标签整理，取同类传感器最高值。</summary>
        public List<TempReading> Temperatures { get; set; } = new List<TempReading>();

        /// <summary>一条硬件温度读数。</summary>
        public sealed class TempReading
        {
            public string Label { get; set; }
            public string Value { get; set; }

            /// <summary>同类传感器的逐个读数明细（悬停查看）；只有一个传感器时为空。</summary>
            public string Detail { get; set; }
        }

        /// <summary>CPU 占用最高的若干个进程，按占整机 CPU 的百分比降序排列。</summary>
        public List<ProcessCpuReading> Processes { get; set; } = new List<ProcessCpuReading>();

        /// <summary>一条进程 CPU 占用。</summary>
        public sealed class ProcessCpuReading
        {
            public string Name { get; set; }
            public string Value { get; set; }
            public double Percent { get; set; }
        }

        public string NetworkInterface { get; set; }
        public string IpAddress { get; set; }

        /// <summary>本轮是否以 su 提权身份读取：设备已获 root 授权且 shell 自身不是 root 时为 true。</summary>
        public bool Elevated { get; set; }

        public string ScreenSize { get; set; }
        public string ScreenDensity { get; set; }
        public string Brightness { get; set; }
        public string ScreenTimeout { get; set; }
        public string AutoRotate { get; set; }

        /// <summary>
        /// 读取设备信息时使用的权限方式：不同 root 方案的 su 命令行语法不一样，
        /// 现代 su 支持 su -c，旧版 AOSP su 只接受 uid 参数，需要 su 0 sh -c 的形式。
        /// </summary>
        public enum PrivilegeMode
        {
            /// <summary>普通 shell 权限。</summary>
            None,

            /// <summary>adb shell 自身已是 root（adb root 或模拟器），命令无需 su 包裹。</summary>
            ShellRoot,

            /// <summary>su -c '脚本'，Magisk、KernelSU 等现代 su。</summary>
            SuCommand,

            /// <summary>su 0 sh -c '脚本'，旧版 AOSP su 不支持 -c。</summary>
            SuUser
        }

        /// <summary>
        /// 拼出读取全部信息的单条 shell 命令（mode 为 su 提权方式时整段脚本以 root 身份执行）：
        /// 取值项用独立标记，避免某个属性为空时后续取值错位；多行输出集中在 BAT/MEM/DISK/CPU/IP/WM/THERM 段落里。
        /// 每段之间用分号隔开，某一段失败或没输出只影响它自己。
        /// 温度与温控这些慢项排在后面，让前面的核心字段先返回；
        /// CPU 与进程的两轮采样固定在整条命令最后，窗口里只有 sleep，本工具自身的命令开销不进分母。
        /// </summary>
        public static string BuildCommand(string adbPath, string serialArg, PrivilegeMode mode = PrivilegeMode.None)
        {
            string script =
                "echo @@B; getprop ro.product.brand"
                + "; echo @@D; getprop ro.product.model"
                + "; echo @@N; getprop ro.product.manufacturer"
                + "; echo @@R; getprop ro.build.version.release"
                + "; echo @@S; getprop ro.build.version.sdk"
                + "; echo @@P; getprop ro.build.version.security_patch"
                + "; echo @@A; getprop ro.product.cpu.abi"
                + "; echo @@I; getprop ro.serialno"
                + "; echo @@U; getprop ro.build.display.id"
                // 芯片平台取三个属性里第一个有值的：新系统有 ro.soc.model，老设备只有 board.platform
                + "; echo @@SOC; getprop ro.soc.model"
                + "; echo @@BRD; getprop ro.board.platform"
                + "; echo @@HW; getprop ro.hardware"
                + "; echo @@KER; uname -r"
                // verifiedbootstate：green 未解锁 / orange 已解锁 / yellow 自签 / red 校验失败
                + "; echo @@BL; getprop ro.boot.verifiedbootstate"
                + "; echo @@SU; which su"
                + "; echo @@T; cat /proc/uptime"
                + "; echo @@BR; settings get system screen_brightness"
                + "; echo @@BM; settings get system screen_brightness_mode"
                + "; echo @@TO; settings get system screen_off_timeout"
                + "; echo @@AR; settings get system accelerometer_rotation"
                + "; echo @@BAT; dumpsys battery"
                // 满电与设计容量一次扫全部供电轨，battery 读不到时还能从 bms / fuel_gauge / mtk-gauge 取
                + "; echo @@BATF; grep -H . /sys/class/power_supply/*/charge_full 2>/dev/null"
                + "; echo @@BATD; grep -H . /sys/class/power_supply/*/charge_full_design 2>/dev/null"
                // 电量计与供电轨一次批量读，字段名自带 POWER_SUPPLY_ 前缀；
                // 只取真实节点，不支持的机型输出为空，后续整卡隐藏
                + "; echo @@PWR; grep -H . /sys/class/power_supply/*/uevent 2>/dev/null"
                // 电池存在判定：确认该目录是否存在并列出节点名与 type，
                // 区分「目录读得到但没有电池节点」和「整批读取失败」
                + "; echo @@PSL; if [ -d /sys/class/power_supply ]; then echo DIR_OK;"
                + " ls /sys/class/power_supply 2>/dev/null;"
                + " grep -H . /sys/class/power_supply/*/type 2>/dev/null; else echo DIR_MISSING; fi"
                // 容量兜底：属性文件与 uevent 都拿不到时，才读系统按充放电积分学到的容量，
                // 避免每次都跑 batterystats 拖慢读取
                + "; echo @@BATS; if ! grep -q . /sys/class/power_supply/*/charge_full 2>/dev/null"
                + " && ! grep -q 'POWER_SUPPLY_CHARGE_FULL=' /sys/class/power_supply/*/uevent 2>/dev/null;"
                + " then dumpsys batterystats 2>/dev/null | grep 'Estimated battery capacity'; fi"
                // 部分 MTK 机型的 battery/uevent 把电流报成 0，真实电流只在 mtk-gauge 节点里且需要 root
                + "; echo @@GAUGE; cat /sys/class/power_supply/mtk-gauge/current_now 2>/dev/null"
                + "; echo @@MEM; cat /proc/meminfo"
                + "; echo @@DISK; df -k /data"
                + "; echo @@CPU; cat /proc/cpuinfo"
                // 各核心的当前频率与最高频率：一次 grep 批量读，
                // 不要按核心起子进程，8 核能省掉二十多次 fork
                + "; echo @@FREQ; grep -H . /sys/devices/system/cpu/cpu*/cpufreq/scaling_cur_freq /sys/devices/system/cpu/cpu*/cpufreq/cpuinfo_max_freq /sys/devices/system/cpu/cpu*/cpufreq/scaling_max_freq 2>/dev/null"
                + "; echo @@IP; ip -f inet addr show"
                + "; echo @@WM; wm size; wm density"
                // 屏幕刷新率：显示管理模式里默认值与峰值两个字段，比 settings 里的 null 靠谱
                + "; echo @@DISP; dumpsys display 2>/dev/null | grep -E 'mDefaultRefreshRate'"
                // GPU 型号与 GLES 版本；不能用 grep -m，提前退出会让 dumpsys 收到 SIGPIPE 报错
                + "; echo @@GPU; dumpsys SurfaceFlinger 2>/dev/null | grep -E 'GLES:'"
                // WiFi 名称、信号、速率与频段；部分机型没有 cmd wifi，报错直接丢弃
                + "; echo @@WIFI; cmd wifi status 2>/dev/null"
                // 温度放最后：thermal_zone 多的设备这一项最慢，不能拖住前面的字段。
                // 用一次 grep 批量读全部 zone，别在 for 循环里对每个 zone 起两次子 shell
                // （94 个 zone 的循环要 2.4 秒，批量读只要约 0.1 秒）。
                + "; echo @@THERM; grep -H . /sys/class/thermal/thermal_zone*/type /sys/class/thermal/thermal_zone*/temp 2>/dev/null"
                // thermalservice 顺带给出「Thermal Status」温控等级，所以每次都读一遍；
                // thermal_zone 读不到时（部分机型限制权限）它也充当温度兜底。
                // 不用 { } 分组，cmd 转发参数时会破坏大括号
                + "; echo @@THS; dumpsys thermalservice 2>/dev/null"
                // 采样区单独放在整条命令最后，前面所有读操作（dumpsys、grep、df…）都跑完再开始：
                // 第一轮进程快照 → 读聚合 cpu 行 → 静置 1 秒 → 再读聚合行 → 第二轮快照。
                // 窗口里只剩 sleep，命令自己起的短命进程（cat/grep/dumpsys）不会挤进分母，
                // 进程占用合计才能和整机 CPU 使用率对上；1 秒也让 jiffies 有足够增量，不再是 0。
                + "; echo @@PROC1; cat /proc/[0-9]*/stat 2>/dev/null"
                + "; echo @@CPUSTAT; grep '^cpu' /proc/stat"
                + "; sleep 1"
                + "; echo @@CPUSTAT2; grep '^cpu' /proc/stat"
                // 第二轮快照同样紧跟在聚合行之后，cmdline 的批量读放在采样区外，
                // 顺带给 stat 里被截断的 comm 补上完整进程名或包名
                + "; echo @@PROC2; cat /proc/[0-9]*/stat 2>/dev/null"
                + "; grep -a -H . /proc/[0-9]*/cmdline 2>/dev/null";

            return BuildShellCommand(adbPath, serialArg, script, mode);
        }

        /// <summary>
        /// 定时刷新用的轻量命令：只读会变化的统计项，包括运行时长、电池、内存、存储、
        /// CPU 占用与频率、硬件温度与温控等级；品牌、型号、系统版本等固定信息不再重读。
        /// 标记与解析规则和全量命令一致，走同一个增量解析器。
        /// </summary>
        public static string BuildLiveCommand(string adbPath, string serialArg, PrivilegeMode mode = PrivilegeMode.None)
        {
            string script =
                "echo @@T; cat /proc/uptime"
                + "; echo @@BAT; dumpsys battery"
                // 满电容量与设计容量一起读：全供电轨扫描与全量命令保持一致，健康度要两者都在才能算
                + "; echo @@BATF; grep -H . /sys/class/power_supply/*/charge_full 2>/dev/null"
                + "; echo @@BATD; grep -H . /sys/class/power_supply/*/charge_full_design 2>/dev/null"
                + "; echo @@PWR; grep -H . /sys/class/power_supply/*/uevent 2>/dev/null"
                // 电池存在判定与全量命令保持一致，定时刷新时也能维持状态
                + "; echo @@PSL; if [ -d /sys/class/power_supply ]; then echo DIR_OK;"
                + " ls /sys/class/power_supply 2>/dev/null;"
                + " grep -H . /sys/class/power_supply/*/type 2>/dev/null; else echo DIR_MISSING; fi"
                // MTK 电流兜底节点与全量命令保持一致，定时刷新也能读到功耗
                + "; echo @@GAUGE; cat /sys/class/power_supply/mtk-gauge/current_now 2>/dev/null"
                + "; echo @@MEM; cat /proc/meminfo"
                + "; echo @@DISK; df -k /data"
                + "; echo @@FREQ; grep -H . /sys/devices/system/cpu/cpu*/cpufreq/scaling_cur_freq /sys/devices/system/cpu/cpu*/cpufreq/cpuinfo_max_freq /sys/devices/system/cpu/cpu*/cpufreq/scaling_max_freq 2>/dev/null"
                + "; echo @@THERM; grep -H . /sys/class/thermal/thermal_zone*/type /sys/class/thermal/thermal_zone*/temp 2>/dev/null"
                // 温控等级只能从 thermalservice 取，每轮都读；thermal_zone 不可读时它也充当温度兜底
                + "; echo @@THS; dumpsys thermalservice 2>/dev/null"
                // 采样区放在最后：第一轮快照 → 聚合 cpu 行 → 静置 1 秒 → 聚合行 → 第二轮快照。
                // 窗口里只有 sleep，dumpsys/cat 这些短命进程的 CPU 不会把分母撑大，
                // 进程占用合计与整机使用率才是同一个口径
                + "; echo @@PROC1; cat /proc/[0-9]*/stat 2>/dev/null"
                + "; echo @@CPUSTAT; grep '^cpu' /proc/stat"
                + "; sleep 1"
                + "; echo @@CPUSTAT2; grep '^cpu' /proc/stat"
                + "; echo @@PROC2; cat /proc/[0-9]*/stat 2>/dev/null"
                + "; grep -a -H . /proc/[0-9]*/cmdline 2>/dev/null";

            return BuildShellCommand(adbPath, serialArg, script, mode);
        }

        /// <summary>
        /// 组装读取命令：普通读取与 shell 已 root 时直接走 adb shell；提权时整段脚本按 su 语法包裹。
        /// 脚本里的单引号按 POSIX 规则转义成 '\''，避免和包裹引号冲突。
        /// </summary>
        private static string BuildShellCommand(string adbPath, string serialArg, string script, PrivilegeMode mode)
        {
            if (mode != PrivilegeMode.SuCommand && mode != PrivilegeMode.SuUser)
            {
                return adbPath + " -s " + serialArg + " shell \"" + script + "\"";
            }

            string quoted = script.Replace("'", "'\\''");
            string elevated = mode == PrivilegeMode.SuUser
                ? "su 0 sh -c '" + quoted + "'"
                : "su -c '" + quoted + "'";
            return adbPath + " -s " + serialArg + " shell \"" + elevated + "\"";
        }

        /// <summary>
        /// 探测当前读取权限的轻量命令：先看 shell 自身身份，再分别试 su -c 与 su 0 两种语法。
        /// 现代 su 支持 -c，旧版 AOSP su 只接受 uid 参数，两种输出都看才能识别对应的提权方式；
        /// su 未授权时会在设备上弹授权框，超时由调用方按普通权限回退；末尾的 : 保证退出码为 0。
        /// </summary>
        public static string BuildPrivilegeProbeCommand(string adbPath, string serialArg)
        {
            const string script =
                "echo @@ID; id"
                + "; echo @@SUC; su -c id 2>/dev/null"
                + "; echo @@SU0; su 0 id 2>/dev/null"
                + "; :";

            return adbPath + " -s " + serialArg + " shell \"" + script + "\"";
        }

        /// <summary>
        /// 解析探测命令的输出：@@ID 段是 shell 自身身份，@@SUC 段是 su -c 的身份，@@SU0 段是 su 0 的身份，
        /// 出现 uid=0( 即表示该段具备 root 身份。shell 自身已是 root 时不必再用 su 包裹；
        /// 现代 su 优先，只有 su -c 不可用时才落到旧版 su 0 的形式。
        /// </summary>
        public static PrivilegeMode ParsePrivilegeProbe(string output)
        {
            bool shellRoot = false;
            bool suCommand = false;
            bool suUser = false;
            if (string.IsNullOrEmpty(output))
            {
                return PrivilegeMode.None;
            }

            string section = null;
            foreach (string raw in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                // 命令回显行里同时含 shell 与标记，不能当成分段标记
                if (line.StartsWith("@@", StringComparison.Ordinal)
                    && line.IndexOf("shell", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    section = line.Substring(2).Trim();
                    continue;
                }

                if (line.IndexOf("uid=0(", StringComparison.Ordinal) < 0)
                {
                    continue;
                }

                if (string.Equals(section, "ID", StringComparison.OrdinalIgnoreCase))
                {
                    shellRoot = true;
                }
                else if (string.Equals(section, "SUC", StringComparison.OrdinalIgnoreCase))
                {
                    suCommand = true;
                }
                else if (string.Equals(section, "SU0", StringComparison.OrdinalIgnoreCase))
                {
                    suUser = true;
                }
            }

            if (shellRoot) return PrivilegeMode.ShellRoot;
            if (suCommand) return PrivilegeMode.SuCommand;
            if (suUser) return PrivilegeMode.SuUser;
            return PrivilegeMode.None;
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
                try
                {
                    ApplySection(_value, section, _simple, _multi);
                }
                catch
                {
                    // 单段解析出错只丢这一段，不能中断整条命令的读取
                }

                // 无论解析成败都算「这一段到过了」，后续填充流程才不会卡在等待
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
                case "SOC":
                case "BRD":
                case "HW":
                    value.Soc = Pick(Get(simple, "SOC"), Get(simple, "BRD"), Get(simple, "HW"));
                    break;
                case "KER":
                    value.KernelVersion = Get(simple, "KER");
                    break;
                case "BL":
                    value.BootState = FormatBootState(Get(simple, "BL"));
                    break;
                case "SU":
                    // which su 没找到时输出为空，同样算一条有效结果
                    value.RootState = string.IsNullOrWhiteSpace(Get(simple, "SU")) ? L.Get("S2021") : L.Get("S2022");
                    break;
                case "T":
                    value.Uptime = FormatUptime(Get(simple, "T"));
                    double uptimeSeconds = ParseUptimeSeconds(Get(simple, "T"));
                    if (uptimeSeconds >= 0)
                    {
                        value.UptimeSeconds = uptimeSeconds;
                    }
                    break;
                case "BR":
                case "BM":
                    value.Brightness = FormatBrightness(Get(simple, "BR"), Get(simple, "BM"));
                    break;
                case "TO":
                    value.ScreenTimeout = FormatTimeout(Get(simple, "TO"));
                    break;
                case "AR":
                    value.AutoRotate = FormatToggle(Get(simple, "AR"), L.Get("S0852"), L.Get("S2023"));
                    break;
                case "BAT":
                case "BATF":
                case "BATD":
                    // 健康度要等 BATF/BATD 到了才能算，三个段落都走同一次解析
                    ParseBattery(value, Text(multi, "BAT"), Text(multi, "BATF"), Text(multi, "BATD"),
                        Text(multi, "PWR"), Text(multi, "BATS"));
                    break;
                case "PWR":
                    ParsePower(value, Text(multi, "PWR"));
                    // uevent 里也可能带 CHARGE_FULL，解析完供电轨后重算一次容量与健康度
                    ParseBattery(value, Text(multi, "BAT"), Text(multi, "BATF"), Text(multi, "BATD"),
                        Text(multi, "PWR"), Text(multi, "BATS"));
                    break;
                case "BATS":
                    ParseBattery(value, Text(multi, "BAT"), Text(multi, "BATF"), Text(multi, "BATD"),
                        Text(multi, "PWR"), Text(multi, "BATS"));
                    break;
                case "PSL":
                    ParsePowerSupply(value, Text(multi, "PSL"));
                    break;
                case "GAUGE":
                    // MTK 机型的电池电流兜底：PWR 段已解析完，只有电池电流缺失时才会生效
                    ApplyGaugeCurrent(value, Text(multi, "GAUGE"));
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
                case "CPUSTAT2":
                    // 两轮采样分在两个段落里，拼起来交给同一个解析器
                    ParseCpuUsage(value, Text(multi, "CPUSTAT") + "\n" + Text(multi, "CPUSTAT2"));
                    break;
                case "PROC2":
                    // 进程榜单同样靠两轮差值，分母复用 /proc/stat 聚合行的总 jiffies 增量
                    ParseProcessUsage(value, Text(multi, "PROC1"), Text(multi, "PROC2"),
                        Text(multi, "CPUSTAT"), Text(multi, "CPUSTAT2"));
                    break;
                case "FREQ":
                    ParseCpuFreqs(value, Text(multi, "FREQ"));
                    break;
                case "THERM":
                case "THS":
                    ParseThermal(value, Text(multi, "THERM"), Text(multi, "THS"));
                    value.ThermalStatus = ParseThermalStatus(Text(multi, "THS"));
                    break;
                case "IP":
                    ParseNetwork(value, Text(multi, "IP"));
                    break;
                case "WIFI":
                    ParseWifi(value, Text(multi, "WIFI"));
                    break;
                case "WM":
                    ParseDisplay(value, Text(multi, "WM"));
                    break;
                case "DISP":
                    value.RefreshRate = ParseRefreshRate(Text(multi, "DISP"));
                    break;
                case "GPU":
                    value.Gpu = ParseGpu(Text(multi, "GPU"));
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
                case "SOC":
                case "BRD":
                case "HW":
                case "KER":
                case "BL":
                case "SU":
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


        private static void ParseBattery(DeviceInfoSnapshot value, string text, string chargeFullText,
            string chargeDesignText, string powerText, string batteryStatsText)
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
                    case "present":
                        {
                            if (item.Equals("true", StringComparison.OrdinalIgnoreCase) || item == "1")
                            {
                                value.BatteryDumpsysPresent = true;
                            }
                            else if (item.Equals("false", StringComparison.OrdinalIgnoreCase) || item == "0")
                            {
                                value.BatteryDumpsysPresent = false;
                            }
                        }
                        break;
                    case "AC powered": ac = item.Equals("true", StringComparison.OrdinalIgnoreCase); break;
                    case "USB powered": usb = item.Equals("true", StringComparison.OrdinalIgnoreCase); break;
                    case "Wireless powered": wireless = item.Equals("true", StringComparison.OrdinalIgnoreCase); break;
                }
            }

            if (text.IndexOf("Can't find service", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("Unable to find service", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                value.BatteryDumpsysServiceMissing = true;
            }

            if (level >= 0)
            {
                int percent = scale > 0 ? level * 100 / scale : level;
                value.BatteryLevel = percent.ToString(CultureInfo.InvariantCulture) + "%";
            }

            value.BatteryStatus = DescribeBatteryStatus(status);
            value.BatteryHealth = DescribeBatteryHealth(health);
            value.ChargeCounter = counter;

            List<string> powers = new List<string>();
            if (usb) powers.Add("USB");
            if (ac) powers.Add(L.Get("S2024"));
            if (wireless) powers.Add(L.Get("S2025"));
            value.BatteryPlugged = powers.Count > 0;
            value.BatteryPower = powers.Count == 0 ? L.Get("S2026") : string.Join(" + ", powers) + " " + L.Get("S2027");

            int millivolts;
            if (int.TryParse(voltage, out millivolts) && millivolts > 0)
            {
                value.BatteryVoltage = (millivolts / 1000.0).ToString("0.00", CultureInfo.InvariantCulture) + " V";
                value.BatteryDumpsysPhysical = true;
            }

            if (counter > 0)
            {
                value.BatteryDumpsysPhysical = true;
            }

            int tenths;
            if (int.TryParse(temperature, out tenths))
            {
                value.BatteryTemperature = (tenths / 10.0).ToString("0.0", CultureInfo.InvariantCulture) + " ℃";
            }

            // 容量优先读 sysfs 属性；属性没权限时从同一批 uevent 里的 CHARGE_FULL 取
            long full = PickCapacityMicro(chargeFullText, powerText, "charge_full", "CHARGE_FULL");
            long designRaw = PickCapacityMicro(chargeDesignText, powerText, "charge_full_design", "CHARGE_FULL_DESIGN");
            long design = NormalizeDesign(designRaw);
            long learnedMilli = ParseLearnedCapacity(batteryStatsText);

            bool estimated;
            bool systemLearned;
            value.BatteryCapacity = DescribeCapacity(full, design, counter, level, scale, learnedMilli,
                out estimated, out systemLearned);
            value.BatteryCapacityEstimated = estimated;
            value.BatteryCapacitySystemLearned = systemLearned;
            value.BatteryDesign = FormatMilliAmpHours(design / 1000);
            value.BatteryCapacitySuspect = designRaw > 0 && designRaw < MinPlausibleDesignMicro;
            value.BatteryHealthPercent = DescribeHealthPercent(full, design);

            if (full > 0 || designRaw > 0 || learnedMilli > 0)
            {
                value.BatteryCapacityEvidence = true;
            }

            ResolveBatteryPresence(value);
        }

        /// <summary>
        /// 综合电池存在证据得出最终判定：明确报无电池或节点 present=0 直接判无电池；
        /// 有电池节点、dumpsys 报出真实电压 / 计数或存在容量数据则判有电池；
        /// 确认 sysfs 读得到且没有电池节点、或电池服务明确不存在时判无电池；
        /// 其余证据不足的情况保持未知，避免读取失败被当成无电池。
        /// </summary>
        internal static void ResolveBatteryPresence(DeviceInfoSnapshot value)
        {
            if (value.BatteryDumpsysPresent == false || value.BatterySysfsPresentZero)
            {
                value.BatteryPresenceState = BatteryPresence.Absent;
                return;
            }

            if (value.BatterySysfsBatteryNode
                || value.BatteryDumpsysPhysical
                || value.BatteryCapacityEvidence)
            {
                value.BatteryPresenceState = BatteryPresence.Present;
                return;
            }

            if ((value.BatterySysfsScanOk && !value.BatterySysfsBatteryNode)
                || value.BatteryDumpsysServiceMissing)
            {
                value.BatteryPresenceState = BatteryPresence.Absent;
                return;
            }

            value.BatteryPresenceState = BatteryPresence.Unknown;
        }

        /// <summary>
        /// 解析 /sys/class/power_supply/*/uevent：读取电量计电流与各供电轨，
        /// 只有单位、量级与方向都通过校验的项才落到快照，其余保持空值由界面隐藏。
        /// </summary>
        private static void ParsePower(DeviceInfoSnapshot value, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            Dictionary<string, Dictionary<string, string>> rails =
                new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                string rail = RailName(line.Substring(0, colon));
                if (string.IsNullOrEmpty(rail))
                {
                    continue;
                }

                string body = line.Substring(colon + 1);
                int equal = body.IndexOf('=');
                if (equal <= 0)
                {
                    continue;
                }

                string key = body.Substring(0, equal).Trim();
                string item = body.Substring(equal + 1).Trim();
                if (key.Length == 0)
                {
                    continue;
                }

                Dictionary<string, string> map;
                if (!rails.TryGetValue(rail, out map))
                {
                    map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    rails[rail] = map;
                }

                map[key] = item;
            }

            if (rails.Count == 0)
            {
                return;
            }

            value.PowerRead = true;
            value.BatterySysfsScanOk = true;

            Dictionary<string, string> battery = PickPowerRail(rails, "battery", "bms", "fuel_gauge");
            if (battery == null)
            {
                foreach (Dictionary<string, string> rail in rails.Values)
                {
                    if (string.Equals(GetPowerField(rail, "TYPE"), "Battery", StringComparison.OrdinalIgnoreCase))
                    {
                        battery = rail;
                        break;
                    }
                }
            }

            if (battery != null)
            {
                value.BatterySysfsBatteryNode = true;
                if (string.Equals(GetPowerField(battery, "PRESENT"), "0", StringComparison.Ordinal))
                {
                    value.BatterySysfsPresentZero = true;
                }
            }

            double volts;
            long microVolts;
            bool hasVoltage = TryParseBatteryVoltage(value.BatteryVoltage, out volts, out microVolts);
            if (battery != null)
            {
                double railVolts;
                long railMicroVolts;
                if (TryParseVoltageMicro(GetPowerField(battery, "VOLTAGE_NOW"), out railVolts, out railMicroVolts)
                    && !hasVoltage)
                {
                    volts = railVolts;
                    microVolts = railMicroVolts;
                    hasVoltage = true;
                }
            }

            bool charging;
            bool discharging;
            ResolveChargeDirection(battery, value.BatteryStatus, out charging, out discharging);

            double amps;
            if (battery != null
                && TryReadCurrentAmps(GetPowerField(battery, "CURRENT_NOW"),
                    GetPowerField(battery, "POWER_NOW"), microVolts, out amps))
            {
                double magnitude = Math.Abs(amps);
                string current = FormatAmps(magnitude);
                value.PowerCurrentAmps = magnitude;
                value.PowerCurrent = discharging ? L.Get("S2028") + " " + current
                    : charging ? L.Get("S2029") + current : current;

                if (hasVoltage)
                {
                    double watts = volts * magnitude;
                    if (watts > 0 && watts <= 300)
                    {
                        value.PowerVoltage = FormatVolts(volts);
                        if (discharging)
                        {
                            value.PowerTotal = FormatWatts(watts);
                            value.PowerGaugeValue = value.PowerTotal;
                            value.PowerGaugeDetail = L.Get("S2030");
                            value.PowerGaugeWatt = watts;
                        }
                        else if (charging)
                        {
                            value.PowerCharge = FormatWatts(watts);
                            value.PowerGaugeValue = value.PowerCharge;
                            value.PowerGaugeDetail = L.Get("S2031");
                            value.PowerGaugeWatt = watts;
                        }
                        else
                        {
                            AssignUnclassifiedPower(value, watts);
                        }
                    }
                }
            }

            ParsePowerInput(value, rails, battery);
            ResolveBatteryPresence(value);
        }

        /// <summary>
        /// 解析 @@PSL：power_supply 目录已确认存在或缺失，以及各节点名与 type 文件内容。
        /// 只用来判断有没有电池节点，不显示；目录存在但没有电池节点就是无电池的直接证据。
        /// </summary>
        private static void ParsePowerSupply(DeviceInfoSnapshot value, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                if (line == "DIR_OK" || line == "DIR_MISSING")
                {
                    value.BatterySysfsScanOk = true;
                    continue;
                }

                int colon = line.IndexOf(':');
                if (colon > 0 && line.IndexOf('/') >= 0)
                {
                    string typePath = line.Substring(0, colon);
                    string type = line.Substring(colon + 1).Trim();
                    string name = PowerSupplyNodeName(typePath);
                    if (type.Equals("Battery", StringComparison.OrdinalIgnoreCase) || IsBatteryNodeName(name))
                    {
                        value.BatterySysfsBatteryNode = true;
                    }
                    continue;
                }

                // ls 输出的裸节点名，没有路径也没有冒号
                if (line.IndexOf('/') < 0 && line.IndexOf(' ') < 0 && IsBatteryNodeName(line))
                {
                    value.BatterySysfsBatteryNode = true;
                }
            }

            ResolveBatteryPresence(value);
        }

        private static string PowerSupplyNodeName(string typePath)
        {
            int slash = typePath.LastIndexOf('/');
            if (slash <= 0)
            {
                return null;
            }

            string dir = typePath.Substring(0, slash);
            int dirSlash = dir.LastIndexOf('/');
            return dirSlash < 0 ? dir : dir.Substring(dirSlash + 1);
        }

        private static bool IsBatteryNodeName(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return false;
            }

            return string.Equals(name, "battery", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "bms", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "fuel_gauge", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "mtk-gauge", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 部分 MTK 机型的 battery/uevent 把 CURRENT_NOW 报成 0，真实电流只在 mtk-gauge/current_now，
        /// 且需要 root 才读得到。电池电流缺失时用这个节点兜底：mtk-gauge 单位是 µA，
        /// 方向仍按电池状态判断，幅值配合电池电压算出功耗。
        /// </summary>
        private static void ApplyGaugeCurrent(DeviceInfoSnapshot value, string text)
        {
            if (!string.IsNullOrEmpty(value.PowerCurrent) || string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            string line = null;
            foreach (string raw in text.Split('\n'))
            {
                string trimmed = raw.Trim();
                if (trimmed.Length > 0)
                {
                    line = trimmed;
                    break;
                }
            }

            // 只接受 5 mA ~ 25 A 的候选值，量级都落在区间时默认按 µA，与 mtk-gauge 单位一致
            double amps;
            if (!TryReadCurrentAmps(line, null, 0, out amps))
            {
                return;
            }

            double magnitude = Math.Abs(amps);
            string current = FormatAmps(magnitude);
            value.PowerCurrentAmps = magnitude;
            bool charging = string.Equals(value.BatteryStatus, "充电中", StringComparison.Ordinal);
            bool discharging = string.Equals(value.BatteryStatus, "放电中", StringComparison.Ordinal);
            value.PowerCurrent = discharging ? L.Get("S2028") + " " + current
                : charging ? L.Get("S2029") + current : current;
            value.PowerRead = true;

            double volts;
            long microVolts;
            if (!TryParseBatteryVoltage(value.BatteryVoltage, out volts, out microVolts))
            {
                return;
            }

            double watts = volts * magnitude;
            if (watts <= 0 || watts > 300)
            {
                return;
            }

            value.PowerVoltage = FormatVolts(volts);
            if (discharging)
            {
                value.PowerTotal = FormatWatts(watts);
                value.PowerGaugeValue = value.PowerTotal;
                value.PowerGaugeDetail = L.Get("S2030");
                value.PowerGaugeWatt = watts;
            }
            else if (charging)
            {
                value.PowerCharge = FormatWatts(watts);
                value.PowerGaugeValue = value.PowerCharge;
                value.PowerGaugeDetail = L.Get("S2031");
                value.PowerGaugeWatt = watts;
            }
            else
            {
                AssignUnclassifiedPower(value, watts);
            }
        }

        /// <summary>
        /// 状态既非充电也非放电时的功率处理：仍按电池电压 × 电流计算并保留功耗指标，
        /// 外接供电时在说明里标明这是电池净功率。
        /// </summary>
        private static void AssignUnclassifiedPower(DeviceInfoSnapshot value, double watts)
        {
            value.PowerBattery = FormatWatts(watts);
            value.PowerGaugeValue = value.PowerBattery;
            value.PowerGaugeDetail = value.BatteryPlugged
                ? L.Get("S2032")
                : L.Get("S2033");
            value.PowerGaugeWatt = watts;
        }

        private static void ParsePowerInput(DeviceInfoSnapshot value,
            Dictionary<string, Dictionary<string, string>> rails, Dictionary<string, string> battery)
        {
            double bestWatts = 0;
            string bestText = null;

            foreach (KeyValuePair<string, Dictionary<string, string>> pair in rails)
            {
                Dictionary<string, string> rail = pair.Value;
                if (ReferenceEquals(rail, battery))
                {
                    continue;
                }

                string type = GetPowerField(rail, "TYPE");
                if (string.Equals(type, "Battery", StringComparison.OrdinalIgnoreCase)
                    || !IsPowerRailOnline(rail))
                {
                    continue;
                }

                double volts;
                long microVolts;
                if (!TryParseVoltageMicro(GetPowerField(rail, "VOLTAGE_NOW"), out volts, out microVolts))
                {
                    continue;
                }

                double amps;
                if (!TryReadCurrentAmps(GetPowerField(rail, "CURRENT_NOW"),
                    GetPowerField(rail, "POWER_NOW"), microVolts, out amps))
                {
                    continue;
                }

                double magnitude = Math.Abs(amps);
                double watts = volts * magnitude;
                if (watts <= 0 || watts > 300 || watts <= bestWatts)
                {
                    continue;
                }

                bestWatts = watts;
                bestText = DescribePowerRail(pair.Key, type) + " "
                    + FormatVolts(volts) + " · " + FormatAmps(magnitude) + " · " + FormatWatts(watts);
            }

            if (!string.IsNullOrEmpty(bestText))
            {
                value.PowerInput = bestText;
            }
        }

        private static string RailName(string path)
        {
            const string marker = "/power_supply/";
            int at = path.IndexOf(marker, StringComparison.Ordinal);
            if (at < 0)
            {
                return null;
            }

            int start = at + marker.Length;
            int end = path.IndexOf('/', start);
            return end < 0 ? path.Substring(start) : path.Substring(start, end - start);
        }

        private static Dictionary<string, string> PickPowerRail(
            Dictionary<string, Dictionary<string, string>> rails, params string[] names)
        {
            foreach (string name in names)
            {
                Dictionary<string, string> rail;
                if (rails.TryGetValue(name, out rail))
                {
                    return rail;
                }
            }

            return null;
        }

        private static string GetPowerField(Dictionary<string, string> rail, string name)
        {
            string value;
            return rail != null
                && rail.TryGetValue("POWER_SUPPLY_" + name, out value) ? value : null;
        }

        private static bool IsPowerRailOnline(Dictionary<string, string> rail)
        {
            string online = GetPowerField(rail, "ONLINE");
            if (string.IsNullOrWhiteSpace(online))
            {
                return false;
            }

            online = online.Trim();
            return online == "1" || online.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryParseBatteryVoltage(string text, out double volts, out long microVolts)
        {
            volts = 0;
            microVolts = 0;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string trimmed = text.Trim();
            int space = trimmed.IndexOf(' ');
            if (space > 0)
            {
                trimmed = trimmed.Substring(0, space);
            }

            double parsed;
            if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)
                || parsed <= 0)
            {
                return false;
            }

            volts = parsed;
            microVolts = (long)Math.Round(parsed * 1000000);
            return true;
        }

        /// <summary>供电电压可能是 µV 或 mV：两个量级区间不重叠，先识别再统一成 V 与 µV。</summary>
        private static bool TryParseVoltageMicro(string text, out double volts, out long microVolts)
        {
            volts = 0;
            microVolts = 0;
            long raw;
            if (!long.TryParse((text ?? string.Empty).Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out raw) || raw <= 0)
            {
                return false;
            }

            if (raw >= 1500000 && raw <= 12000000)
            {
                microVolts = raw;
                volts = raw / 1000000.0;
                return true;
            }

            if (raw >= 1500 && raw <= 12000)
            {
                microVolts = raw * 1000;
                volts = raw / 1000.0;
                return true;
            }

            return false;
        }

        /// <summary>
        /// 电流单位可能是 µA 或 mA，Android 约定为 µA。
        /// 两种解释都合理时优先 µA，只有 POWER_NOW 反推结果明确贴近 mA 时才按 mA 解释，
        /// 避免几千 µA 的小电流被放大成几安。
        /// </summary>
        private static bool TryReadCurrentAmps(string currentText, string powerText,
            long voltageMicroVolts, out double amps)
        {
            amps = 0;
            long raw;
            if (!long.TryParse((currentText ?? string.Empty).Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out raw))
            {
                return false;
            }

            long magnitude = Math.Abs(raw);
            if (magnitude == 0)
            {
                return false;
            }

            const double minAmps = 0.00001;
            const double maxAmps = 25;

            double micro = magnitude / 1000000.0;
            double milli = magnitude / 1000.0;
            bool microOk = micro >= minAmps && micro <= maxAmps;
            bool milliOk = milli >= minAmps && milli <= maxAmps;

            double powerRaw = 0;
            bool hasPower = voltageMicroVolts > 0
                && double.TryParse((powerText ?? string.Empty).Trim(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out powerRaw)
                && Math.Abs(powerRaw) > 0;
            double implied = hasPower ? Math.Abs(powerRaw) / voltageMicroVolts : 0;

            // POWER_NOW 能唯一对应某一种解释时优先采纳，量级校验不再依赖区间拍脑袋
            if (hasPower)
            {
                double tolerance = Math.Max(implied * 0.25, 0.00001);
                bool powerMicro = microOk && Math.Abs(implied - micro) <= tolerance;
                bool powerMilli = milliOk && Math.Abs(implied - milli) <= tolerance;
                if (powerMicro != powerMilli)
                {
                    amps = raw < 0 ? -(powerMicro ? micro : milli) : (powerMicro ? micro : milli);
                    return true;
                }
            }

            double chosen;
            if (microOk)
            {
                chosen = micro;
            }
            else if (milliOk)
            {
                chosen = milli;
            }
            else
            {
                return false;
            }

            amps = raw < 0 ? -chosen : chosen;
            return true;
        }

        private static void ResolveChargeDirection(Dictionary<string, string> battery,
            string batteryStatus, out bool charging, out bool discharging)
        {
            charging = false;
            discharging = false;

            // uevent 可能给出 Not charging / Full / Unknown 这类非充放电状态，
            // 这时继续用 dumpsys battery 的中文状态兜底，避免明明在充电却不计算功率
            string railStatus = GetPowerField(battery, "STATUS");
            if (ApplyChargeDirection(railStatus, out charging, out discharging))
            {
                return;
            }

            ApplyChargeDirection(batteryStatus, out charging, out discharging);
        }

        private static bool ApplyChargeDirection(string status, out bool charging, out bool discharging)
        {
            charging = false;
            discharging = false;
            if (string.IsNullOrWhiteSpace(status))
            {
                return false;
            }

            status = status.Trim();
            if (status.Equals("Charging", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "充电中", StringComparison.Ordinal))
            {
                charging = true;
                return true;
            }

            if (status.Equals("Discharging", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "放电中", StringComparison.Ordinal))
            {
                discharging = true;
                return true;
            }

            return false;
        }

        private static string DescribePowerRail(string rail, string type)
        {
            string mark = (type ?? string.Empty).ToUpperInvariant();
            string name = (rail ?? string.Empty).ToUpperInvariant();
            if (mark.IndexOf("WIRELESS", StringComparison.Ordinal) >= 0
                || name.IndexOf("WIRELESS", StringComparison.Ordinal) >= 0)
            {
                return L.Get("S2025");
            }

            if (mark.IndexOf("USB", StringComparison.Ordinal) >= 0
                || name.IndexOf("USB", StringComparison.Ordinal) >= 0
                || name.IndexOf("PC_PORT", StringComparison.Ordinal) >= 0
                || name.IndexOf("WIRED", StringComparison.Ordinal) >= 0)
            {
                return "USB";
            }

            if (mark.IndexOf("MAINS", StringComparison.Ordinal) >= 0
                || name == "AC" || name == "MAINS")
            {
                return L.Get("S2024");
            }

            return L.Get("S2034");
        }

        private static string FormatVolts(double volts)
        {
            return volts.ToString("0.00", CultureInfo.InvariantCulture) + " V";
        }

        private static string FormatAmps(double amps)
        {
            double value = Math.Abs(amps);
            if (value < 0.01)
            {
                return (value * 1000).ToString("0.##", CultureInfo.InvariantCulture) + " mA";
            }

            if (value < 1)
            {
                return Math.Round(value * 1000).ToString("0", CultureInfo.InvariantCulture) + " mA";
            }

            return value.ToString(value < 10 ? "0.00" : "0.0", CultureInfo.InvariantCulture) + " A";
        }

        private static string FormatWatts(double watts)
        {
            return watts.ToString(watts < 10 ? "0.00" : "0.0", CultureInfo.InvariantCulture) + " W";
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
        /// 满电容量：sysfs 的 charge_full 单位是 µAh，一次扫描全部供电轨。
        /// 直接读属性被 SELinux 拦截时，先取 uevent 里的 CHARGE_FULL，再退到 dumpsys batterystats 的系统学习值；
        /// 都没有时才用「充电计数 ÷ 电量百分比」反推，并校验量级，避免出现 4 mAh 这类离谱结果。
        /// </summary>
        private static string DescribeCapacity(long fullMicro, long designMicro, long counter, int level, int scale,
            long learnedMilli, out bool estimated, out bool systemLearned)
        {
            estimated = false;
            systemLearned = false;

            if (fullMicro > 0)
            {
                return FormatMilliAmpHours(fullMicro / 1000);
            }

            double designMilli = designMicro / 1000.0;
            if (learnedMilli > 0 && IsPlausibleCapacity(learnedMilli, designMilli))
            {
                estimated = true;
                systemLearned = true;
                return FormatMilliAmpHours(learnedMilli);
            }

            if (counter > 0 && level > 0)
            {
                double rawMilli = counter * (double)Math.Max(1, scale) / level / 1000.0;
                double candidate = rawMilli;

                // 个别机型把 Charge counter 报成 mAh 而不是 µAh，反推结果会小 1000 倍；
                // 只有设计容量能印证时才按 ×1000 修正，没有参照就宁可显示未知
                if (designMilli > 0 && !IsPlausibleCapacity(candidate, designMilli)
                    && IsPlausibleCapacity(candidate * 1000.0, designMilli))
                {
                    candidate = candidate * 1000.0;
                }

                if (IsPlausibleCapacity(candidate, designMilli))
                {
                    estimated = true;
                    return FormatMilliAmpHours((long)Math.Round(candidate));
                }
            }

            return null;
        }

        /// <summary>手机 / 平板的电池容量合理区间；有设计容量时再要求与设计值同量级。</summary>
        private const double MinPlausibleCapacityMilli = 100;
        private const double MaxPlausibleCapacityMilli = 30000;

        private static bool IsPlausibleCapacity(double milliampHours, double designMilli)
        {
            if (milliampHours < MinPlausibleCapacityMilli || milliampHours > MaxPlausibleCapacityMilli)
            {
                return false;
            }

            if (designMilli > 0)
            {
                double ratio = milliampHours / designMilli;
                if (ratio < 0.4 || ratio > 1.5)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// 从 BATF / BATD 的属性扫描结果里挑满电或设计容量，格式为「路径:数值」；
        /// 同一批 uevent 里带 POWER_SUPPLY_CHARGE_FULL 时也能兜底，按 battery、bms、fuel_gauge、mtk-gauge 顺序取第一个。
        /// </summary>
        private static long PickCapacityMicro(string attrText, string powerText, string attrName, string ueventName)
        {
            long best = 0;
            int bestRank = int.MaxValue;

            foreach (string raw in (attrText ?? string.Empty).Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;

                int colon = line.IndexOf(':');
                if (colon <= 0) continue;

                string path = line.Substring(0, colon);
                if (!path.EndsWith("/" + attrName, StringComparison.Ordinal)) continue;

                long parsed = ParsePositiveLong(line.Substring(colon + 1));
                if (parsed <= 0) continue;

                int rank = RailRank(PowerRailFromPath(path));
                if (rank < bestRank)
                {
                    best = parsed;
                    bestRank = rank;
                }
            }

            string ueventKey = "POWER_SUPPLY_" + ueventName;
            foreach (string raw in (powerText ?? string.Empty).Split('\n'))
            {
                string line = raw.Trim();
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;

                string path = line.Substring(0, colon);
                if (!path.EndsWith("/uevent", StringComparison.Ordinal)) continue;

                string body = line.Substring(colon + 1).Trim();
                int equal = body.IndexOf('=');
                if (equal <= 0) continue;

                string key = body.Substring(0, equal).Trim();
                if (!key.Equals(ueventKey, StringComparison.OrdinalIgnoreCase)) continue;

                long parsed = ParsePositiveLong(body.Substring(equal + 1));
                if (parsed <= 0) continue;

                int rank = RailRank(PowerRailFromPath(path));
                if (rank < bestRank)
                {
                    best = parsed;
                    bestRank = rank;
                }
            }

            return best;
        }

        private static string PowerRailFromPath(string path)
        {
            int marker = path.IndexOf("/power_supply/", StringComparison.Ordinal);
            if (marker < 0) return null;

            int start = marker + "/power_supply/".Length;
            int slash = path.IndexOf('/', start);
            return slash > start ? path.Substring(start, slash - start) : null;
        }

        private static int RailRank(string rail)
        {
            if (string.IsNullOrEmpty(rail)) return 20;

            switch (rail.ToLowerInvariant())
            {
                case "battery": return 0;
                case "bms": return 1;
                case "fuel_gauge":
                case "fuelgauge": return 2;
                case "mtk-gauge": return 3;
                default: return 10;
            }
        }

        private static long ParsePositiveLong(string text)
        {
            long value;
            return long.TryParse((text ?? string.Empty).Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out value) && value > 0 ? value : 0;
        }

        /// <summary>
        /// 解析 dumpsys batterystats 的「Estimated battery capacity: 4000 mAh」，
        /// 这是系统根据充放电累计电量学到的满电容量，比单次用充电计数反推稳得多。
        /// </summary>
        private static long ParseLearnedCapacity(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return 0;
            }

            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                int marker = line.IndexOf("Estimated battery capacity", StringComparison.OrdinalIgnoreCase);
                if (marker < 0) continue;

                int colon = line.IndexOf(':', marker);
                if (colon < 0) continue;

                long value = 0;
                bool any = false;
                for (int i = colon + 1; i < line.Length; i++)
                {
                    char c = line[i];
                    if (c >= '0' && c <= '9')
                    {
                        any = true;
                        value = value * 10 + (c - '0');
                    }
                    else if (c == ',')
                    {
                        continue;
                    }
                    else if (any)
                    {
                        break;
                    }
                }

                if (value > 0)
                {
                    return value;
                }
            }

            return 0;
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

        private static string DescribeBatteryStatus(string status)
        {
            switch ((status ?? string.Empty).Trim())
            {
                case "1": return L.Get("S0944");
                case "2": return L.Get("S2035");
                case "3": return L.Get("S2036");
                case "4": return L.Get("S2037");
                case "5": return L.Get("S2038");
                default: return null;
            }
        }

        private static string DescribeBatteryHealth(string health)
        {
            switch ((health ?? string.Empty).Trim())
            {
                case "1": return L.Get("S0944");
                case "2": return L.Get("S2039");
                case "3": return L.Get("S2040");
                case "4": return L.Get("S2041");
                case "5": return L.Get("S2042");
                case "6": return L.Get("S2043");
                case "7": return L.Get("S2044");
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
            value.MemoryFree = FormatSize(usable * 1024) + " " + L.Get("S2045");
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
                value.StorageFree = FormatSize(free * 1024) + " " + L.Get("S2045");
                value.StorageUsed = FormatSize(used * 1024) + L.Get("S2046");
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
            string title = null;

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

                if (key.Equals("processor", StringComparison.OrdinalIgnoreCase))
                {
                    // 只有「processor : 0」这种值是编号的才算一个核心。
                    // ARM64 设备开头还有一行「Processor : AArch64 Processor rev 0 (aarch64)」，
                    // 那是整机描述而不是核心，按核心数计会多算一个（8 核会显示成 9 核）。
                    int index;
                    if (int.TryParse(item, NumberStyles.Integer, CultureInfo.InvariantCulture, out index))
                    {
                        cores++;
                    }
                    else if (title == null)
                    {
                        title = item;
                    }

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

            value.CpuCores = cores > 0 ? cores + " " + L.Get("S2047") : null;
            value.CpuModel = model ?? hardware ?? title;
        }

        /// <summary>
        /// CPU 使用率：取 /proc/stat 的全部 cpu 行（聚合行 + 每个核心），各采样两次，
        /// 用差值算「非空闲占比」。总占用给关键指标，各核心占用留给悬停明细。
        /// 只采到一轮（sleep 不支持等）就都不显示。
        /// </summary>
        private static void ParseCpuUsage(DeviceInfoSnapshot value, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            // 两轮采样的输出连在一起，没有分隔标记：见到已经采过的名字就说明下一轮开始了
            Dictionary<string, long[]> previous = new Dictionary<string, long[]>(StringComparer.Ordinal);
            Dictionary<string, long[]> current = new Dictionary<string, long[]>(StringComparer.Ordinal);
            List<string> order = new List<string>();

            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();

                int space = line.IndexOf(' ');
                // 只要「cpu ...」（聚合行）和「cpuN ...」（各核心）这两种行
                if (space <= 2 || !line.StartsWith("cpu", StringComparison.Ordinal))
                {
                    continue;
                }

                string name = line.Substring(0, space);
                if (!IsCpuStatName(name))
                {
                    continue;
                }

                long[] fields = ParseStatFields(line.Substring(space));
                if (fields == null)
                {
                    continue;
                }

                if (current.Count > 0 && current.ContainsKey(name))
                {
                    // 同一个名字又出现：上一轮已经采完，接着记下一轮
                    previous = current;
                    current = new Dictionary<string, long[]>(StringComparer.Ordinal);
                }

                current[name] = fields;
                if (previous.Count == 0 && !order.Contains(name))
                {
                    order.Add(name);
                }
            }

            long[] before;
            long[] after;

            if (previous.TryGetValue("cpu", out before) && current.TryGetValue("cpu", out after))
            {
                double busy;
                if (TryBusyPercent(before, after, out busy))
                {
                    value.CpuUsage = Math.Round(busy).ToString("0", CultureInfo.InvariantCulture) + "%";
                }
            }

            foreach (string name in order)
            {
                // 聚合行已经算过总占用，各核心只留 cpu0、cpu1…
                if (name.Length <= 3)
                {
                    continue;
                }

                if (!previous.TryGetValue(name, out before) || !current.TryGetValue(name, out after))
                {
                    continue;
                }

                double busy;
                if (!TryBusyPercent(before, after, out busy))
                {
                    continue;
                }

                value.CpuCoreUsages.Add(new CpuCoreReading
                {
                    Name = name,
                    Value = Math.Round(busy).ToString("0", CultureInfo.InvariantCulture) + "%"
                });
            }
        }

        /// <summary>
        /// 进程 CPU 占用：两轮 /proc/pid/stat 里 utime+stime 的增量，除以 /proc/stat 聚合行的总 jiffies 增量，
        /// 得到占整机 CPU 的百分比。同名的多份进程合并成一条，按占用降序取前 10 条；
        /// 采样窗口内没跑的进程按 0.0% 排在末尾，保证榜单凑满，和 top 的观感一致。
        /// 分母用聚合行而不是各进程之和，没露面的内核线程和受限进程不会把数值虚高。
        /// 命令里两轮快照之间只有 sleep，聚合行的窗口就是这段静置时间，合计才和整机使用率同口径。
        /// </summary>
        private static void ParseProcessUsage(DeviceInfoSnapshot value, string first, string second,
            string statFirst, string statSecond)
        {
            value.Processes.Clear();
            if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second))
            {
                return;
            }

            long totalDelta;
            if (!TryTotalCpuDelta(statFirst, statSecond, out totalDelta))
            {
                return;
            }

            Dictionary<long, ProcSample> before = ParseProcSamples(first);
            Dictionary<long, ProcSample> after = ParseProcSamples(second);
            if (before.Count == 0 || after.Count == 0)
            {
                return;
            }

            // stat 里的 comm 只有 15 字节且可能被套壳改写，优先用 cmdline 首段
            Dictionary<long, string> names = ParseProcNames(second);

            // 同名进程可能有多份，例如 kworker 和同一应用的子进程，合并后更好读
            Dictionary<string, double> totals = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (KeyValuePair<long, ProcSample> item in after)
            {
                ProcSample old;
                // 两次采样之间新起的进程没有基线，直接跳过
                if (!before.TryGetValue(item.Key, out old))
                {
                    continue;
                }

                long delta = item.Value.Ticks - old.Ticks;
                // PID 复用等异常会算出负值，直接丢弃；0 是窗口内完全没跑的进程，保留下来填充榜单末尾
                if (delta < 0)
                {
                    continue;
                }

                string label;
                if (!names.TryGetValue(item.Key, out label) || string.IsNullOrWhiteSpace(label))
                {
                    label = item.Value.Name;
                }

                double percent = delta * 100.0 / totalDelta;
                double sum;
                totals.TryGetValue(label, out sum);
                totals[label] = sum + percent;
            }

            List<ProcessCpuReading> readings = new List<ProcessCpuReading>();
            foreach (KeyValuePair<string, double> item in totals)
            {
                readings.Add(new ProcessCpuReading
                {
                    Name = item.Key,
                    Percent = item.Value,
                    Value = item.Value.ToString("0.0", CultureInfo.InvariantCulture) + "%"
                });
            }

            // 占用高的在前；同为 0.0% 的按进程名排序，避免每次刷新顺序乱跳
            readings.Sort((left, right) =>
            {
                int compare = right.Percent.CompareTo(left.Percent);
                return compare != 0 ? compare : string.CompareOrdinal(left.Name, right.Name);
            });
            int take = Math.Min(10, readings.Count);
            for (int i = 0; i < take; i++)
            {
                value.Processes.Add(readings[i]);
            }
        }

        /// <summary>单条 /proc/pid/stat 的采样：进程名与 utime+stime 之和。</summary>
        private struct ProcSample
        {
            public string Name;
            public long Ticks;
        }

        /// <summary>
        /// 解析一次 cat /proc/[0-9]*/stat 的输出。行格式为「pid (comm) state ...」，
        /// comm 里可能带空格和括号，所以按第一个左括号和最后一个右括号切分；
        /// 右括号之后的第一个字段是 state，utime 与 stime 分别落在索引 11 和 12。
        /// </summary>
        private static Dictionary<long, ProcSample> ParseProcSamples(string text)
        {
            Dictionary<long, ProcSample> samples = new Dictionary<long, ProcSample>();
            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                int open = line.IndexOf('(');
                int close = line.LastIndexOf(')');
                if (open <= 0 || close <= open)
                {
                    continue;
                }

                long pid;
                if (!long.TryParse(line.Substring(0, open).Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out pid))
                {
                    continue;
                }

                string name = line.Substring(open + 1, close - open - 1).Trim();
                if (name.Length == 0)
                {
                    continue;
                }

                string[] fields = line.Substring(close + 1)
                    .Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 13)
                {
                    continue;
                }

                long utime;
                long stime;
                if (!long.TryParse(fields[11], NumberStyles.Integer, CultureInfo.InvariantCulture, out utime)
                    || !long.TryParse(fields[12], NumberStyles.Integer, CultureInfo.InvariantCulture, out stime))
                {
                    continue;
                }

                ProcSample sample;
                sample.Name = name;
                sample.Ticks = utime + stime;
                samples[pid] = sample;
            }

            return samples;
        }

        /// <summary>
        /// 解析 grep -a -H 输出的 /proc/pid/cmdline，形如「/proc/1234/cmdline:com.foo」。
        /// cmdline 是 NUL 分隔的参数列表，只取首段；可执行文件路径只保留文件名，包名保持原样。
        /// </summary>
        private static Dictionary<long, string> ParseProcNames(string text)
        {
            Dictionary<long, string> names = new Dictionary<long, string>();
            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (!line.StartsWith("/proc/", StringComparison.Ordinal))
                {
                    continue;
                }

                int colon = line.IndexOf(':');
                if (colon <= 6)
                {
                    continue;
                }

                string path = line.Substring(0, colon);
                int slash = path.LastIndexOf('/');
                if (slash <= 6)
                {
                    continue;
                }

                long pid;
                if (!long.TryParse(path.Substring(6, slash - 6), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out pid))
                {
                    continue;
                }

                string cmd = line.Substring(colon + 1);
                int nul = cmd.IndexOf('\0');
                if (nul >= 0)
                {
                    cmd = cmd.Substring(0, nul);
                }

                cmd = cmd.Trim();
                if (cmd.Length == 0)
                {
                    continue;
                }

                // /system/bin/surfaceflinger 只留 surfaceflinger，包名原样保留
                int cut = cmd.LastIndexOf('/');
                if (cut >= 0 && cut < cmd.Length - 1)
                {
                    cmd = cmd.Substring(cut + 1);
                }

                names[pid] = cmd;
            }

            return names;
        }

        /// <summary>两轮 /proc/stat 聚合行的总 jiffies 增量，用作进程占用百分比的分母。</summary>
        private static bool TryTotalCpuDelta(string first, string second, out long totalDelta)
        {
            totalDelta = 0;
            long[] before = FindAggregateCpuLine(first);
            long[] after = FindAggregateCpuLine(second);
            if (before == null || after == null)
            {
                return false;
            }

            int count = Math.Min(before.Length, after.Length);
            for (int i = 0; i < count; i++)
            {
                long delta = after[i] - before[i];
                if (delta > 0)
                {
                    totalDelta += delta;
                }
            }

            return totalDelta > 0;
        }

        /// <summary>从 /proc/stat 输出里取出「cpu」聚合行，cpu0 这类核心行不算。</summary>
        private static long[] FindAggregateCpuLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (!line.StartsWith("cpu ", StringComparison.Ordinal))
                {
                    continue;
                }

                return ParseStatFields(line.Substring(4));
            }

            return null;
        }

        /// <summary>/proc/stat 里的行名只接受「cpu」和「cpu0…cpu15」。</summary>
        private static bool IsCpuStatName(string name)
        {
            if (!name.StartsWith("cpu", StringComparison.Ordinal))
            {
                return false;
            }

            if (name.Length == 3)
            {
                return true;
            }

            for (int i = 3; i < name.Length; i++)
            {
                if (name[i] < '0' || name[i] > '9')
                {
                    return false;
                }
            }

            return true;
        }

        private static long[] ParseStatFields(string text)
        {
            string[] parts = text.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4)
            {
                return null;
            }

            long[] fields = new long[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!long.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out fields[i]))
                {
                    return null;
                }
            }

            return fields;
        }

        /// <summary>两轮 jiffies 求非空闲占比；计数器回绕或没增长时返回 false。</summary>
        private static bool TryBusyPercent(long[] before, long[] after, out double busy)
        {
            busy = 0;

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
                return false;
            }

            busy = (totalDelta - idleDelta) * 100.0 / totalDelta;
            busy = Math.Max(0, Math.Min(100, busy));
            return true;
        }

        /// <summary>
        /// 各核心频率：命令用一次 grep 批量读 cpufreq 的三个节点，输出形如
        /// 「/sys/.../cpu0/cpufreq/scaling_cur_freq:1800000」。单位 kHz，
        /// 这里按核心名聚合并换算成「1.80 GHz」「576 MHz」；cpuinfo_max_freq 缺失时用 scaling_max_freq 兜底。
        /// </summary>
        private static void ParseCpuFreqs(DeviceInfoSnapshot value, string text)
        {
            value.CpuFreqs.Clear();
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            Dictionary<string, long> currents = new Dictionary<string, long>(StringComparer.Ordinal);
            Dictionary<string, long> maxes = new Dictionary<string, long>(StringComparer.Ordinal);
            Dictionary<string, long> fallbackMaxes = new Dictionary<string, long>(StringComparer.Ordinal);
            List<string> order = new List<string>();

            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                int colon = line.LastIndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                string path = line.Substring(0, colon);
                long khz;
                if (!long.TryParse(line.Substring(colon + 1).Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out khz)
                    || khz <= 0)
                {
                    continue;
                }

                string name = FreqCoreName(path);
                if (name == null)
                {
                    continue;
                }

                if (path.EndsWith("/scaling_cur_freq", StringComparison.Ordinal))
                {
                    currents[name] = khz;
                    if (!order.Contains(name))
                    {
                        order.Add(name);
                    }
                }
                else if (path.EndsWith("/cpuinfo_max_freq", StringComparison.Ordinal))
                {
                    maxes[name] = khz;
                }
                else if (path.EndsWith("/scaling_max_freq", StringComparison.Ordinal))
                {
                    fallbackMaxes[name] = khz;
                }
            }

            foreach (string name in order)
            {
                long current;
                if (!currents.TryGetValue(name, out current))
                {
                    continue;
                }

                long max;
                if (!maxes.TryGetValue(name, out max))
                {
                    fallbackMaxes.TryGetValue(name, out max);
                }

                value.CpuFreqs.Add(new CpuFreqReading
                {
                    Name = name,
                    Current = FormatFrequency(current),
                    Max = max > 0 ? FormatFrequency(max) : null
                });
            }
        }

        /// <summary>从 cpufreq 节点路径里取核心名，如 /sys/devices/system/cpu/cpu3/cpufreq/... 取 cpu3。</summary>
        private static string FreqCoreName(string path)
        {
            int index = -1;
            while ((index = path.IndexOf("/cpu", index + 1, StringComparison.Ordinal)) >= 0)
            {
                int start = index + 1;
                int end = path.IndexOf('/', start);
                if (end < 0)
                {
                    return null;
                }

                string name = path.Substring(start, end - start);
                // 跳过 /sys/devices/system/cpu 这一层，只认 cpu0、cpu1 这类核心目录
                if (name.Length > 3 && IsCpuStatName(name))
                {
                    return name;
                }
            }

            return null;
        }

        /// <summary>kHz 换算成便于阅读的频率文本。</summary>
        private static string FormatFrequency(long khz)
        {
            double mhz = khz / 1000.0;
            return mhz >= 1000
                ? (mhz / 1000).ToString("0.00", CultureInfo.InvariantCulture) + " GHz"
                : mhz.ToString("0", CultureInfo.InvariantCulture) + " MHz";
        }

        /// <summary>取第一个非空值。</summary>
        private static string Pick(params string[] values)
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

        /// <summary>把 ro.boot.verifiedbootstate 翻译成看得懂的解锁状态。</summary>
        private static string FormatBootState(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            switch (raw.Trim().ToLowerInvariant())
            {
                case "green":
                    return L.Get("S2048");
                case "orange":
                    return L.Get("S2049");
                case "yellow":
                    return L.Get("S2050");
                case "red":
                    return L.Get("S2051");
                default:
                    return raw.Trim();
            }
        }

        /// <summary>温控等级（Android ThermalStatus）：0 正常，数值越大降频越狠。</summary>
        private static string ParseThermalStatus(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            const string key = "Thermal Status:";
            int at = text.IndexOf(key, StringComparison.Ordinal);
            if (at < 0)
            {
                return null;
            }

            string rest = text.Substring(at + key.Length);
            int end = rest.IndexOfAny(new[] { '\r', '\n' });
            if (end >= 0)
            {
                rest = rest.Substring(0, end);
            }

            int status;
            if (!int.TryParse(rest.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out status))
            {
                return null;
            }

            string name;
            switch (status)
            {
                case 0: name = L.Get("S2052"); break;
                case 1: name = L.Get("S2053"); break;
                case 2: name = L.Get("S2054"); break;
                case 3: name = L.Get("S2055"); break;
                case 4: name = L.Get("S2056"); break;
                case 5: name = L.Get("S2057"); break;
                case 6: name = L.Get("S2058"); break;
                default: name = L.Get("S0944"); break;
            }

            return name + "（" + status.ToString(CultureInfo.InvariantCulture) + "）";
        }

        /// <summary>屏幕刷新率：取 display 里的默认值与峰值，如「120 Hz（峰值 144 Hz）」。</summary>
        private static string ParseRefreshRate(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            double normal = NumberAfter(text, "mDefaultRefreshRate=");
            double peak = NumberAfter(text, "mDefaultPeakRefreshRate=");

            if (normal <= 0 && peak <= 0)
            {
                return null;
            }

            string main = FormatHz(normal > 0 ? normal : peak);
            if (normal > 0 && peak > normal + 0.5)
            {
                return main + L.Get("S2059") + " " + FormatHz(peak) + "）";
            }

            return main;
        }

        private static string FormatHz(double hz)
        {
            return Math.Round(hz).ToString("0", CultureInfo.InvariantCulture) + " Hz";
        }

        /// <summary>取「key= 12.5」或「key: -67」里的数字，找不到返回 0。</summary>
        private static double NumberAfter(string text, string key)
        {
            int at = text.IndexOf(key, StringComparison.Ordinal);
            if (at < 0)
            {
                return 0;
            }

            int i = at + key.Length;
            while (i < text.Length && (text[i] == ' ' || text[i] == '\t'))
            {
                i++;
            }

            int sign = 1;
            if (i < text.Length && text[i] == '-')
            {
                sign = -1;
                i++;
            }

            int start = i;
            while (i < text.Length && (char.IsDigit(text[i]) || text[i] == '.'))
            {
                i++;
            }

            double value;
            return start < i
                && double.TryParse(text.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                ? sign * value
                : 0;
        }

        /// <summary>取「key」后面到 stop 字符（或行尾）之间的文本。</summary>
        private static string TextAfter(string text, string key, char stop)
        {
            int at = text.IndexOf(key, StringComparison.Ordinal);
            if (at < 0)
            {
                return null;
            }

            string rest = text.Substring(at + key.Length);
            int end = rest.IndexOf(stop);
            if (end >= 0)
            {
                rest = rest.Substring(0, end);
            }

            rest = rest.Trim();
            return rest.Length == 0 ? null : rest;
        }

        /// <summary>从 SurfaceFlinger 的 GLES 行取 GPU 型号与 OpenGL ES 版本。</summary>
        private static string ParseGpu(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            const string key = "GLES:";
            int at = text.IndexOf(key, StringComparison.Ordinal);
            if (at < 0)
            {
                return null;
            }

            string line = text.Substring(at + key.Length);
            int end = line.IndexOfAny(new[] { '\r', '\n' });
            if (end >= 0)
            {
                line = line.Substring(0, end);
            }

            // 形如「ARM, Mali-G615 MC6, OpenGL ES 3.2 v1.r44p1-...」：取渲染器名 + 版本前三段
            string[] parts = line.Split(',');
            if (parts.Length < 3)
            {
                return line.Trim();
            }

            string renderer = parts[1].Trim();
            string version = parts[2].Trim();

            string[] tokens = version.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length > 3)
            {
                version = string.Join(" ", tokens, 0, 3);
            }

            return renderer.Length == 0 ? version : renderer + " · " + version;
        }

        /// <summary>解析 cmd wifi status：WiFi 名称、信号强度、连接速率与频段。</summary>
        private static void ParseWifi(DeviceInfoSnapshot value, string text)
        {
            value.WifiSsid = null;
            value.WifiSignal = null;

            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            if (text.IndexOf("WifiInfo:", StringComparison.Ordinal) < 0)
            {
                // 开着但没连上，或者已经关掉；老系统没有 cmd wifi 时两种都读不到，留空不猜
                if (text.IndexOf("Wifi is enabled", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    value.WifiSsid = L.Get("S2060");
                }
                else if (text.IndexOf("Wifi is disabled", StringComparison.OrdinalIgnoreCase) >= 0
                    || text.IndexOf("Wifi is off", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    value.WifiSsid = L.Get("S2061");
                }

                return;
            }

            const string ssidKey = "SSID: ";
            int at = text.IndexOf(ssidKey, StringComparison.Ordinal);
            if (at < 0)
            {
                value.WifiSsid = L.Get("S2060");
                return;
            }

            string raw = text.Substring(at + ssidKey.Length).TrimStart();
            string ssid;
            if (raw.StartsWith("\"", StringComparison.Ordinal))
            {
                int close = raw.IndexOf('"', 1);
                ssid = close > 1 ? raw.Substring(1, close - 1) : null;
            }
            else
            {
                int comma = raw.IndexOf(',');
                ssid = comma > 0 ? raw.Substring(0, comma).Trim() : raw.Trim();
            }

            value.WifiSsid = string.IsNullOrWhiteSpace(ssid) || ssid == "<unknown ssid>" ? L.Get("S2060") : ssid;

            List<string> details = new List<string>();

            double rssi = NumberAfter(text, "RSSI: ");
            if (rssi < 0)
            {
                details.Add(Math.Round(rssi).ToString("0", CultureInfo.InvariantCulture) + " dBm");
            }

            string speed = TextAfter(text, "Link speed: ", ',');
            if (speed != null)
            {
                details.Add(speed);
            }

            double frequency = NumberAfter(text, "Frequency: ");
            if (frequency >= 4900)
            {
                details.Add("5 GHz");
            }
            else if (frequency >= 2400)
            {
                details.Add("2.4 GHz");
            }

            if (details.Count > 0)
            {
                value.WifiSignal = string.Join(" · ", details);
            }
        }

        /// <summary>
        /// 硬件温度：优先读 /sys/class/thermal/thermal_zone*（按名称归类到 CPU / GPU / 内存 / SoC，
        /// 同类取最高值），读不到时退回 dumpsys thermalservice。
        /// 同类传感器的逐个读数一并留下，界面上悬停就能看到是哪几颗、各多少度。
        /// </summary>
        private static void ParseThermal(DeviceInfoSnapshot value, string zoneText, string serviceText)
        {
            value.Temperatures.Clear();

            // 标签 → 同类传感器的逐个读数，顺序按标签首次出现的先后保留
            List<string> order = new List<string>();
            Dictionary<string, List<TempSensor>> groups =
                new Dictionary<string, List<TempSensor>>(StringComparer.Ordinal);

            ParseThermalZones(zoneText, order, groups);
            if (groups.Count == 0)
            {
                ParseThermalService(serviceText, order, groups);
            }

            foreach (string label in order)
            {
                // 同一颗物理传感器常同时暴露 xxx-usr 和 xxx-step 两个节点，合并后再统计
                MergeUsrStepSensors(groups[label]);

                List<TempSensor> sensors = groups[label];
                if (sensors.Count == 0)
                {
                    continue;
                }

                // 卡片上显示同类里的最高值（热设计看峰值），其余留给悬停明细
                TempSensor hottest = sensors[0];
                for (int i = 1; i < sensors.Count; i++)
                {
                    if (sensors[i].Celsius > hottest.Celsius)
                    {
                        hottest = sensors[i];
                    }
                }

                value.Temperatures.Add(new TempReading
                {
                    Label = label,
                    Value = FormatTemp(hottest.Celsius),
                    Detail = BuildTempDetail(sensors)
                });
            }
        }

        /// <summary>一条原始传感器读数：名字取 thermal_zone 的 type（如 cpu-7-0）或 thermalservice 的 mName。</summary>
        private sealed class TempSensor
        {
            public string Name { get; set; }
            public double Celsius { get; set; }
        }

        /// <summary>
        /// 高通平台同一个物理测温点会同时注册 xxx-usr 和 xxx-step 两个 zone：
        /// usr 是给上层读的实时温度，step 是同一颗传感器的分档门限副本，读数只差零点几度。
        /// 两者都留着会让明细里同一颗传感器出现两次（12 颗核心硬是列出 24 行），只保留 -usr 那份。
        /// 集群级的 xxx-max-step（如 gpuss-max-step）同理，只保留同族的 xxx-N-usr。
        /// </summary>
        private static void MergeUsrStepSensors(List<TempSensor> sensors)
        {
            if (sensors.Count < 2)
            {
                return;
            }

            HashSet<string> names = new HashSet<string>(StringComparer.Ordinal);
            int usrCount = 0;
            foreach (TempSensor sensor in sensors)
            {
                if (string.IsNullOrEmpty(sensor.Name))
                {
                    continue;
                }

                names.Add(sensor.Name);
                if (sensor.Name.EndsWith("-usr", StringComparison.Ordinal))
                {
                    usrCount++;
                }
            }

            for (int i = sensors.Count - 1; i >= 0; i--)
            {
                string name = sensors[i].Name;
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                // 集群级聚合副本（apc-0-max-step、gpuss-max-step）：组里已经有多颗 usr 读数时
                // 它只是把同族读数再算一遍最大值，留着只会让明细里出现两颗几乎相同的传感器
                if (name.EndsWith("-max-step", StringComparison.Ordinal) && usrCount >= 2)
                {
                    sensors.RemoveAt(i);
                    continue;
                }

                string baseName = StepBaseName(name);
                if (baseName != null && HasUsrSensor(names, baseName))
                {
                    sensors.RemoveAt(i);
                }
            }
        }

        /// <summary>取出 xxx-step / xxx-max-step 的前缀；不是这类门限节点时返回 null。</summary>
        private static string StepBaseName(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }

            if (name.EndsWith("-max-step", StringComparison.Ordinal))
            {
                return name.Substring(0, name.Length - "-max-step".Length);
            }

            if (name.EndsWith("-step", StringComparison.Ordinal))
            {
                return name.Substring(0, name.Length - "-step".Length);
            }

            return null;
        }

        /// <summary>同组里是否已有这颗传感器的 usr 读数（同名，或 gpuss 这种「前缀-序号-usr」）。</summary>
        private static bool HasUsrSensor(HashSet<string> names, string baseName)
        {
            if (names.Contains(baseName + "-usr"))
            {
                return true;
            }

            // gpuss-max-step 对应的是 gpuss-0-usr / gpuss-1-usr 这些同族节点
            string prefix = baseName + "-";
            foreach (string name in names)
            {
                if (name.StartsWith(prefix, StringComparison.Ordinal)
                    && name.EndsWith("-usr", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>同类传感器的逐个读数，按温度从高到低排；传感器太多时只列前若干个。</summary>
        private static string BuildTempDetail(List<TempSensor> sensors)
        {
            const int maxLines = 26;

            List<TempSensor> sorted = new List<TempSensor>(sensors);
            sorted.Sort((left, right) => right.Celsius.CompareTo(left.Celsius));

            // 只有一个传感器时说明卡片上的数值来自哪一颗，多于一个时列出全部（按温度从高到低）
            StringBuilder builder = new StringBuilder();
            builder.Append(sorted.Count > 1
                ? L.Get("S0729") + " " + sorted.Count + " " + L.Get("S2062")
                : L.Get("S2063"));

            int shown = Math.Min(sorted.Count, maxLines);
            for (int i = 0; i < shown; i++)
            {
                builder.Append('\n')
                    .Append(sorted[i].Name)
                    .Append("  ")
                    .Append(FormatTemp(sorted[i].Celsius));
            }

            if (sorted.Count > shown)
            {
                builder.Append('\n').Append("…");
            }

            return builder.ToString();
        }

        /// <summary>
        /// 解析 <c>grep -H . thermal_zone*/type thermal_zone*/temp</c> 的输出，形如
        /// <c>/sys/class/thermal/thermal_zone0/temp:32400</c>，按 zone 路径把 type 和 temp 配起来。
        /// </summary>
        private static void ParseThermalZones(string text, List<string> order,
            Dictionary<string, List<TempSensor>> groups)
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

                // 明细里用 zone 自己的 type 名（如 cpu-7-0），比 thermal_zone7 更能说明是哪颗传感器
                AddSensor(order, groups, ThermalLabel(pair.Value.ToLowerInvariant()), pair.Value, celsius);
            }
        }

        /// <summary>
        /// 兜底解析 dumpsys thermalservice，取 HAL 段形如
        /// <c>Temperature{mValue=26.111, mType=0, mName=CPU, mStatus=0}</c> 的实时温度。
        /// </summary>
        private static void ParseThermalService(string text, List<string> order,
            Dictionary<string, List<TempSensor>> groups)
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

                AddSensor(order, groups, ThermalServiceLabel(name.ToUpperInvariant()), name, celsius);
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

        /// <summary>记录一个温度读数：按标签归组，标签首次出现时记下顺序。</summary>
        private static void AddSensor(List<string> order, Dictionary<string, List<TempSensor>> groups,
            string label, string name, double celsius)
        {
            if (label == null)
            {
                return;
            }

            List<TempSensor> sensors;
            if (!groups.TryGetValue(label, out sensors))
            {
                sensors = new List<TempSensor>();
                groups[label] = sensors;
                order.Add(label);
            }

            sensors.Add(new TempSensor { Name = name, Celsius = celsius });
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

            // flash 指 UFS/闪存温度（高通叫 flash_therm，不叫 ufs），和 ddr / pop-mem 一起归到内存
            if (type.Contains("ddr") || type.Contains("mem") || type.Contains("ufs") || type.Contains("flash"))
            {
                return L.Get("S2064");
            }

            if (type.Contains("soc") || type.Contains("aoss") || type.Contains("pmic") || type.Contains("board"))
            {
                return "SoC";
            }

            // 高通 PMIC 的 zone 名是 pm8150_tz / pm8150b_tz / pm8350_tz 这种，不含 "pmic" 字样，
            // 只认 "pmic" 会让电源管理芯片的温度一直读不到，这里按「pm 开头 + _tz 结尾」补上
            if (type.StartsWith("pm", StringComparison.Ordinal) && type.EndsWith("_tz", StringComparison.Ordinal))
            {
                return L.Get("S2065");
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
                    return L.Get("S2066");
                case "SKIN":
                    return L.Get("S2067");
                case "DISPLAY":
                    return L.Get("S2068");
                case "POWER_AMPLIFIER":
                    return L.Get("S2069");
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
            return percent + "%（" + (auto ? L.Get("S2070") : L.Get("S2071")) + "）";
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
                return L.Get("S2072");
            }

            long seconds = milliseconds / 1000;
            if (seconds < 60)
            {
                return seconds + " " + L.Get("S0654");
            }
            long minutes = seconds / 60;
            if (minutes < 60)
            {
                return minutes + " " + L.Get("S1738");
            }
            return minutes / 60 + " " + L.Get("S2073") + " " + minutes % 60 + " " + L.Get("S1738");
        }

        private static string FormatToggle(string value, string onText, string offText)
        {
            string text = (value ?? string.Empty).Trim();
            if (text == "1") return onText;
            if (text == "0") return offText;
            return null;
        }

        /// <summary>解析 /proc/uptime 第一列，返回秒数；缺失或非法返回 -1。</summary>
        private static double ParseUptimeSeconds(string uptime)
        {
            if (string.IsNullOrWhiteSpace(uptime))
            {
                return -1;
            }

            string first = uptime.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)[0];
            double seconds;
            if (!double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds)
                || seconds < 0)
            {
                return -1;
            }

            return seconds;
        }

        private static string FormatUptime(string uptime)
        {
            double seconds = ParseUptimeSeconds(uptime);
            if (seconds < 0)
            {
                return null;
            }

            TimeSpan span = TimeSpan.FromSeconds(seconds);
            if (span.TotalDays >= 1)
            {
                return (int)span.TotalDays + " " + L.Get("S0836") + " " + span.Hours + " " + L.Get("S2073") + " " + span.Minutes + " " + L.Get("S1738");
            }
            if (span.TotalHours >= 1)
            {
                return span.Hours + " " + L.Get("S2073") + " " + span.Minutes + " " + L.Get("S1738");
            }
            return Math.Max(1, span.Minutes) + " " + L.Get("S1738");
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
        private static readonly Brush StatusBrush = CreateBrush(0x6B, 0x72, 0x80);

        private static readonly Brush ErrorBrush = CreateBrush(0xDC, 0x26, 0x26);

        /// <summary>轻提示失败时的深红字，和文件管理器、应用列表的提示保持一致。</summary>
        private static readonly Brush ToastErrorBrush = CreateBrush(0xB9, 0x1C, 0x1C);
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

        private const string IconPower =
            "M13,2.5 L5.5,13.5 H11 L10.5,21.5 L18.5,10.5 H12.5 Z";

        /// <summary>复制图标：前面板加后面板的 L 形轮廓。</summary>
        private const string IconCopy =
            "M9,3.5 H18 A1.5,1.5 0 0 1 19.5,5 V14 A1.5,1.5 0 0 1 18,15.5 H9 "
            + "A1.5,1.5 0 0 1 7.5,14 V5 A1.5,1.5 0 0 1 9,3.5 Z M4.5,8 V18.5 A1.5,1.5 0 0 0 6,20 H15";

        /// <summary>表格图标：外框加横竖分隔线，表示 CSV 这种简化表格。</summary>
        private const string IconTable =
            "M4,4 H20 V20 H4 Z M4,9.5 H20 M4,14.5 H20 M9.5,4 V20 M15,4 V20";

        private readonly string _adbPath;
        private readonly string _serial;
        private readonly string _deviceName;

        /// <summary>完整名称里「 · 连接方式 (序列号)」这一段，数据回来后只换掉前面的品牌型号。</summary>
        private readonly string _deviceTail;

        private readonly string _deviceKey;

        /// <summary>标题栏第二行的设备形态徽标文案：手机、平板或 TV。</summary>
        private readonly string _deviceKindText;

        /// <summary>主界面已知的 root 状态，数据返回前先据此显示标题图标角标。</summary>
        private readonly bool _rootedHint;
        private readonly StringBuilder _plainText = new StringBuilder();

        /// <summary>流式填充阶段丢弃复制文本（填充顺序和卡片顺序不一致），结束后整体重建。</summary>
        private readonly StringBuilder _plainDiscard = new StringBuilder();
        private bool _plainMuted;

        /// <summary>复制文本是否已按「功耗疑似固定值」重写过；切换时重建一次，把标签文字补进去。</summary>
        private bool _plainPowerSuspect;

        /// <summary>当前功耗卡片是按「未判可疑」还是「疑似固定值」建的：翻转时整卡重建挂标签。</summary>
        private bool _powerCardSuspect;

        /// <summary>当前电池卡片是按有电池还是无电池建的：判定翻转时整卡重建。</summary>
        private BatteryPresence _batteryCardPresence = BatteryPresence.Unknown;

        private bool _loading;

        /// <summary>
        /// 读取使用的权限方式：每次全量读取前探测一次，按结果选择普通 shell、su -c 或 su 0 形式，
        /// 定时刷新沿用同一结论。
        /// </summary>
        private DeviceInfoSnapshot.PrivilegeMode _privilege = DeviceInfoSnapshot.PrivilegeMode.None;

        /// <summary>是否以 su 提权身份读取；shell 自身已是 root 时不需要 su，不算提权。</summary>
        private static bool IsSuElevated(DeviceInfoSnapshot.PrivilegeMode mode)
        {
            return mode == DeviceInfoSnapshot.PrivilegeMode.SuCommand
                || mode == DeviceInfoSnapshot.PrivilegeMode.SuUser;
        }

        /// <summary>命令报错但已有部分数据时，暂存错误文本，等收尾回调一起显示。</summary>
        private string _pendingError;

        /// <summary>本轮是否收到过任何标准输出：有输出就说明命令跑过，不能因为报错整屏清掉。</summary>
        private bool _sawOutput;

        /// <summary>读取令牌：刷新/重开窗口后，旧的流式回调凭令牌自动失效。</summary>
        private int _loadToken;

        /// <summary>定时刷新计时器：间隔为 0（不刷新）时不启动。</summary>
        private readonly DispatcherTimer _autoRefreshTimer = new DispatcherTimer();

        /// <summary>轻提示的自动收起计时器，每次弹出重新计时。</summary>
        private readonly DispatcherTimer _toastTimer = new DispatcherTimer();

        /// <summary>是否有一次定时刷新正在执行，避免与上一次、与全量刷新叠加。</summary>
        private bool _liveRefreshing;

        /// <summary>最近一次读到并合并过定时刷新数据的快照；为空表示还没有可覆盖的数据。</summary>
        private DeviceInfoSnapshot _lastInfo;

        /// <summary>定时刷新可直接改写的取值控件，键形如「battery.temperature」。</summary>
        private readonly Dictionary<string, TextBlock> _liveCells =
            new Dictionary<string, TextBlock>(StringComparer.Ordinal);

        /// <summary>各行悬停卡片里的正文，键与 _liveCells 一致；刷新时只换文字，卡片不重建。</summary>
        private readonly Dictionary<string, TextBlock> _liveTips =
            new Dictionary<string, TextBlock>(StringComparer.Ordinal);

        /// <summary>功耗卡片里各行的容器，键与 _liveCells 一致；取值为空时整行折叠。</summary>
        private readonly Dictionary<string, Grid> _powerRows =
            new Dictionary<string, Grid>(StringComparer.Ordinal);

        /// <summary>功耗卡片根元素；设备不支持功耗时整张卡片隐藏。</summary>
        private FrameworkElement _powerCardRoot;

        /// <summary>关键指标四栏的控件，定时刷新时就地更新。</summary>
        private readonly Dictionary<string, GaugeCell> _gauges =
            new Dictionary<string, GaugeCell>(StringComparer.Ordinal);

        /// <summary>温度卡片当前的行标签；标签集合变化时才重建卡片。</summary>
        private readonly List<string> _thermalLabels = new List<string>();

        /// <summary>仅在填充界面上的卡片时登记取值控件（构建复制文本时不登记）。</summary>
        private bool _captureLiveCells;

        /// <summary>每张卡片的行容器，流式填充时按段落复用。</summary>
        private readonly Dictionary<string, StackPanel> _cardBodies = new Dictionary<string, StackPanel>(StringComparer.Ordinal);

        /// <summary>已经填过内容的卡片，避免重复构建。</summary>
        private readonly HashSet<string> _filledCards = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>已经收完的段落名。</summary>
        private readonly HashSet<string> _seenSections = new HashSet<string>(StringComparer.Ordinal);

        private bool _heroFilled;
        private bool _overviewFilled;

        /// <summary>各卡片依赖的段落：全部到齐才填，避免显示半截内容。</summary>
        private static readonly string[] DeviceSections = { "B", "D", "N", "R", "S", "P", "A", "I", "U", "T" };
        private static readonly string[] CpuSections = { "CPU", "CPUSTAT2", "FREQ" };
        private static readonly string[] MemorySections = { "MEM" };
        private static readonly string[] NetworkSections = { "IP" };
        private static readonly string[] BatterySections = { "BAT", "BATF", "BATD", "PWR", "PSL", "BATS" };
        private static readonly string[] PowerSections = { "PWR", "BAT" };
        private static readonly string[] StorageSections = { "DISK" };
        private static readonly string[] ScreenSections = { "WM", "BR", "BM", "TO", "AR" };
        private static readonly string[] HeroSections = { "B", "D", "R", "S", "SU", "IP", "BAT", "PSL" };
        private static readonly string[] OverviewSections = { "BAT", "MEM", "DISK", "CPU", "CPUSTAT2", "FREQ", "PWR", "PSL" };

        /// <summary>写复制文本用的目标：静音时写到丢弃区，界面上看不出来。</summary>
        private StringBuilder Plain
        {
            get { return _plainMuted ? _plainDiscard : _plainText; }
        }

        /// <summary>读取中的旋转动画；数据回来后停掉，避免后台空转。</summary>
        private RotateTransform _spinnerSpin;

        private static readonly Dictionary<string, DeviceInfoWindow> openWindows =
            new Dictionary<string, DeviceInfoWindow>();

        public DeviceInfoWindow(string adbPath, string serial, string deviceName, string deviceKey,
            string kindIconKey, bool isRooted = false, DeviceKind kind = DeviceKind.Phone)
        {
            InitializeComponent();

            _adbPath = adbPath;
            _serial = serial;
            _deviceName = string.IsNullOrWhiteSpace(deviceName) ? serial : deviceName;
            _deviceKindText = DescribeDeviceKind(kind);
            _rootedHint = isRooted;
            if (_rootedHint)
            {
                heroRootBadge.Visibility = Visibility.Visible;
            }

            // 名称是「品牌型号 · 连接方式 (序列号)」，把后半段留住，数据回来后只替换品牌型号
            int tailAt = _deviceName.IndexOf(" · ", StringComparison.Ordinal);
            _deviceTail = tailAt >= 0 ? _deviceName.Substring(tailAt) : string.Empty;

            _deviceKey = string.IsNullOrEmpty(deviceKey) ? serial : deviceKey;

            // 顶部图标跟主界面设备列表用同一套几何：手表、手机、平板、电视各按实际类型显示
            Geometry kindIcon = null;
            if (!string.IsNullOrEmpty(kindIconKey))
            {
                kindIcon = TryFindResource(kindIconKey) as Geometry;
            }
            if (kindIcon == null)
            {
                kindIcon = TryFindResource("IconDevicePhone") as Geometry;
            }
            if (kindIcon != null)
            {
                heroKindIcon.Data = kindIcon;
            }

            // 无边框窗口：自绘圆角与阴影，边缘可拖拽缩放，最大化限制在系统工作区
            CustomWindowHelper.EnableCustomChrome(this, chromeRoot, chromeContent, titleBar,
                enableResize: true, shadowMargin: 16, cornerRadius: 10);
            CustomWindowHelper.EnableTitleBarDrag(this, titleBar);
            CustomWindowHelper.EnableMinimize(this, minButton);
            CustomWindowHelper.EnableMaximize(this, maxButton, maximizeIcon, restoreIcon);

            Title = L.Get("S2074") + " " + _deviceName;

            // 档位存在全局配置里，下次打开沿用
            RestoreAutoRefreshSetting();

            _autoRefreshTimer.Tick += AutoRefresh_Tick;

            _toastTimer.Interval = TimeSpan.FromSeconds(3);
            _toastTimer.Tick += (sender, args) =>
            {
                _toastTimer.Stop();
                toastTip.Visibility = Visibility.Collapsed;
            };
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
            ApplyAutoRefreshInterval(false);
            LoadAsync();
        }

        /// <summary>窗口级统一转发滚轮给内容区：固定指标区、底部按钮区或卡片内不滚动区域都不会吞掉滚轮。</summary>
        private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (contentScroller == null) return;
            e.Handled = true;
            contentScroller.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = UIElement.MouseWheelEvent
            });
        }

        protected override void OnClosed(EventArgs e)
        {
            // 窗口关掉后必须停表，否则计时器会一直引用已关闭的窗口继续发 adb 命令
            _autoRefreshTimer.Stop();
            _toastTimer.Stop();
            _loadToken++;

            base.OnClosed(e);
        }

        /// <summary>
        /// 按屏幕可用区域收敛初始尺寸，内容过多只在内部滚动。
        /// 不限制最大高度，最大化后的贴边由 CustomWindowHelper 按工作区处理。
        /// </summary>
        private void FitToWorkArea()
        {
            Rect area = SystemParameters.WorkArea;
            double maxWidth = area.Width - 48;
            double maxHeight = area.Height - 48;

            Width = Math.Min(Width, Math.Max(MinWidth, maxWidth));
            Height = Math.Min(Height, Math.Max(MinHeight, maxHeight));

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
            _sawOutput = false;
            refreshButton.IsEnabled = false;
            statusText.Foreground = StatusBrush;
            statusText.Text = L.Get("S1244");

            RenderSkeleton();

            // 每次读取换一个令牌：已关闭/已刷新的窗口收到的旧回调直接丢弃
            int token = ++_loadToken;
            ProbePrivilegeAndLoad(token);
        }

        /// <summary>
        /// 读取前先探测设备当前有没有可用的读取权限，再决定全量命令是否用 su 提权执行：
        /// shell 自身已是 root、su 未授权或探测失败都按普通权限读取，只有确认 su 可用才提权。
        /// </summary>
        private void ProbePrivilegeAndLoad(int token)
        {
            CmdExecutor.ExecuteCommandAndReturnAsync(
                new[] { DeviceInfoSnapshot.BuildPrivilegeProbeCommand(_adbPath, Globals.QuoteSerial(_serial)) },
                result =>
                {
                    if (token != _loadToken)
                    {
                        return;
                    }

                    _privilege = DeviceInfoSnapshot.ParsePrivilegeProbe(result);
                    StartLoadCommand(token, _privilege);
                },
                err =>
                {
                    if (token != _loadToken)
                    {
                        return true;
                    }

                    // 探测失败（su 授权框未确认、adb 超时等）按普通权限读取，不阻塞窗口
                    _privilege = DeviceInfoSnapshot.PrivilegeMode.None;
                    StartLoadCommand(token, DeviceInfoSnapshot.PrivilegeMode.None);
                    return true;
                },
                10);
        }

        /// <summary>按给定的提权方式发出全量读取命令，流式填充卡片。</summary>
        private void StartLoadCommand(int token, DeviceInfoSnapshot.PrivilegeMode mode)
        {
            DeviceInfoSnapshot.LiveParser live = new DeviceInfoSnapshot.LiveParser();

            CmdExecutor.ExecuteCommandStreamingAsync(
                new[] { DeviceInfoSnapshot.BuildCommand(_adbPath, Globals.QuoteSerial(_serial), mode) },
                chunk =>
                {
                    if (token != _loadToken)
                    {
                        return;
                    }

                    if (!string.IsNullOrEmpty(chunk))
                    {
                        _sawOutput = true;
                    }

                    try
                    {
                        ApplyLiveChunk(live, chunk);
                    }
                    catch
                    {
                        // 界面填充出错不能中断读取，丢掉这一块继续收后面的数据
                    }
                },
                result =>
                {
                    if (token != _loadToken)
                    {
                        return;
                    }

                    live.Value.Elevated = IsSuElevated(mode);

                    // Finish 会补完最后一段（它没等到下一个标记），这些段落同样算「已到达」
                    foreach (string section in live.Finish())
                    {
                        _seenSections.Add(section);
                    }

                    FinishLoad(live.Value);
                },
                err =>
                {
                    if (token != _loadToken)
                    {
                        return true;
                    }

                    // 提权读取整个失败（su 授权被收回、su 执行出错等）：退回普通权限再读一次，
                    // 不能因为提权这一步把整屏判成读取失败
                    if (IsSuElevated(mode) && _seenSections.Count == 0 && !_sawOutput)
                    {
                        _privilege = DeviceInfoSnapshot.PrivilegeMode.None;
                        StartLoadCommand(token, DeviceInfoSnapshot.PrivilegeMode.None);
                        return true;
                    }

                    // 只要命令有输出（哪怕只到一个标记、一段都没读完整），就说明只是其中某条子命令报错，
                    // 不能让整屏消失：暂存错误并返回 false，让成功回调照常收尾并显示「部分读取失败」。
                    // 只有完全没有任何输出（设备掉线、未授权等）才走全失败界面。
                    if (_seenSections.Count > 0 || _sawOutput)
                    {
                        _pendingError = err.Trim();
                        return false;
                    }

                    _loading = false;
                    refreshButton.IsEnabled = true;
                    statusText.Foreground = ErrorBrush;
                    statusText.Text = L.Get("S1748");

                    // 界面上已经没有卡片了，定时刷新先停下，等手动刷新成功后自然恢复
                    _lastInfo = null;

                    _plainMuted = false;
                    _plainText.Clear();
                    _plainText.AppendLine(L.Get("S2075"));
                    _plainText.Append(err.Trim());

                    RenderHint(L.Get("S2076") + FirstLine(err), ErrorBrush);
                    exportButton.IsEnabled = true;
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

            // 功耗校验基准与「疑似固定值」结论跨全量刷新沿用，避免每次重读都从零开始等窗口
            info.AdoptPowerBaseline(_lastInfo);
            info.ValidatePowerCredibility();

            // 后续定时刷新都在这份快照上覆盖动态字段，固定信息保持全量读取的结果
            _lastInfo = info;

            FillAllCards(info);
            BuildPlainText(info);
            _plainPowerSuspect = info.PowerSuspect;
            RefreshLateCells(info);
            // 兜底：进程数据在命令末尾才齐，卡片可能还停在上一轮的列表上
            FillProcessPanel(info);

            string error = _pendingError;
            _pendingError = null;
            if (string.IsNullOrWhiteSpace(error))
            {
                partialWarning.Visibility = Visibility.Collapsed;
                ShowUpdatedAt();
            }
            else
            {
                partialWarningText.Text = L.Get("S2077") + FirstLine(error)
                    + L.Get("S2078");
                partialWarning.Visibility = Visibility.Visible;
                statusText.Foreground = ErrorBrush;
                statusText.Text = L.Get("S2079");

                _plainText.AppendLine();
                _plainText.AppendLine(L.Get("S2077"));
                _plainText.AppendLine(error);
            }

            exportButton.IsEnabled = true;
        }

        /// <summary>
        /// GPU、刷新率、WiFi 这几段的命令比卡片本身慢，卡片可能先带着「未知」建好了，
        /// 收尾时统一补一次文字，避免这些行一直空着。
        /// </summary>
        private void RefreshLateCells(DeviceInfoSnapshot info)
        {
            UpdateCell("cpu.gpu", info.Gpu);
            UpdateCell("screen.refresh", info.RefreshRate);
            UpdateCell("network.wifi", info.WifiSsid);
            UpdateCell("network.wifiSignal", info.WifiSignal);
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
            FillCardOnce("power", true, body => FillPowerCard(body, info));
            FillCardOnce("storage", true, body => FillStorageCard(body, info));
            FillCardOnce("screen", true, body => FillScreenCard(body, info));
            FillCardOnce("thermal", true, body => FillThermalCard(body, info));

            AppendTrendSample(info);

            // 卡片内容齐了才有真实高度，这时候再把两列重新分一次
            ScheduleColumnBalance();
        }

        /// <summary>
        /// 按卡片显示顺序重跑一遍填充，只为了得到顺序正确的复制文本：
        /// 流式填充是数据到哪填哪，和卡片顺序不一致，所以这里统一重建。
        /// </summary>
        private void BuildPlainText(DeviceInfoSnapshot info)
        {
            _plainMuted = false;

            _plainText.Clear();
            _plainText.AppendLine(L.Get("S0414"));
            _plainText.AppendLine(L.Get("S2080") + _deviceName);
            _plainText.AppendLine(new string('-', 40));

            // BuildOverview 会把 CPU / 内存 / 存储 / 电量四项写进复制文本
            BuildOverview(info);

            StackPanel scratch = new StackPanel();
            FillDeviceCard(AddCard(scratch, L.Get("S0320"), AccentBlue, ChipBlueBg, IconDevice), info);
            FillCpuCard(AddCard(scratch, L.Get("S2081"), AccentPurple, ChipPurpleBg, IconCpu), info);
            FillMemoryCard(AddCard(scratch, L.Get("S2064"), AccentTeal, ChipTealBg, IconMemory), info);
            FillNetworkCard(AddCard(scratch, L.Get("S2082"), AccentSky, ChipSkyBg, IconNetwork), info);
            FillBatteryCard(AddCard(scratch, L.Get("S2066"), AccentGreen, ChipGreenBg, IconBattery), info);
            if (DeviceInfoSnapshot.HasPowerData(info))
            {
                FillPowerCard(AddCard(scratch, L.Get("S2083"), AccentAmber, ChipAmberBg, IconPower), info);
            }
            FillThermalCard(AddCard(scratch, L.Get("S2084"), AccentCoral, ChipCoralBg, IconThermo), info);
            FillStorageCard(AddCard(scratch, L.Get("S2085"), AccentAmber, ChipAmberBg, IconStorage), info);
            FillScreenCard(AddCard(scratch, L.Get("S2068"), AccentRose, ChipRoseBg, IconScreen), info);
        }

        /// <summary>
        /// 先按最终布局把卡片壳全部画出来（每张先显示「读取中…」），
        /// 数据到达后再逐个填充，卡片位置不会因为到达顺序不同而跳动。
        /// </summary>
        private void RenderSkeleton()
        {
            StopSpinner();
            hintCard.Visibility = Visibility.Collapsed;
            partialWarning.Visibility = Visibility.Collapsed;
            cardsGrid.Visibility = Visibility.Visible;
            exportButton.IsEnabled = false;

            leftColumn.Children.Clear();
            rightColumn.Children.Clear();
            _cards.Clear();
            _cardsArranged = false;

            _cardBodies.Clear();
            _filledCards.Clear();
            _seenSections.Clear();
            _liveCells.Clear();
            _liveTips.Clear();
            _powerRows.Clear();
            _powerCardRoot = null;
            _batteryCardPresence = BatteryPresence.Unknown;
            _gauges.Clear();
            _thermalLabels.Clear();
            _heroFilled = false;
            _overviewFilled = false;

            // 填充顺序与卡片顺序不一致，复制文本留到命令结束后整体重建
            _plainMuted = true;
            _plainPowerSuspect = false;
            _plainDiscard.Clear();

            // 顶部先用已知的设备名和空指标占位：数据到达后只是填内容，
            // 不会把下面的卡片整块顶下去
            heroCard.Visibility = Visibility.Visible;
            heroTitle.Text = _deviceName;
            heroChips.Children.Clear();
            AddChip(heroChips, _deviceKindText, AccentAmber, ChipAmberBg);
            BuildOverview(new DeviceInfoSnapshot());

            AddPendingCard("device", leftColumn, AddCard(leftColumn, L.Get("S0320"), AccentBlue, ChipBlueBg, IconDevice));
            AddPendingCard("cpu", leftColumn, AddCard(leftColumn, L.Get("S2081"), AccentPurple, ChipPurpleBg, IconCpu));
            AddProcessCard(leftColumn);
            AddPendingCard("memory", leftColumn, AddCard(leftColumn, L.Get("S2064"), AccentTeal, ChipTealBg, IconMemory));
            AddPendingCard("network", leftColumn, AddCard(leftColumn, L.Get("S2082"), AccentSky, ChipSkyBg, IconNetwork));
            AddPendingCard("battery", rightColumn, AddCard(rightColumn, L.Get("S2066"), AccentGreen, ChipGreenBg, IconBattery));
            AddPendingCard("power", rightColumn, AddCard(rightColumn, L.Get("S2083"), AccentAmber, ChipAmberBg, IconPower));
            // 功耗卡片先收起，读到可靠数据后显示；整卡隐藏时列平衡也不计入高度
            if (_cards.Count > 0)
            {
                _powerCardRoot = _cards[_cards.Count - 1].Element;
                _powerCardRoot.Visibility = Visibility.Collapsed;
            }
            AddTrendCard(rightColumn);
            AddPendingCard("thermal", rightColumn, AddCard(rightColumn, L.Get("S2084"), AccentCoral, ChipCoralBg, IconThermo));
            AddPendingCard("storage", rightColumn, AddCard(rightColumn, L.Get("S2085"), AccentAmber, ChipAmberBg, IconStorage));
            AddPendingCard("screen", rightColumn, AddCard(rightColumn, L.Get("S2068"), AccentRose, ChipRoseBg, IconScreen));
        }

        /// <summary>还没拿到数据的卡片：居中的骨架条加一行提示，比单行「读取中…」更像占位。</summary>
        private void AddPendingCard(string key, StackPanel host, StackPanel body)
        {
            _cardBodies[key] = body;
            RegisterCard(key, host);

            StackPanel pending = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 8, 0, 8)
            };

            int[] widths = { 108, 84, 60 };
            for (int i = 0; i < widths.Length; i++)
            {
                pending.Children.Add(new Border
                {
                    Width = widths[i],
                    Height = 8,
                    CornerRadius = new CornerRadius(4),
                    Background = CreateBrush(0xED, 0xF1, 0xF6),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, i == 0 ? 0 : 7, 0, 0)
                });
            }

            pending.Children.Add(new TextBlock
            {
                Text = L.Get("S1380"),
                Foreground = HintBrush,
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 10, 0, 0)
            });

            body.Children.Add(pending);
        }

        /// <summary>收到一段输出：先解析，再把依赖已经齐了的分区填出来。</summary>
        private void ApplyLiveChunk(DeviceInfoSnapshot.LiveParser live, string chunk)
        {
            bool procArrived = false;
            bool gaugeArrived = false;
            foreach (string section in live.Feed(chunk))
            {
                _seenSections.Add(section);
                if (string.Equals(section, "PROC2", StringComparison.Ordinal))
                {
                    procArrived = true;
                }
                else if (string.Equals(section, "GAUGE", StringComparison.Ordinal))
                {
                    gaugeArrived = true;
                }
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
            FillCardOnce("power", AllSeen(PowerSections), body => FillPowerCard(body, info));
            FillCardOnce("storage", AllSeen(StorageSections), body => FillStorageCard(body, info));
            FillCardOnce("screen", AllSeen(ScreenSections), body => FillScreenCard(body, info));

            // 温度有读数就填；读不到时等 thermalservice 兜底段落，或者命令结束时再填「未知」
            FillCardOnce("thermal",
                _seenSections.Contains("THERM")
                    && (info.Temperatures.Count > 0 || _seenSections.Contains("THS")),
                body => FillThermalCard(body, info));

            // 进程数据用的是命令末尾的第二轮快照，到得比 CPU 卡片其它行晚，到了就推给常驻列表
            if (procArrived)
            {
                FillProcessPanel(info);
            }

            // MTK 电流兜底段比 PWR 晚到：功耗卡片可能已按空电流建好，补一次行内容与整卡可见性
            if (gaugeArrived && _filledCards.Contains("power"))
            {
                UpdatePowerCard(info);
            }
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

            // 只有画到界面上的卡片才登记取值控件：BuildPlainText 里的草稿卡片不能覆盖登记
            bool previous = _captureLiveCells;
            _captureLiveCells = true;
            try
            {
                fill(body);
            }
            finally
            {
                _captureLiveCells = previous;
            }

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
            AddRow(body, L.Get("S2086"), info.Brand);
            AddRow(body, L.Get("S2087"), info.Manufacturer);
            AddRow(body, L.Get("S2088"), info.Model);
            AddRow(body, L.Get("S2089"), Join(info.AndroidVersion, string.IsNullOrEmpty(info.SdkVersion) ? null : "SDK " + info.SdkVersion));
            AddRow(body, L.Get("S2090"), info.SecurityPatch);
            AddRow(body, L.Get("S2091"), info.BuildId);
            // 解锁与 root 状态：排查能不能刷机、能不能改系统时最先看这两项
            AddRow(body, L.Get("S2092"), info.BootState, null,
                info.BootState != null && info.BootState.StartsWith("已解锁", StringComparison.Ordinal)
                    ? AccentAmber
                    : null);
            // 提权读取时一并标出，便于确认这些数据是以 root 身份读到的
            string rootText = info.Elevated
                ? (string.IsNullOrWhiteSpace(info.RootState) ? L.Get("S2093") : info.RootState + " " + L.Get("S2094"))
                : info.RootState;
            AddRow(body, L.Get("S2095"), rootText, null,
                info.RootState == "存在 su" || info.Elevated ? AccentAmber : null);
            AddRow(body, L.Get("S2096"), info.Abi);
            AddRow(body, L.Get("S2097"), info.Serial);
            AddRow(body, L.Get("S2098"), info.Uptime, null, null, null, "device.uptime");
        }

        private void FillBatteryCard(StackPanel body, DeviceInfoSnapshot info)
        {
            if (_captureLiveCells)
            {
                _batteryCardPresence = info.BatteryPresenceState;
            }

            bool absent = info.BatteryPresenceState == BatteryPresence.Absent;
            AddRow(body, L.Get("S2099"), BatteryStatusText(info), null,
                absent ? AccentAmber : null, null, "battery.status",
                absent ? L.Get("S2100") : null);
            AddRow(body, L.Get("S2027"), info.BatteryPower, null, null, null, "battery.power");

            if (absent)
            {
                // 无电池设备只保留状态与供电来源，其余电池专属行没有意义
                return;
            }

            // 算得出健康度就显示百分比；算不出来直接拿系统给的「良好 / 过热…」兜底，不解释原因
            bool healthKnown = !string.IsNullOrWhiteSpace(info.BatteryHealthPercent);
            if (healthKnown)
            {
                AddRow(body, L.Get("S2101"), info.BatteryHealth, null, null, null, "battery.health");
            }

            AddRow(body, L.Get("S2102"),
                healthKnown ? info.BatteryHealthPercent : info.BatteryHealth,
                null,
                healthKnown ? AccentGreen : null,
                null,
                "battery.healthPercent");
            // 容量只能从设备电量计拿，来源与可信度做成标签，悬停看细节
            string design = string.IsNullOrWhiteSpace(info.BatteryDesign) ? null : L.Get("S2103") + " " + info.BatteryDesign;
            AddRow(body, L.Get("S2104"), info.BatteryCapacity, design, null, BatteryCapacityTags(info), "battery.capacity");
            AddRow(body, L.Get("S2105"), info.BatteryTemperature, null, null, null, "battery.temperature");
            AddRow(body, L.Get("S2106"), info.BatteryVoltage, null, null, null, "battery.voltage");
        }

        /// <summary>电池状态行的显示文字：判定无电池时直接写明，避免假电量带上来的系统状态误导。</summary>
        private static string BatteryStatusText(DeviceInfoSnapshot info)
        {
            return info.BatteryPresenceState == BatteryPresence.Absent ? L.Get("S2107") : info.BatteryStatus;
        }

        /// <summary>电池存在判定翻转时重建一次电池卡片，行集合会随有电池 / 无电池变化。</summary>
        private void RebuildBatteryCard(DeviceInfoSnapshot info)
        {
            StackPanel body;
            if (!_filledCards.Contains("battery") || !_cardBodies.TryGetValue("battery", out body))
            {
                return;
            }

            body.Children.Clear();

            bool previous = _captureLiveCells;
            _captureLiveCells = true;
            try
            {
                WithoutPlainText(() => FillBatteryCard(body, info));
            }
            finally
            {
                _captureLiveCells = previous;
            }
        }

        /// <summary>
        /// 功耗卡片：只显示通过校验的电压、电流、整机功耗 / 充电功率与充电输入；
        /// 单项不可靠时该行折叠，全部不可用时整张卡片隐藏。
        /// </summary>
        private void FillPowerCard(StackPanel body, DeviceInfoSnapshot info)
        {
            if (_captureLiveCells)
            {
                _powerRows.Clear();
                _powerCardSuspect = info.PowerSuspect;
            }

            // 疑似固定值的标签挂在电流与由它算出的功耗行上，悬停可看判定依据
            List<RowTag> suspectTags = PowerSuspectTags(info);
            AddPowerRow(body, L.Get("S2106"), "power.voltage", info.PowerVoltage,
                L.Get("S2108"));
            AddPowerRow(body, L.Get("S2109"), "power.current", info.PowerCurrent,
                L.Get("S2110"), suspectTags);
            string batteryPowerTip = info.BatteryPlugged
                ? L.Get("S2111")
                    + L.Get("S2112")
                : L.Get("S2113");
            AddPowerRow(body, L.Get("S2114"), "power.battery", info.PowerBattery, batteryPowerTip, suspectTags);
            AddPowerRow(body, L.Get("S2115"), "power.total", info.PowerTotal,
                L.Get("S2116"), suspectTags);
            AddPowerRow(body, L.Get("S2117"), "power.charge", info.PowerCharge,
                L.Get("S2118"), suspectTags);
            AddPowerRow(body, L.Get("S2034"), "power.input", info.PowerInput,
                L.Get("S2571"));

            if (_captureLiveCells)
            {
                UpdatePowerCardVisibility(info);
            }
        }

        private void AddPowerRow(StackPanel body, string label, string key, string value, string tip,
            IList<RowTag> tags = null)
        {
            Grid row;
            if (string.IsNullOrWhiteSpace(value))
            {
                row = null;
                WithoutPlainText(() =>
                {
                    row = AddRow(body, label, null, null, null, tags, key, tip);
                });
            }
            else
            {
                row = AddRow(body, label, value, null, null, tags, key, tip);
            }

            if (_captureLiveCells && row != null)
            {
                _powerRows[key] = row;
                row.Visibility = string.IsNullOrWhiteSpace(value) ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        /// <summary>定时刷新时就地更新功耗行与整卡可见性，不重建卡片；疑似状态翻转时重建一次挂上标签。</summary>
        private void UpdatePowerCard(DeviceInfoSnapshot info)
        {
            if (info.PowerSuspect != _powerCardSuspect)
            {
                RebuildPowerCard(info);
                return;
            }

            UpdatePowerRow("power.voltage", info.PowerVoltage);
            UpdatePowerRow("power.current", info.PowerCurrent);
            UpdatePowerRow("power.battery", info.PowerBattery);
            UpdatePowerRow("power.total", info.PowerTotal);
            UpdatePowerRow("power.charge", info.PowerCharge);
            UpdatePowerRow("power.input", info.PowerInput);
            UpdatePowerCardVisibility(info);
        }

        /// <summary>
        /// 「疑似固定值」标签只在建行时写入：校验翻转后整卡重建一次，
        /// 重建的行同样要登记取值控件，下一次定时刷新才能继续就地更新。
        /// </summary>
        private void RebuildPowerCard(DeviceInfoSnapshot info)
        {
            StackPanel body;
            if (!_filledCards.Contains("power") || !_cardBodies.TryGetValue("power", out body))
            {
                return;
            }

            body.Children.Clear();

            bool previous = _captureLiveCells;
            _captureLiveCells = true;
            try
            {
                FillPowerCard(body, info);
            }
            finally
            {
                _captureLiveCells = previous;
            }
        }

        private void UpdatePowerRow(string key, string value)
        {
            Grid row;
            if (!_powerRows.TryGetValue(key, out row) || row == null)
            {
                return;
            }

            bool known = !string.IsNullOrWhiteSpace(value);
            row.Visibility = known ? Visibility.Visible : Visibility.Collapsed;
            if (known)
            {
                UpdateCell(key, value);
            }
        }

        private void UpdatePowerCardVisibility(DeviceInfoSnapshot info)
        {
            if (_powerCardRoot == null)
            {
                return;
            }

            Visibility target = DeviceInfoSnapshot.HasPowerData(info)
                ? Visibility.Visible : Visibility.Collapsed;
            if (_powerCardRoot.Visibility == target)
            {
                return;
            }

            _powerCardRoot.Visibility = target;
            ScheduleColumnBalance();
        }

        /// <summary>容量值旁边的小标签：系统估算 / 估算 / 设备上报 / 固件数据可疑，各自带悬停说明。</summary>
        private static List<RowTag> BatteryCapacityTags(DeviceInfoSnapshot info)
        {
            List<RowTag> tags = new List<RowTag>();
            if (string.IsNullOrWhiteSpace(info.BatteryCapacity))
            {
                return tags;
            }

            if (info.BatteryCapacityEstimated && info.BatteryCapacitySystemLearned)
            {
                tags.Add(new RowTag
                {
                    Text = L.Get("S2119"),
                    Tip = L.Get("S2120")
                        + L.Get("S2121"),
                    Foreground = AccentSky,
                    Background = ChipSkyBg
                });
            }
            else if (info.BatteryCapacityEstimated)
            {
                tags.Add(new RowTag
                {
                    Text = L.Get("S2122"),
                    Tip = L.Get("S2123")
                        + L.Get("S2124"),
                    Foreground = AccentSky,
                    Background = ChipSkyBg
                });
            }
            else
            {
                tags.Add(new RowTag
                {
                    Text = L.Get("S2125"),
                    Tip = L.Get("S2572")
                        + L.Get("S2126"),
                    Foreground = TagForeground,
                    Background = TagBackground
                });
            }

            if (info.BatteryCapacitySuspect)
            {
                tags.Add(new RowTag
                {
                    Text = L.Get("S2127"),
                    Tip = L.Get("S2128")
                        + L.Get("S2129")
                        + L.Get("S2130"),
                    Foreground = AccentAmber,
                    Background = ChipAmberBg
                });
            }

            return tags;
        }

        private void FillThermalCard(StackPanel body, DeviceInfoSnapshot info)
        {
            _thermalLabels.Clear();

            // 温控等级：0 正常，数值越大降频越狠，比单个温度读数更能说明「现在为什么卡」
            AddRow(body, L.Get("S2131"), info.ThermalStatus, null, ThermalStatusBrush(info.ThermalStatus),
                null, ThermalStatusKey);

            // 温度来自 /sys/class/thermal 或 thermalservice，同类传感器取最高值，只列设备实际有的类别
            if (info.Temperatures.Count == 0)
            {
                AddRow(body, L.Get("S2132"), null);
                return;
            }

            foreach (DeviceInfoSnapshot.TempReading reading in info.Temperatures)
            {
                // 卡片上显示同类传感器最高值，逐颗读数挂在行上，悬停即可展开
                AddRow(body, reading.Label, reading.Value, null, null, null,
                    ThermalKey(reading.Label), reading.Detail);
                _thermalLabels.Add(reading.Label);
            }
        }

        /// <summary>温度行的键：定时刷新按「thermal.标签」就地改数值和悬停内容。</summary>
        private static string ThermalKey(string label)
        {
            return "thermal." + label;
        }

        /// <summary>温控等级行的键，随定时刷新就地改文字与配色。</summary>
        private const string ThermalStatusKey = "thermal.status";

        /// <summary>温控等级的配色：正常绿、轻中度琥珀、严重以上红。</summary>
        private static Brush ThermalStatusBrush(string status)
        {
            if (string.IsNullOrEmpty(status))
            {
                return null;
            }

            if (status.StartsWith("正常", StringComparison.Ordinal))
            {
                return AccentGreen;
            }

            if (status.StartsWith("严重", StringComparison.Ordinal)
                || status.StartsWith("临界", StringComparison.Ordinal)
                || status.StartsWith("紧急", StringComparison.Ordinal)
                || status.StartsWith("即将", StringComparison.Ordinal))
            {
                return ErrorBrush;
            }

            return AccentAmber;
        }

        /// <summary>
        /// 定时刷新时更新温度卡片：类别没变就地改数值和悬停内容（行控件留着，
        /// 悬停中的卡片不会消失再出现）；类别有增减才整卡重建。
        /// </summary>
        private void UpdateThermalCard(DeviceInfoSnapshot info)
        {
            StackPanel body;
            if (!_cardBodies.TryGetValue("thermal", out body))
            {
                return;
            }

            if (ThermalLabelsChanged(info))
            {
                body.Children.Clear();

                // 重建的行同样要登记取值控件和悬停卡片，否则下一次刷新就找不到它们了
                bool previous = _captureLiveCells;
                _captureLiveCells = true;
                try
                {
                    FillThermalCard(body, info);
                }
                finally
                {
                    _captureLiveCells = previous;
                }

                return;
            }

            foreach (DeviceInfoSnapshot.TempReading reading in info.Temperatures)
            {
                string key = ThermalKey(reading.Label);
                UpdateCell(key, reading.Value);
                UpdateTip(key, reading.Detail);
            }
        }

        private bool ThermalLabelsChanged(DeviceInfoSnapshot info)
        {
            if (_thermalLabels.Count != info.Temperatures.Count)
            {
                return true;
            }

            for (int i = 0; i < _thermalLabels.Count; i++)
            {
                if (!string.Equals(_thermalLabels[i], info.Temperatures[i].Label, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private void FillStorageCard(StackPanel body, DeviceInfoSnapshot info)
        {
            AddRow(body, L.Get("S2133"), info.StorageTotal);
            AddRow(body, L.Get("S2134"), info.StorageUsed, null, null, null, "storage.used");
            AddRow(body, L.Get("S2135"), info.StorageFree, null, null, null, "storage.free");
        }

        private void FillCpuCard(StackPanel body, DeviceInfoSnapshot info)
        {
            AddRow(body, L.Get("S2136"), info.CpuUsage, null, AccentPurple, null, "cpu.usage");
            AddRow(body, L.Get("S2137"), info.CpuCores);
            AddRow(body, L.Get("S2138"), info.Soc);
            AddRow(body, L.Get("S2088"), info.CpuModel);
            AddRow(body, L.Get("S2139"), info.KernelVersion);
            AddRow(body, "GPU", info.Gpu, null, null, null, "cpu.gpu");

            // 各核心的当前 / 总频率，右侧带该核心的使用率；定时刷新时按核心就地改这一行
            List<string> coreNames = new List<string>();
            Dictionary<string, DeviceInfoSnapshot.CpuFreqReading> freqs =
                new Dictionary<string, DeviceInfoSnapshot.CpuFreqReading>(StringComparer.Ordinal);
            Dictionary<string, string> usages =
                new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (DeviceInfoSnapshot.CpuFreqReading freq in info.CpuFreqs)
            {
                if (!string.IsNullOrEmpty(freq.Name))
                {
                    freqs[freq.Name] = freq;
                    coreNames.Add(freq.Name);
                }
            }

            // /proc/stat 与 cpufreq 的核心集合偶尔会差一颗：取并集，缺的那一侧显示「—」
            foreach (DeviceInfoSnapshot.CpuCoreReading core in info.CpuCoreUsages)
            {
                if (string.IsNullOrEmpty(core.Name))
                {
                    continue;
                }

                usages[core.Name] = core.Value;
                if (!freqs.ContainsKey(core.Name))
                {
                    coreNames.Add(core.Name);
                }
            }

            foreach (string name in coreNames)
            {
                DeviceInfoSnapshot.CpuFreqReading freq;
                string usage;

                freqs.TryGetValue(name, out freq);
                usages.TryGetValue(name, out usage);
                AddCoreRow(body, name, FreqCellText(freq), usage);
            }
        }

        /// <summary>一行核心：左边「当前 / 总频率」，右边该核心的使用率，右对齐成一小列。</summary>
        private void AddCoreRow(StackPanel body, string name, string freqText, string usageText)
        {
            Grid line = new Grid();
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            bool hasFreq = !string.IsNullOrWhiteSpace(freqText);
            TextBlock freqBlock = new TextBlock
            {
                Text = hasFreq ? freqText : "—",
                Foreground = hasFreq ? ValueBrush : HintBrush,
                FontSize = 12.5,
                FontWeight = hasFreq ? FontWeights.Medium : FontWeights.Normal,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            line.Children.Add(freqBlock);

            bool hasUsage = !string.IsNullOrWhiteSpace(usageText);
            TextBlock usageBlock = new TextBlock
            {
                Text = hasUsage ? usageText : "—",
                Foreground = hasUsage ? AccentPurple : HintBrush,
                FontSize = 12,
                FontWeight = hasUsage ? FontWeights.Medium : FontWeights.Normal,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0)
            };
            Grid.SetColumn(usageBlock, 1);
            line.Children.Add(usageBlock);

            AddRowShell(body, name, line);

            if (_captureLiveCells)
            {
                _liveCells["cpu.freq." + name] = freqBlock;
                _liveCells["cpu.core." + name] = usageBlock;
            }

            Plain.Append(name).Append("：").Append(freqBlock.Text)
                 .Append(" / ").Append(usageBlock.Text).AppendLine();
        }

        /// <summary>处理器卡片里的一格频率：「当前 / 总频率」，没有总频率时只显示当前。</summary>
        private static string FreqCellText(DeviceInfoSnapshot.CpuFreqReading freq)
        {
            if (freq == null)
            {
                return null;
            }

            return string.IsNullOrEmpty(freq.Max) ? freq.Current : freq.Current + " / " + freq.Max;
        }

        /// <summary>卡片槽位：记录每张卡片在阅读顺序里的位置，两列分配时按它排列。</summary>
        private sealed class CardSlot
        {
            public string Key;
            public FrameworkElement Element;
        }

        private readonly List<CardSlot> _cards = new List<CardSlot>();

        /// <summary>上一次分列的分界下标，前几张在左列；刷新时沿用，避免卡片来回跳列。</summary>
        private int _cardSplit = -1;

        /// <summary>两列是否已经按最近一次分界摆好，没摆好时即使分界不变也要重排。</summary>
        private bool _cardsArranged;

        private bool _columnBalanceQueued;

        /// <summary>进程占用列表固定显示的行数：卡片高度不随进程数量变化。</summary>
        private const int ProcessRowCount = 10;

        /// <summary>进程占用单行高度，10 行加起来就是列表固定占用的空间。</summary>
        private const double ProcessRowHeight = 24;

        /// <summary>两列之间的间距，和 XAML 里 cardsGrid 的中间列宽度保持一致。</summary>
        private const double ColumnGap = 12;

        private StackPanel _processList;
        private TextBlock _processSummary;

        /// <summary>登记卡片的根元素：两列重新分配时按测量高度给它们排队。</summary>
        private void RegisterCard(string key, StackPanel host)
        {
            _cards.Add(new CardSlot
            {
                Key = key,
                Element = (FrameworkElement)host.Children[host.Children.Count - 1]
            });
        }

        /// <summary>延迟到布局完成后重新分列：这时候卡片才有真实宽度和高度。</summary>
        private void ScheduleColumnBalance()
        {
            if (_columnBalanceQueued)
            {
                return;
            }

            _columnBalanceQueued = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _columnBalanceQueued = false;
                BalanceColumns();
            }), DispatcherPriority.Loaded);
        }

        /// <summary>
        /// 按测量高度重新分配两列：卡片阅读顺序不变，只移动分界，
        /// 让左右两列的累计高度尽量接近；上次的分界仍然够接近时保持原样。
        /// </summary>
        private void BalanceColumns()
        {
            if (_cards.Count < 2 || cardsGrid.Visibility != Visibility.Visible)
            {
                return;
            }

            double width = (cardsGrid.ActualWidth - ColumnGap) / 2;
            if (width <= 0)
            {
                return;
            }

            double[] heights = new double[_cards.Count];
            double total = 0;
            for (int i = 0; i < _cards.Count; i++)
            {
                FrameworkElement card = _cards[i].Element;
                // 隐藏的卡片不占高度，也不参与两列分界
                if (card.Visibility != Visibility.Visible)
                {
                    heights[i] = 0;
                    continue;
                }

                card.Measure(new Size(width, double.PositiveInfinity));
                heights[i] = card.DesiredSize.Height + card.Margin.Top + card.Margin.Bottom;
                total += heights[i];
            }

            int best = 1;
            double bestDiff = double.MaxValue;
            for (int split = 1; split < _cards.Count; split++)
            {
                double diff = Math.Abs(PrefixHeight(heights, split) * 2 - total);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    best = split;
                }
            }

            // 上次分界比最优值多不到 48 像素就当够用，定时刷新时不会因为数值变化换列
            int target = best;
            if (_cardSplit >= 1 && _cardSplit < _cards.Count
                && Math.Abs(PrefixHeight(heights, _cardSplit) * 2 - total) <= bestDiff + 48)
            {
                target = _cardSplit;
            }

            bool arranged = target == _cardSplit && _cardsArranged;
            _cardSplit = target;
            if (arranged)
            {
                return;
            }

            leftColumn.Children.Clear();
            rightColumn.Children.Clear();
            for (int i = 0; i < _cards.Count; i++)
            {
                (i < target ? leftColumn : rightColumn).Children.Add(_cards[i].Element);
            }

            _cardsArranged = true;
        }

        private static double PrefixHeight(double[] heights, int count)
        {
            double sum = 0;
            for (int i = 0; i < count; i++)
            {
                sum += heights[i];
            }

            return sum;
        }

        /// <summary>
        /// 「进程占用」常驻卡片：标题右侧是复制图标，正文固定留出 10 行的空间，
        /// 进程不足 10 条时用灰色空行补齐，卡片高度始终不变。
        /// </summary>
        private void AddProcessCard(StackPanel host)
        {
            StackPanel body = AddCard(host, L.Get("S2140"), AccentPurple, ChipPurpleBg, IconCpu, CopyProcessList);

            _processSummary = new TextBlock
            {
                Text = L.Get("S2141"),
                Foreground = LabelBrush,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            };
            body.Children.Add(_processSummary);

            _processList = new StackPanel
            {
                Height = ProcessRowCount * ProcessRowHeight
            };
            body.Children.Add(_processList);

            RegisterCard("proc", host);
        }

        // ---------------------------------------------------------------- 性能趋势

        /// <summary>趋势图最少显示的点数，也是窗口较窄时的默认显示数量。</summary>
        private const int TrendCapacity = 30;

        /// <summary>
        /// 趋势采样缓存组数：5000 组约 1 MB 内存，按 3 秒刷新可覆盖约 4 小时，CSV 可导出超过图表显示范围的历史数据。
        /// </summary>
        private const int TrendCacheCapacity = 5000;

        /// <summary>CSV 单次最多导出的数据条数，与缓存上限保持一致。</summary>
        private const int TrendCsvMaxRows = 5000;

        /// <summary>按窗口宽度增加显示点数时的上限，避免极端宽窗口一次绘制过多点。</summary>
        private const int TrendDisplayMax = 150;

        /// <summary>每个采样点在横轴上至少占用的像素，用来根据窗口宽度决定最多显示多少个点。</summary>
        private const double TrendPointSpacing = 10;

        /// <summary>绘图区留白：左侧给百分比刻度，底部给时间刻度。</summary>
        private const double TrendPadLeft = 34;
        private const double TrendPadRight = 10;

        /// <summary>有功耗曲线时右侧要留出刻度宽度。</summary>
        private const double TrendPadRightPower = 36;

        /// <summary>趋势图里功耗曲线按 30 W 满量程绘制，超出部分贴顶，实际瓦数在悬停与图例中显示。</summary>
        private const double PowerTrendMaxWatts = 30;

        private const double TrendPadTop = 8;
        private const double TrendPadBottom = 18;
        private const double TrendHeight = 118;

        /// <summary>折点直径：要能一眼看清也能对准，又不至于把细线糊成一串珠子。</summary>
        private const double TrendDotSize = 5;

        private readonly List<int> _trendCpu = new List<int>();
        private readonly List<int> _trendMemory = new List<int>();
        private readonly List<int> _trendBattery = new List<int>();
        private readonly List<int> _trendPower = new List<int>();
        private readonly List<DateTime> _trendTimes = new List<DateTime>();

        /// <summary>与百分数同一时刻的绝对值，悬停时和百分比一起显示；取不到的空串。</summary>
        private readonly List<string> _trendMemoryDetail = new List<string>();
        private readonly List<string> _trendBatteryDetail = new List<string>();
        private readonly List<string> _trendPowerDetail = new List<string>();

        private Canvas _trendCanvas;
        private Canvas _trendAxisLayer;
        private Canvas _trendDotLayer;
        private Polyline _trendCpuLine;
        private Polyline _trendMemoryLine;
        private Polyline _trendBatteryLine;
        private Polyline _trendPowerLine;
        private TextBlock _trendCpuText;
        private TextBlock _trendMemoryText;
        private TextBlock _trendBatteryText;
        private TextBlock _trendPowerText;

        // 图例项与色块：整项可点击，用来切换对应曲线的显示 / 隐藏
        private Border _trendCpuLegend;
        private Border _trendMemoryLegend;
        private Border _trendBatteryLegend;
        private Border _trendPowerLegend;
        private Border _trendCpuSwatch;
        private Border _trendMemorySwatch;
        private Border _trendBatterySwatch;
        private Border _trendPowerSwatch;

        // 各条曲线各自的显示开关：关掉只是不画，采样数据照常累积，随时能再打开
        private bool _trendCpuVisible = true;
        private bool _trendMemoryVisible = true;
        private bool _trendBatteryVisible = true;
        private bool _trendPowerVisible = true;

        /// <summary>当前窗口中是否采到过可显示的功耗值；没有时图例与曲线整体隐藏。</summary>
        private bool _trendPowerAvailable;

        /// <summary>设备是否带电池：判为无电池时图例、曲线与悬停行整体隐藏。</summary>
        private bool _trendBatteryAvailable = true;

        // 悬停层：竖线 + 高亮点 + 数值卡片，全部不吃鼠标事件
        private Canvas _trendHoverLayer;
        private Line _trendHoverLine;
        private Ellipse _trendHoverCpuDot;
        private Ellipse _trendHoverMemoryDot;
        private Ellipse _trendHoverBatteryDot;
        private Ellipse _trendHoverPowerDot;
        private Border _trendHoverCard;
        private TextBlock _trendHoverTime;
        private TextBlock _trendHoverCpuValue;
        private TextBlock _trendHoverMemoryValue;
        private TextBlock _trendHoverBatteryValue;
        private TextBlock _trendHoverPowerValue;

        // 悬停卡片里的数值行：曲线隐藏时整行一起收起，卡片只留看得见的维度
        private StackPanel _trendHoverCpuRow;
        private StackPanel _trendHoverMemoryRow;
        private StackPanel _trendHoverBatteryRow;
        private StackPanel _trendHoverPowerRow;

        /// <summary>趋势图的曲线，图例点击时用来指定要切换哪一条。</summary>
        private enum TrendSeries
        {
            Cpu,
            Memory,
            Battery,
            Power
        }

        /// <summary>图例色块做成小胶囊：比细线更醒目，点起来也更容易对准。</summary>
        private const double TrendLegendSwatchWidth = 20;
        private const double TrendLegendSwatchHeight = 9;

        private static readonly Brush TrendLegendHoverBrush = CreateBrush(0xF1, 0xF5, 0xF9);
        private static readonly Brush TrendLegendOffBrush = CreateBrush(0xC7, 0xD4, 0xE8);

        private double _trendStep = 1;
        private double _trendPlotHeight = 1;
        private int _trendVisibleStart;
        private int _trendHoverIndex = -1;
        private bool _trendRedrawing;
        private DateTime _trendLastSample = DateTime.MinValue;

        /// <summary>
        /// 性能趋势卡片：把 CPU、内存与电量百分比曲线画在同一张图上，
        /// 设备支持功耗时再叠加一条功耗曲线，数值来自已有的定时刷新，不额外发命令，也不引入第三方图表库。
        /// </summary>
        private void AddTrendCard(StackPanel host)
        {
            _trendPowerAvailable = false;
            _trendBatteryAvailable = true;
            if (hoverOverlay != null)
            {
                hoverOverlay.Children.Clear();
            }
            StackPanel body = AddCard(host, L.Get("S2142"), AccentPurple, ChipPurpleBg, IconGauge,
                CopyTrendText, ExportTrendCsv);

            _trendCanvas = new Canvas
            {
                Height = TrendHeight,
                ClipToBounds = true,
                Background = Brushes.Transparent
            };
            _trendCanvas.SizeChanged += (s, e) => RedrawTrend();

            // 悬停取值走自绘卡片，比系统 ToolTip 更贴合，也不用手动关掉
            _trendCanvas.MouseMove += TrendCanvas_MouseMove;
            _trendCanvas.MouseLeave += TrendCanvas_MouseLeave;

            // 坐标轴单独一层：重绘时整层换掉，三条曲线只更新点集，互不影响
            _trendAxisLayer = new Canvas { IsHitTestVisible = false };
            _trendCanvas.Children.Add(_trendAxisLayer);

            _trendCpuLine = CreateTrendLine(AccentPurple);
            _trendMemoryLine = CreateTrendLine(AccentBlue);
            _trendBatteryLine = CreateTrendLine(AccentGreen);
            _trendPowerLine = CreateTrendLine(AccentAmber);

            _trendCanvas.Children.Add(_trendCpuLine);
            _trendCanvas.Children.Add(_trendMemoryLine);
            _trendCanvas.Children.Add(_trendBatteryLine);
            _trendCanvas.Children.Add(_trendPowerLine);

            // 折点层压在曲线之上、悬停层之下：平时看得见，悬停时被放大的高亮点盖住
            _trendDotLayer = new Canvas { IsHitTestVisible = false };
            _trendCanvas.Children.Add(_trendDotLayer);

            CreateTrendHoverLayer();

            // 曲线画布会裁掉超出自身的内容，悬停卡片单独一层叠在它上面，
            // 指针靠右时卡片能完整翻到左侧，不会像压在画布边缘那样被切掉半张
            Grid chart = new Grid { Height = TrendHeight };
            chart.Children.Add(_trendCanvas);
            chart.Children.Add(_trendHoverLayer);

            body.Children.Add(new Border
            {
                Background = CreateBrush(0xF8, 0xFA, 0xFC),
                BorderBrush = CreateBrush(0xE7, 0xEA, 0xF0),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(4, 4, 6, 2),
                Child = chart
            });

            // 图例带色块，颜色与曲线一一对应，不再靠文字里点名的颜色顺序去猜
            WrapPanel legend = new WrapPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0)
            };
            legend.Children.Add(CreateTrendLegendItem(TrendSeries.Cpu, AccentPurple, "CPU", out _trendCpuText));
            legend.Children.Add(CreateTrendLegendItem(TrendSeries.Memory, AccentBlue, L.Get("S2064"), out _trendMemoryText));
            legend.Children.Add(CreateTrendLegendItem(TrendSeries.Battery, AccentGreen, L.Get("S2143"), out _trendBatteryText));
            legend.Children.Add(CreateTrendLegendItem(TrendSeries.Power, AccentAmber, L.Get("S2083"), out _trendPowerText));
            body.Children.Add(legend);

            ApplyTrendSeriesVisuals();

            RegisterCard("trend", host);
            RedrawTrend();
        }

        /// <summary>
        /// 图例项：大号色块 + 名称 + 当前值。整项可点击，用来切换该曲线显示 / 隐藏，
        /// 隐藏只影响绘制，采样数据仍在后台按原有节奏累积。
        /// </summary>
        private Border CreateTrendLegendItem(TrendSeries series, Brush brush, string name, out TextBlock text)
        {
            Border swatch = new Border
            {
                Width = TrendLegendSwatchWidth,
                Height = TrendLegendSwatchHeight,
                CornerRadius = new CornerRadius(TrendLegendSwatchHeight / 2),
                Background = brush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };

            text = new TextBlock
            {
                FontSize = 11.5,
                Foreground = HintBrush,
                VerticalAlignment = VerticalAlignment.Center
            };

            StackPanel content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            content.Children.Add(swatch);
            content.Children.Add(text);

            Border item = new Border
            {
                Background = Brushes.Transparent,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 2, 7, 2),
                Margin = new Thickness(0, 1, 6, 1),
                Cursor = Cursors.Hand,
                VerticalAlignment = VerticalAlignment.Center,
                Child = content,
                ToolTip = series == TrendSeries.Power
                    ? L.Get("S2573")
                    : name + L.Get("S2574")
            };
            item.MouseEnter += (s, e) => item.Background = TrendLegendHoverBrush;
            item.MouseLeave += (s, e) => item.Background = Brushes.Transparent;
            item.MouseLeftButtonUp += (s, e) => ToggleTrendSeries(series);

            switch (series)
            {
                case TrendSeries.Cpu:
                    _trendCpuLegend = item;
                    _trendCpuSwatch = swatch;
                    break;
                case TrendSeries.Memory:
                    _trendMemoryLegend = item;
                    _trendMemorySwatch = swatch;
                    break;
                case TrendSeries.Battery:
                    _trendBatteryLegend = item;
                    _trendBatterySwatch = swatch;
                    break;
                case TrendSeries.Power:
                    _trendPowerLegend = item;
                    _trendPowerSwatch = swatch;
                    break;
            }

            return item;
        }

        /// <summary>点击图例：切换一条曲线是否显示，不动已经采到的数据。</summary>
        private void ToggleTrendSeries(TrendSeries series)
        {
            switch (series)
            {
                case TrendSeries.Cpu:
                    _trendCpuVisible = !_trendCpuVisible;
                    break;
                case TrendSeries.Memory:
                    _trendMemoryVisible = !_trendMemoryVisible;
                    break;
                case TrendSeries.Battery:
                    _trendBatteryVisible = !_trendBatteryVisible;
                    break;
                case TrendSeries.Power:
                    _trendPowerVisible = !_trendPowerVisible;
                    break;
            }

            ApplyTrendSeriesVisuals();
            RedrawTrend();
        }

        /// <summary>
        /// 按显示开关同步曲线、折点、图例与悬停行：隐藏的曲线连折点一起收起，
        /// 图例变淡、色块转灰，再点一次即可恢复。
        /// </summary>
        private void ApplyTrendSeriesVisuals()
        {
            ApplyTrendSeriesVisual(_trendCpuVisible, _trendCpuLine, _trendCpuLegend, _trendCpuSwatch,
                AccentPurple, _trendHoverCpuRow);
            ApplyTrendSeriesVisual(_trendMemoryVisible, _trendMemoryLine, _trendMemoryLegend, _trendMemorySwatch,
                AccentBlue, _trendHoverMemoryRow);

            // 电量曲线在无电池设备上整体隐藏，图例也不显示
            bool batteryShown = _trendBatteryAvailable && _trendBatteryVisible;
            ApplyTrendSeriesVisual(batteryShown, _trendBatteryLine, _trendBatteryLegend, _trendBatterySwatch,
                AccentGreen, _trendHoverBatteryRow);
            if (_trendBatteryLegend != null)
            {
                _trendBatteryLegend.Visibility = _trendBatteryAvailable
                    ? Visibility.Visible : Visibility.Collapsed;
            }

            // 功耗曲线只在设备确实读到过功率时出现，不支持时连图例一起隐藏
            bool powerShown = _trendPowerAvailable && _trendPowerVisible;
            ApplyTrendSeriesVisual(powerShown, _trendPowerLine, _trendPowerLegend, _trendPowerSwatch,
                AccentAmber, _trendHoverPowerRow);
            if (_trendPowerLegend != null)
            {
                _trendPowerLegend.Visibility = _trendPowerAvailable
                    ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private static void ApplyTrendSeriesVisual(bool visible, Polyline line, Border legend,
            Border swatch, Brush brush, StackPanel hoverRow)
        {
            if (line != null) line.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (legend != null) legend.Opacity = visible ? 1 : 0.45;
            if (swatch != null) swatch.Background = visible ? brush : TrendLegendOffBrush;
            if (hoverRow != null) hoverRow.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        private static Polyline CreateTrendLine(Brush brush)
        {
            return new Polyline
            {
                Stroke = brush,
                StrokeThickness = 1.8,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                SnapsToDevicePixels = true
            };
        }

        /// <summary>悬停层：竖向指示线、三个高亮采样点，以及跟随指针的数值卡片。</summary>
        private void CreateTrendHoverLayer()
        {
            _trendHoverLayer = new Canvas { IsHitTestVisible = false, Visibility = Visibility.Collapsed };

            _trendHoverLine = new Line
            {
                Stroke = CreateBrush(0x94, 0xA3, 0xB8),
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 2, 2 },
                SnapsToDevicePixels = true
            };
            _trendHoverLayer.Children.Add(_trendHoverLine);

            _trendHoverCpuDot = CreateTrendHoverDot(AccentPurple);
            _trendHoverMemoryDot = CreateTrendHoverDot(AccentBlue);
            _trendHoverBatteryDot = CreateTrendHoverDot(AccentGreen);
            _trendHoverPowerDot = CreateTrendHoverDot(AccentAmber);
            _trendHoverLayer.Children.Add(_trendHoverCpuDot);
            _trendHoverLayer.Children.Add(_trendHoverMemoryDot);
            _trendHoverLayer.Children.Add(_trendHoverBatteryDot);
            _trendHoverLayer.Children.Add(_trendHoverPowerDot);

            StackPanel rows = new StackPanel();
            _trendHoverTime = new TextBlock
            {
                FontSize = 11,
                Foreground = HintBrush,
                Margin = new Thickness(0, 0, 0, 3)
            };
            rows.Children.Add(_trendHoverTime);

            _trendHoverCpuRow = CreateTrendHoverRow(AccentPurple, "CPU", out _trendHoverCpuValue);
            _trendHoverMemoryRow = CreateTrendHoverRow(AccentBlue, L.Get("S2064"), out _trendHoverMemoryValue);
            _trendHoverBatteryRow = CreateTrendHoverRow(AccentGreen, L.Get("S2143"), out _trendHoverBatteryValue);
            _trendHoverPowerRow = CreateTrendHoverRow(AccentAmber, L.Get("S2083"), out _trendHoverPowerValue);
            rows.Children.Add(_trendHoverCpuRow);
            rows.Children.Add(_trendHoverMemoryRow);
            rows.Children.Add(_trendHoverBatteryRow);
            rows.Children.Add(_trendHoverPowerRow);

            _trendHoverCard = new Border
            {
                Background = Brushes.White,
                BorderBrush = CreateBrush(0xD8, 0xE1, 0xF0),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6, 10, 6),
                Child = rows,
                Visibility = Visibility.Collapsed,
                Effect = new DropShadowEffect
                {
                    BlurRadius = 12,
                    ShadowDepth = 0,
                    Color = Color.FromRgb(0x1F, 0x29, 0x37),
                    Opacity = 0.16
                }
            };

            if (hoverOverlay != null)
            {
                hoverOverlay.Children.Add(_trendHoverCard);
            }
        }

        private static Ellipse CreateTrendHoverDot(Brush brush)
        {
            return new Ellipse
            {
                Width = 9,
                Height = 9,
                Fill = brush,
                Stroke = Brushes.White,
                StrokeThickness = 1.5,
                Visibility = Visibility.Collapsed
            };
        }

        private static StackPanel CreateTrendHoverRow(Brush brush, string name, out TextBlock value)
        {
            StackPanel row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 1, 0, 0)
            };

            row.Children.Add(new TextBlock
            {
                Text = name,
                Foreground = brush,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Width = 30
            });

            value = new TextBlock
            {
                FontSize = 11,
                Foreground = ValueBrush
            };
            row.Children.Add(value);

            return row;
        }

        private void TrendCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (_trendHoverLayer == null) return;

            int index = TrendIndexAt(e.GetPosition(_trendCanvas).X);
            if (index < 0)
            {
                HideTrendHover();
                return;
            }

            ShowTrendHover(index);
        }

        private void TrendCanvas_MouseLeave(object sender, MouseEventArgs e)
        {
            HideTrendHover();
        }

        /// <summary>把指针横坐标折算成最近的采样点序号；落在没有数据的区域返回 -1。</summary>
        private int TrendIndexAt(double x)
        {
            int count = _trendCpu.Count;
            if (count == 0 || _trendStep <= 0) return -1;

            double offset = x - TrendPadLeft;
            if (offset < -_trendStep / 2) return -1;

            int local = (int)Math.Round(offset / _trendStep);
            int index = _trendVisibleStart + local;
            return index >= _trendVisibleStart && index < count ? index : -1;
        }

        private void ShowTrendHover(int index)
        {
            if (_trendHoverLayer == null || index < _trendVisibleStart || index >= _trendCpu.Count)
            {
                HideTrendHover();
                return;
            }

            _trendHoverIndex = index;

            double x = TrendPadLeft + (index - _trendVisibleStart) * _trendStep;
            _trendHoverLine.X1 = x;
            _trendHoverLine.X2 = x;
            _trendHoverLine.Y1 = TrendPadTop;
            _trendHoverLine.Y2 = TrendPadTop + _trendPlotHeight;

            // 隐藏的曲线连悬停点一起收起：传 -1 让 PlaceTrendHoverDot 把点折叠掉
            PlaceTrendHoverDot(_trendHoverCpuDot, x, _trendCpuVisible ? _trendCpu[index] : -1);
            PlaceTrendHoverDot(_trendHoverMemoryDot, x, _trendMemoryVisible ? _trendMemory[index] : -1);
            PlaceTrendHoverDot(_trendHoverBatteryDot, x,
                _trendBatteryAvailable && _trendBatteryVisible ? _trendBattery[index] : -1);
            PlaceTrendHoverDot(_trendHoverPowerDot, x,
                _trendPowerAvailable && _trendPowerVisible ? _trendPower[index] : -1);

            _trendHoverTime.Text = _trendTimes[index].ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            _trendHoverCpuValue.Text = DescribeHoverValue(_trendCpu[index], null);
            _trendHoverMemoryValue.Text = DescribeHoverValue(_trendMemory[index], DetailAt(_trendMemoryDetail, index));
            _trendHoverBatteryValue.Text = DescribeHoverValue(_trendBattery[index], DetailAt(_trendBatteryDetail, index));
            _trendHoverPowerValue.Text = DescribePowerHoverValue(_trendPowerDetail, index);

            _trendHoverLayer.Visibility = Visibility.Visible;
            _trendHoverCard.Visibility = Visibility.Visible;

            // 悬停卡片挂在窗口级 overlay 上：优先放在图表外侧，下方放不下就翻到上方，
            // 再按窗口边界收回来，既不会压在折线图里，也能完整显示长文本
            Point origin = _trendCanvas.TranslatePoint(new Point(0, 0), hoverOverlay);
            double overlayWidth = hoverOverlay.ActualWidth > 2 ? hoverOverlay.ActualWidth : ActualWidth;
            double overlayHeight = hoverOverlay.ActualHeight > 2 ? hoverOverlay.ActualHeight : ActualHeight;
            _trendHoverCard.MaxWidth = Math.Max(140, overlayWidth - 12);
            _trendHoverCard.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double cardWidth = _trendHoverCard.DesiredSize.Width;
            double cardHeight = _trendHoverCard.DesiredSize.Height;

            double chartTop = origin.Y;
            double chartBottom = chartTop + _trendCanvas.ActualHeight;
            double pointerX = origin.X + x;

            double cardLeft = pointerX + 10;
            if (cardLeft + cardWidth > overlayWidth - 4)
            {
                cardLeft = pointerX - 10 - cardWidth;
            }
            if (cardLeft < 4) cardLeft = 4;
            if (cardLeft + cardWidth > overlayWidth - 4)
            {
                cardLeft = Math.Max(4, overlayWidth - 4 - cardWidth);
            }

            double belowTop = chartBottom + 6;
            double aboveTop = chartTop - cardHeight - 6;
            double cardTop;
            if (belowTop + cardHeight <= overlayHeight - 4)
            {
                cardTop = belowTop;
            }
            else if (aboveTop >= 4)
            {
                cardTop = aboveTop;
            }
            else
            {
                cardTop = Math.Max(4, Math.Min(belowTop, overlayHeight - 4 - cardHeight));
            }

            Canvas.SetLeft(_trendHoverCard, cardLeft);
            Canvas.SetTop(_trendHoverCard, cardTop);
        }

        private void PlaceTrendHoverDot(Ellipse dot, double x, int value)
        {
            if (dot == null) return;

            if (value < 0)
            {
                dot.Visibility = Visibility.Collapsed;
                return;
            }

            double y = TrendPadTop + (1 - value / 100.0) * _trendPlotHeight;
            dot.Visibility = Visibility.Visible;
            Canvas.SetLeft(dot, x - dot.Width / 2);
            Canvas.SetTop(dot, y - dot.Height / 2);
        }

        private void HideTrendHover()
        {
            _trendHoverIndex = -1;
            if (_trendHoverLayer != null)
            {
                _trendHoverLayer.Visibility = Visibility.Collapsed;
            }
            if (_trendHoverCard != null)
            {
                _trendHoverCard.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>悬停文本：百分比在前，绝对值在后；采样不到的位置明确写「无数据」。</summary>
        private static string DescribeHoverValue(int value, string detail)
        {
            if (value < 0) return L.Get("S2144");

            string text = value + "%";
            return string.IsNullOrWhiteSpace(detail) ? text : text + " · " + detail;
        }

        private static string DetailAt(List<string> details, int index)
        {
            if (details == null || index < 0 || index >= details.Count) return null;
            return details[index];
        }

        /// <summary>悬停里功耗直接显示实际瓦数（如「4.62 W」），没有采样时写「无数据」。</summary>
        private static string DescribePowerHoverValue(List<string> details, int index)
        {
            string detail = DetailAt(details, index);
            return string.IsNullOrWhiteSpace(detail) ? L.Get("S2144") : detail;
        }

        /// <summary>每次刷新追加一个采样点；两次采样过近时忽略，避免同一次刷新重复记点。</summary>
        private void AppendTrendSample(DeviceInfoSnapshot info)
        {
            if (info == null || _trendCanvas == null)
            {
                return;
            }

            // 即使这一轮因采样过近被跳过，也要先把功耗图例与右轴显示出来
            bool becamePowerAvailable = info.PowerGaugeWatt > 0 && !_trendPowerAvailable;
            if (becamePowerAvailable)
            {
                _trendPowerAvailable = true;
                ApplyTrendSeriesVisuals();
            }

            // 无电池设备不画电量曲线，图例也隐藏
            bool batteryNow = info.BatteryPresenceState != BatteryPresence.Absent;
            bool batteryChanged = batteryNow != _trendBatteryAvailable;
            if (batteryChanged)
            {
                _trendBatteryAvailable = batteryNow;
                ApplyTrendSeriesVisuals();
            }

            DateTime now = DateTime.Now;
            if ((now - _trendLastSample).TotalMilliseconds < 500)
            {
                if (becamePowerAvailable || batteryChanged)
                {
                    RedrawTrend();
                }
                return;
            }
            _trendLastSample = now;

            _trendCpu.Add(ParsePercentValue(info.CpuUsage));
            _trendMemory.Add(ParsePercentValue(info.MemoryPercent));
            _trendBattery.Add(batteryNow ? ParsePercentValue(info.BatteryLevel) : -1);
            bool powerNow = info.PowerGaugeWatt > 0;
            _trendPower.Add(powerNow
                ? (int)Math.Round(Math.Min(100, info.PowerGaugeWatt * 100.0 / PowerTrendMaxWatts))
                : -1);
            _trendTimes.Add(now);

            // 悬停要显示的具体值：内存的绝对占用、电池的满电容量、功耗的实际瓦数
            string memoryDetail = Join(
                string.IsNullOrWhiteSpace(info.MemoryTotal) ? null : L.Get("S0729") + " " + info.MemoryTotal,
                info.MemoryFree);
            _trendMemoryDetail.Add(memoryDetail == null ? null : memoryDetail.Replace(" · ", "，"));
            _trendBatteryDetail.Add(string.IsNullOrWhiteSpace(info.BatteryCapacity)
                ? null
                : L.Get("S2145") + " " + info.BatteryCapacity);
            _trendPowerDetail.Add(powerNow
                ? (string.IsNullOrWhiteSpace(info.PowerGaugeValue)
                    ? PowerGaugeNumber(info.PowerGaugeWatt) + " W" : info.PowerGaugeValue)
                : null);

            while (_trendCpu.Count > TrendCacheCapacity) _trendCpu.RemoveAt(0);
            while (_trendMemory.Count > TrendCacheCapacity) _trendMemory.RemoveAt(0);
            while (_trendBattery.Count > TrendCacheCapacity) _trendBattery.RemoveAt(0);
            while (_trendPower.Count > TrendCacheCapacity) _trendPower.RemoveAt(0);
            while (_trendTimes.Count > TrendCacheCapacity) _trendTimes.RemoveAt(0);
            while (_trendMemoryDetail.Count > TrendCacheCapacity) _trendMemoryDetail.RemoveAt(0);
            while (_trendBatteryDetail.Count > TrendCacheCapacity) _trendBatteryDetail.RemoveAt(0);
            while (_trendPowerDetail.Count > TrendCacheCapacity) _trendPowerDetail.RemoveAt(0);

            // 第一次采到功耗后把功耗图例与曲线显示出来
            if (powerNow && !_trendPowerAvailable)
            {
                _trendPowerAvailable = true;
                ApplyTrendSeriesVisuals();
            }

            RedrawTrend();
        }

        /// <summary>
        /// 按卡片可视宽度重画两条轴与多条曲线。槽位固定为容量减一，
        /// 点不满时曲线贴左边生长，满 30 点后整条曲线铺满宽度并跟着新数据滚动，
        /// 画布始终与卡片同宽，不产生横向滚动。
        /// </summary>
        private void RedrawTrend()
        {
            if (_trendRedrawing) return;
            if (_trendCanvas == null || _trendAxisLayer == null || _trendCpuText == null) return;

            _trendRedrawing = true;
            try
            {
                double viewport = _trendCanvas.ActualWidth;
                if (viewport <= 2) return;

                bool showPower = _trendPowerAvailable && _trendPowerVisible;
                double padRight = showPower ? TrendPadRightPower : TrendPadRight;
                double plotWidth = Math.Max(viewport - TrendPadLeft - padRight, 40);

                // 显示点数按窗口宽度决定，最少保留当前设置的 30 个
                int visibleCount = TrendVisibleCount(plotWidth);
                int slots = Math.Max(visibleCount - 1, 1);
                int visibleStart = Math.Max(0, _trendCpu.Count - visibleCount);

                double plotHeight = TrendHeight - TrendPadTop - TrendPadBottom;
                double step = plotWidth / slots;

                _trendStep = step;
                _trendPlotHeight = plotHeight;
                _trendVisibleStart = visibleStart;

                DrawTrendAxis(plotWidth, plotHeight, showPower, visibleStart, slots);
                // 隐藏的曲线传 null：清空点集即可，采样数据本身保留在列表里
                DrawTrendSeries(_trendCpuLine, _trendCpuVisible ? _trendCpu : null, step, plotHeight, visibleStart);
                DrawTrendSeries(_trendMemoryLine, _trendMemoryVisible ? _trendMemory : null, step, plotHeight, visibleStart);
                DrawTrendSeries(_trendBatteryLine,
                    _trendBatteryAvailable && _trendBatteryVisible ? _trendBattery : null,
                    step, plotHeight, visibleStart);
                DrawTrendSeries(_trendPowerLine, showPower ? _trendPower : null, step, plotHeight, visibleStart);
                DrawTrendDots(step, plotHeight, visibleStart);

                _trendCpuText.Text = "CPU " + DescribeTrendValue(_trendCpu);
                _trendMemoryText.Text = L.Get("S2064") + " " + DescribeTrendValue(_trendMemory);
                _trendBatteryText.Text = L.Get("S2143") + DescribeTrendValue(_trendBattery);
                _trendPowerText.Text = L.Get("S2083") + DescribePowerTrendValue(_trendPowerDetail);

                // 数据或宽度变了，正显示的指示线要落到新的位置上；滚出显示范围就收起
                if (_trendHoverIndex < _trendVisibleStart || _trendHoverIndex >= _trendCpu.Count)
                {
                    _trendHoverIndex = -1;
                }
                if (_trendHoverIndex >= 0) ShowTrendHover(_trendHoverIndex);
            }
            finally
            {
                _trendRedrawing = false;
            }
        }

        /// <summary>按可用绘图宽度计算最多显示多少个采样点，最少为当前设置的数量。</summary>
        private static int TrendVisibleCount(double plotWidth)
        {
            int fit = (int)Math.Floor(Math.Max(plotWidth, 0) / TrendPointSpacing);
            return Math.Max(TrendCapacity, Math.Min(TrendDisplayMax, fit));
        }

        /// <summary>纵轴 0/50/100 百分比刻度、横轴首尾采样时刻与绘图区两条基线；有功耗时右侧加 W 刻度。</summary>
        private void DrawTrendAxis(double plotWidth, double plotHeight, bool showPower,
            int visibleStart, int slots)
        {
            _trendAxisLayer.Children.Clear();
            _trendAxisLayer.Width = TrendPadLeft + plotWidth + (showPower ? TrendPadRightPower : TrendPadRight);
            _trendAxisLayer.Height = TrendHeight;

            double right = TrendPadLeft + plotWidth;
            double bottom = TrendPadTop + plotHeight;
            Brush axisBrush = CreateBrush(0xC7, 0xD4, 0xE8);

            for (int i = 0; i <= 2; i++)
            {
                double percent = i * 50;
                double y = TrendPadTop + (1 - percent / 100.0) * plotHeight;

                // 0 与 100 正好压在绘图区上下边界上，中间补一条虚线就够，网格太密反而压曲线
                if (i == 1)
                {
                    _trendAxisLayer.Children.Add(new Line
                    {
                        X1 = TrendPadLeft,
                        X2 = right,
                        Y1 = y,
                        Y2 = y,
                        Stroke = CreateBrush(0xE2, 0xE8, 0xF2),
                        StrokeThickness = 1,
                        StrokeDashArray = new DoubleCollection { 3, 3 },
                        SnapsToDevicePixels = true
                    });
                }

                TextBlock label = new TextBlock
                {
                    Text = percent.ToString("0", CultureInfo.InvariantCulture) + "%",
                    FontSize = 10,
                    Foreground = HintBrush,
                    Width = TrendPadLeft - 7,
                    TextAlignment = TextAlignment.Right
                };
                Canvas.SetLeft(label, 0);
                // 0% 贴着横轴，往上收一行给下面的时间刻度让位，否则两个标签会叠在一起
                Canvas.SetTop(label, i == 0 ? bottom - 14 : y - 7);
                _trendAxisLayer.Children.Add(label);

                if (showPower)
                {
                    TextBlock wattsLabel = new TextBlock
                    {
                        Text = (i * PowerTrendMaxWatts / 2.0).ToString("0", CultureInfo.InvariantCulture) + " W",
                        FontSize = 10,
                        Foreground = HintBrush,
                        Width = TrendPadRightPower - 6,
                        TextAlignment = TextAlignment.Left
                    };
                    Canvas.SetLeft(wattsLabel, right + 4);
                    Canvas.SetTop(wattsLabel, i == 0 ? bottom - 14 : y - 7);
                    _trendAxisLayer.Children.Add(wattsLabel);
                }
            }

            _trendAxisLayer.Children.Add(new Line
            {
                X1 = TrendPadLeft,
                X2 = right,
                Y1 = bottom,
                Y2 = bottom,
                Stroke = axisBrush,
                StrokeThickness = 1,
                SnapsToDevicePixels = true
            });
            _trendAxisLayer.Children.Add(new Line
            {
                X1 = TrendPadLeft,
                X2 = TrendPadLeft,
                Y1 = TrendPadTop,
                Y2 = bottom,
                Stroke = axisBrush,
                StrokeThickness = 1,
                SnapsToDevicePixels = true
            });

            // 横轴按可用宽度铺若干个时刻，相邻标签至少隔 70px，再密就只剩重叠的文字
            double step = plotWidth / Math.Max(slots, 1);
            int tickCount = Math.Max(1, (int)(plotWidth / 70));
            int interval = Math.Max(1, (int)Math.Ceiling((double)slots / tickCount));

            int shown = Math.Max(0, _trendTimes.Count - visibleStart);
            for (int j = 0; j < shown; j += interval)
            {
                TextBlock label = CreateTrendTimeLabel(_trendTimes[visibleStart + j], TextAlignment.Center);

                // 末尾几个刻度会顶到右边界，往回收一点，别让时间被裁掉
                double left = TrendPadLeft + j * step - 29;
                double maxLeft = _trendAxisLayer.Width - 60;
                if (left > maxLeft) left = maxLeft;
                if (left < 2) left = 2;

                Canvas.SetLeft(label, left);
                Canvas.SetTop(label, bottom + 3);
                _trendAxisLayer.Children.Add(label);
            }
        }

        private static TextBlock CreateTrendTimeLabel(DateTime time, TextAlignment alignment)
        {
            return new TextBlock
            {
                Text = time.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                FontSize = 10,
                Foreground = HintBrush,
                Width = 58,
                TextAlignment = alignment
            };
        }

        private static void DrawTrendSeries(Polyline line, List<int> values, double step, double plotHeight,
            int visibleStart)
        {
            if (line == null) return;

            line.Points.Clear();
            if (values == null || values.Count == 0) return;

            for (int i = visibleStart; i < values.Count; i++)
            {
                int value = values[i];
                if (value < 0) continue;

                double x = TrendPadLeft + (i - visibleStart) * step;
                double y = TrendPadTop + (1 - value / 100.0) * plotHeight;
                line.Points.Add(new Point(x, y));
            }
        }

        /// <summary>每个采样点画一个小圆：一来看得出采样密度，二来鼠标更容易对准某个点。</summary>
        private void DrawTrendDots(double step, double plotHeight, int visibleStart)
        {
            if (_trendDotLayer == null) return;

            _trendDotLayer.Children.Clear();
            if (_trendCpuVisible) AddTrendDots(_trendCpu, AccentPurple, step, plotHeight, visibleStart);
            if (_trendMemoryVisible) AddTrendDots(_trendMemory, AccentBlue, step, plotHeight, visibleStart);
            if (_trendBatteryAvailable && _trendBatteryVisible)
            {
                AddTrendDots(_trendBattery, AccentGreen, step, plotHeight, visibleStart);
            }
            if (_trendPowerAvailable && _trendPowerVisible) AddTrendDots(_trendPower, AccentAmber, step, plotHeight, visibleStart);
        }

        private void AddTrendDots(List<int> values, Brush brush, double step, double plotHeight, int visibleStart)
        {
            if (values == null) return;

            for (int i = visibleStart; i < values.Count; i++)
            {
                int value = values[i];
                if (value < 0) continue;

                Ellipse dot = new Ellipse
                {
                    Width = TrendDotSize,
                    Height = TrendDotSize,
                    Fill = brush
                };
                Canvas.SetLeft(dot, TrendPadLeft + (i - visibleStart) * step - TrendDotSize / 2);
                Canvas.SetTop(dot, TrendPadTop + (1 - value / 100.0) * plotHeight - TrendDotSize / 2);
                _trendDotLayer.Children.Add(dot);
            }
        }

        private static string DescribeTrendValue(List<int> values)
        {
            if (values == null || values.Count == 0) return "—";

            int last = values[values.Count - 1];
            return last < 0 ? "—" : last + "%";
        }

        private static string DescribePowerTrendValue(List<string> details)
        {
            if (details == null || details.Count == 0) return "—";
            string last = details[details.Count - 1];
            return string.IsNullOrWhiteSpace(last) ? "—" : last;
        }

        /// <summary>
        /// 趋势卡片自己的复制内容：这张图没有写进整份文本，按时刻逐点列出来，
        /// 贴到聊天或表格里还能看出变化过程。
        /// </summary>
        private void CopyTrendText()
        {
            if (_trendCpu.Count == 0)
            {
                ShowToast(L.Get("S2146"));
                return;
            }

            StringBuilder builder = new StringBuilder();
            builder.AppendLine(L.Get("S2142"));
            builder.AppendLine(L.Get("S2147") + " " + _trendCpu.Count + " " + L.Get("S2148"));
            bool includePower = _trendPowerAvailable;
            builder.AppendLine(includePower ? L.Get("S2149") : L.Get("S2150"));

            for (int i = 0; i < _trendCpu.Count; i++)
            {
                builder.Append(_trendTimes[i].ToString("HH:mm:ss", CultureInfo.InvariantCulture));
                builder.Append('\t').Append(PercentText(_trendCpu[i]));
                builder.Append('\t').Append(PercentText(_trendMemory[i]));
                builder.Append('\t').Append(PercentText(_trendBattery[i]));
                if (includePower)
                {
                    string power = DetailAt(_trendPowerDetail, i);
                    builder.Append('\t').Append(string.IsNullOrWhiteSpace(power) ? "—" : power);
                }
                builder.AppendLine();
            }

            try
            {
                Clipboard.SetText(builder.ToString().TrimEnd());
                ShowToast(L.Get("S2151"));
            }
            catch (Exception)
            {
                ShowToast(L.Get("S2152"), true);
            }
        }

        /// <summary>
        /// 导出性能趋势 CSV：按时间顺序导出缓存里的采样，不受图表当前显示点数限制，
        /// 最多 TrendCsvMaxRows 条；时间与数值均为纯量，方便直接用表格软件筛选分析。
        /// </summary>
        private void ExportTrendCsv()
        {
            if (_trendCpu.Count == 0)
            {
                ShowToast(L.Get("S2153"));
                return;
            }

            SaveFileDialog dialog = new SaveFileDialog
            {
                Title = L.Get("S2154"),
                Filter = L.Get("S2155"),
                DefaultExt = ".csv",
                FileName = "trend-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
            };

            if (dialog.ShowDialog(this) != true) return;

            try
            {
                int total = _trendCpu.Count;
                int start = Math.Max(0, total - TrendCsvMaxRows);
                StringBuilder builder = new StringBuilder();
                builder.AppendLine(L.Get("S2156"));

                for (int i = start; i < total; i++)
                {
                    builder.Append(_trendTimes[i].ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                    builder.Append(',').Append(NumericCsvValue(_trendCpu[i]));
                    builder.Append(',').Append(NumericCsvValue(_trendMemory[i]));
                    builder.Append(',').Append(NumericCsvValue(_trendBattery[i]));
                    builder.Append(',').AppendLine(CsvPowerValue(DetailAt(_trendPowerDetail, i)));
                }

                File.WriteAllText(dialog.FileName, builder.ToString(), new UTF8Encoding(true));
                ShowToast(L.Get("S2157") + " " + (total - start) + " " + L.Get("S2158"));
            }
            catch (Exception ex)
            {
                ShowToast(L.Get("S2159") + ex.Message, true);
            }
        }

        private static string NumericCsvValue(int percent)
        {
            return percent < 0 ? string.Empty : percent.ToString(CultureInfo.InvariantCulture);
        }

        private static string CsvPowerValue(string detail)
        {
            if (string.IsNullOrWhiteSpace(detail)) return string.Empty;
            string value = detail.Trim();
            if (value.EndsWith(" W", StringComparison.Ordinal))
            {
                value = value.Substring(0, value.Length - 2).Trim();
            }
            return value;
        }

        /// <summary>按当前图表可见窗口生成性能趋势文本段，供整页复制使用；不包含缓存中的全部历史。</summary>
        private string BuildTrendVisibleText()
        {
            int total = _trendCpu.Count;
            if (total == 0)
            {
                return null;
            }

            double viewport = _trendCanvas != null && _trendCanvas.ActualWidth > 2
                ? _trendCanvas.ActualWidth : 0;
            int visibleCount = TrendCapacity;
            if (viewport > 2)
            {
                bool showPower = _trendPowerAvailable && _trendPowerVisible;
                double padRight = showPower ? TrendPadRightPower : TrendPadRight;
                double plotWidth = Math.Max(viewport - TrendPadLeft - padRight, 40);
                visibleCount = TrendVisibleCount(plotWidth);
            }

            int start = Math.Max(0, total - visibleCount);
            bool includePower = _trendPowerAvailable;
            StringBuilder builder = new StringBuilder();
            builder.AppendLine(L.Get("S2160"));
            builder.AppendLine(L.Get("S2161") + " " + (total - start) + " " + L.Get("S2148")
                + L.Get("S2162"));
            builder.AppendLine(includePower ? L.Get("S2149") : L.Get("S2150"));

            for (int i = start; i < total; i++)
            {
                builder.Append(_trendTimes[i].ToString("HH:mm:ss", CultureInfo.InvariantCulture));
                builder.Append('\t').Append(PercentText(_trendCpu[i]));
                builder.Append('\t').Append(PercentText(_trendMemory[i]));
                builder.Append('\t').Append(PercentText(_trendBattery[i]));
                if (includePower)
                {
                    string power = DetailAt(_trendPowerDetail, i);
                    builder.Append('\t').Append(string.IsNullOrWhiteSpace(power) ? "—" : power);
                }
                builder.AppendLine();
            }

            return builder.ToString().TrimEnd();
        }

        private static string PercentText(int value)
        {
            return value < 0 ? "—" : value + "%";
        }

        /// <summary>从「12%」「62 %」这类文本里取整数百分比，取不到返回 -1。</summary>
        private static int ParsePercentValue(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return -1;

            string cleaned = text.Trim().TrimEnd('%').Trim();
            double value;
            if (!double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            {
                return -1;
            }

            int percent = (int)Math.Round(value);
            if (percent < 0) return 0;
            return percent > 100 ? 100 : percent;
        }

        /// <summary>填充常驻面板：序号、进程名与占整机 CPU 的百分比，固定 10 行，不足的补空行。</summary>
        private void FillProcessPanel(DeviceInfoSnapshot info)
        {
            if (_processList == null)
            {
                return;
            }

            List<DeviceInfoSnapshot.ProcessCpuReading> processes = info == null ? null : info.Processes;
            int count = processes == null ? 0 : Math.Min(processes.Count, ProcessRowCount);

            _processList.Children.Clear();
            for (int i = 0; i < ProcessRowCount; i++)
            {
                _processList.Children.Add(CreateProcessRow(i + 1, i < count ? processes[i] : null));
            }

            if (count == 0)
            {
                // 提示都收在一行里，避免说明文字换行把卡片撑高
                _processSummary.Text = info == null ? L.Get("S2141") : L.Get("S2163");
                return;
            }

            _processSummary.Text = L.Get("S2165") + " ";
        }

        private static Grid CreateProcessRow(int index, DeviceInfoSnapshot.ProcessCpuReading proc)
        {
            Grid line = new Grid { Height = ProcessRowHeight };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            TextBlock number = new TextBlock
            {
                Text = index.ToString(CultureInfo.InvariantCulture),
                Foreground = HintBrush,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(number, 0);
            line.Children.Add(number);

            TextBlock name = new TextBlock
            {
                Text = proc == null ? "—" : proc.Name,
                Foreground = proc == null ? HintBrush : LabelBrush,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = proc == null ? null : proc.Name,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(name, 1);
            line.Children.Add(name);

            TextBlock value = new TextBlock
            {
                Text = proc == null ? "—" : proc.Value,
                // 超过两成的进程标红，一眼能看出谁在拖后腿
                Foreground = proc == null ? HintBrush : (proc.Percent >= 20 ? ErrorBrush : ValueBrush),
                FontSize = 12.5,
                FontWeight = FontWeights.Medium,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(value, 2);
            line.Children.Add(value);

            return line;
        }

        /// <summary>进程卡片上的复制：把当前榜单写进剪贴板，结果用统一提示浮出。</summary>
        private void CopyProcessList()
        {
            List<DeviceInfoSnapshot.ProcessCpuReading> processes = _lastInfo == null ? null : _lastInfo.Processes;
            if (processes == null || processes.Count == 0)
            {
                ShowToast(L.Get("S2167"));
                return;
            }

            StringBuilder text = new StringBuilder();
            text.AppendLine(L.Get("S2140"));
            for (int i = 0; i < processes.Count; i++)
            {
                text.Append(i + 1).Append(". ").Append(processes[i].Name)
                    .Append(' ').Append(processes[i].Value).AppendLine();
            }

            try
            {
                Clipboard.SetText(text.ToString());
                ShowToast(L.Get("S1214") + " " + processes.Count + " " + L.Get("S2168"));
            }
            catch (Exception)
            {
                ShowToast(L.Get("S2152"), true);
            }
        }

        private void FillMemoryCard(StackPanel body, DeviceInfoSnapshot info)
        {
            AddRow(body, L.Get("S2169"), info.MemoryTotal);
            AddRow(body, L.Get("S2045"), info.MemoryFree, null, null, null, "memory.free");
        }

        private void FillNetworkCard(StackPanel body, DeviceInfoSnapshot info)
        {
            AddRow(body, L.Get("S2170"), info.IpAddress, null, AccentSky);
            AddRow(body, L.Get("S2171"), info.NetworkInterface);
            AddRow(body, "WiFi", info.WifiSsid, null, null, null, "network.wifi");
            AddRow(body, L.Get("S2172"), info.WifiSignal, null, null, null, "network.wifiSignal");
        }

        private void FillScreenCard(StackPanel body, DeviceInfoSnapshot info)
        {
            AddRow(body, L.Get("S2173") + " ", info.ScreenSize);
            AddRow(body, L.Get("S2174"), info.ScreenDensity);
            AddRow(body, L.Get("S2175"), info.RefreshRate, null, null, null, "screen.refresh");
            AddMeterRow(body, L.Get("S0600"),
                string.IsNullOrWhiteSpace(info.Brightness) ? null : L.Get("S0600") + info.Brightness,
                null,
                ParsePercent(info.Brightness), AccentRose);
            AddRow(body, L.Get("S0608"), info.AutoRotate);
            AddRow(body, L.Get("S0607"), info.ScreenTimeout);
        }

        private const double PowerGaugeMaxWatts = 100;
        private static string PowerGaugeTip =>
            L.Get("S2176")
            + L.Get("S2177")
            + L.Get("S2178");

        /// <summary>功耗被判为疑似固定值时的说明文字：标签悬停与指标圆盘悬停共用。</summary>
        private static string PowerSuspectTip =>
            L.Get("S2179")
            + L.Get("S2180");

        /// <summary>指标圆盘的功耗悬停说明：疑似固定值时在原有说明前补上原因。</summary>
        private static string PowerGaugeTipFor(DeviceInfoSnapshot info)
        {
            return info != null && info.PowerSuspect ? PowerSuspectTip + "\n\n" + PowerGaugeTip : PowerGaugeTip;
        }

        /// <summary>功耗卡片取值旁的「疑似固定值」标签：悬停展开判定依据，建议仅供参考。</summary>
        private static List<RowTag> PowerSuspectTags(DeviceInfoSnapshot info)
        {
            if (info == null || !info.PowerSuspect)
            {
                return null;
            }

            return new List<RowTag>
            {
                new RowTag
                {
                    Text = L.Get("S2181"),
                    Tip = PowerSuspectTip,
                    Foreground = AccentAmber,
                    Background = ChipAmberBg
                }
            };
        }

        /// <summary>功耗圆盘的进度百分比，按 100 W 满量程归一化。</summary>
        private static double PowerArcPercent(double watts)
        {
            return Math.Max(0, Math.Min(100, watts * 100.0 / PowerGaugeMaxWatts));
        }

        /// <summary>功耗圆盘环心的数值部分，不含单位；单位在下一行单独显示。</summary>
        private static string PowerGaugeNumber(double watts)
        {
            return watts.ToString(watts < 10 ? "0.00" : "0.0", CultureInfo.InvariantCulture);
        }

        /// <summary>关键指标卡：CPU / 内存 / 存储 / 电量 / 功耗居中，各带数值与环形进度。</summary>
        private void BuildOverview(DeviceInfoSnapshot info)
        {
            overviewHost.Visibility = Visibility.Visible;
            overviewHost.Children.Clear();
            _gauges.Clear();

            StackPanel body = AddCard(overviewHost, L.Get("S2182"), AccentBlue, ChipBlueBg, IconGauge);

            bool showBattery = info.BatteryPresenceState != BatteryPresence.Absent;
            bool showPower = info.PowerGaugeWatt > 0;
            int gaugeCount = 3 + (showBattery ? 1 : 0) + (showPower ? 1 : 0);
            // 五栏时收窄单栏宽度，避免超出指标区
            double tileWidth = gaugeCount >= 5 ? 126 : 150;

            Grid row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            for (int i = 0; i < gaugeCount; i++)
            {
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                if (i < gaugeCount - 1)
                {
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
                }
            }

            // 顺序：CPU、内存、存储、电量；功耗只在有可靠总功耗时出现，无电池设备不显示电量环
            int gaugeColumn = 0;
            AddGauge(row, gaugeColumn, "CPU", AccentPurple, info.CpuUsage, CpuLoadText(info), null, null, tileWidth);
            gaugeColumn += 2;
            AddGauge(row, gaugeColumn, L.Get("S2064") + " ", AccentBlue, info.MemoryPercent,
                Join(info.MemoryTotal == null ? null : L.Get("S0729") + info.MemoryTotal, info.MemoryFree),
                null, null, tileWidth);
            gaugeColumn += 2;
            AddGauge(row, gaugeColumn, L.Get("S2085"), AccentAmber, info.StoragePercent,
                Join(info.StorageUsed, info.StorageFree), null, null, tileWidth);
            gaugeColumn += 2;
            if (showBattery)
            {
                AddGauge(row, gaugeColumn, L.Get("S2143"), AccentGreen, info.BatteryLevel,
                    Join(BatteryStatusText(info), info.BatteryPower), null, null, tileWidth);
                gaugeColumn += 2;
            }
            if (showPower)
            {
                AddGauge(row, gaugeColumn, L.Get("S2083"), AccentAmber, PowerGaugeNumber(info.PowerGaugeWatt),
                    info.PowerGaugeDetail, PowerGaugeTipFor(info), PowerArcPercent(info.PowerGaugeWatt),
                    tileWidth, "W");
            }

            for (int column = 1; column < gaugeCount * 2 - 1; column += 2)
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

            Plain.Append(L.Get("S2183")).AppendLine(Fallback(info.CpuUsage));
            string cpuLoad = CpuLoadText(info);
            if (!string.IsNullOrEmpty(cpuLoad))
            {
                Plain.Append(L.Get("S2184")).AppendLine(cpuLoad);
            }
            Plain.Append(L.Get("S2185")).AppendLine(Fallback(info.MemoryPercent));
            Plain.Append(L.Get("S2186")).AppendLine(Fallback(info.StoragePercent));
            Plain.Append(L.Get("S2187")).AppendLine(showBattery ? Fallback(info.BatteryLevel) : L.Get("S2107"));
            if (showPower)
            {
                Plain.Append(L.Get("S2188")).AppendLine(Fallback(info.PowerGaugeValue));
            }
        }

        /// <summary>
        /// 定时刷新时更新关键指标：只改数值、进度弧和悬停卡片里的文字，控件本身留着不动，
        /// 这样悬停中的卡片不会因为重建而先消失再弹出。
        /// </summary>
        private void RefreshOverview(DeviceInfoSnapshot info)
        {
            if (_gauges.Count == 0)
            {
                BuildOverview(info);
                return;
            }

            // 功耗环或电量环可能在刷新时出现或消失，此时重建一次指标区
            bool wantPower = info.PowerGaugeWatt > 0;
            bool wantBattery = info.BatteryPresenceState != BatteryPresence.Absent;
            if (wantPower != _gauges.ContainsKey(L.Get("S2083")) || wantBattery != _gauges.ContainsKey(L.Get("S2143")))
            {
                BuildOverview(info);
                return;
            }

            overviewHost.Visibility = Visibility.Visible;

            UpdateGauge(TryGauge("CPU"), info.CpuUsage, CpuLoadText(info), null);
            UpdateGauge(TryGauge(L.Get("S2064") + " "), info.MemoryPercent,
                Join(info.MemoryTotal == null ? null : L.Get("S0729") + info.MemoryTotal, info.MemoryFree), null);
            UpdateGauge(TryGauge(L.Get("S2085")), info.StoragePercent,
                Join(info.StorageUsed, info.StorageFree), null);
            if (wantBattery)
            {
                UpdateGauge(TryGauge(L.Get("S2143")), info.BatteryLevel,
                    Join(BatteryStatusText(info), info.BatteryPower), null);
            }
            if (wantPower)
            {
                UpdateGauge(TryGauge(L.Get("S2083")), PowerGaugeNumber(info.PowerGaugeWatt),
                    info.PowerGaugeDetail, PowerGaugeTipFor(info), PowerArcPercent(info.PowerGaugeWatt), "W");
            }
        }

        private GaugeCell TryGauge(string label)
        {
            GaugeCell cell;
            return _gauges.TryGetValue(label, out cell) ? cell : null;
        }

        /// <summary>
        /// 关键指标 CPU 栏的明细：把百分比换算成已用核数，形如「6.4 核 / 8 核」。
        /// 核心数未知时退回「8 核 · 型号」这类原始说明。
        /// </summary>
        private static string CpuLoadText(DeviceInfoSnapshot info)
        {
            int cores = CoreCount(info);
            if (string.IsNullOrWhiteSpace(info.CpuUsage) || cores <= 0)
            {
                return Join(info.CpuCores, info.CpuModel);
            }

            double percent = ParsePercent(info.CpuUsage);
            double used = Math.Min(cores, percent * cores / 100.0);
            return used.ToString("0.0", CultureInfo.InvariantCulture) +  " " + L.Get("S2575")  + " "
                + cores.ToString(CultureInfo.InvariantCulture) + " " + L.Get("S2047");
        }

        /// <summary>核心数优先取「8 核」里的数字，读不到时按 /proc/stat 列出的在线核心数。</summary>
        private static int CoreCount(DeviceInfoSnapshot info)
        {
            int cores = DeclaredCoreCount(info.CpuCores);
            return cores > 0 ? cores : info.CpuCoreUsages.Count;
        }

        /// <summary>从「8 核」这类文本里取核心数，取不到返回 0。</summary>
        private static int DeclaredCoreCount(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return 0;
            }

            int space = text.IndexOf(' ');
            int cores;
            return int.TryParse(space > 0 ? text.Substring(0, space) : text,
                NumberStyles.Integer, CultureInfo.InvariantCulture, out cores) ? cores : 0;
        }

        /// <summary>一栏居中指标：环形进度（数值写在环心）+ 名称 + 明细；tip 非空时整块可悬停看明细。</summary>
        private GaugeCell AddGauge(Grid host, int column, string label, Brush accent, string percentText,
            string detail, string tip, double? arcPercent = null, double tileWidth = 150, string unit = null)
        {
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

            // 环心的数值与单位：单位单独一行放在数值下方，避免「4.62 W」这类长文本超出圆环
            TextBlock percentBlock = new TextBlock
            {
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                Foreground = accent,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center
            };
            TextBlock unitBlock = new TextBlock
            {
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = accent,
                Opacity = 0.72,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 1, 0, 0),
                Visibility = Visibility.Collapsed
            };
            StackPanel center = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Orientation = Orientation.Vertical
            };
            center.Children.Add(percentBlock);
            center.Children.Add(unitBlock);
            ring.Children.Add(center);

            StackPanel tile = new StackPanel
            {
                Width = tileWidth,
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

            // 明细行常驻（内容为空时收起），刷新时只换文字，避免增删子元素
            TextBlock detailBlock = new TextBlock
            {
                FontSize = 11,
                Foreground = HintBrush,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0)
            };
            tile.Children.Add(detailBlock);

            GaugeCell cell = new GaugeCell
            {
                Ring = ring,
                Percent = percentBlock,
                Unit = unitBlock,
                Detail = detailBlock,
                Accent = accent
            };

            if (!string.IsNullOrWhiteSpace(tip))
            {
                // 挂在整块（环 + 名称 + 明细）上：鼠标进到任意子元素都会弹出
                cell.Tip = CreateTipBlock(tip);
                tile.ToolTip = cell.Tip;
                ToolTipService.SetShowDuration(tile, 20000);
                ToolTipService.SetInitialShowDelay(tile, 300);
            }

            UpdateGauge(cell, percentText, detail, tip, arcPercent, unit);

            Grid.SetColumn(tile, column);
            host.Children.Add(tile);

            _gauges[label] = cell;
            return cell;
        }

        /// <summary>关键指标里的一栏：环形进度、百分比、明细和悬停卡片，定时刷新时就地改这几处。</summary>
        private sealed class GaugeCell
        {
            public Grid Ring { get; set; }
            public TextBlock Percent { get; set; }

            /// <summary>环心数值下方的单位行；没有单位的百分比指标保持收起。</summary>
            public TextBlock Unit { get; set; }

            public TextBlock Detail { get; set; }

            /// <summary>悬停卡片里的正文；没有明细可看时为空。</summary>
            public TextBlock Tip { get; set; }

            public Brush Accent { get; set; }
        }

        /// <summary>进度弧在环里的标记，更新时据此把它摘掉重画。</summary>
        private const string RingArcTag = "ring-arc";

        /// <summary>就地更新一栏指标：数值、进度弧、明细文本和悬停卡片内容；arcPercent 非空时按它画弧。</summary>
        private void UpdateGauge(GaugeCell cell, string percentText, string detail, string tip,
            double? arcPercent = null, string unit = null)
        {
            if (cell == null)
            {
                return;
            }

            double percent = arcPercent.HasValue ? arcPercent.Value : ParsePercent(percentText);
            bool known = !string.IsNullOrWhiteSpace(percentText);

            string display = known ? percentText : "—";
            cell.Percent.Text = display;
            cell.Percent.FontSize = display.Length > 4 ? 14.5 : 17;
            if (cell.Unit != null)
            {
                cell.Unit.Text = unit ?? string.Empty;
                cell.Unit.Visibility = string.IsNullOrWhiteSpace(unit)
                    ? Visibility.Collapsed : Visibility.Visible;
            }

            // 弧跟着百分比走：先摘旧弧，再插回底环之上、百分比文字之下
            RemoveRingArc(cell.Ring);
            if (known && percent > 0)
            {
                FrameworkElement arc = CreateRingArc(percent, cell.Accent);
                arc.Tag = RingArcTag;
                cell.Ring.Children.Insert(1, arc);
            }

            cell.Detail.Text = detail ?? string.Empty;
            cell.Detail.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;

            if (cell.Tip != null)
            {
                // 直接改文字：卡片开着时内容会跟着刷新，不会关掉再打开
                cell.Tip.Text = tip ?? string.Empty;
            }
        }

        private static void RemoveRingArc(Grid ring)
        {
            for (int i = ring.Children.Count - 1; i >= 0; i--)
            {
                FrameworkElement child = ring.Children[i] as FrameworkElement;
                if (child != null && RingArcTag.Equals(child.Tag))
                {
                    ring.Children.RemoveAt(i);
                }
            }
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

            bool rooted = info.Elevated
                || string.Equals(info.RootState, "存在 su", StringComparison.Ordinal)
                || (string.IsNullOrEmpty(info.RootState) && _rootedHint);
            heroRootBadge.Visibility = rooted ? Visibility.Visible : Visibility.Collapsed;
            heroRootBadge.ToolTip = info.Elevated && !string.Equals(info.RootState, "存在 su", StringComparison.Ordinal)
                ? L.Get("S2189") : L.Get("S0416");

            string brand = FirstNonEmpty(info.Brand, info.Manufacturer);

            // 标题保持「品牌型号 · 连接方式 (序列号)」：前半段按读到的数据刷新，后半段沿用打开时的串。
            // 型号里已经带品牌时只留一份，避免写成「Redmi Redmi Note 12」
            string model = info.Model;
            string brandModel;
            if (string.IsNullOrWhiteSpace(model))
            {
                brandModel = string.IsNullOrWhiteSpace(brand) ? null : brand;
            }
            else if (string.IsNullOrWhiteSpace(brand)
                || model.IndexOf(brand, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                brandModel = model;
            }
            else
            {
                brandModel = brand + " " + model;
            }

            heroTitle.Text = string.IsNullOrEmpty(brandModel) ? _deviceName : brandModel + _deviceTail;

            heroChips.Children.Clear();
            AddChip(heroChips, _deviceKindText, AccentAmber, ChipAmberBg);
            AddChip(heroChips, Join(
                string.IsNullOrEmpty(info.AndroidVersion) ? null : "Android " + info.AndroidVersion,
                string.IsNullOrEmpty(info.SdkVersion) ? null : "SDK " + info.SdkVersion),
                AccentBlue, ChipBlueBg);
            AddChip(heroChips, info.IpAddress, AccentSky, ChipSkyBg);
            if (info.BatteryPresenceState == BatteryPresence.Absent)
            {
                AddChip(heroChips, L.Get("S2190"), AccentAmber, ChipAmberBg);
            }
            else
            {
                AddChip(heroChips,
                    string.IsNullOrWhiteSpace(info.BatteryLevel) ? null : L.Get("S2143") + " " + info.BatteryLevel,
                    AccentGreen, ChipGreenBg);
            }
            AddChip(heroChips, info.CpuCores, AccentPurple, ChipPurpleBg);
        }

        private static string DescribeDeviceKind(DeviceKind kind)
        {
            switch (kind)
            {
                case DeviceKind.Watch: return L.Get("S2191");
                case DeviceKind.Tablet: return L.Get("S2192");
                case DeviceKind.Tv: return "TV";
                default: return L.Get("S2193");
            }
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

        /// <summary>卡片标题右侧的 CSV 导出按钮：用表格图标表示 CSV 简化表格，仅在支持导出的卡片上传入动作。</summary>
        private Button CreateCardCsvButton(string title)
        {
            return new Button
            {
                Style = (Style)FindResource("CardCopyButtonStyle"),
                Width = 22,
                Height = 22,
                ToolTip = L.Get("S2194") + title + L.Get("S2195") + " " + TrendCsvMaxRows + " " + L.Get("S2196"),
                Content = new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse(IconTable),
                    Stroke = StatusBrush,
                    StrokeThickness = 1.6,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    Width = 13,
                    Height = 13,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }

        /// <summary>每张卡片标题右侧的复制图标：点击把这一张卡片的内容写进剪贴板。</summary>
        private Button CreateCardCopyButton(string title)
        {
            Button button = new Button
            {
                Style = (Style)FindResource("CardCopyButtonStyle"),
                Width = 22,
                Height = 22,
                ToolTip = L.Get("S2197") + title + L.Get("S2198")
            };

            button.Content = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(IconCopy),
                Stroke = StatusBrush,
                StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Width = 13,
                Height = 13,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            return button;
        }

        /// <summary>复制某一张卡片的内容：整份文本按「【标题】」分段，取这一段就够了。</summary>
        private void CopyCardText(string title)
        {
            string text = ExtractCardText(title);
            if (string.IsNullOrWhiteSpace(text))
            {
                ShowToast(L.Get("S2199") + title + L.Get("S2200"));
                return;
            }

            try
            {
                Clipboard.SetText(text);
                ShowToast(L.Get("S0913") + title + L.Get("S2592"));
            }
            catch (Exception)
            {
                ShowToast(L.Get("S2152"), true);
            }
        }

        /// <summary>从整份复制文本里取出某张卡片那一段，遇到下一个「【」为止。</summary>
        private string ExtractCardText(string title)
        {
            string marker = "【" + title + "】";
            string all = _plainText.ToString();
            int start = all.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0)
            {
                return null;
            }

            int end = all.IndexOf("【", start + marker.Length, StringComparison.Ordinal);
            string body = end < 0 ? all.Substring(start) : all.Substring(start, end - start);
            return body.Trim();
        }

        /// <summary>
        /// 添加一张分区卡片：标题左侧是主题色圆角图标（线描），右侧是复制图标，
        /// 下方细分隔线，返回用于追加行的容器。
        /// 卡片放进指定列，视觉顺序与复制文本顺序都由调用顺序决定。
        /// </summary>
        /// <param name="copyAction">单独的复制动作；不给时按标题从整份文本里取这一段。</param>
        /// <param name="csvAction">非空时在复制图标左侧增加 CSV 导出按钮。</param>
        private StackPanel AddCard(StackPanel host, string title, Brush accent, Brush accentSoft, string iconData,
            Action copyAction = null, Action csvAction = null)
        {
            StackPanel body = new StackPanel();

            StackPanel headLeft = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            headLeft.Children.Add(new Border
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
            headLeft.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = TitleBrush,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            });

            // 标题行：左侧图标与文字，右侧按需放导出按钮，最后固定放一个复制图标
            Grid head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(headLeft, 0);
            head.Children.Add(headLeft);

            Button copy = CreateCardCopyButton(title);
            copy.Click += (sender, args) =>
            {
                if (copyAction != null)
                {
                    copyAction();
                }
                else
                {
                    CopyCardText(title);
                }
            };

            int copyColumn = 2;
            if (csvAction != null)
            {
                head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Button export = CreateCardCsvButton(title);
                export.VerticalAlignment = VerticalAlignment.Center;
                export.Margin = new Thickness(8, 0, 0, 0);
                export.Click += (sender, args) => csvAction();
                Grid.SetColumn(export, 2);
                head.Children.Add(export);
                copyColumn = 3;
            }

            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            copy.VerticalAlignment = VerticalAlignment.Center;
            copy.Margin = new Thickness(csvAction != null ? 4 : 8, 0, 0, 0);
            Grid.SetColumn(copy, copyColumn);
            head.Children.Add(copy);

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
        /// <param name="key">定时刷新用的键：给出时这一行的取值控件会被登记下来，后续直接改文字覆盖。</param>
        /// <param name="tip">整行的悬停说明（如温度的逐颗传感器读数）。</param>
        private Grid AddRow(StackPanel body, string label, string value, string extra = null, Brush accent = null,
            IList<RowTag> tags = null, string key = null, string tip = null)
        {
            string text = string.IsNullOrWhiteSpace(value) ? L.Get("S0944") : value;

            TextBlock valueBlock = new TextBlock
            {
                Text = text,
                Foreground = string.IsNullOrWhiteSpace(value) ? HintBrush : (accent ?? ValueBrush),
                FontSize = 12.5,
                FontWeight = string.IsNullOrWhiteSpace(value) ? FontWeights.Normal : FontWeights.Medium,
                TextWrapping = TextWrapping.Wrap,
                ToolTip = text.Length > 16 ? text : null
            };

            if (_captureLiveCells && !string.IsNullOrEmpty(key))
            {
                _liveCells[key] = valueBlock;
            }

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

            Grid row = AddRowShell(body, label, valuePanel);

            if (!string.IsNullOrWhiteSpace(tip))
            {
                // 挂在整行上：悬停标签或取值都能看到明细；取值自身的提示（超长文本）优先于行提示
                TextBlock tipBlock = CreateTipBlock(tip);
                row.ToolTip = tipBlock;
                ToolTipService.SetShowDuration(row, 20000);
                ToolTipService.SetInitialShowDelay(row, 300);

                if (_captureLiveCells && !string.IsNullOrEmpty(key))
                {
                    _liveTips[key] = tipBlock;
                }
            }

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
            return row;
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
            string text = string.IsNullOrWhiteSpace(headline) ? L.Get("S0944") : headline;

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

        private Grid AddRowShell(StackPanel body, string label, FrameworkElement valueContent)
        {
            Grid row = new Grid { Margin = new Thickness(0, 0, 0, 7) };
            // 标签列按内容取宽度，但保留约六个汉字的底宽，短标签时数值不会贴着左边；
            // 遇到更长的名称再自然拉宽，右列占满剩余宽度，两列之间靠标签右边距留出间隔
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, MinWidth = 78 });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            TextBlock labelBlock = new TextBlock
            {
                Text = label,
                Foreground = LabelBrush,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 1, 12, 0)
            };
            Grid.SetColumn(labelBlock, 0);
            row.Children.Add(labelBlock);

            Grid.SetColumn(valueContent, 1);
            row.Children.Add(valueContent);
            body.Children.Add(row);
            return row;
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

            // 标题里的设备概览保持可见：提示出现在内容区，标题栏不该跟着变空
            overviewHost.Visibility = Visibility.Collapsed;
            overviewHost.Children.Clear();
            partialWarning.Visibility = Visibility.Collapsed;
            cardsGrid.Visibility = Visibility.Collapsed;
            leftColumn.Children.Clear();
            rightColumn.Children.Clear();
            if (hoverOverlay != null)
            {
                hoverOverlay.Children.Clear();
            }

            bool error = ReferenceEquals(brush, ErrorBrush);

            hintCard.Visibility = Visibility.Visible;
            hintPanel.Children.Clear();

            // 圆标：读取中是转动的环形进度，失败时是一个红点感叹号
            FrameworkElement badge = error ? CreateErrorBadge() : CreateSpinner();
            badge.HorizontalAlignment = HorizontalAlignment.Center;
            badge.Margin = new Thickness(0, 0, 0, 18);
            hintPanel.Children.Add(badge);

            hintPanel.Children.Add(new TextBlock
            {
                Text = text,
                Foreground = brush,
                FontSize = 13.5,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                LineHeight = 21
            });

            exportButton.IsEnabled = false;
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
            return string.IsNullOrWhiteSpace(value) ? L.Get("S0944") : value;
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
            if (string.IsNullOrWhiteSpace(text)) return L.Get("S0916");
            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return lines.Length == 0 ? text.Trim() : lines[0].Trim();
        }

        private static Brush CreateBrush(byte r, byte g, byte b)
        {
            SolidColorBrush brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        #region 《定时刷新》

        /// <summary>状态位显示最近一次成功读取的时间，紧跟在定时刷新下拉框后面。</summary>
        private void ShowUpdatedAt()
        {
            // 显式设回常态灰：报错时这里被改成过红色，清掉本地值会退回默认黑
            statusText.Foreground = StatusBrush;
            statusText.Text = L.Get("S1691") + " " + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 窗口内轻提示：和其他窗口一样用主题蓝底白字，底部居中浮一层，几秒后自动收起。
        /// 只用于一次性的操作反馈，持续状态仍留在底部状态位。
        /// </summary>
        /// <param name="error">失败提示翻成白底深红字，蓝底上的浅色红字对比太低。</param>
        private void ShowToast(string text, bool error = false)
        {
            if (toastTip == null || string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            toastTipText.Text = text;
            toastTip.Background = error
                ? Brushes.White
                : (Brush)FindResource("TipToastBackground");
            toastTipText.Foreground = error ? ToastErrorBrush : Brushes.White;
            toastTip.Visibility = Visibility.Visible;

            _toastTimer.Stop();
            _toastTimer.Start();
        }

        /// <summary>当前选中档位对应的间隔（秒），0 表示不刷新。</summary>
        private int SelectedAutoRefreshSeconds()
        {
            ComboBoxItem item = autoRefreshBox == null ? null : autoRefreshBox.SelectedItem as ComboBoxItem;
            int seconds;
            if (item == null || item.Tag == null || !int.TryParse(item.Tag.ToString(), out seconds))
            {
                return 0;
            }
            return seconds < 0 ? 0 : seconds;
        }

        /// <summary>按当前档位启停计时器；切换到有效档位时立即刷新一次，不用等第一个周期。</summary>
        private void ApplyAutoRefreshInterval(bool refreshNow)
        {
            _autoRefreshTimer.Stop();

            int seconds = SelectedAutoRefreshSeconds();
            if (seconds <= 0)
            {
                return;
            }

            _autoRefreshTimer.Interval = TimeSpan.FromSeconds(seconds);
            _autoRefreshTimer.Start();

            if (refreshNow)
            {
                StartLiveRefresh();
            }
        }

        /// <summary>把下拉框恢复到全局配置里的档位，配置缺失或非法时保持默认的 3 秒。</summary>
        private void RestoreAutoRefreshSetting()
        {
            if (autoRefreshBox == null)
            {
                return;
            }

            int saved = Globals.AppSettings.DEVICE_INFO_REFRESH_INTERVAL;
            foreach (object entry in autoRefreshBox.Items)
            {
                ComboBoxItem item = entry as ComboBoxItem;
                int seconds;
                if (item == null || item.Tag == null
                    || !int.TryParse(item.Tag.ToString(), out seconds) || seconds != saved)
                {
                    continue;
                }

                autoRefreshBox.SelectedItem = item;
                return;
            }
        }

        private void autoRefreshBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // 窗口还没加载完时下拉框就已经设过默认值，这里只是记住档位，不用刷新
            if (!IsLoaded)
            {
                return;
            }

            // 档位写回全局配置，下次打开窗口沿用
            Globals.AppSettings.DEVICE_INFO_REFRESH_INTERVAL = SelectedAutoRefreshSeconds();

            ApplyAutoRefreshInterval(true);
        }

        private void AutoRefresh_Tick(object sender, EventArgs e)
        {
            StartLiveRefresh();
        }

        /// <summary>
        /// 定时刷新：只重读会变化的统计项（电量、内存、存储、CPU 占用、温度、温控等级、运行时长），
        /// 读到的值直接覆盖到已有卡片上——不重建骨架、不清屏、不显示「读取中」，
        /// 固定信息（品牌、型号、系统版本、屏幕参数等）保持原样，复制文本也不动。
        /// </summary>
        private void StartLiveRefresh()
        {
            if (_loading || _liveRefreshing || _lastInfo == null)
            {
                return;
            }

            // 窗口收起或最小化时没有显示的数值，跳过这一轮，省掉整条命令的开销
            if (!IsVisible || WindowState == WindowState.Minimized)
            {
                return;
            }

            _liveRefreshing = true;

            // 用当前令牌：中途用户点了「刷新」，这次定时刷新的回调就整批作废
            int token = _loadToken;

            DeviceInfoSnapshot.LiveParser live = new DeviceInfoSnapshot.LiveParser();
            HashSet<string> sections = new HashSet<string>(StringComparer.Ordinal);
            bool sawOutput = false;

            CmdExecutor.ExecuteCommandStreamingAsync(
                new[] { DeviceInfoSnapshot.BuildLiveCommand(_adbPath, Globals.QuoteSerial(_serial), _privilege) },
                chunk =>
                {
                    if (token != _loadToken)
                    {
                        return;
                    }

                    if (!string.IsNullOrEmpty(chunk))
                    {
                        sawOutput = true;
                    }

                    try
                    {
                        foreach (string section in live.Feed(chunk))
                        {
                            sections.Add(section);
                        }
                    }
                    catch
                    {
                        // 解析异常只丢掉这一块，下一次刷新继续
                    }
                },
                result =>
                {
                    if (token != _loadToken)
                    {
                        _liveRefreshing = false;
                        return;
                    }

                    foreach (string section in live.Finish())
                    {
                        sections.Add(section);
                    }

                    _liveRefreshing = false;

                    // 一段都没读到（只有报错输出）：界面上的旧数据保持不动，只提示失败
                    if (_lastInfo == null || sections.Count == 0)
                    {
                        statusText.Foreground = ErrorBrush;
                        statusText.Text = L.Get("S2201");
                        return;
                    }

                    try
                    {
                        MergeLive(_lastInfo, live.Value, sections);
                        _lastInfo.ValidatePowerCredibility();
                        ApplyLiveRefresh();
                        ShowUpdatedAt();
                    }
                    catch
                    {
                        // 界面更新出问题也不清屏，保留上一轮的内容，下一轮继续
                        statusText.Foreground = ErrorBrush;
                        statusText.Text = L.Get("S2201");
                    }
                },
                err =>
                {
                    if (token != _loadToken)
                    {
                        _liveRefreshing = false;
                        return true;
                    }

                    // 有输出就照常收尾：某条子命令失败只影响它自己那段（保留旧值），
                    // 不能因为一条报错把整次刷新丢掉
                    if (sections.Count > 0 || sawOutput)
                    {
                        return false;
                    }

                    _liveRefreshing = false;

                    // 完全没读到任何东西：不清屏、不动已有数据，只提示一次，下个周期继续尝试
                    statusText.Foreground = ErrorBrush;
                    statusText.Text = L.Get("S2201");
                    return true;
                },
                20);
        }

        /// <summary>把轻量读取到的动态字段合并到完整快照上；没读到（或读到空）的分组保持原值。</summary>
        private static void MergeLive(DeviceInfoSnapshot target, DeviceInfoSnapshot live, HashSet<string> sections)
        {
            if (sections.Contains("T"))
            {
                target.Uptime = Keep(target.Uptime, live.Uptime);
                if (live.UptimeSeconds > 0)
                {
                    target.UptimeSeconds = live.UptimeSeconds;
                }
            }

            // 电量、健康度等字段由 BAT/BATF/BATD 三段共同算出，三段到齐后取最后一次解析结果；
            // 三段都没解析出东西（dumpsys 偶发返回空）时整组保持原值
            if (sections.Contains("BAT") && !string.IsNullOrWhiteSpace(live.BatteryStatus))
            {
                target.BatteryLevel = Keep(target.BatteryLevel, live.BatteryLevel);
                target.BatteryStatus = live.BatteryStatus;
                target.BatteryPower = Keep(target.BatteryPower, live.BatteryPower);
                target.BatteryPlugged = live.BatteryPlugged;
                target.BatteryTemperature = Keep(target.BatteryTemperature, live.BatteryTemperature);
                target.BatteryVoltage = Keep(target.BatteryVoltage, live.BatteryVoltage);
                target.BatteryHealth = Keep(target.BatteryHealth, live.BatteryHealth);
                target.BatteryHealthPercent = Keep(target.BatteryHealthPercent, live.BatteryHealthPercent);
                // 定时刷新不带 batterystats 段，只有新结果来源同样可靠时才覆盖，
                // 避免把全量读取得到的系统学习值降级成单次反推值或清掉估算标记
                if (!string.IsNullOrWhiteSpace(live.BatteryCapacity))
                {
                    bool replace = string.IsNullOrWhiteSpace(target.BatteryCapacity)
                        || CapacityRank(live.BatteryCapacityEstimated, live.BatteryCapacitySystemLearned)
                            <= CapacityRank(target.BatteryCapacityEstimated, target.BatteryCapacitySystemLearned);
                    if (replace)
                    {
                        target.BatteryCapacity = live.BatteryCapacity;
                        target.BatteryCapacityEstimated = live.BatteryCapacityEstimated;
                        target.BatteryCapacitySystemLearned = live.BatteryCapacitySystemLearned;
                    }
                }
                if (!string.IsNullOrWhiteSpace(live.BatteryDesign))
                {
                    target.BatteryDesign = live.BatteryDesign;
                    target.BatteryCapacitySuspect = live.BatteryCapacitySuspect;
                }
                target.ChargeCounter = live.ChargeCounter;
            }

            // 电池存在判定需要 dumpsys、uevent 与目录探针三段到齐才重算；
            // 缺失任意一段时保留上一轮结论，避免一次读取失败让卡片在有电池 / 无电池之间跳动
            if (sections.Contains("BAT") && sections.Contains("PWR") && sections.Contains("PSL"))
            {
                target.BatteryDumpsysPresent = live.BatteryDumpsysPresent;
                target.BatteryDumpsysPhysical = live.BatteryDumpsysPhysical;
                target.BatteryDumpsysServiceMissing = live.BatteryDumpsysServiceMissing;
                target.BatterySysfsScanOk = live.BatterySysfsScanOk;
                target.BatterySysfsBatteryNode = live.BatterySysfsBatteryNode;
                target.BatterySysfsPresentZero = live.BatterySysfsPresentZero;
                target.BatteryCapacityEvidence = target.BatteryCapacityEvidence || live.BatteryCapacityEvidence;
                DeviceInfoSnapshot.ResolveBatteryPresence(target);
            }

            // 功耗一键整组替换：充放电状态切换时整机功耗 / 充电功率要互相清掉；
            // 只有真正读到 uevent（PowerRead）才覆盖，命令偶发失败时保留上一轮
            if (sections.Contains("PWR") && live.PowerRead)
            {
                target.PowerRead = true;
                target.PowerVoltage = live.PowerVoltage;
                target.PowerCurrent = live.PowerCurrent;
                target.PowerTotal = live.PowerTotal;
                target.PowerCharge = live.PowerCharge;
                target.PowerBattery = live.PowerBattery;
                target.PowerGaugeValue = live.PowerGaugeValue;
                target.PowerGaugeDetail = live.PowerGaugeDetail;
                target.PowerGaugeWatt = live.PowerGaugeWatt;
                target.PowerInput = live.PowerInput;
                target.PowerCurrentAmps = live.PowerCurrentAmps;
            }

            if (sections.Contains("MEM") && !string.IsNullOrWhiteSpace(live.MemoryTotal))
            {
                target.MemoryTotal = live.MemoryTotal;
                target.MemoryFree = Keep(target.MemoryFree, live.MemoryFree);
                target.MemoryPercent = Keep(target.MemoryPercent, live.MemoryPercent);
            }

            if (sections.Contains("DISK") && !string.IsNullOrWhiteSpace(live.StorageTotal))
            {
                target.StorageTotal = live.StorageTotal;
                target.StorageUsed = Keep(target.StorageUsed, live.StorageUsed);
                target.StorageFree = Keep(target.StorageFree, live.StorageFree);
                target.StoragePercent = Keep(target.StoragePercent, live.StoragePercent);
            }

            if (sections.Contains("CPUSTAT2"))
            {
                target.CpuUsage = Keep(target.CpuUsage, live.CpuUsage);
                if (live.CpuCoreUsages.Count > 0)
                {
                    target.CpuCoreUsages = live.CpuCoreUsages;
                }
            }

            if (sections.Contains("FREQ") && live.CpuFreqs.Count > 0)
            {
                target.CpuFreqs = live.CpuFreqs;
            }

            // 进程榜整表替换：两次采样之间集合可能变化，不做逐条合并
            if (sections.Contains("PROC2") && live.Processes.Count > 0)
            {
                target.Processes = live.Processes;
            }

            if ((sections.Contains("THERM") || sections.Contains("THS")) && live.Temperatures.Count > 0)
            {
                target.Temperatures = live.Temperatures;
            }

            // 温控等级只来自 thermalservice，读不到时沿用上一次
            if (sections.Contains("THS"))
            {
                target.ThermalStatus = Keep(target.ThermalStatus, live.ThermalStatus);
            }
        }

        /// <summary>容量来源可信度：设备上报最高，系统学习次之，充电计数反推最低。</summary>
        private static int CapacityRank(bool estimated, bool systemLearned)
        {
            if (!estimated) return 0;
            return systemLearned ? 1 : 2;
        }

        /// <summary>定时刷新读到空值时沿用上一次的值，避免设备偶发返回空让一屏数据变成「未知」。</summary>
        private static string Keep(string current, string live)
        {
            return string.IsNullOrWhiteSpace(live) ? current : live;
        }

        /// <summary>
        /// 把最新数值写到界面：文字行直接改取值控件，指标环、温度行连悬停卡片一起就地换内容，
        /// 全程不新建控件，鼠标下正在显示的悬停卡片不会消失。
        /// </summary>
        private void ApplyLiveRefresh()
        {
            DeviceInfoSnapshot info = _lastInfo;
            if (info == null)
            {
                return;
            }

            // 功耗被判为疑似固定值：重写一次复制文本，把「疑似固定值」标签补进去
            if (info.PowerSuspect && !_plainPowerSuspect)
            {
                _plainPowerSuspect = true;
                BuildPlainText(info);
            }

            AppendTrendSample(info);

            UpdateCell("device.uptime", info.Uptime);

            bool healthKnown = !string.IsNullOrWhiteSpace(info.BatteryHealthPercent);
            if (info.BatteryPresenceState != _batteryCardPresence)
            {
                RebuildBatteryCard(info);
            }

            if (info.BatteryPresenceState == _batteryCardPresence)
            {
                // 无电池判定要一直保持橙色强调，定时刷新不能把它刷回普通取值色
                bool batteryAbsent = info.BatteryPresenceState == BatteryPresence.Absent;
                UpdateCell("battery.status", BatteryStatusText(info), batteryAbsent ? AccentAmber : null);
                UpdateCell("battery.power", info.BatteryPower);
                if (info.BatteryPresenceState != BatteryPresence.Absent)
                {
                    UpdateCell("battery.health", info.BatteryHealth);
                    UpdateCell("battery.healthPercent", healthKnown ? info.BatteryHealthPercent : info.BatteryHealth,
                        healthKnown ? AccentGreen : null);
                    UpdateCell("battery.capacity", info.BatteryCapacity);
                    UpdateCell("battery.temperature", info.BatteryTemperature);
                    UpdateCell("battery.voltage", info.BatteryVoltage);
                }
            }
            UpdatePowerCard(info);

            UpdateCell("memory.free", info.MemoryFree);
            UpdateCell("storage.used", info.StorageUsed);
            UpdateCell("storage.free", info.StorageFree);
            UpdateCell("cpu.usage", info.CpuUsage);
            FillProcessPanel(info);
            UpdateCell(ThermalStatusKey, info.ThermalStatus, ThermalStatusBrush(info.ThermalStatus));

            // 各核心频率与使用率随定时刷新一起更新
            foreach (DeviceInfoSnapshot.CpuFreqReading freq in info.CpuFreqs)
            {
                UpdateCell("cpu.freq." + freq.Name, FreqCellText(freq));
            }

            foreach (DeviceInfoSnapshot.CpuCoreReading core in info.CpuCoreUsages)
            {
                UpdateCell("cpu.core." + core.Name, core.Value, AccentPurple);
            }

            // 温度行与指标环都就地改内容：悬停卡片只换文字，不会因为重建而消失再弹出
            WithoutPlainText(() =>
            {
                UpdateThermalCard(info);

                if (_overviewFilled)
                {
                    RefreshOverview(info);
                }
            });

            if (_heroFilled)
            {
                FillHero(info);
            }
        }

        /// <summary>就地覆盖一行取值，样式（未知 / 有值 / 强调色）跟着走，不重建行。</summary>
        private void UpdateCell(string key, string value, Brush accent = null)
        {
            TextBlock block;
            if (!_liveCells.TryGetValue(key, out block) || block == null)
            {
                return;
            }

            bool known = !string.IsNullOrWhiteSpace(value);
            string text = known ? value : L.Get("S0944");

            block.Text = text;
            block.Foreground = known ? (accent ?? ValueBrush) : HintBrush;
            block.FontWeight = known ? FontWeights.Medium : FontWeights.Normal;
            block.ToolTip = text.Length > 16 ? text : null;
        }

        /// <summary>就地覆盖一行悬停卡片的内容；卡片开着时文字会跟着刷新。</summary>
        private void UpdateTip(string key, string text)
        {
            TextBlock block;
            if (!_liveTips.TryGetValue(key, out block) || block == null)
            {
                return;
            }

            block.Text = text ?? string.Empty;
        }

        /// <summary>悬停卡片里的正文：限宽自动换行，逐条明细各占一行。</summary>
        private static TextBlock CreateTipBlock(string text)
        {
            return new TextBlock
            {
                Text = text ?? string.Empty,
                FontSize = 12,
                LineHeight = 19,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 320
            };
        }

        /// <summary>重画局部区域时不要往复制文本里追加内容（复制文本仍来自最近一次全量读取）。</summary>
        private void WithoutPlainText(Action action)
        {
            bool previous = _plainMuted;
            _plainMuted = true;
            _plainDiscard.Clear();

            try
            {
                action();
            }
            finally
            {
                _plainMuted = previous;
            }
        }

        #endregion

        private void refreshButton_Click(object sender, RoutedEventArgs e)
        {
            LoadAsync();
        }

        private void exportButton_Click(object sender, RoutedEventArgs e)
        {
            string text = BuildWholeCopyText();
            if (string.IsNullOrWhiteSpace(text))
            {
                ShowToast(L.Get("S2202"));
                return;
            }

            SaveFileDialog dialog = new SaveFileDialog
            {
                Title = L.Get("S2203"),
                Filter = L.Get("S2204"),
                DefaultExt = ".xlsx",
                FileName = BuildExportFileName()
            };

            if (dialog.ShowDialog(this) != true) return;

            try
            {
                int sheetCount = WriteDeviceWorkbook(dialog.FileName, text);
                ShowToast(L.Get("S2157") + " " + sheetCount + " " + L.Get("S2205") + " " + System.IO.Path.GetFileName(dialog.FileName));
            }
            catch (Exception ex)
            {
                ShowToast(L.Get("S2159") + ex.Message, true);
            }
        }

        /// <summary>
        /// 导出文件名：品牌型号 + 设备唯一标识（系统序列号，缺失时用 ADB 序列号）+ 时间。
        /// 去掉 Windows 文件名非法字符，避免无线 ADB 地址里的冒号等问题。
        /// </summary>
        private string BuildExportFileName()
        {
            string device = null;
            string brand = _lastInfo == null ? null : _lastInfo.Brand;
            string model = _lastInfo == null ? null : _lastInfo.Model;
            if (!string.IsNullOrWhiteSpace(model))
            {
                device = string.IsNullOrWhiteSpace(brand)
                    || model.IndexOf(brand, StringComparison.OrdinalIgnoreCase) >= 0
                    ? model
                    : brand + " " + model;
            }

            if (string.IsNullOrWhiteSpace(device))
            {
                // 显示名是「品牌型号 · 连接方式 (序列号)」，只取前半段避免和序列号重复
                string name = _deviceName ?? string.Empty;
                int tailAt = name.IndexOf(" · ", StringComparison.Ordinal);
                device = tailAt > 0 ? name.Substring(0, tailAt) : name;
            }

            string unique = _lastInfo == null ? null : _lastInfo.Serial;
            if (string.IsNullOrWhiteSpace(unique))
            {
                unique = _serial;
            }

            device = SanitizeFileNamePart(device, "device");
            unique = SanitizeFileNamePart(unique, null);
            if (!string.IsNullOrEmpty(unique)
                && device.IndexOf(unique, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                unique = null;
            }

            StringBuilder nameBuilder = new StringBuilder();
            nameBuilder.Append(device);
            if (!string.IsNullOrEmpty(unique))
            {
                nameBuilder.Append('-').Append(unique);
            }
            nameBuilder.Append('-').Append(DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));
            nameBuilder.Append(".xlsx");
            return nameBuilder.ToString();
        }

        private static string SanitizeFileNamePart(string text, string fallback)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return fallback;
            }

            char[] invalid = System.IO.Path.GetInvalidFileNameChars();
            StringBuilder builder = new StringBuilder();
            bool lastSpace = false;
            foreach (char ch in text.Trim())
            {
                char value = Array.IndexOf(invalid, ch) >= 0 ? '-' : ch;
                if (value == ' ')
                {
                    if (lastSpace) continue;
                    lastSpace = true;
                }
                else
                {
                    lastSpace = false;
                }
                builder.Append(value);
            }

            string result = builder.ToString().Trim(' ', '.');
            if (result.Length == 0)
            {
                return fallback;
            }

            return result.Length > 60 ? result.Substring(0, 60).Trim(' ', '.') : result;
        }

        /// <summary>
        /// 整页文本：原始卡片内容 +「性能趋势」当前图表显示窗口。
        /// 完整趋势缓存仍由趋势卡片的独立复制按钮和 CSV 导出提供。
        /// </summary>
        private string BuildWholeCopyText()
        {
            string text = _plainText.ToString();
            string trend = BuildTrendVisibleText();
            if (string.IsNullOrEmpty(trend))
            {
                return text;
            }

            string trimmed = text.TrimEnd();
            string marker = L.Get("S2206");
            int at = trimmed.IndexOf(marker, StringComparison.Ordinal);
            if (at >= 0)
            {
                return trimmed.Insert(at, trend + Environment.NewLine + Environment.NewLine);
            }

            return trimmed + Environment.NewLine + Environment.NewLine + trend;
        }

        private sealed class SheetTable
        {
            public string Name { get; set; }
            public List<List<string>> Rows { get; } = new List<List<string>>();
        }

        private int WriteDeviceWorkbook(string fileName, string text)
        {
            List<SheetTable> sheets = ParseWorkbookSheets(text);
            if (sheets.Count == 0)
            {
                throw new InvalidOperationException("没有可导出的内容");
            }

            WriteXlsxWorkbook(fileName, sheets);
            return sheets.Count;
        }

        /// <summary>按【标题】拆成工作表，首个标题前的概览内容单独放一个「概览」工作表。</summary>
        private static List<SheetTable> ParseWorkbookSheets(string text)
        {
            List<SheetTable> sheets = new List<SheetTable>();
            SheetTable current = null;
            string overviewName = L.Get("S2207");

            foreach (string raw in text.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                string trimmed = line.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                if (trimmed.Length >= 3 && trimmed[0] == '【' && trimmed[trimmed.Length - 1] == '】')
                {
                    string name = trimmed.Substring(1, trimmed.Length - 2).Trim();
                    current = new SheetTable { Name = string.IsNullOrEmpty(name) ? overviewName : name };
                    sheets.Add(current);
                    continue;
                }

                if (trimmed.StartsWith("---", StringComparison.Ordinal))
                {
                    continue;
                }

                if (current == null)
                {
                    current = new SheetTable { Name = overviewName };
                    sheets.Add(current);
                }

                current.Rows.Add(ParseSheetRow(line));
            }

            return sheets;
        }

        /// <summary>制表符分隔的行按列拆开；标签：值 拆成两列；其余整行放第一列。</summary>
        private static List<string> ParseSheetRow(string line)
        {
            List<string> cells = new List<string>();
            if (line.IndexOf('\t') >= 0)
            {
                foreach (string part in line.Split('\t'))
                {
                    cells.Add(part.Trim());
                }
                return cells;
            }

            int colon = line.IndexOf('：');
            if (colon > 0)
            {
                cells.Add(line.Substring(0, colon).Trim());
                cells.Add(line.Substring(colon + 1).Trim());
                return cells;
            }

            cells.Add(line.Trim());
            return cells;
        }

        private static void WriteXlsxWorkbook(string fileName, List<SheetTable> sheets)
        {
            HashSet<string> usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<string> names = new List<string>();
            foreach (SheetTable sheet in sheets)
            {
                names.Add(SanitizeSheetName(sheet.Name, usedNames));
            }

            using (FileStream stream = new FileStream(fileName, FileMode.Create, FileAccess.Write))
            using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                WriteZipEntry(archive, "[Content_Types].xml", BuildContentTypes(names.Count));
                WriteZipEntry(archive, "_rels/.rels", BuildPackageRels());
                WriteZipEntry(archive, "xl/workbook.xml", BuildWorkbookXml(names));
                WriteZipEntry(archive, "xl/_rels/workbook.xml.rels", BuildWorkbookRels(names.Count));
                WriteZipEntry(archive, "xl/styles.xml", BuildStylesXml());
                for (int i = 0; i < sheets.Count; i++)
                {
                    WriteZipEntry(archive,
                        "xl/worksheets/sheet" + (i + 1).ToString(CultureInfo.InvariantCulture) + ".xml",
                        BuildWorksheetXml(sheets[i].Rows));
                }
            }
        }

        private static void WriteZipEntry(ZipArchive archive, string path, string content)
        {
            ZipArchiveEntry entry = archive.CreateEntry(path, CompressionLevel.Optimal);
            using (Stream stream = entry.Open())
            using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(content);
            }
        }

        private static string BuildContentTypes(int sheetCount)
        {
            StringBuilder b = new StringBuilder();
            b.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            b.Append("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">");
            b.Append("<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>");
            b.Append("<Default Extension=\"xml\" ContentType=\"application/xml\"/>");
            b.Append("<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>");
            b.Append("<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>");
            for (int i = 1; i <= sheetCount; i++)
            {
                b.Append("<Override PartName=\"/xl/worksheets/sheet").Append(i)
                    .Append(".xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
            }
            b.Append("</Types>");
            return b.ToString();
        }

        private static string BuildPackageRels()
        {
            return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>"
                + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">"
                + "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>"
                + "</Relationships>";
        }

        private static string BuildWorkbookXml(List<string> sheetNames)
        {
            StringBuilder b = new StringBuilder();
            b.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            b.Append("<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" ");
            b.Append("xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>");
            for (int i = 0; i < sheetNames.Count; i++)
            {
                b.Append("<sheet name=\"");
                AppendXmlEscaped(b, sheetNames[i]);
                b.Append("\" sheetId=\"").Append(i + 1).Append("\" r:id=\"rId").Append(i + 1).Append("\"/>");
            }
            b.Append("</sheets></workbook>");
            return b.ToString();
        }

        private static string BuildWorkbookRels(int sheetCount)
        {
            StringBuilder b = new StringBuilder();
            b.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            b.Append("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
            for (int i = 1; i <= sheetCount; i++)
            {
                b.Append("<Relationship Id=\"rId").Append(i)
                    .Append("\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet")
                    .Append(i).Append(".xml\"/>");
            }
            b.Append("<Relationship Id=\"rId").Append(sheetCount + 1)
                .Append("\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>");
            b.Append("</Relationships>");
            return b.ToString();
        }

        private static string BuildStylesXml()
        {
            return "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>"
                + "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">"
                + "<fonts count=\"1\"><font><sz val=\"11\"/><name val=\"Calibri\"/><family val=\"2\"/></font></fonts>"
                + "<fills count=\"2\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill></fills>"
                + "<borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>"
                + "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>"
                + "<cellXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/></cellXfs>"
                + "<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles>"
                + "</styleSheet>";
        }

        private static string BuildWorksheetXml(List<List<string>> rows)
        {
            int columnCount = 0;
            foreach (List<string> row in rows)
            {
                if (row.Count > columnCount) columnCount = row.Count;
            }

            int[] widths = new int[columnCount];
            foreach (List<string> row in rows)
            {
                for (int c = 0; c < row.Count; c++)
                {
                    int width = DisplayWidth(row[c]);
                    if (width > widths[c]) widths[c] = width;
                }
            }

            StringBuilder b = new StringBuilder();
            b.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
            b.Append("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">");

            if (columnCount > 0)
            {
                b.Append("<cols>");
                for (int c = 0; c < columnCount; c++)
                {
                    int width = Math.Max(10, Math.Min(60, widths[c] + 2));
                    b.Append("<col min=\"").Append(c + 1).Append("\" max=\"").Append(c + 1)
                        .Append("\" width=\"").Append(width).Append("\" customWidth=\"1\"/>");
                }
                b.Append("</cols>");
            }

            b.Append("<sheetData>");
            for (int r = 0; r < rows.Count; r++)
            {
                b.Append("<row r=\"").Append(r + 1).Append("\">");
                List<string> cells = rows[r];
                for (int c = 0; c < cells.Count; c++)
                {
                    b.Append("<c r=\"").Append(ColumnName(c + 1)).Append(r + 1)
                        .Append("\" t=\"inlineStr\"><is><t xml:space=\"preserve\">");
                    AppendXmlEscaped(b, cells[c]);
                    b.Append("</t></is></c>");
                }
                b.Append("</row>");
            }
            b.Append("</sheetData></worksheet>");
            return b.ToString();
        }

        private static int DisplayWidth(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int width = 0;
            foreach (char ch in text)
            {
                width += ch > 0xFF ? 2 : 1;
            }
            return width;
        }

        private static string ColumnName(int column)
        {
            StringBuilder name = new StringBuilder();
            int value = column;
            while (value > 0)
            {
                value--;
                name.Insert(0, (char)('A' + value % 26));
                value /= 26;
            }
            return name.ToString();
        }

        private static void AppendXmlEscaped(StringBuilder builder, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            foreach (char ch in text)
            {
                switch (ch)
                {
                    case '&': builder.Append("&amp;"); break;
                    case '<': builder.Append("&lt;"); break;
                    case '>': builder.Append("&gt;"); break;
                    case '"': builder.Append("&quot;"); break;
                    case '\'': builder.Append("&apos;"); break;
                    default:
                        if (ch == '\t' || ch == '\n' || ch == '\r' || ch >= ' ')
                        {
                            builder.Append(ch);
                        }
                        else
                        {
                            builder.Append(' ');
                        }
                        break;
                }
            }
        }

        /// <summary>工作表名去掉 Excel 禁用字符、裁到 31 个字符，并保证重名时自动加序号。</summary>
        private static string SanitizeSheetName(string name, HashSet<string> usedNames)
        {
            string source = string.IsNullOrWhiteSpace(name) ? "Sheet" : name.Trim();
            StringBuilder clean = new StringBuilder();
            foreach (char ch in source)
            {
                if (ch == ':' || ch == '\\' || ch == '/' || ch == '?' || ch == '*'
                    || ch == '[' || ch == ']' || ch == '\'' || ch < ' ')
                {
                    clean.Append(' ');
                }
                else
                {
                    clean.Append(ch);
                }
            }

            string result = clean.ToString().Trim();
            if (result.Length == 0) result = "Sheet";
            if (result.Length > 31) result = result.Substring(0, 31).Trim();
            string baseName = result;
            int suffix = 2;
            while (!usedNames.Add(result))
            {
                string tail = " (" + suffix.ToString(CultureInfo.InvariantCulture) + ")";
                int keep = 31 - tail.Length;
                result = (baseName.Length > keep ? baseName.Substring(0, keep) : baseName) + tail;
                suffix++;
            }
            return result;
        }

        private void closeButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                // 下拉框展开时 Esc 只收起下拉，不关窗口
                if (autoRefreshBox != null && autoRefreshBox.IsDropDownOpen)
                {
                    autoRefreshBox.IsDropDownOpen = false;
                    e.Handled = true;
                    return;
                }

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
