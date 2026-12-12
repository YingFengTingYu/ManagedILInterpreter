# 用现代 DLL 编写整数规则

[两套标准库的桌面实测与选型建议](RESULTS.md)

[Rules.cs](Guest/Rules.cs) 用 .NET 10 编译。宿主保存角色状态、驱动游戏循环、处理存档和 UI，规则 DLL 只接收本次结算所需的数据。一次命中调用一次 `Damage`，不用每帧重新加载 DLL。这里约定最低伤害为 1，生命值降到 0 后停止扣减。

## .NET 10 宿主

```csharp
var bytes = File.ReadAllBytes("PortableGuest.dll");
using var vm = IlSession.Load("PortableGuest.dll",
    new Dictionary<string, byte[]> { ["PortableGuest.dll"] = bytes });

int remaining = (int)vm.InvokeStatic("PortableGuest.Rules", "Damage",
    typeof(int), [typeof(int), typeof(int), typeof(int)], 100, 35, 10)!;
// remaining == 75
```

普通会话在完成入口解析、校验和初始化后，尝试为合适的客体方法准备[整数指令](../../src/ManagedILInterpreter/Portable/Int32Plan.cs)。每个方法先检查分支目标和汇合处的栈高度，运行时参数、局部变量和计算栈共用整数数组。被调用方法直接使用调用方栈顶的实参。每条 IL 和调用分派仍按原规则计数。计数、时间或调用深度不足时，宿主仍能拿到客体堆栈。

不符合条件的方法继续使用完整解释器。ManagedCoreLib 分支开启 `IlSessionOptions.Trace` 时也走完整解释器，以便逐次观察调用。框架方法仍按该会话选定的标准库执行。预解码不会把原版框架 IL 改派给旧版标准库。

## Windows Phone 7 实验宿主

手机项目只引用对应版本的 `ManagedILInterpreter.WP7.dll` 和 `Mono.Cecil.dll`。把客体 DLL 当作资源读取，参见 [App.cs](Phone/App.cs)。对可信的离线资源，可在页面初始化时创建会话并在 UI 线程复用。

```csharp
var vm = new ManagedILInterpreter.Int32Session(image);
int remaining = vm.InvokeStatic("PortableGuest.Rules", "Damage", 100, 35, 10);
```

- 手机端只接受不超过 1 MiB 的受信程序集。入口必须是公开、顶层、非泛型类型上的公开静态方法，返回值、参数和局部变量都是 `int`。模块或入口类型有静态初始化器时拒绝执行。
- 支持常量、局部变量、参数读写、未检查的加减乘、位运算、移位、比较、条件跳转、循环和同一类型内无递归的静态调用。每个入口的调用图最多 8 层、2048 条静态指令，每个方法最多 32 个参数、128 个局部变量、128 个求值栈槽。
- 每次调用默认限 100 万次计数。这里没有墙钟超时、线程、文件、反射、指针、异常处理、对象、集合或完整标准库。无法准备整个入口时抛出 `NotSupportedException`。该子集不提供针对恶意程序集的隔离。
- 常规应用遵循 [Windows Phone 7 认证要求第 5.4 节](https://regmedia.co.uk/2010/08/23/new_windows_marketplace_does_and_donts.pdf#page=18) 的类型安全与安全透明性约束。手机端三个程序集使用 `-nostdlib+ -unsafe-` 和手机 SDK 引用编译。CLR 只执行宿主代码，客体字节只供解释器读取。

### 构建与验证

从仓库根目录使用 PowerShell 7.4+。除常规 SDK 外，打包还需要 Windows Phone SDK 的两个引用目录、[Cecil 0.9.6 源码](https://github.com/jbevain/cecil/tree/0.9.6) 和供桌面对照程序使用的 .NET Framework 4.8 引用。旧 Cecil 只用于手机实验。以下命令中的三个输入路径由本机 SDK 和源码位置决定。

```powershell
dotnet tool install dotnet-ilverify --version 10.0.0 --tool-path artifacts/ilverify
./tests/PortableIL/build-phone.ps1 -CecilSource $cecil096 -Wp70References $wp70 -Wp75References $wp71 -ILVerify ./artifacts/ilverify/ilverify.exe
```

默认产物在 `artifacts/portable-il` 下。WP7.0 对应 `wp70-rules.xap`，WP7.5 使用 SDK 7.1 引用，对应 `wp75-rules.xap`。脚本从 XAP 中重新提取客体，核对实际加载的解释器和 Cecil 的 SHA-256，再在桌面上运行[同一组检查](Phone/Checks.cs)。传入 `-ILVerify` 时，还会使用对应手机 SDK 引用验证三个程序集。

真机验收要在对应系统上安装、启动 XAP，确认显示 `WP7 IL PASSED`、`health=75`，并核对两个循环与 `results.json`。桌面验证无法覆盖手机 CLR、Silverlight 导航和设备性能。

## 桌面基准

```powershell
dotnet build tests/PortableIL/Desktop -c Release
$previous = $env:DOTNET_TieredCompilation
$env:DOTNET_TieredCompilation = '0'
try {
    dotnet tests/PortableIL/Desktop/bin/Release/net10.0/Desktop.dll
} finally {
    $env:DOTNET_TieredCompilation = $previous
}
```

每项预热四次，之后取七轮中位数。`median_ms` 是一次宿主入口调用的耗时，包含参数传递。`clr_ms` 来自同一客体的直接委托调用，每轮取 32 次的平均值。`allocated_bytes` 是当前线程上一次入口调用累计分配的字节数。计时之后还会检查边界值、初始化、回退、泛型、虚分派、调用深度和预算耗尽。使用 `--measure-only` 可仅运行基准。

`WideLoop` 测试宿主进入一个包含 50,000 次 128 位数值运算的循环，含嵌套调用和参数写回。桌面测试会另查有符号和无符号转换、跨调用修改的静态字段、布尔参数、异常恢复、预热前后指令计数与耗尽预算时的客体调用栈。WP7 的整数子集仍只执行它支持的规则。

2026-12-12 在 Windows x64、.NET 10.0.16 上用相同的 Release 客体和宿主分别加载以下解释器，保留默认分层编译设置。每项预热四次后取七轮中位数。三次测试均返回 `2072216698`，每次入口计数都是 `800023`。

| 解释器 | WideLoop 耗时 | 每次入口分配字节数 |
| --- | ---: | ---: |
| `6b03192` 的 .NET 10 版 | 25.595 ms | 13,204,928 |
| `3222eb0` 的 .NET 10 版 | 4.616 ms | 4,192 |
| `3222eb0` 的 .NET Standard 2.0 版 | 3.473 ms | 4,192 |

### 结构体循环和复制测试

`StructLoop` 在一次入口中执行 10,000 次运算。每次都传递两个只读结构体，通过属性读取 `Int128` 字段，再构造并返回新的结构体。另用 `StructCopy` 对照可变属性、按引用修改、嵌套结构体、元组复制与装箱副本。`WideCast` 覆盖有符号和无符号转换、移位、溢出回绕和比较。

2026-12-12 在 Windows x64、.NET 10.0.16 宿主上使用默认分层编译设置，复用相同的 Release 客体。三版解释器都通过了对照检查，`StructLoop` 都返回 `1441218981`，指令计数均为 `520037`。

| 解释器 | StructLoop 耗时中位数 | 每次入口分配字节数 |
| --- | ---: | ---: |
| `84e643d` 的 .NET 10 版 | 68.007 ms | 65,849,352 |
| `fde4369` 的 .NET 10 版 | 45.057 ms | 18,403,264 |
| `fde4369` 的 .NET Standard 2.0 版 | 74.802 ms | 18,403,264 |

加入结构体字段和静态调用优化后，使用同一份新版客体分别加载 `6c870dc` 和 `ff02e40` 的解释器。仍在 Windows x64、.NET 10.0.16 上按上述方法测量。四次结果都是 `1441218981`，每次入口都是 `520037` 条指令。

| 解释器目标 | `6c870dc` 耗时 | `ff02e40` 耗时 | `6c870dc` 分配字节数 | `ff02e40` 分配字节数 |
| --- | ---: | ---: | ---: | ---: |
| .NET 10 | 60.806 ms | 50.862 ms | 18,403,264 | 8,329,936 |
| .NET Standard 2.0 | 77.758 ms | 42.461 ms | 18,403,264 | 8,173,680 |

新增的 `StructAliases` 用含 `UInt128` 的可变结构体测试递归、参数传递、写回和装箱。`CheckLoopLimits` 先量出循环一次和两次的指令数，再把指令上限逐条移过这段区间。每个上限都检查预热前后计数、超限位置和随后的会话恢复，并要求失败堆栈覆盖构造函数和属性读取方法。另用两层调用深度上限检查已预热的属性读取仍会触发深度限制。

### 求值栈回归测试

`StackLoop` 在另一个操作数仍留在栈上时，连续调用 5,000 次混合六个 `Int128` 和 `UInt128` 参数的方法。每次入口返回 `-1245579590`，计数为 `270021`。`StackWide` 对照扩容、重复栈顶、装箱身份和不同返回类型。`StackSnapshots` 保留结构体变量的引用，覆写该变量后通过旧引用修改新值，再核对先前的副本和装箱值。三个循环均通过逐条指令的预算耗尽和恢复检查。另有[异步测试](../TargetCompatibility/README.md)覆盖栈上带有宽整数或结构体时的暂停与恢复。

在 Windows x64、.NET 10.0.16 宿主上使用同一份 Release 客体，保留默认分层编译。执行 `Desktop.dll --repeat --measure-only`，每个进程复用会话连续测三遍完整套件，每遍各项仍预热四次再取七次中位数。对每个目标交替启动新旧版本，共四轮，表中报告四轮中位数。每格先列 `af823d1`，再列 `6fddc30`。第一遍指套件中的第一次测量，包含此前运行其他项目对编译和缓存的影响。

| 解释器目标 | 循环 | 第一遍耗时（ms） | 第三遍耗时（ms） | 每次入口分配字节数 |
| --- | --- | ---: | ---: | ---: |
| .NET 10 | StructLoop | 51.15 → 38.38 | 8.28 → 8.47 | 8,329,936 → 2,884,544 |
| .NET 10 | StackLoop | 7.98 → 14.93 | 3.98 → 4.23 | 2,561,424 → 641,264 |
| .NET 10 | ScalarLoop | 17.91 → 62.59 | 14.24 → 9.24 | 5,241,864 → 4,721,864 |
| .NET Standard 2.0 | StructLoop | 51.29 → 37.92 | 8.47 → 8.19 | 8,173,680 → 2,884,544 |
| .NET Standard 2.0 | StackLoop | 13.63 → 23.36 | 8.18 → 5.87 | 4,840,648 → 2,920,040 |
| .NET Standard 2.0 | ScalarLoop | 19.63 → 62.17 | 12.34 → 9.96 | 6,242,056 → 5,722,056 |

三项的分配量都下降了。两个目标的 `StackLoop` 和 `ScalarLoop` 第一遍均变慢。第三遍的 .NET 10 版 `StructLoop` 和 `StackLoop` 仍略慢。另用仅执行 `ScalarLoop` 的临时宿主做了四轮 .NET 10 对照，中位数从 49.12 ms 变为 48.76 ms。套件内首遍的耗时变化与独立进程的结果差别很大，测量短时调用时应保留实际执行顺序和宿主编译设置。

### 标准库数值调用和字段访问

`ScalarLoop` 在一次入口中循环 5,000 次，调用 `Math.BigMul`、`Int64.DivRem`、`Math.Abs` 和 `Int128.CompareTo`。它读取乘积的高低位、商和余数，再把结果带入下一次迭代。2026-12-12 在 Windows x64、.NET 10.0.16 宿主上使用默认分层编译和同一份 Release 客体。每次入口的结果均为 `-1237437105`，指令计数均为 `280018`。

| 解释器目标 | `cd22079` 耗时 | `5546965` 耗时 | `cd22079` 分配字节数 | `5546965` 分配字节数 |
| --- | ---: | ---: | ---: | ---: |
| .NET 10 | 61.770 ms | 20.679 ms | 24,961,864 | 5,241,864 |
| .NET Standard 2.0 | 67.214 ms | 21.729 ms | 27,642,536 | 6,242,056 |

`CheckLoopLimits` 对结构体循环和数值循环都执行逐条预算检查。另有 `ScalarCalls` 和 `ScalarFailure` 对照带符号的乘除、无符号 128 位运算、双精度位模式、元组副本、除零、溢出和异常恢复。`FieldCopies` 交替读取不同实例、基类和静态字段，并检查结构体副本和数组引用的写回行为。

真实业务还要量单独的冷启动、帧 P95 和回收后存活量。[ReplayBench](../../tools/ReplayBench/ReplayMeasurement.cs) 使用外部提供的两个包与确定性轨迹，在校验每帧输出后做 50 次替换。微基准的加速比不能直接用于估计整个游戏。真实比赛数据见[无窗口回放报告](../HeadlessCore/README.md)。
