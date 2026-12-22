# 可重复验证工具

在仓库根目录构建：

```powershell
dotnet build scripts/ScanBenchmark/ScanBenchmark.csproj -c Release
```

固定 5,000 文件扫描（创建独立临时样本并自动清理）：

```powershell
dotnet scripts/ScanBenchmark/bin/Release/net8.0-windows/ScanBenchmark.dll 5000
```

共享目录体积计量可使用 `5000 --folder-size`，可叠加 `--flat`；该模式只校验逻辑总字节及计量完整性，不报告检测文件数量、首项或取消延迟。

跨卷文件迁移和恢复：提供已存在的目标父目录，以及可选的来源父目录。两者必须位于不同卷；只处理本次生成的独立样本。

```powershell
dotnet scripts/ScanBenchmark/bin/Release/net8.0-windows/ScanBenchmark.dll --cross-volume <目标父目录> <来源父目录>
```

分进程中断恢复：准备目录必须不存在。第一条命令在搬完文件、提交之前直接退出，非零退出属于预期；第二条由新进程读取快照恢复。该模式保留样本和快照供检查，不自动删除。

```powershell
dotnet scripts/ScanBenchmark/bin/Release/net8.0-windows/ScanBenchmark.dll --recovery-prepare <新的样本目录>
dotnet scripts/ScanBenchmark/bin/Release/net8.0-windows/ScanBenchmark.dll --recovery-resume <同一样本目录>
```

结果记录位于 `docs/benchmarks/`。小样本、系统缓存、不同卷和不同机器的结果不能直接用于宣称竞品倍数；这些工具也没有覆盖断电、任意复制时点崩溃及真实软件迁移。

搬家 I/O 分阶段量测（默认 64 MiB 主文件、1 MiB NTFS 备用数据流，三轮）：

```powershell
dotnet scripts/ScanBenchmark/bin/Release/net8.0-windows/ScanBenchmark.dll --migration-io 64
```

主文件允许 8–1024 MiB。每轮先测带校验的复制，再测带删源前复查的搬家和快照恢复，并核对主内容及备用数据流。记录阶段间隔、执行耗时、快照耗时、恢复耗时和进程范围托管分配；样本结束后校验清理路径并移除临时目录。系统缓存不清除，固定先复制后搬家，因此两个模式不能直接视为单一改动前后的差值；不包括真实 UI、峰值内存、物理磁盘计数、跨卷或竞品。原始基线、大文件流缓冲及最终池化分块方案记录为 migration-io-64mib*.json。

单目录多文件样本可在文件数后追加 `--flat`，例如 `5000 --flat`。该样本用于观察目录枚举的分配量；逐项枚举的前后记录见 `scan-flat-5000-before.json` 与 `scan-flat-5000-after.json`，当前耗时没有稳定改善。

追加 `--cslim` 使用 C 盘瘦身的流式扫描入口，例如 `5000 --flat --cslim`。除总耗时和托管分配量外，还记录首项返回时间，以及收到首项后取消到观察到取消的耗时；不代表取消正在阻塞的文件系统调用所需时间，也不测实际 UI 或进程峰值内存。

只读检查真实计划任务查询，输出数量和耗时，不修改任务：

```powershell
dotnet scripts/ScanBenchmark/bin/Release/net8.0-windows/ScanBenchmark.dll --task-query
```

复制中途退出验证（使用新的、尚不存在的样本目录）：

```powershell
dotnet scripts/ScanBenchmark/bin/Release/net8.0-windows/ScanBenchmark.dll --recovery-prepare-midcopy <新的样本目录>
dotnet scripts/ScanBenchmark/bin/Release/net8.0-windows/ScanBenchmark.dll --recovery-resume <同一样本目录>
```

第一条命令在原生复制回调确认部分数据已传输后退出；第二条验证源内容、未提交快照以及记录的暂存文件清理。此模式保留样本和证据供检查，仍不覆盖断电或任意时点的强制终止。

独立进程快照竞争验证：

```powershell
dotnet scripts/ScanBenchmark/bin/Release/net8.0-windows/ScanBenchmark.dll --snapshot-contention
```

自动创建独立临时样本，启动两个进程并控制重叠时段，验证竞争者被拒绝、持锁者完成、锁释放及快照逐字节恢复。结束后清理本次样本；不覆盖断电和外部路径替换。

实例锁的跨进程及异常退出验证：

```powershell
dotnet scripts/ScanBenchmark/bin/Release/net8.0-windows/ScanBenchmark.dll --instance-lease
```

启动本探针自己的控制台子进程持锁，验证重复持有被拒绝及持有者编号可读，然后仅强制结束该子进程并验证锁释放、重新获取。全部文件位于独立临时样本中，结束后自动清理；不验证正式应用窗口激活或断电。

当前用户会话实例锁的跨进程验证：

    dotnet scripts/ScanBenchmark/bin/Release/net8.0-windows/ScanBenchmark.dll --session-lease

使用生产会话锁与数据目录锁类型，启动独立控制台持有者和竞争者，验证不同数据目录也不能绕过会话锁、被拒绝进程不创建数据目录、正常释放与强制退出后均能重新获取。强制退出时保留观察句柄，覆盖异常持有者退出后的恢复。仅结束本探针启动的进程，临时文件在验证所有权路径后清理；不启动正式窗口，不验证窗口激活或跨用户/会话。
