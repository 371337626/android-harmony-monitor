# 本地数据与隐私

## 应用保存哪些数据

| Windows 默认位置 | 用途和可能包含的信息 |
| --- | --- |
| `%USERPROFILE%\.adb_monitor\settings.json` | 工具路径、已知 HDC 网络目标、主题、采样间隔和告警阈值 |
| `%USERPROFILE%\.adb_monitor\history.db` | 启用历史记录后，按设备标识和时间保存 CPU、内存、温度、电量和屏幕状态等采样值 |
| `%TEMP%\adbmon_hdc_sync.log` | HDC 设备同步记录，可能包含设备标识和网络地址 |
| `%TEMP%\adb-monitor-crash.log` | 异常信息和调用栈，可能包含本机路径 |

HDC 会保存已知网络目标，供应用重启后重新连接。历史记录默认关闭，可在「设置 → 历史」调整采样间隔和每台设备的最大记录数。诊断日志使用 256 KiB 的轮换阈值，超过阈值后只保留最近一段内容。

设备详情还可能显示序列号、UDID、SSID、MAC 和 IP 地址。分享截图、日志或命令输出前，请遮挡这些值及本机用户名。提交复现示例时，可以用 `DEMO_USB_DEVICE_01` 和 `192.0.2.10` 代替真实标识与地址。

## 哪些文件留在本地

- `tests/`、`artifacts/` 和 `_p0_backup_*/` 可能包含设备样本、原始诊断输出和旧源码。
- `validation.md`、`_audio_track_test_result.txt`、`.last_audit_dir` 和 `.last_backup_dir` 用于本地验证或记录工作目录。
- `bin/`、`obj/`、`dist/mybuild/` 及发布二进制文件由构建生成。仓库保留 `dist/` 下的构建和清理脚本。

这些路径由 [`.gitignore`](../.gitignore) 排除。忽略规则无法清除已跟踪文件中的敏感内容。提交前可用 `git diff --cached --name-only` 核对范围，再用 `git diff --cached` 检查源码、注释和示例中的具体值。
