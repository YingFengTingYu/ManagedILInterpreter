# 用解释器运行 WindEngine 和 Flipside 核心

在 .NET 10 桌面宿主中执行真实的 `WindEngine.dll`、`Flipside.Game.dll` 和 [客体入口](Guest/CoreProbe.cs)。[宿主](Host/Program.cs) 先用 CLR 计算参考值，再通过 `IlSession.InvokeStatic` 解释执行同一方法。两边各自持有比赛状态，逐帧检查 `RaceSession.Checksum()`。运行前逐个核对两边的程序集字节。

## 复跑

在解释器仓库根目录使用 PowerShell 7.2 或更新版本。需要 .NET 10 运行时、兼容的 SDK、Flipside 已有的 Release 输出和匹配的本地 NuGet 缓存。默认查找相邻的 Flipside 仓库。只使用可信的输入，参考计算会在本机 CLR 上直接调用它们。

```powershell
./tests/HeadlessCore/run.ps1 -Flipside D:/repos/Flipside
```

脚本读取 `src/Flipside.Game/bin/Release/net10.0/Flipside.Game.deps.json`，按里面的包版本和目标框架，从 NuGet 缓存复制 WindEngine 和依赖，同时复制 Flipside.Game、16 个 XML 文件和双人回放输入。它只构建解释器和测试。快照留在解释器仓库的 `artifacts/headless-core`，可用 `-NuGet` 指定缓存。要固定版本，用首次运行打印的快照路径替换下面的示例路径，复跑时无需访问外部仓库。

```powershell
./tests/HeadlessCore/run.ps1 -Snapshot ./artifacts/headless-core/input -Case race -Ticks 5
```

`-Portable` 将解释器切换到 .NET Standard 2.0 版。宿主会核对实际加载的目标框架。两种模式都用 .NET 10 CLR 直接运行同一份客体作对照。下面的命令同时覆盖起跑后的比赛逻辑。

```powershell
$snapshot = './artifacts/headless-core/input'
./tests/HeadlessCore/run.ps1 -Snapshot $snapshot -Portable -Ticks 180 *> artifacts/portable-race.log
if ($LASTEXITCODE) { throw 'Replay failed. See artifacts/portable-race.log' }
./tests/HeadlessCore/summarize.ps1 -Log artifacts/portable-race.log | Format-Table
```

[汇总脚本](summarize.ps1) 要求日志中有一次成功结束的回放、连续帧号和吻合的末帧校验值。它分别统计前五帧、前 120 帧、后续帧和全程。P95 采用向上取整的序位。分配量按执行线程的累计分配字节计算，1 MB 为 100 万字节，包含随后被 GC 回收的对象。启动和加载耗时另见原始日志。

### 用相同宿主比较两版解释器

保留基线 DLL，用同一快照执行上面的 `run.ps1` 构建待测版本，然后运行[交替对照脚本](compare.ps1)。两份解释器需要使用相同的目标框架和兼容的依赖。若比较 .NET Standard 2.0，在两个脚本中都加上 `-Portable`。这里假设已经把基线 DLL 放在 `artifacts/baseline` 目录。

```powershell
$snapshot = './artifacts/headless-core/input'
./tests/HeadlessCore/run.ps1 -Snapshot $snapshot -Case race -Ticks 0
./tests/HeadlessCore/compare.ps1 -Snapshot $snapshot -Baseline ./artifacts/baseline/ManagedILInterpreter.dll -Ticks 5 -Rounds 4
```

脚本复制两份相同的宿主和入口，只替换其中一份的解释器 DLL。它打印 DLL 哈希，每轮切换启动顺序，每次使用独立进程。两个版本各自与 CLR 对照，跨版本再检查每帧校验值和指令计数。脚本会保留每次运行的日志。如果改动有意调整了计数规则，应分别调用 `run.ps1` 并核查计数差异。

`-InterpreterProject` 可选，指向带有本次修改的另一个解释器 csproj。默认使用当前检出。各用例独立打开会话，任一结果不符都会以非零状态退出。

| `-Case` | 比较内容 |
| --- | --- |
| `guards` | 只读字典、锁、含引用的值类型数组、列表、带余数除法。另检查未授予文件权限时执行读取会失败。 |
| `address`、`binary` | WindEngine 资源 ID 和二进制加载器返回的完整赛道字节。 |
| `vector` | Flipside 的定点向量归一化和旋转。 |
| `drop` | 在 Box2D 世界中模拟球落地，共 120 步。每步比较位置和速度四个分量的完整 128 位原值以及接触数，要求至少一次接触。 |
| `tracks` | 在客体内实现只提供 XML 字节的 `IResourcePackage`，经由 WindEngine 的注册、挂载、加载、释放和 Flipside 的 `TrackContent.Load`。 |
| `race` | 加载赛道，创建第 1 关双人比赛，种子 37。读取 `track1-dual.inputs`，每帧调用 `Tick` 和 `Checksum`。 |
| `all` | 默认执行以上全部用例。 |

默认回放 5 帧，仍在起跑倒计时内。可用 `-Ticks 0` 仅测初始化，或用 `-Ticks 2660` 跑长测并检查最终校验值 `239D3D68`。五帧通过只能确认开局逻辑。渲染、窗口、音频输出、原始资源归档解压、完整比赛和手机宿主均不在五帧验收范围内。测试不分发第三方 DLL 和游戏资源。

## .NET Framework 4.8 宿主

Windows 上先按上文运行一次默认的 .NET 10 测试，保留对应快照和生成的 `HeadlessGuest.dll`。下面的[旧宿主](LegacyHost/Program.cs)通过本地包使用 .NET Standard 2.0 解释器。它只把入口和游戏程序集作为字节交给解释器，按文末这份快照的已知值检查初始化和前五帧。更换输入版本时应先在现代宿主上重新获取 CLR 参考值。

```powershell
$snapshot = './artifacts/headless-core/input'
$version = '0.1.0-race.' + [DateTime]::UtcNow.Ticks
$feed = Join-Path $PWD 'artifacts/feed'
dotnet pack src/ManagedILInterpreter -c Release -p:PortablePackage=true "-p:PackageVersion=$version" -o $feed
dotnet build tests/HeadlessCore/LegacyHost -c Release "-p:CorePackageVersion=$version" "-p:RestoreAdditionalProjectSources=$feed"
& ./tests/HeadlessCore/LegacyHost/bin/Release/net48/LegacyHost.exe $snapshot ./artifacts/headless-core/runner-net10.0/HeadlessGuest.dll
```

## 执行边界

资源管理器含有通向文件系统和 Zstd 原生调用的备用分支。资源和比赛用例显式设置 `IlSessionOptions.ValidateOnDemand`，在调用时检查依赖。默认会话继续在入口之前检查静态可达方法。按需检查时，失败前执行过的代码可能已经改变客体状态，出错后应丢弃该会话。这个开关不授予文件系统权限或原生调用能力。托管 CoreLib 用例另为集合哈希种子提供随机字节。自研标准库的 XML 子集只从客体内存流读取，禁止 DTD 和外部解析器。

每次最外层调用限 1 亿条计数、2 分钟。打印的 CLR 和 IL 时间包含各自的调用边界，不含磁盘读取、构建和创建会话。单帧时间含状态校验。不同标准库的计数表示各自解释执行的工作量，不能直接当作加速倍数。

## 2026-12-12 128 位数值运算优化

使用上面的 `compare.ps1`，Windows x64，.NET 10.0.16 宿主，Release，同一份入口和文末输入。每轮对照两个版本各跑五帧，每轮交换执行顺序。八次运行的帧校验值与指令计数相同。

| 版本 | 第一轮 | 第二轮 | 第三轮 | 第四轮 | 四轮中位数 | 平均每帧分配量 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 基线 `6b03192` | 598.42 ms | 714.85 ms | 691.71 ms | 730.78 ms | 703.28 ms | 404.79 MB |
| 数值槽 `3222eb0` | 398.07 ms | 398.63 ms | 470.02 ms | 433.37 ms | 416.00 ms | 292.28 MB |

按这组开局样本，帧耗时中位数下降 40.8%，平均每帧分配量下降 27.8%。机器负载会影响耗时，只在同一轮对照中比较版本。各轮显示的都是五帧的中位数。

[WidePlan](../../src/ManagedILInterpreter/WidePlan.cs) 为包含 `Int128` 或 `UInt128` 参数的部分静态方法预先检查栈类型和跳转目标。符合条件的方法把操作数保存在调用帧的数值数组里。对于同一类型上已初始化、已验证并且有空闲调用帧的方法，可以直接传递这些数值。需要显式装箱、取局部地址或受检转换的方法继续走通用解释路径。独立循环的结果见[桌面基准](../PortableIL/README.md)。

### 数值优化后的完整回放

在相同快照上用 `3222eb0` 的 .NET 10 版运行 `-Case all -Ticks 2660`，资源、向量、落球、赛道和比赛测试全部通过。2,660 帧的校验值与同次 CLR 参考逐帧相符，每帧的校验值和指令计数也与 `4be3659` 的完整回放日志一致。两次长测时的机器负载不同，版本间的耗时对照采用上面的四轮交替测试。

| 帧号 | 末帧校验值 | CLR 平均 | 解释器平均 | 解释器中位数 | 解释器 P95 | 平均每帧分配量 |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 1–120 | `BAC49934` | 0.84 ms | 303.03 ms | 254.87 ms | 645.88 ms | 196.05 MB |
| 121–2,660 | `239D3D68` | 1.40 ms | 690.24 ms | 629.64 ms | 1,380.15 ms | 427.79 MB |
| 1–2,660 | `239D3D68` | 1.38 ms | 672.77 ms | 614.72 ms | 1,349.32 ms | 417.34 MB |

含比赛资源加载、初始化、回放和释放，解释器合计 1,791.67 秒，CLR 合计 3.68 秒。896 帧低于 500 ms，占 33.7%。第 356 帧的指令计数最高，为 33,657,909，分配量为 1,160.25 MB。仍有明显的实时性能差距。

.NET Standard 2.0 版在 .NET 10 宿主通过 `-Portable -Case all -Ticks 180`，前 180 帧的校验值和指令计数也都与完整回放一致。第 180 帧为 `85217A4B`。另在 .NET Framework 4.8 上验证了这版解释器的比赛初始化和前五帧。

## 2026-12-12 调用帧复用后的对照

Windows x64，.NET 10.0.16，Release。基线为 `f54d1cb` 中的解释器，待测版本为 `811171c`。使用相同的 .NET 10 宿主、入口和快照，交替测试四轮。表中每轮为前五帧的单帧耗时中位数，分配量为五帧的平均值。机器同时有其他开发任务。

| 版本 | 第一轮 | 第二轮 | 第三轮 | 第四轮 | 四轮中位数 | 平均每帧分配量 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| 基线 | 1,510.75 ms | 1,559.74 ms | 1,453.91 ms | 1,079.55 ms | 1,482.33 ms | 720.34 MB |
| 复用调用帧并减少临时对象 | 1,136.45 ms | 1,039.39 ms | 1,047.46 ms | 1,012.68 ms | 1,043.43 ms | 404.79 MB |

这组开局样本的耗时下降 29.6%，平均分配量下降 43.8%。两版的逐帧校验值和指令计数一致。新版本另在 .NET 10 和 .NET Standard 2.0 两种实现上分别通过了 `all -Ticks 180`，每帧结果和指令计数均与下方完整回放的对应记录相同，第 180 帧为 `85217A4B`。两次 180 帧验证有并行负载，仅用于核对正确性。

## 2026-12-12 调用帧优化前的完整回放

在 Windows x64 的 .NET 10.0.16 宿主上，用 Release 版解释器 `4be3659` 和文末快照运行 `-Case race -Ticks 2660`。2,660 帧的校验值逐帧与 CLR 相同，结束值也匹配固定参考值 `239D3D68`。第 166 帧经过了轮胎受力逻辑用到的列表初始化，覆盖 `CollectionsMarshal.SetCount` 和 `AsSpan` 写入。

| 帧号 | 末帧校验值 | CLR 平均 | 解释器平均 | 解释器中位数 | 解释器 P95 | 平均每帧分配量 |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| 1–120 | `BAC49934` | 0.98 ms | 609.71 ms | 431.29 ms | 1,552.03 ms | 487.84 MB |
| 121–2,660 | `239D3D68` | 1.75 ms | 1,831.45 ms | 1,563.03 ms | 3,827.77 ms | 1,049.45 MB |
| 1–2,660 | `239D3D68` | 1.71 ms | 1,776.33 ms | 1,522.20 ms | 3,806.72 ms | 1,024.11 MB |

含加载、初始化和释放，解释器合计 4,729.16 秒，CLR 对照合计 4.62 秒。只有 174 帧的解释器耗时低于 500 ms。最大单帧计数为第 356 帧的 33,657,909，未放宽执行预算。长测与部分构建和其他测试并行，耗时受机器负载影响。回放只覆盖这一份赛道、种子和输入。

## 2026-12-12 自研标准库的性能变化

Windows x64，.NET 10.0.16 宿主，Release。使用同一份入口和游戏快照，对比 `622cc1c` 的解释器与 `4be3659` 的两种目标框架。基线从提交单独构建，将同一宿主输出目录复制一份后替换其中的解释器 DLL。每种配置跑三次 `all`，每次启动独立进程，每轮轮换三种配置的先后顺序。测试时机器还在执行长回放和其他开发任务。

| 指标 | 优化前 .NET 10 | 优化后 .NET 10 | 优化后 .NET Standard 2.0 |
| --- | ---: | ---: | ---: |
| 120 步落球，中位数 | 19.67 秒 | 5.05 秒 | 5.42 秒 |
| 初始化及初始校验，中位数 | 16.37 秒 | 5.18 秒 | 5.07 秒 |
| 前五帧，每轮帧耗时中位数的中位数 | 8.49 秒 | 1.54 秒 | 1.62 秒 |
| 三轮帧耗时中位数范围 | 8.48–9.65 秒 | 1.53–1.58 秒 | 1.58–2.79 秒 |
| 前五帧平均每帧分配量，三轮中位数 | 7,329.69 MB | 720.34 MB | 727.75 MB |

九次运行的逐帧校验值和指令计数相同。按这组开局样本，.NET 10 版耗时缩短约 82%（约 5.5 倍加速），分配量减少约 90%。主要改动是缓存固定程序集里的常见 128 位运算和直接调用、减少参数复制、延迟为单字段结构体分配字段字典。调用深度和指令预算继续生效。每帧仍有大量装箱和调用帧分配，当前适合离线验证，尚不适合实时比赛。

同一份 .NET Standard 2.0 实现还在 .NET 10 宿主通过了 180 帧回放，末帧为 `85217A4B`。在 .NET Framework 4.8 宿主中，初始化和前五帧也都与记录的 CLR 校验值相符。WP7 只验证了[整数规则子集](../PortableIL/README.md)的构建、IL 校验和桌面对照。

## 2026-12-12 优化前的两套标准库对照

Windows x64，.NET 10 宿主，Release，WindEngine 0.1.0-dev.70 和同一份 Flipside.Game。两版均带运行这套用例所需的兼容性修改。自研版在 `main` 的独立源码副本上测试。表内记录较早的一次顺序复跑，机器负载与上表不同。只在同一张表内比较，五帧样本只用于定位差距。

| 项目 | 自研标准库（基于 101203b） | 托管 CoreLib（基于 253a9ae） |
| --- | ---: | ---: |
| 120 步落球 | 12.30 秒 | 20.15 秒 |
| 比赛初始化及初始校验 | 11.53 秒 | 19.46 秒 |
| 每帧含校验，中位数 | 4.51 秒 | 7.91 秒 |
| 加载、初始化、5 帧和释放合计 | 34.95 秒 | 59.14 秒 |
| 同次 CLR 对照合计 | 44.68 毫秒 | 42.84 毫秒 |

初始状态为 `4B250B1B`，前五帧依次为 `95FC9112`、`341C7D62`、`B60BBE2D`、`F279DA4D`、`4142734A`。两边均与直接运行一致。前五帧每位玩家输入均为 2。第 4 帧覆盖了含引用元组的列表移除操作。

本次输入的 SHA-256 如下。

```text
WindEngine.dll     2E14746F0F30F049AB914A4A4DEAA9DFA6DD4CA7FCB6B6798FC248AFEAAC6B2D
Flipside.Game.dll  DCE7DAF7C52A227DC91F13FEC5FFBB76F9232A46088D91F854A37F5621CCFFA7
track1-dual.inputs 553434CE6055B8DDC3F305B44EE7BCAF399A9E76964D0157012BB39D0A131B12
```
