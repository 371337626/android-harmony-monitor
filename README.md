# Android / HarmonyOS Monitor

在 Windows 上同时监控多台 Android 和 HarmonyOS 设备。在同一窗口比较各台设备的 CPU、内存、温度和电量，也可以打开单台设备的详情与历史曲线。应用使用 WPF 和 .NET 8，通过 ADB 或 HDC 读取设备信息。

## 功能

- **设备管理**　自动列出调试工具已识别的设备，也可以按平台和地址连接网络设备。
- **实时监控**　通过设备卡片查看资源占用、电池、屏幕状态和温度，按自定义阈值显示健康告警。
- **设备详情**　查看系统版本、处理器、显示、图形、网络和外设等信息。实际可读字段取决于系统版本、硬件和调试权限。
- **历史曲线**　可选用本机 SQLite 数据库保存采样记录，按设备查看变化趋势。

## 系统要求

从源码运行需要 Windows 和 .NET 8 SDK。按要连接的设备安装对应工具，并在设备端开启调试、完成授权。只使用一种平台时，只需配置对应工具。

| 设备 | 工具 | 在终端检查设备是否可见 |
| --- | --- | --- |
| Android | Android SDK Platform-Tools 中的 `adb.exe` | `adb devices -l` |
| 支持 HDC 的 HarmonyOS / OpenHarmony 设备 | DevEco Studio 或 SDK 中的 `hdc.exe` | `hdc list targets` |

如果工具不在 `PATH` 中，可在应用设置里指定可执行文件的完整路径。运行表中的命令时也需要使用对应路径。

## 开始使用

在 PowerShell 中克隆仓库、还原依赖并启动应用。

```powershell
git clone https://github.com/371337626/android-harmony-monitor.git
Set-Location android-harmony-monitor
dotnet restore AdbMonitor.sln
dotnet build AdbMonitor.sln -c Release --no-restore
dotnet run --project src/AdbMonitor.App/AdbMonitor.App.csproj -c Release --no-build
```

如需生成独立的 Windows x64 可执行文件，参见[发布说明](docs/development.md#发布)。

## 连接设备

1. 打开「设备管理」。使用 USB 时，连接设备并在设备端确认授权。使用网络时，点击「连接设备」，选择 Android 或 HarmonyOS，填写设备的 IP 和调试端口，再点击「连接」。端口以设备当前显示为准。需要配对的设备请先使用对应调试工具完成配对。
2. 选中在线设备，点击「加入监控」，切换到「实时监控」查看卡片。新连接的设备需要手动加入监控。
3. 如需保留曲线，在「设置 → 历史」中打开「记录历史」。该选项默认关闭，开启后默认每 5 秒采样一次，每台设备最多保留 1,000 条记录。

设备未出现时，先用上表的命令检查工具能否识别它，再核对应用中的工具路径和「启用 HarmonyOS(HDC) 扫描」开关。也可以通过 `ADB_PATH` 或 `HDC_PATH` 指定工具。未找到 HDC 时，应用会跳过 HarmonyOS 扫描，Android 设备仍可通过 ADB 连接。

## 数据和隐私

设置和历史数据保存在 `%USERPROFILE%\.adb_monitor\`，诊断及崩溃日志写入 `%TEMP%`。设备详情和日志可能包含设备标识、网络地址或 Wi-Fi 信息。分享截图或日志前，请先遮挡这些内容。具体文件和字段见[数据处理说明](docs/data-handling.md)。

## 项目结构

```text
src/AdbMonitor.App/       Windows WPF 界面和视图模型
src/AdbMonitor.Services/  设备发现、实时采集、监控和历史存储
src/AdbMonitor.Core/      ADB/HDC 传输、指标模型和数据解析
dist/                     发布及清理脚本（生成产物不纳入版本控制）
```

构建、测试范围和打包命令见[开发说明](docs/development.md)。
