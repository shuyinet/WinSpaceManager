#requires -Version 7.0
param([string]$OutputParent = '', [switch]$PortableData)

$ErrorActionPreference = 'Stop'
$workspaceRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if ([string]::IsNullOrWhiteSpace($OutputParent)) { $OutputParent = Join-Path $workspaceRoot 'artifacts' }
$OutputParent = [System.IO.Path]::GetFullPath($OutputParent)
$modeName = if ($PortableData) { 'portable-data-review' } else { 'review' }
$packageName = 'WinSpaceManager-' + $modeName + '-win-x64-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
$packageDirectory = Join-Path $OutputParent $packageName
if (Test-Path -LiteralPath $packageDirectory) { throw 'Package directory already exists' }
New-Item -ItemType Directory -Path $packageDirectory -Force | Out-Null

dotnet publish (Join-Path $workspaceRoot 'src/SysMgr.App/SysMgr.App.csproj') -c Release --no-restore -r win-x64 -o $packageDirectory -p:DebugSymbols=false -p:DebugType=None -v quiet
if ($LASTEXITCODE -ne 0) { throw "Publish failed: $LASTEXITCODE" }
$executable = Join-Path $packageDirectory 'sysmgr.exe'
if (!(Test-Path -LiteralPath $executable -PathType Leaf)) { throw 'Published executable is missing' }
$reader = [System.IO.BinaryReader]::new([System.IO.File]::OpenRead($executable))
try {
    if ($reader.ReadUInt16() -ne 0x5A4D) { throw 'Executable has no DOS header' }
    $reader.BaseStream.Position = 0x3C
    $peOffset = $reader.ReadInt32()
    $reader.BaseStream.Position = $peOffset
    if ($reader.ReadUInt32() -ne 0x00004550 -or $reader.ReadUInt16() -ne 0x8664) { throw 'Executable is not a Windows x64 PE image' }
}
finally { $reader.Dispose() }

$rules = @(Get-ChildItem -LiteralPath (Join-Path $workspaceRoot 'rules') -Filter '*.json' -File)
if ($rules.Count -eq 0) { throw 'No source rules found' }
foreach ($rule in $rules) {
    $publishedRule = Join-Path (Join-Path $packageDirectory 'rules') $rule.Name
    if (!(Test-Path -LiteralPath $publishedRule -PathType Leaf)) { throw "Missing rule: $($rule.Name)" }
    if ((Get-FileHash -LiteralPath $rule.FullName -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $publishedRule -Algorithm SHA256).Hash) { throw "Rule content mismatch: $($rule.Name)" }
    Get-Content -LiteralPath $publishedRule -Raw | ConvertFrom-Json | Out-Null
}

if ($PortableData) { '{}' | Set-Content -LiteralPath (Join-Path $packageDirectory 'sysmgr_portable.json') -Encoding utf8 }
$dataDescription = if ($PortableData) {
    'Portable data mode is enabled by sysmgr_portable.json. Configuration stays in that file; history and recovery data stay in sysmgr-data beside the executable. Keep these files when moving the application. Automatic update download is skipped.'
} else {
    'Normal mode stores configuration, history and recovery data in Windows LocalApplicationData/sysmgr. Start with --portable to keep application data beside the executable instead.'
}
@"
WinSpaceManager Windows x64 review build

Extract the complete directory and open sysmgr.exe. Administrator permission is requested by the application manifest.
Keep the rules directory beside the executable.

$dataDescription
This is an install-free review build. OS/runtime extraction and zero-residue behavior have not been verified.
This package script verifies published files and archive contents. It does not run the application or prove desktop behavior, application compatibility or cleanup/migration performance.
"@ | Set-Content -LiteralPath (Join-Path $packageDirectory 'REVIEW.txt') -Encoding utf8

$chineseDataDescription = if ($PortableData) {
    '本包已启用便携数据模式：配置保存在 sysmgr_portable.json，历史和恢复数据保存在旁边的 sysmgr-data 目录。移动软件时请一并保留这些文件。'
} else {
    '默认将配置、历史和恢复数据保存在当前用户的 LocalApplicationData/sysmgr。使用 --portable 启动可将数据放到程序旁边。'
}
@"
WinSpaceManager 便携审阅版（Windows x64）

开始使用
1. 完整解压此文件夹，运行 sysmgr.exe；程序会请求管理员权限。
2. 保留程序旁的 rules 目录。
3. 设置页可选择浏览器和开发工具缓存位置，点击保存或按 Ctrl+S；更改在下次扫描生效。
4. 设置中的排除路径也用于大文件搬家扫描；更改后请重新扫描。搬家前会再次核对排除设置。

清理与搬家
- 先扫描，查看分类、完整路径和扫描不完整提示，再选择需要处理的内容并预览确认。
- “扫描范围详情”可复制未完成检查的原因和路径样本，样本不代表全部遗漏位置；重扫失败保留旧结果时，也保留旧说明。
- 浏览器支持 Edge、Chrome、Firefox、Brave、Opera、Vivaldi；独立安装或自定义配置目录可在设置页填写实际位置。
- C 盘瘦身的大文件列表支持中文类型、英文类型和路径筛选；筛选不会取消隐藏项目的勾选，迁移会处理全部已勾选项目。
- 大文件扫描显示不完整时，可展开“查看未检查范围”复制已记录的路径样本；样本不是全部遗漏位置，目录或文件链接不会跟随扫描。
- 永久清理不保留内容备份，无法撤回；开发工具缓存清理后可能需要重新下载。
- 搬家前关闭相关软件；完成后检查文件与软件常用功能。
- 大文件搬家扫描实际系统盘，默认目标只推荐已确认不同卷的数据盘；未推荐目标时请手动选择其他卷的位置。
- 软件搬家也按实际系统卷筛选；若安装目录或其内部内容被加入排除范围，请先调整设置或取消该软件的选择。目录重叠时只选择一个范围。
- 软件搬家执行详情可复制每款软件的完整警告、执行编号与恢复编号；批量操作可能部分完成，请分别核对已完成及未完成项目。
- 分类容量和文件逻辑大小属于估算，不能直接当作最终可释放空间；安装信息无法确认、权限不足或路径变化时请查看部分扫描提示。
- Firefox 会读取 profiles.ini 和已登记的配置组数据库以补充配置目录；登记损坏或读取失败会提示扫描不完整。未自动识别所有命令行配置和自定义缓存偏好。
- Firefox 历史数据库同时包含书签，当前不会整库删除，请在 Firefox 内清理历史。
- WPS 文档自动备份可能用于恢复未保存文件，本工具只显示并保留；请在 WPS 备份中心管理。其他 WPS 缓存需明确选择并关闭相关程序。
- 预读缓存仅供按需手动选择，不参与默认清理。
- npm 诊断日志在应用日志中按需手动选择；默认检测缓存根下 _logs 的顶层 .log，独立日志目录可在设置页指定。不会递归处理该目录的子目录。
- 已明确为文件的日志、数据库或单个转储目标若变成目录，会拒绝处理，请重新扫描。
- 新扫描的文件型目标若被同路径其他文件替换，或路径变成目录联接，会保留并提示重新扫描；遇到仍打开的写入文件时也可能保留，请查看结果后关闭相关程序再重扫。
- 搬家预演如提示程序路径缺失、无法确认完整路径或任务含未解析动作，表示运行检测不完整，请先关闭相关软件并核对源目录活动；查询失败则会阻止提交。
- 历史页选中记录后可复制操作编号和完整描述；恢复返回成功但历史状态尚未确认时，请刷新记录并核对文件。
- 失败时会尝试恢复可回滚步骤。出现恢复冲突时请保留源目录、目标副本和恢复数据，按结果中的报告检查。

$chineseDataDescription

这是免安装审阅包。打包过程已检查可执行格式、规则及压缩包内容，未启动实际窗口；不代表真实应用兼容性、窗口体验或竞品性能验收完成。
"@ | Set-Content -LiteralPath (Join-Path $packageDirectory '使用说明.txt') -Encoding utf8

$files = @(Get-ChildItem -LiteralPath $packageDirectory -File -Recurse | ForEach-Object {
    [ordered]@{
        path = [System.IO.Path]::GetRelativePath($packageDirectory, $_.FullName).Replace([char]92, [char]47)
        bytes = $_.Length
        sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
})
$manifest = [ordered]@{
    builtAt = [DateTimeOffset]::Now.ToString('o')
    architecture = 'win-x64'
    portableDataMode = [bool]$PortableData
    executableBytes = (Get-Item -LiteralPath $executable).Length
    fileVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($executable).FileVersion
    sourceRulesVerified = $rules.Count
    uiLaunched = $false
    files = $files
}
$manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $packageDirectory 'package-manifest.json') -Encoding utf8
$archivePath = $packageDirectory + '.zip'
Compress-Archive -LiteralPath $packageDirectory -DestinationPath $archivePath -CompressionLevel Optimal

$archive = [System.IO.Compression.ZipFile]::OpenRead($archivePath)
try {
    foreach ($file in @(Get-ChildItem -LiteralPath $packageDirectory -File -Recurse)) {
        $relative = [System.IO.Path]::GetRelativePath($packageDirectory, $file.FullName).Replace([char]92, [char]47)
        $entryName = $packageName + '/' + $relative
        $entry = $archive.GetEntry($entryName)
        if ($null -eq $entry -or $entry.Length -ne $file.Length) { throw "Missing or incorrect archive entry: $entryName" }
        $stream = $entry.Open()
        $hash = [System.Security.Cryptography.SHA256]::Create()
        try { $actual = [BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-', '') }
        finally { $hash.Dispose(); $stream.Dispose() }
        if ($actual -ne (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash) { throw "Archive content mismatch: $entryName" }
    }
}
finally { $archive.Dispose() }

[ordered]@{
    directory = $packageDirectory
    archive = $archivePath
    executableBytes = (Get-Item -LiteralPath $executable).Length
    archiveBytes = (Get-Item -LiteralPath $archivePath).Length
    archiveSha256 = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    verifiedRules = $rules.Count
    portableDataMode = [bool]$PortableData
    archiveContentsVerified = $true
    uiLaunched = $false
} | ConvertTo-Json
