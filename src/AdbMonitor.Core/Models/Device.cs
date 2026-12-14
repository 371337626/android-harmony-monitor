using System;
using System.Collections.Generic;
using AdbMonitor.Core.Adb;

namespace AdbMonitor.Core.Models;

/// <summary>固定信息缓存（由 StaticInfoService 一次性采集写入）。</summary>
public sealed class DeviceStaticCache
{
    public bool Fetched { get; set; }
    public StaticInfo? Static { get; set; }
    public SystemDetail? System { get; set; }
    public ThermalProtection? ThermalProtection { get; set; }
    public string CpuModel { get; set; } = "";
    public int CpuCoreCount { get; set; }
    public double? TotalMemoryMb { get; set; }
    public double? TotalStorageGb { get; set; }
    public double? StorageUsedGb { get; set; }
    /// <summary>整块物理盘的容量（GB 十进制，来自 /sys/block/&lt;disk&gt;/size）。与 /data 分区容量是两回事。</summary>
    public double? DiskCapacityGb { get; set; }
    /// <summary>鸿蒙设备稳定标识（bm get --udid）；换 IP 也不变，当前仅作展示与排障依据。</summary>
    public string Udid { get; set; } = "";
}

/// <summary>设备运行态模型（对应 models/device.py Device）。</summary>
public sealed class Device
{
    public required string Serial { get; init; }
    public string Model { get; set; } = "";
    public string Manufacturer { get; set; } = "";
    public string AndroidVersion { get; set; } = "";
    public string SdkVersion { get; set; } = "";
    public string CpuAbi { get; set; } = "";
    public string Hardware { get; set; } = "";
    public string BoardPlatform { get; set; } = "";

    // ---------- 多传输（ADB / HDC）支持 ----------
    // Serial 同时承担全局唯一键：ADB 设备为原生 serial（保持历史兼容），
    // HarmonyOS HDC 设备为 "hdc:" + target（见 DeviceKeys）。
    /// <summary>传输协议；默认 ADB，保证既有 Android 设备/测试行为不变。</summary>
    public DeviceTransportKind Transport { get; set; } = DeviceTransportKind.Adb;
    /// <summary>该协议下的原生设备 ID（ADB=serial，HDC=target）；为空时回退 Serial。</summary>
    public string NativeDeviceId { get; set; } = "";
    /// <summary>平台名称（Android / HarmonyOS）；为空时按 Transport 推断。</summary>
    public string PlatformName { get; set; } = "";
    /// <summary>HarmonyOS 系统版本（Android 仍使用 AndroidVersion）。</summary>
    public string OsVersion { get; set; } = "";

    /// <summary>全局唯一键（当前等于 Serial，语义化暴露给采集/历史/UI）。</summary>
    public string DeviceKey => Serial;

    /// <summary>是否为 HarmonyOS（HDC）设备。</summary>
    public bool IsHarmony => Transport == DeviceTransportKind.Hdc;

    /// <summary>下发 shell 时使用的原生设备标识。</summary>
    public string ShellTarget =>
        Transport == DeviceTransportKind.Hdc
            ? (string.IsNullOrEmpty(NativeDeviceId) ? DeviceKeys.ToNativeId(Serial) : NativeDeviceId)
            : Serial;

    /// <summary>平台显示名。</summary>
    public string PlatformLabel =>
        !string.IsNullOrEmpty(PlatformName)
            ? PlatformName
            : (Transport == DeviceTransportKind.Hdc ? "HarmonyOS" : "Android");

    /// <summary>系统版本显示值（HarmonyOS 取 OsVersion，Android 取 AndroidVersion）。</summary>
    public string SystemVersion =>
        Transport == DeviceTransportKind.Hdc ? OsVersion : AndroidVersion;

    // adb_state：ADB/HDC 实际连接状态（沿用枚举名，对两类协议通用）
    public AdbState AdbState { get; set; } = AdbState.Unknown;
    // monitor_enabled：用户是否要求监控（掉线不自动清零）
    public bool MonitorEnabled { get; set; }
    // collector_state：采集 Worker 当前运行状态
    public CollectorState CollectorState { get; set; } = CollectorState.Stopped;

    public double LastSeen { get; set; }
    public string LastError { get; set; } = "";
    public DeviceStaticCache StaticCache { get; } = new();

    // 固定信息缓存状态机
    public StaticInfoState StaticInfoState { get; set; } = StaticInfoState.None;
    public string StaticInfoError { get; set; } = "";
    public double StaticInfoUpdatedAt { get; set; }
    private readonly object _lock = new();

    /// <summary>后台采集完成后统一写入；UI 只读，不得单独查询 ADB。</summary>
    public void SetStaticInfo(StaticInfoState? state = null, string? error = null,
        double? updatedAt = null, DeviceStaticCache? fields = null)
    {
        lock (_lock)
        {
            if (state != null) StaticInfoState = state.Value;
            if (error != null) StaticInfoError = error;
            if (updatedAt != null) StaticInfoUpdatedAt = updatedAt.Value;
            if (fields != null)
            {
                if (fields.Static != null) StaticCache.Static = fields.Static;
                if (fields.System != null) StaticCache.System = fields.System;
                if (fields.ThermalProtection != null) StaticCache.ThermalProtection = fields.ThermalProtection;
                if (!string.IsNullOrEmpty(fields.CpuModel)) StaticCache.CpuModel = fields.CpuModel;
                if (fields.CpuCoreCount > 0) StaticCache.CpuCoreCount = fields.CpuCoreCount;
                if (fields.TotalMemoryMb != null) StaticCache.TotalMemoryMb = fields.TotalMemoryMb;
                if (fields.TotalStorageGb != null) StaticCache.TotalStorageGb = fields.TotalStorageGb;
                if (fields.StorageUsedGb != null) StaticCache.StorageUsedGb = fields.StorageUsedGb;
                if (fields.DiskCapacityGb != null) StaticCache.DiskCapacityGb = fields.DiskCapacityGb;
                if (!string.IsNullOrEmpty(fields.Udid)) StaticCache.Udid = fields.Udid;
            }
            if (StaticInfoState == StaticInfoState.Ready)
                StaticCache.Fetched = true;
        }
    }

    public DeviceStaticCache GetStaticInfo()
    {
        lock (_lock) return StaticCache;
    }

    public bool HasStaticInfo()
    {
        lock (_lock)
            return StaticInfoState == StaticInfoState.Ready && StaticCache.Fetched;
    }
}
