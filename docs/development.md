# 开发说明

## 解决方案

`AdbMonitor.sln` 包含三个 .NET 8 项目。

- `AdbMonitor.Core`：设备协议、命令参数、指标模型、原始文本解析和通用诊断功能。
- `AdbMonitor.Services`：设备管理、ADB/HDC 命令分派、监控任务、健康评估、设置与 SQLite 历史写入。
- `AdbMonitor.App`：WPF 窗口、主题和视图模型。

应用采用 MVVM。`ServicesHost` 负责创建服务。`DeviceManager` 维护设备列表和连接状态，`MonitorService` 采集实时指标，`DetailService` 负责设备详情。排查某一平台的数据缺失时，可以先检查对应的 ADB 或 HDC 输出，再看 Core 层的解析结果和 App 层的字段绑定。

## 环境与常用命令

在安装了 .NET 8 SDK 的 Windows 上，从仓库根目录运行以下命令。首次还原需要从 NuGet 获取依赖。编译应用无需连接设备。

```powershell
dotnet restore AdbMonitor.sln
dotnet build AdbMonitor.sln -c Release --no-restore
dotnet run --project src/AdbMonitor.App/AdbMonitor.App.csproj -c Release --no-build
```

## 验证

公开解决方案只包含应用和组件。`tests/` 中的本地用例依赖设备样本，未纳入版本控制。仅克隆仓库时，可通过 Release 构建检查项目引用和编译结果。具备已授权的设备时，还可以手动验证以下流程。

1. 分别确认 `adb devices -l` 或 `hdc list targets` 能列出设备，核对「设备管理」里的平台和连接状态。
2. 选择设备并点击「加入监控」，检查「实时监控」中有设备卡片，且设备支持的指标随采样周期更新。
3. 开启「记录历史」，等待至少两个历史采样周期，检查对应设备的历史曲线。验证完毕后恢复原设置。

## 发布

```powershell
dotnet publish src/AdbMonitor.App/AdbMonitor.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist/mybuild
```

上述命令和根目录的 `release_start.bat` 将自包含程序输出到 `dist/mybuild/`。也可运行 `dist/build-release.bat` 生成压缩的单文件程序，脚本将项目版本和日期写入文件名，遇到重名会自动编号。发布包不包含 ADB 或 HDC。

`dist/clean-workspace.bat` 默认只列出可清理的目录。使用 `/run` 前请先核对清单。

## 贡献与兼容性

- 设备间的输出差异优先在 Core 层的传输适配器、采集器或解析器中处理。
- 设备输出和日志可能含有标识信息。示例使用虚构设备名和文档专用 IP 地址，详见[数据处理说明](data-handling.md)。
- ADB/HDC 命令及其结果取决于设备型号、系统和 SDK 版本、调试授权、网络情况以及厂商访问权限。对设备未返回的指标，应显示为不可用，避免将缺失值当作零。
