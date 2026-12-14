using System.Collections.Generic;

namespace AdbMonitor.Core.Models;

public static class DisplayText
{
    public const string Unknown = "未知";
    /// <summary>
    /// 三态之一：这条通道**本轮**没回数据。界面必须紧跟一句这是旧值还是没有旧值，
    /// 光秃秃的"取不到"会让人以为设备从来没有这项。
    /// </summary>
    public const string NotThisRound = "本次未取到";
    /// <summary>
    /// 三态之二：在本机找不到可读来源。刻意不写"该平台不支持"——
    /// 零售 HarmonyOS NEXT 与非 root hdc 还没验过，说"不支持"就是替整个平台下结论。
    /// </summary>
    public const string NoReadableSource = "本机未找到可读来源";
    /// <summary>三态之三：字段/节点在，但设备回空或回占位串。</summary>
    public const string NotReported = "设备未上报";
}

/// <summary>getprop 静态信息。</summary>
public sealed class StaticInfo
{
    public string Manufacturer { get; set; } = "";
    public string Model { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string Device { get; set; } = "";
    public string Brand { get; set; } = "";
    public string Board { get; set; } = "";
    public string Hardware { get; set; } = "";
    public string BoardPlatform { get; set; } = "";
    public string SocModel { get; set; } = "";
    public string AndroidVersion { get; set; } = "";
    public string SdkVersion { get; set; } = "";
    public string BuildId { get; set; } = "";
    /// <summary>对外显示的版本号（Android android.os.Build.DISPLAY 即 ro.build.display.id /
    /// 鸿蒙 const.product.software.version），与 BuildId（ro.build.id）不是同一个值。</summary>
    public string DisplayVersion { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public string Incremental { get; set; } = "";
    /// <summary>构建时间（Android ro.build.date）。取不到留空，不显示占位串。</summary>
    public string BuildDate { get; set; } = "";
    /// <summary>构建用户/主机（ro.build.user、ro.build.host）——排查"这个包是谁在哪台机上打的"。</summary>
    public string BuildUser { get; set; } = "";
    public string BuildHost { get; set; } = "";
    /// <summary>Bootloader 版本；实测两端都是占位（Android unknown、鸿蒙 bootloader），滤掉后通常为空。</summary>
    public string Bootloader { get; set; } = "";
    /// <summary>验证启动状态（ro.boot.verifiedbootstate：green/orange/yellow/red）。</summary>
    public string VerifiedBootState { get; set; } = "";
    /// <summary>ro.debuggable 原值。空串是"没读到"，"0" 是"读到了：不可调试"，两者不能混。</summary>
    public string Debuggable { get; set; } = "";
    /// <summary>ro.adb.secure 原值："1" 需设备授权后才可调试。</summary>
    public string AdbSecure { get; set; } = "";
    /// <summary>API 次要版本（鸿蒙 const.ohos.apiminorversion，实测真值 0）；Android 无对应属性。</summary>
    public string ApiMinorVersion { get; set; } = "";
    /// <summary>API 补丁版本（鸿蒙 const.ohos.apipatchversion）；Android 无这一档。</summary>
    public string ApiPatchVersion { get; set; } = "";
    /// <summary>Ark 运行时版本（鸿蒙 const.ark.version，实测 13.0.1.0）；Android 无对等概念。</summary>
    public string ArkVersion { get; set; } = "";
    /// <summary>首次出厂时的 API 级别：鸿蒙 const.product.firstapiversion / Android ro.product.first_api_level。
    /// 7.1.2 实测没有这个属性，取不到就整行不显示。</summary>
    public string FirstApiVersion { get; set; } = "";
    public string Abi { get; set; } = "";
    public string AbiList { get; set; } = "";
    /// <summary>设备序列号（Android ro.serialno），与鸿蒙 UDID 同一用途：概览页"设备标识"。</summary>
    public string Serial { get; set; } = "";
    /// <summary>安全补丁级别（Android ro.build.version.security_patch / 鸿蒙 const.ohos.version.security_patch）。</summary>
    public string SecurityPatch { get; set; } = "";
    /// <summary>构建类型（Android ro.build.type / 鸿蒙 const.ohos.releasetype）。</summary>
    public string BuildType { get; set; } = "";
    public string Timezone { get; set; } = "";
    public string Language { get; set; } = "";
}

/// <summary>CPU 频率信息。</summary>
public sealed record CpuFreqInfo(
    int Core,
    int? CurMhz,
    int? MinMhz,
    int? MaxMhz,
    int? CpuInfoMaxMhz,
    string Governor,
    string CpuPart = "");

/// <summary>CPU 架构分类信息。</summary>
public sealed record CpuArchitectureInfo(
    string Name,
    string Generation,
    string ReleaseYear,
    string PerformancePosition);

/// <summary>散热档位。</summary>
public sealed record CoolingState(string Type, int? Cur, int? Max);

/// <summary>CPU 详情。</summary>
public sealed class CpuDetail
{
    public int CoreCount { get; set; }
    public double? TotalUsage { get; set; }
    public List<CpuCore> PerCore { get; set; } = new();
    public List<CpuFreqInfo> Freqs { get; set; } = new();
    public string ThrottleState { get; set; } = DisplayText.Unknown;
    public string ThrottleReason { get; set; } = "";
}

/// <summary>显示详情。</summary>
public sealed class DisplayDetail
{
    public int? Width { get; set; }
    public int? Height { get; set; }
    public int? DensityDpi { get; set; }
    public double? RefreshRate { get; set; }
    /// <summary>screen_brightness 原始索引，值域 0–255（不是百分比）。</summary>
    public int? Brightness { get; set; }
    /// <summary>亮度索引上限；设备未上报时为 null，由界面按默认 255 折算并标注。</summary>
    public int? BrightnessMax { get; set; }
    public bool? Awake { get; set; }
    public bool? Locked { get; set; }
}

/// <summary>GPU 详情。</summary>
public sealed class GpuDetail
{
    public string Vendor { get; set; } = "";
    public string Renderer { get; set; } = "";
    public string Version { get; set; } = "";
    public string Node { get; set; } = "";
    public string Governor { get; set; } = "";
    public int? CurMhz { get; set; }
    public int? MaxMhz { get; set; }
    public string Load { get; set; } = "";
    public double? TempC { get; set; }
}

/// <summary>存储行（df 输出）。</summary>
public sealed record StorageRow(
    string Filesystem, long TotalKb, long UsedKb, long AvailableKb,
    double UsagePercent, string Mount);

/// <summary>存储详情。</summary>
public sealed class StorageDetail
{
    public StorageRow? Data { get; set; }
    public StorageRow? Sdcard { get; set; }
    public List<StorageRow> Rows { get; set; } = new();
}

/// <summary>电池详情。</summary>
public sealed class BatteryDetail
{
    /// <summary>电芯是否在位。false 时电量/电压/温度都不报——没接电池的板子，PMIC 温度不属于"电池温度"。</summary>
    public bool? Present { get; set; }
    public int? Level { get; set; }
    public string Status { get; set; } = "";
    public string Plugged { get; set; } = "";
    public string Health { get; set; } = "";
    public int? VoltageMv { get; set; }
    public double? TemperatureC { get; set; }
    public string Technology { get; set; } = "";
}

/// <summary>网络详情。</summary>
public sealed class NetworkDetail
{
    public string AdbAddress { get; set; } = "";
    public bool? WifiOn { get; set; }
    public string Ssid { get; set; } = "";
    public string Ip { get; set; } = "";
    public string Gateway { get; set; } = "";
    public string Dns { get; set; } = "";
    public string Mac { get; set; } = "";
    /// <summary>实际承载默认路由的网卡名（wlan0 / eth0 …），取不到为空。</summary>
    public string Interface { get; set; } = "";
    /// <summary>WiFi=无线网络，以太网设备不能显示成"Wi-Fi 关"。</summary>
    public string ConnectionType { get; set; } = "";
    public string Bssid { get; set; } = "";
    public int? Rssi { get; set; }
    public int? FrequencyMHz { get; set; }
    public int? LinkSpeedMbps { get; set; }
}

/// <summary>系统详情。</summary>
public sealed class SystemDetail
{
    public string AndroidVersion { get; set; } = "";
    public string SdkVersion { get; set; } = "";
    public string BuildId { get; set; } = "";
    /// <summary>版本号（Android ro.build.display.id / 鸿蒙 const.product.software.version）。</summary>
    public string DisplayVersion { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public string Kernel { get; set; } = "";
    public string Selinux { get; set; } = "";
    public string UptimeText { get; set; } = "";
    public string Timezone { get; set; } = "";
    public string Language { get; set; } = "";
    public string DeviceTime { get; set; } = "";
    public string SecurityPatch { get; set; } = "";
    /// <summary>构建类型（Android ro.build.type / 鸿蒙 const.ohos.releasetype），两端都有才并列展示。</summary>
    public string BuildType { get; set; } = "";
}

/// <summary>硬件详情。</summary>
public sealed class HardwareDetail
{
    public string Manufacturer { get; set; } = "";
    public string Model { get; set; } = "";
    public string Product { get; set; } = "";
    public string Device { get; set; } = "";
    public string Board { get; set; } = "";
    public string Hardware { get; set; } = "";
    public string Soc { get; set; } = "";
    public string Arch { get; set; } = "";
    public string Abi { get; set; } = "";
    public string Gpu { get; set; } = "";
    public double? RamMb { get; set; }
    public double? StorageTotalGb { get; set; }
}

/// <summary>过热保护温度。</summary>
public sealed record ThermalProtection(double? TemperatureC, string Source);

/// <summary>单个应用内存占用。</summary>
public sealed record AppMemInfo(string Name, double PssMb);

/// <summary>单个进程的 CPU 占用。</summary>
public sealed record AppCpuInfo(string Name, double CpuPercent)
{
    public int ProcessId { get; init; }
}

public enum CpuProcessPercentBasis
{
    Unknown,
    WholeDevice,
    PerCore,
}

public sealed record TopCpuSample(List<AppCpuInfo> Processes, CpuProcessPercentBasis PercentBasis);

/// <summary>详情页按需读取的摄像头、麦克风与外设状态。</summary>
public sealed record CameraInfo(string Id, string Facing, string MaxResolution, string MaxFps)
{
    public string Orientation { get; init; } = "";
    public string PreviewSizes { get; init; } = "";
    public string VideoSizes { get; init; } = "";
    public string FpsRanges { get; init; } = "";
    /// <summary>动态 camera dump 明确报告的当前流值；能力信息不能代替当前值。</summary>
    public string CurrentResolution { get; init; } = "--";
    public string CurrentFps { get; init; } = "--";
    /// <summary>摄像头服务不提供编码码率时保持 --，码率应来自编码/WebRTC 统计。</summary>
    public string CurrentKbps { get; init; } = "--";
}

/// <summary>
/// 一路音量。取自 dumpsys audio 的 "Stream volumes (device: index)" 段：
/// Current 是"当前输出设备那一档"的索引，不是 (default) 档——两者可以不同（实测通话 1 vs 4）。
/// 任何一项取不到为 null，由界面显示 "--"。
/// </summary>
public sealed record VolumeInfo(
    string Stream,
    string Name,
    int? Current,
    int? Min,
    int? Max,
    bool? Muted,
    string OutputDevice);

/// <summary>audio policy 报告的单个输入或输出设备。</summary>
public sealed class AudioDeviceDetail
{
    public string Id { get; set; } = "--";
    public string Name { get; set; } = "--";
    public string Type { get; set; } = "--";
    public string TypeName { get; set; } = "未知音频设备";
    public string Address { get; set; } = "--";
    public string SampleRates { get; set; } = "--";
    public string Formats { get; set; } = "--";
    public string Channels { get; set; } = "--";
}

public sealed class PeripheralDetail
{
    public int? CameraCount { get; set; }
    public List<CameraInfo> Cameras { get; set; } = new();
    public string CameraOwner { get; set; } = "";
    public string MicrophoneMuted { get; set; } = "";
    public string RecordingClients { get; set; } = "";
    public string AudioMode { get; set; } = "";
    public string AudioInputDevice { get; set; } = "";
    public string AudioInputSampleRate { get; set; } = "";
    public string AudioInputActiveTrackSampleRate { get; set; } = "";
    public string AudioInputActiveTrackClient { get; set; } = "";
    public string AudioInputSupportedSampleRates { get; set; } = "";
    public string AudioInputFormat { get; set; } = "";
    public string AudioInputChannels { get; set; } = "";
    public string AvailableAudioInputs { get; set; } = "";
    public List<AudioDeviceDetail> AudioInputDevices { get; set; } = new();
    public string AudioOutputDevice { get; set; } = "";
    public string AudioOutputSampleRate { get; set; } = "";
    public string AudioOutputSupportedSampleRates { get; set; } = "";
    public string AudioOutputFormat { get; set; } = "";
    public string AudioOutputChannels { get; set; } = "";
    public string AvailableAudioOutputs { get; set; } = "";
    public List<AudioDeviceDetail> AudioOutputDevices { get; set; } = new();
    /// <summary>各路音量（Android dumpsys audio 的 Stream volumes 段）。鸿蒙无等价通道，列表为空。</summary>
    public List<VolumeInfo> Volumes { get; set; } = new();
    public string BluetoothState { get; set; } = "";
    public string UsbState { get; set; } = "";
    public string DisplayRotation { get; set; } = "";
}

public enum DetailChannelState
{
    Unchanged,
    Loading,
    Success,
    Failed,
    /// <summary>该平台/传输根本不提供此通道（如 HarmonyOS 无 dumpsys），与"本次读取失败"区分。</summary>
    NotSupported,
}

/// <summary>
/// 采集通道名。采集侧与界面说明行共用同一组常量，避免两边各写一套字符串对不上。
/// 一个通道背后可以有几条命令：只要本轮有任一命令没回来，整个通道算 Failed
/// （已合并进来的旧值由界面标成"以下为上次有效数据"，不敢说本轮成功）。
/// </summary>
public static class DetailChannel
{
    public const string Monitor = "monitor";
    public const string Temperature = "temperature";
    public const string CpuFreq = "cpu_freq";
    public const string Cooling = "cooling";
    public const string Gpu = "gpu";
    public const string Storage = "storage";
    public const string Network = "network";
    public const string Battery = "battery";
    public const string Display = "display";
    public const string StaticInfo = "static_info";
    public const string TopApps = "top_apps";
    public const string TopCpu = "top_cpu";
    public const string Peripherals = "peripherals";
}

/// <summary>
/// 通道健康度：本轮状态 + 最后一次真正采到的时刻（时钟文本，没成功过为 null）。
/// 低频/按需通道此前只有值没有出处，设备抖动时界面分不清是新值还是上一轮的旧值。
/// </summary>
public sealed record ChannelStatus(DetailChannelState State, string? LastSuccessTime);

/// <summary>设备详情完整快照。</summary>
public sealed class DetailSnapshot
{
    public required string Serial { get; init; }
    public required string Timestamp { get; init; }
    public bool Online { get; init; } = true;
    public StaticInfo? Static { get; init; }
    public CpuDetail? Cpu { get; init; }
    public MemoryInfo? Memory { get; init; }
    public TemperatureInfo? Temperature { get; init; }
    public List<ThermalZone> Zones { get; init; } = new();
    public DisplayDetail? Display { get; init; }
    public GpuDetail? Gpu { get; init; }
    public BatteryDetail? Battery { get; init; }
    public StorageDetail? Storage { get; init; }
    public NetworkDetail? Network { get; init; }
    public SystemDetail? System { get; init; }
    public HardwareDetail? Hardware { get; init; }
    public ThermalProtection? ThermalProtection { get; init; }
    public PeripheralDetail? Peripherals { get; init; }
    public bool PeripheralsUpdated { get; init; }
    public DetailChannelState PeripheralsState { get; init; }
    public List<AppMemInfo> TopApps { get; init; } = new();
    public bool TopAppsUpdated { get; init; }
    public DetailChannelState TopAppsState { get; init; }
    public bool TopAppsLoading { get; init; }
    public List<AppCpuInfo> TopCpuProcesses { get; init; } = new();
    public CpuProcessPercentBasis TopCpuPercentBasis { get; init; }
    public bool TopCpuProcessesUpdated { get; init; }
    public DetailChannelState TopCpuProcessesState { get; init; }
    public bool TopCpuProcessesLoading { get; init; }
    public long CompletedRefreshId { get; init; }
    /// <summary>各采集通道的健康度；键为 <see cref="DetailChannel"/> 常量。</summary>
    public IReadOnlyDictionary<string, ChannelStatus>? Channels { get; init; }
}
