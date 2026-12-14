using System;
using System.Collections.Generic;

namespace AdbMonitor.Core.Adb;

/// <summary>设备传输协议类型：Android 使用 ADB，HarmonyOS NEXT 使用 HDC。</summary>
public enum DeviceTransportKind
{
    Adb = 0,
    Hdc = 1,
}

/// <summary>
/// 统一的设备发现记录（与具体协议解耦）。
/// NativeId 为该协议下的原生设备标识：ADB 为 serial，HDC 为 target。
/// </summary>
public sealed record TransportDeviceRecord(
    string NativeId,
    AdbState State,
    string Model = "",
    string Product = "",
    string TransportId = "");

/// <summary>
/// 统一设备传输接口。ADB 与 HDC 各自实现，采集服务只依赖该接口，
/// 不直接调用 adb.exe / hdc.exe。
/// </summary>
public interface IDeviceTransport
{
    DeviceTransportKind Kind { get; }

    /// <summary>可执行文件是否存在、版本命令是否可运行（不抛异常）。</summary>
    bool CheckAvailable();

    /// <summary>发现当前在线设备；协议本身不可用时抛对应异常。</summary>
    IReadOnlyList<TransportDeviceRecord> ListDevices();

    /// <summary>在指定设备上执行 shell 命令并返回标准输出。</summary>
    string Shell(string nativeId, string command, int? timeout = null);

    /// <summary>通过网络地址连接设备（adb connect / hdc tconn）。</summary>
    string Connect(string address, int timeout = 10);

    /// <summary>重启底层调试服务，用于自动恢复（失败不向上抛）。</summary>
    void RestartServer();
}

/// <summary>
/// 设备全局唯一键规则。
/// 为完整保留既有 Android 行为（裸 serial、历史库、UI、单元测试），
/// ADB 设备的键就是原生 serial（不加前缀）；
/// HDC 设备统一加 "hdc:" 命名空间前缀，避免与 ADB 同 ID 串数据。
/// </summary>
public static class DeviceKeys
{
    public const string HdcPrefix = "hdc:";

    public static bool IsHdc(string? keyOrSerial)
        => !string.IsNullOrEmpty(keyOrSerial)
           && keyOrSerial.StartsWith(HdcPrefix, StringComparison.Ordinal);

    public static string ForHdc(string nativeId) => HdcPrefix + nativeId;

    /// <summary>从全局键解析出该协议下的原生设备 ID。</summary>
    public static string ToNativeId(string keyOrSerial)
        => IsHdc(keyOrSerial) ? keyOrSerial![HdcPrefix.Length..] : keyOrSerial;

    /// <summary>根据全局键判断传输协议。</summary>
    public static DeviceTransportKind KindOf(string? keyOrSerial)
        => IsHdc(keyOrSerial) ? DeviceTransportKind.Hdc : DeviceTransportKind.Adb;
}
