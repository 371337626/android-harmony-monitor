namespace AdbMonitor.Core.Models;

/// <summary>采集 Worker 状态。</summary>
public enum CollectorState
{
    Running,
    Stopped,
    Error,
}

/// <summary>固定信息缓存状态机。</summary>
public enum StaticInfoState
{
    None,      // 刚发现，尚未采集
    Loading,   // 正在后台采集
    Ready,     // 缓存完成，所有页面只读这里
    Failed,    // 采集失败
}

/// <summary>全项目唯一三档状态 + 两种数据/连接状态。</summary>
public enum StatusLevel
{
    Normal,
    Warning,
    Critical,
    Unknown,   // 无有效数据，不参与正常/注意/告警统计
    Offline,   // 设备离线，不参与统计
}
