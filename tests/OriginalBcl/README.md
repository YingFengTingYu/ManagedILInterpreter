# 原版 BCL 执行与回归

本分支的公共 `IlSession.Load`、`Inspect` 和 `Replace` 共用嵌入的实现程序集。迁移仍在进行。发布前的验收范围包括本页列出的仓库回归，文末记录了本机运行结果。

## 固定输入

| 输入 | 用途 |
| --- | --- |
| [RuntimePack.props](../../src/ManagedILInterpreter/Framework/RuntimePack.props) | 固定 Microsoft.NETCore.App.Runtime.win-x64 **11.0.0** 的 NuGet ID、版本、包内路径和整包 SHA-256。 |
| [Manifest.tsv](../../src/ManagedILInterpreter/Framework/Manifest.tsv) | 首行记录下载地址。181 行逐项列出实现程序集完整身份、原始 PE 的 SHA-256 和可接受的旧身份。10 的身份来自 10.0.15 包的元数据。 |
| [DependencyReferences.txt](../../src/ManagedILInterpreter/Framework/DependencyReferences.txt) | net10.0 Shop 的 IronPython、DLR 及其私有依赖实际引用的旧框架身份。清单逐条验证公钥标记，只选择当前包的同名实现。 |
| [Frozen10](Frozen10) | Guest.dll 和 Arithmetic.dll 取自迁移前独立 Smoke 运行的 guest-bin。Probes.dll 是本轮编译一次后冻结的补充用例。验收脚本只校验和读取这三个文件。 |
| [Guest](Guest)、[Arithmetic](Arithmetic)、[Probes](Probes) | 用 .NET 11 SDK 独立编译 net11.0 二进制。Smoke 的两个项目复用仓库现有源码。 |

整包摘要为 `1ACB5DA59CD994D3D50C9C52A9701BC8342948A1D8E4165F49BEDF267C286B36`。构建时从原始 nupkg 提取并核对整套 DLL，保留 PE 的元数据、IL、资源和 RVA 数据。NuGet 产物包含微软许可证及第三方声明。解释器按需校验并缓存只读映像，每次会话单独创建 Cecil 定义、静态字段、类型描述符和调度状态。程序启动不需要安装该版本的共享运行时。构建和独立编译 net11.0 guest 需要 .NET 11 SDK。[微软实现包](https://www.nuget.org/packages/Microsoft.NETCore.App.Runtime.win-x64/11.0.0)

## 执行与授权

程序集解析先验证完整身份，再解析转发链并选择实际定义。应用依赖遵循原有精确身份规则。客体包与额外库都不能提供保留身份的框架实现。程序集缺失、版本不匹配、方法不存在以及未映射的运行时调用会产生诊断。原版 IL 路径不会因调用失败而切回旧 BCL 分派。旧声明目录仍用于兼容仓库中的内部调用方。

`IlSessionOptions.Trace` 的事件包含程序集身份、成员签名以及可选说明。常见事件如下。

| Kind | 含义 |
| --- | --- |
| GuestIL | 进入入口程序集或应用依赖的方法体 |
| FrameworkIL | 进入已校验实现程序集的方法体 |
| FrameworkCacheHit | 复用本会话中由原版 IL 计算的结果 |
| RuntimeBinding | 进入显式的运行时绑定，例如字符串分配、类型句柄或有界内存复制 |
| Unimplemented | 找不到实现或遇到当前 VM 无法表示的操作 |
| Denied | 本次调用未获得宿主能力，或者试图直接导入 native 方法 |

版本适配器处理受信框架方法与字段的确切签名。托管对象持有 guest 类型和存储，VM 地址以拥有者、偏移和边界表示。调度泵在当前会话内运行回调。默认的处理器数为一个逻辑处理器。读取宿主处理器信息要授予 `SystemInformation`。可以注册 `ProcessorCountProvider` 进行审计。供给宿主熵要显式传入 `FillRandomBytes`，回调只收到临时缓冲区。原版线程池的一条调度路径会为随机数生成器取种子。单线程测试同时检查默认拒绝和授权后的调度。

`PackageFileSystem` 授予虚拟包内的读取、属性查询和目录枚举权限。原版 FileStream 使用会话私有句柄和有界缓冲区。写入及异步文件 I/O 缺少后端绑定。反射和表达式树走原版 managed IL。已支持的 `DynamicMethod` 请求由适配器从虚拟元数据和 CIL 生成可解释方法体。

在固定版本的 CoreLib 反射循环中，运行时适配器在精确区分大小写的调用点按名称缩小句柄和元数据枚举范围。普通成员名触发的构造函数查找使用空名称。接口字段查找只枚举可能声明同名字段的接口。原版 IL 仍按实际绑定标志、虚方法槽和成员可见性筛选结果。忽略大小写、前缀及完整枚举保留原版扫描。

适配器还复用固定框架类型上精确查找的空结果，以及已发布短字符串的非随机哈希。反射查询按实际类型、成员类别和绑定标志记录。通常也按具体名称区分。对框架接口，若固定元数据能证明某个简单名称在该接口及父接口中没有任何候选，则同一查询条件下的这类名称可以共享一条空结果。每条缓存记录来自一次真实的原版 IL 执行。`GetMember(All)` 每次仍返回独立数组，返回 `Array.Empty<T>()` 的路径复用同一 guest 数组。向框架字段写入的反射调用会清空这组查询结果。查询结果、哈希和接口名称索引都有会话内容量上限。

这个执行配置面向可信 DLL。通用宿主程序集加载、宿主反射和任意 P/Invoke 均未开放。已实现的虚拟时钟、匿名事件及线程池服务位于版本适配层。调度时钟采用会话内的逻辑时间，以 2000-01-01 UTC 为起点。宿主时钟、线程、进程地址不会通过这些接口返回给 guest。

## 在仓库根目录复现

使用 PowerShell 7.4 或更高版本。双版本测试均运行在 net10.0 宿主。下面第一条命令在任一版本有失败时返回非零。启用 Trace 会在失败处保留近期事件和 guest 调用栈。

```powershell
./tests/OriginalBcl/verify.ps1 -Trace
./tests/OriginalBcl/verify-examples.ps1 -GuestFramework net10.0
./tests/OriginalBcl/verify-examples.ps1 -GuestFramework net11.0
./tests/SingleThread/verify.ps1
```

在 Windows Debug x64 宿主中使用上一步校验过的冻结输入和独立编译的 net11.0 输入。

```powershell
./tests/OriginalBcl/verify.ps1 -WindowsDebugX64 -Trace
```

用 Windows Debug x64 宿主重放已暂存的两个 DLR 用例。下列 `$work` 指向以 `-StageOnly -Members` 生成的目录。

```powershell
$work = 'artifacts/original-bcl-platforms-final'
dotnet build tests/OriginalBcl/ShopHost -c Debug -p:PlatformTarget=x64 --artifacts-path artifacts/original-bcl-debug-x64
$player = 'artifacts/original-bcl-debug-x64/bin/ShopHost/debug/ShopHost.dll'
$package = "$work/packages/member-names"
$catalog = 'examples/Shop/catalog.json'
$expected = dotnet exec --fx-version 11.0.0 "$work/oracle/Oracle.dll" $package MemberNames.dll run $catalog
dotnet $player $package MemberNames.dll memberSnapshot $catalog $expected
dotnet $player "$work/packages/IronPython" PythonShop.dll members
```

`verify-examples.ps1` 构建五种语言的 Shop、替换包以及 Packages 的原始、转发、卫星资源、缺失与冲突用例，共用基于源码构建的 ShopHost。新打包脚本会带上 DLR 所需的独立 System.CodeDom 和 ConfigurationManager 依赖。

从此次本机保留的冻结输入重放 net10.0 Shop 和 Packages。

```powershell
$frozen = Join-Path (Get-Location) 'artifacts/original-bcl-frozen-net10'
foreach ($line in Get-Content "$frozen/SHA256SUMS") {
    $sha, $name = $line -split '  ', 2
    if ((Get-FileHash -LiteralPath "$frozen/$name").Hash -cne $sha) { throw "Frozen guest changed: $name" }
}
./tests/OriginalBcl/verify-examples.ps1 -WindowsDebugX64 -GuestFramework net10.0 -FrozenShop "$frozen/shop" -FrozenPackages "$frozen/packages"
./tests/OriginalBcl/verify-examples.ps1 -WindowsDebugX64 -GuestFramework net11.0
```

其他已有的 Shop 和 Packages 输出可以作为这两个参数的输入。脚本在临时副本中剔除旧包附带的框架 DLL。冻结的应用和私有依赖 DLL 保持原字节。

运行原 Smoke 入口并使用冻结的 .NET 10 二进制：

```powershell
dotnet run --project tests/OriginalBcl/SmokeHost -c Release -- tests/OriginalBcl/Frozen10 managed
$feed = Join-Path (Get-Location) 'artifacts/original-bcl-feed'
$ver = '0.1.0-original.' + [DateTime]::UtcNow.Ticks
dotnet pack src/ManagedILInterpreter -c Release "-p:PackageVersion=$ver" -o $feed
dotnet publish tests/OriginalBcl/SmokeHost -c Release -r win-x64 -p:PublishAot=true -p:RuntimeFrameworkVersion=10.0.15 "-p:CorePackageVersion=$ver" "-p:RestoreAdditionalProjectSources=$feed" -o artifacts/original-bcl-native
./artifacts/original-bcl-native/SmokeHost.exe tests/OriginalBcl/Frozen10 native
```

校验清单时额外提供旧实现包的解压目录。正常运行和最终产物仅使用一套实现。

```powershell
./tools/ManagedILInterpreter.FrameworkCatalog/verify-manifest.ps1 -PreviousPackDirectory "$env:USERPROFILE/.nuget/packages/microsoft.netcore.app.runtime.win-x64/10.0.15/runtimes/win-x64/lib/net10.0"
```

## 后续升级

等微软正式发布 .NET 12 并确定具体补丁后，再创建候选配置。

1. 固定一个官方实现包的 ID、RID、TFM 路径、完整版本和 nupkg SHA-256。校验微软来源，保留其许可证。使用清单工具的 `-Write` 生成候选清单并审阅所有身份和镜像变化。
2. 保存需要继续支持的 net10.0、net11.0 框架引用身份。新增的旧身份可放进额外的精确映射表。对删除、改名、签名或公钥变化的程序集逐项复核，并保留缺失成员的负测。
3. 对照候选 CoreLib 的内部调用、intrinsic、QCall 参数表示、字段布局和调度约定。重新核对反射枚举调用点、比较顺序、接口成员候选范围和空数组返回规则，再启用相应筛选和结果复用。由 `FrameworkPack.Bind` 选择对应的适配器。通用解析、泛型替换、IL 指令与调用分派只依赖映像和适配器接口。碰到真正的新 CLI 语义时单独补 VM 支持和回归。
4. 用冻结的 10 与 11 二进制运行候选实现，另编译新的 12 测试输入。比对输出、异常和原版 IL 追踪，覆盖私有依赖、类型转发、程序集冒名、宿主拒绝、会话替换和调度。执行五语言 Shop、Packages、Smoke、浏览器单线程和 NativeAOT 对照。所有已有交付线恢复并验证后再切换默认包。当前没有 .NET 12 配置，也没有发布 .NET Standard 或 WP7 兼容声明。

## 本机验收结果

2026-12-10 在 Windows 上用 SDK 11.0.100 运行。解释器宿主目标为 net10.0，NativeAOT 宿主运行时版本为 10.0.15。两代 guest 共用同一组 181 个微软 11.0.0 实现程序集，清单重新校验通过。以下结果来自公共会话入口。

| 测试输入和入口 | 实测结果 | 覆盖和首个失败点 |
| --- | --- | --- |
| 冻结的 net10.0，`verify.ps1 -Trace` | 31/31 通过 | 跨程序集调用、静态状态、数组别名与复制、泛型集合与接口、字符串、整数、decimal、异常、委托、基础反射、已完成和排队的 Task、计时器、权限和加载负测。 |
| 独立编译的 net11.0，同一脚本 | 37/37 通过 | 扩展检查包括复合格式、64 位 guest native integer、结构体默认哈希和构造、虚拟文件读写边界。 |
| Windows Debug x64 宿主，复用两代输入 | 31/31 和 42/42 通过 | 扩展回归检查反射筛选、冷查找、空数组身份、接口缺失名称的结果复用，以及 `ICollection<object>.Contains` 对字符串和装箱整数的比较。 |
| 原 Smoke Host 直接读取冻结 DLL | managed x64 和 win-x64 NativeAOT 均通过 | 两者均返回 42，并通过原有的私有依赖、重载、void、静态隔离、预算、签名及释放断言。NativeAOT 报告动态代码关闭。 |
| Packages，两代输入各 5 项 | 各 5/5 通过 | 原始间接依赖、类型转发后 fr-CA 回退到法语、de-DE 回退到中性资源、缺失 Leaf 和错误的 Leaf 版本。 |
| Shop，两代输入各 19 项 | 各 17 项功能检查已通过 | 五种语言、正常和异常 JSON、存档重新加载、独立变体、DLL 和 Python 替换及相邻会话隔离。两项完整 DLR 成员枚举另行记录。 |
| DLR 完整成员快照 | 两代输入的 66 项均与 .NET 11 CLR 逐字一致 | Windows Debug x64，冻结 net10.0 用时 29 分 29 秒，独立 net11.0 用时 29 分 26 秒。 |
| DLR 成员探针 | 两代的首轮、同会话复跑、新会话均通过 | 冻结 net10.0 三轮分别为 776,127,622、738,260,783、776,128,338 个预算计数。独立 net11.0 三轮分别为 776,129,628、738,275,014、776,131,237 个计数。 |
| SingleThread，浏览器内官方运行时与解释器逐项比较 | 通过 | 任务和等待语义、调度公平性、计时器与取消、TaskFactory、外部完成、会话替换和释放。 |
| Shop，win-x64 与 win-x86 NativeAOT | 两个平台的 C#、IronPython 收据用例均通过 | 两个可执行文件均以关闭动态代码的模式运行，IronPython 经原版表达式和委托路径执行。 |
| Shop，NativeAOT WASM 和无头 Chrome | 12/12 通过 | 五种语言、正常和异常 JSON、存档往返、Python 模块与 DLL 的原会话替换，以及相邻会话隔离。 |
| 原 Packages 脚本，win-x64 NativeAOT | 通过 | 独立暂存并编译样例，在发布的解释器中执行传递依赖、转发、卫星回退、缺失和冲突检查。 |
| 原 Smoke 发布脚本，独立项目及 NuGet 缓存 | 通过 | managed、NativeAOT 和还原包的 SHA-512 校验均通过。 |

`verify-examples.ps1` 对每代输入执行 24 项检查，逐项保留结果并在任何失败时返回非零。用 `-WindowsDebugX64 -SkipMemberProbes` 单独运行其余 22 项时，冻结 net10.0 和独立编译的 net11.0 均通过。生成保存结果和 DLR 成员快照的 CLR 对照需要安装固定版本的 .NET 11 运行时。脚本首行记录各用例日志所在目录。原 Shop 对照脚本执行桌面 CLR 对照，写出与本次 NuGet 对应的 `shop-clr.json`。

DLR 的两项验收分别检查 `Int32Members` 首轮、同会话复跑和新会话，以及 `MemberNames.dll` 全量排序结果与 .NET 11 CLR 逐字一致。对 `Int32.GetMember("__class__")` 的单独冷查询，修正构造函数空名称的处理后，指令数由 113,728 降到 22,951。再缩小接口字段枚举范围后，冷查询为 14,467 条。完整 DLR 还会对 `Int32` 的解析顺序中的类型分别枚举成员，其中包括泛型数值接口。

本机最终 DLR 日志为 `artifacts/dlr-final-dispatch-net10-members.log`、`artifacts/dlr-final-dispatch-net11-members.log`、`artifacts/dlr-final-dispatch-net10-snapshot.log` 和 `artifacts/dlr-final-dispatch-net11-snapshot.log`。成员探针的同会话复跑分别用时 20 分 51 秒和 20 分 56 秒，新会话分别用时 21 分 52 秒和 22 分 3 秒。

### DLR 指令开销

在 .NET 11 CLR 上用临时诊断副本统计 DLR 和 IronPython 的 `Type.GetMember` 调用点。诊断副本生成的完整快照与原始 CLR 对照逐字相同。全量枚举调用了 450,838 次 `GetMember`。按类型、名称、成员类别和绑定标志合并后有 31,171 组，93.1% 的调用重复了之前的查询，98.4% 返回空数组。六个泛型数值接口的解析阶段合计贡献了 87.6% 的查询。`IBinaryIntegerParseAndFormatInfo<int>` 的阶段单独发起 102,758 次，其中只有 866 组查询在此前阶段未出现。本机 CLR 记录位于 `artifacts/dlr-clr-audit/profile.log`。

在引入结果复用前，Windows Debug x64 的冻结快照 DLL 在 1.2 亿预算计数的采样中实际执行了 108,363,208 条 IL。`RuntimeType.GetMember` 及其下游调用消耗了 86,297,539 个计数。最大单项为 `String.GetNonRandomizedHashCode`，184,963 次调用共执行了 25,631,437 条 IL。独立编译的 net11.0 成员探针在前 5,000 万预算计数中也表现出同一热点。本机解释器采样记录位于 `artifacts/dlr-instruction-audit-net10.log` 和 `artifacts/dlr-instruction-audit-net11.log`。

引入会话内结果复用前，单独复查 `IParsable<int>` 中缺失的 `GetParse` 会命中原版 CoreLib 的成员表。`MemberTypes.Method` 每次查一张表、计算一次字符串哈希，共消耗 392 个预算计数。`MemberTypes.All` 每次查六张表并重算六次哈希，共消耗 2,542 个计数。复用原版 IL 的空结果后，两种复查分别消耗 15 和 21 个计数。本机单查询记录位于 `artifacts/dlr-query-cost/profile.log` 和 `artifacts/dlr-il-memo-query-cost.log`。

加入接口名称索引后，带诊断计数的冻结快照在 117,352,097 个预算计数处完成 `Int32` 的成员解析阶段，随后进入 `Object` 和泛型数值接口。运行至 12 分钟时处理了 128,818 次 `RuntimeType.GetMember` 调用，消耗 268,281,856 个计数，仍未生成完整快照。本机阶段日志位于 `artifacts/dlr-simple-proof-profile/run.log`。同一阶段的宿主分配采样显示，类虚分派的重写枚举、已解析字段的继承遍历和泛型绑定的闭包会在热路径分配对象。通用 VM 路径现在复用固定框架类的虚分派结果，直接读取已经解析到所属类型上的字段，并在普通调用中跳过泛型参数闭包。

保留 12 分钟上限时，采用上述分派优化的全量快照分别在 303,193,344 和 304,661,248 个计数处超时。扩展预算后，两代成员探针都执行了约 7.76 亿计数并完成枚举。探针随后对 `object[]` 中的字符串进行查找，暴露出 `constrained. object` 调用的分派错误。VM 现在根据引用槽里的实际对象选择虚方法，并对槽内的装箱值提供实际值类型的地址。回归用不同实例的同内容字符串和装箱整数覆盖了这条路径。

文件负测以已存在的宿主哨兵文件为目标执行原版 `File.WriteAllText`。两代输入各进入原版 IL 292 次，最终在 `GetFullPathNameW` 处因缺少虚拟文件系统权限记录 `Denied`，宿主哨兵内容保持原值。启用虚拟文件系统时，写入在虚拟打开文件的绑定处报告 `Unimplemented`。另一个测试验证，未授权的处理器信息查询调用宿主回调的次数为 0，授权后为 1。guest native 导入、框架程序集冒名、未映射版本和缺失成员都有独立负测。

解释器目前面向可信 DLL。固定的 win-x64 映像含有 64 位布局常量。对象头、数组、引用槽和 native integer 执行使用 guest 宽度，完整跨平台 ABI 仍需单独验证。

兼容缺口还包括完整 CLR 反射与 `Reflection.Emit`，带异常表的动态方法、特殊 runtime-async 方法体、完整区域性排序、实际并行线程与异步文件 I/O。虚拟文件系统只开放会话内读取。未覆盖的内部调用仍会报告具体程序集和成员。

默认结构体哈希把 VM 中选定的字段交给原版 `ValueType.GetHashCode` 的托管路径。值字段在 guest 内装箱，产生的哈希数值可能和使用原生布局的 CLR 有差异。[.NET 11 CLR 哈希策略](https://github.com/dotnet/runtime/blob/v11.0.0/src/coreclr/vm/comutilnative.cpp#L1739-L1851)

Shop 的宿主显式配置 512 层 guest 调用深度供 DLR 编译表达式树。Windows Debug x64 的桌面宿主在预留 8 MiB 栈的工作线程中运行，以容纳 Debug 解释器栈帧。普通桌面 Shop 请求使用 1 亿预算计数、3 分钟。两项桌面成员枚举各使用 11 亿计数、45 分钟，按每次调用计。原版 IL 的完整枚举已在诊断中超过此前的 4.5 亿计数上限。WASM Shop 使用 1 亿指令、10 分钟。较早使用 3 分钟的 WASM 回归中，Python 主用例和 Python 替换超时，其他 10 项通过。解释器公共默认上限保持原值。

原仓库的发布路径可独立重放。以下命令在仓库根目录分开执行，桌面步骤生成浏览器使用的同版本 CLR 对照。

```powershell
$work = Join-Path (Get-Location) 'artifacts/original-bcl-platforms'
./examples/Shop/verify.ps1 -Members -Work $work
./tests/Shop/Browser/verify.ps1 -Work $work
$version = (Get-Content "$work/shop-clr.json" -Raw | ConvertFrom-Json).version
$feed = Join-Path $work 'feed'
./tests/ManagedILInterpreter.Smoke/verify.ps1 -Version $version -Feed $feed
$aot = @('-c','Release','-p:PublishAot=true','-p:RuntimeFrameworkVersion=10.0.15',"-p:CorePackageVersion=$version","-p:RestoreAdditionalProjectSources=$feed")
dotnet publish examples/Shop/Host -r win-x64 @aot -o "$work/win-x64"
./tests/ManagedILInterpreter.Packages/verify.ps1 -Work $work
dotnet publish examples/Shop/Host -r win-x86 @aot -o "$work/win-x86"
& "$work/win-x86/ShopHost.exe" "$work/packages/CSharp" CSharpShop.dll run examples/Shop/catalog.json '34/1/1|42/0/2'
& "$work/win-x86/ShopHost.exe" "$work/packages/IronPython" PythonShop.dll run examples/Shop/catalog.json '34/1/1|42/0/2'
```

可向桌面脚本传入 `-StageOnly`，只准备本地 NuGet、guest 和 CLR 对照，再单独运行浏览器测试。
