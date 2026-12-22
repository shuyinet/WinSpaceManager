# WinSpaceManager

Windows 磁盘空间与应用管理工具，基于 C#、.NET 8 和 WPF。

## 功能

- 垃圾扫描与清理、C 盘空间分析
- 软件扫描、分类、排序与卸载
- 软件与大文件迁移、目录联接
- 启动项管理、残留扫描、文件粉碎
- 磁盘可视化、截图、操作历史与回滚

垃圾扫描遇到无法读取或未检查的目标时，可展开“扫描范围详情”复制已记录的原因和路径样本；样本不代表全部遗漏位置。该说明独立于清理执行详情，重新扫描失败并保留旧结果时也保留对应说明，完整重扫成功后更新。

## 构建

需要 Windows、.NET 8 SDK，以及 NuGet 网络访问。

```powershell
dotnet restore sysmgr.sln
dotnet build sysmgr.sln -c Release
dotnet test sysmgr.sln -c Release
```

入口项目：`src/SysMgr.App`。程序需要管理员权限。

生成 Windows x64 自包含评审包（需要 PowerShell 7）：

```powershell
pwsh -File scripts/build_review_package.ps1
# 生成随程序保存数据的评审包：
pwsh -File scripts/build_review_package.ps1 -PortableData
```

脚本在 `artifacts/` 下新建目录和 ZIP，核对可执行文件架构、随包规则及压缩包内逐文件摘要，不会启动程序。解压后保留 `rules/` 与 `sysmgr.exe` 同级。

默认模式的配置、历史及恢复记录保存在 Windows 本地应用数据目录的 `sysmgr` 子目录。使用 `--portable` 启动，或在 exe 同目录保留 `sysmgr_portable.json`，可启用便携数据模式：配置保存在该 JSON 文件，历史及恢复记录保存在同级 `sysmgr-data/`，并跳过自动更新下载。目录必须可写；迁移程序时同时保留配置和数据目录。当前用户会话内普通和便携模式共用实例保护，不能并行清理。运行时自解压与操作系统痕迹尚未验证，不能据此声称零残留。

## 项目状态

项目正在开发中，已完成自动回归与 Release 自包含构建，证据及限制见 [可靠性验证记录](docs/reliability-validation.md)。真实应用兼容性、桌面体验和部分功能仍需继续验证。外部卸载程序的操作和文件粉碎无法保证恢复。

需求与设计说明见 `docs/`。内部项目名暂保留 SysMgr。
