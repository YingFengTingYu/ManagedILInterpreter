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

## 2026-12-12 优化前的桌面对照

Windows x64，.NET 10 宿主，Release，WindEngine 0.1.0-dev.70 和同一份 Flipside.Game。两版均带运行这套用例所需的兼容性修改。自研版在 `main` 的独立源码副本上测试。表内记录一次顺序复跑，机器上还有其他开发任务。五帧样本只用于定位差距。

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
