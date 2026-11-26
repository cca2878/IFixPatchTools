# 能力边界

上游依据为 [InjectFix 固定版本](https://github.com/Tencent/InjectFix/tree/5ba42eb8f63fe37134a3c78690f97d8425e13588)
的 `Source/VSProj/Src/Tools/CodeTranslator.cs`、`GenerateConfigure.cs` 及 Core 实现。
使用其他上游版本时应重新核对限制。

## 支持

- 普通同步 replacement 方法：局部变量、分支和异常表；支持标准 C# `.csproj`（`IFixTarget.props`、`[PatchTarget]`、`[assembly: PatchBind]`、`[PatchExtension]`、`[assembly: PatchExclude]`、`<ProjectReference>`、`<IFixConstant>` 与 `-p/--property`）及 `patch.json` 两种输入。
- 目标与外部程序集成员的引用重绑定。
- 补丁内部 helper：静态、有方法体且不是构造函数；非泛型静态 helper 通过 `process_cfg` 第 2 段登记为 `CallType.Internal`，补丁自有泛型静态 helper（非泛型声明类上）在移植前按闭合调用实参自动单态化（含嵌套泛型 helper 递归展开与无限递归膨胀拦截），均不占 fix list 和 IDMAP slot。
- 闭合泛型类型上的成员，以及作为 extern 引用的泛型方法实例（`writeMethod` 保存方法泛型实参；AOT 可用性需核对目标运行时）。
- 多文件、`partial`、跨静态类型以及跨 `<ProjectReference>` 组件程序集的 helper 与类型图移植。
- 可达的非泛型引用类型、实例成员、静态状态、自动属性、捕获闭包和 iterator。
  新类可直接继承 object，或继承补丁自有的新引用类型。
- `[PatchExtension]` 或 `typeBindings` 显式绑定的目标新增字段、属性和方法；初始化按上游旁表机制生成。
  运行时对象布局保持不变，已有构造函数不被修复。
- 构建时检查目标已有接口与委托桥接（复用 `injection-layout.json` 缓存清单）；缺少对应契约时拒绝，不修改桥接器。
- 原始类型与枚举的常量数组初始化（`new int[] { ... }` 等）：`source compile` 在移植前自动将编译器生成的 RVA 字段 + `RuntimeHelpers.InitializeArray` 降级为逐元素赋值，不引入 `<PrivateImplementationDetails>`。
- 多维数组成员（如 `new T[r, c]` 及索引访问）的引用重绑定（AOT 可用性需核对目标运行时）。
- 目标原生基类代理（`__iFixBaseProxy_*` / `<>iFixBaseProxy_*`）：在 `compile-ref` 中统一以 `__iFixBaseProxy_*` 暴露，`source compile` 核对 `injection-layout.json` 的 `BaseProxyMethods` 后改绑为对应原生外部调用。
- VM 风险静态检查：`source compile` 与 `patch verify` 拒绝 `finally` handler 内嵌套 `try...finally`（IFix VM 每帧单 `leavePoint` 会覆盖外层延续点）、`filter`/`fault` 块，以及上游 `VirtualMachine.Execute` 未实现的 17 个指令。

## 不支持的形态

| 形态 | 原因或替代方式 |
| --- | --- |
| 多模块程序集、模块作用域的类型引用 | 准备与移植只处理单个主模块；入口明确拒绝，避免遗漏其他模块 |
| 泛型 patch 入口、泛型声明类上的 helper | 上游 `addInterpretMethod` / `getMethodId` 拒绝解释泛型方法；仅非泛型声明类上的补丁自有泛型静态 helper 支持按调用点单态化 |
| 被移植 IL 中的开放泛型形参 | 缺少可用于替换形参的具体类型 |
| 字段类型内嵌声明类型形参，如 `T[]`、`List<T>` | 上游字段序列化未传泛型上下文；改用可用的属性或非泛型访问器 |
| 新增值类型、泛型类型、原生类继承、struct async 状态机 | 超出当前非泛型引用类型图的移植范围 |
| 非数组初始化用途的 RVA 数据字段 | 仅常量原始/枚举数组的 `InitializeArray` 模式自动降级；其余 RVA 字段仍拒绝 |
| `calli` / `CallSite` | 当前引用映射不支持 |
| patch 实现直接调用另一个 patch 实现入口 | 应通过目标程序集的方法引用调用 |
| 调用被替换方法的原 Native 实现 | 当前工具没有保留原实现的调用通道 |
| 程序集注入、Unity 编辑器集成、目标运行时桥接生成 | 工具使用已有注入元数据；这些流程由上游提供 |

闭合泛型字段的裸 `T` 可由上游替换，但嵌套形参不支持；方法签名会传声明类型作为上下文。
上游通过 `AnonymousStorey` 表示新增引用类型，`IFixPatch.Build` 将可达类型图登记到 `process_cfg`。
新增值类型不在当前能力范围内。

数组初始化是否使用 RVA 字段取决于编译器生成的 IL；`string[]` 等逐元素写入形式不受该限制。

## 规模限额

`PatchSizeAnalyzer` 根据两项编码或运行时约束计算用量：

1. `StackSpace` 将 locals 和 maxstack 各编码为 16 位。计数超过 65535 时判 `fail`。
2. IFix VM 使用每线程共用求值栈。工具按最深有界调用链累加各帧的
   `实参 + 局部变量 + 运算栈`，以固定上游的 10240 槽位为基准。
   使用其他目标运行时时应核对其 `MAX_EVALUATION_STACK_SIZE`；当前工具不自动提取该值。

| `manifest.limits` / MSBuild 属性 | 默认值 | 含义 |
| --- | --- | --- |
| `evaluationStackLimit` / `IFixEvaluationStackLimit` | `10240` | 目标 VM `MAX_EVALUATION_STACK_SIZE` 槽位数，可按版本覆盖 |
| `warnEvaluationStackPercent` / `IFixWarnEvaluationStackPercent` | 25 | 有界链占共用求值栈的百分比，达到即 warn |
| `failEvaluationStackPercent` / `IFixFailEvaluationStackPercent` | 80 | 同上，达到即 fail，为 extern 回调再入保留余量 |
| `warnInstructionCount` / `IFixWarnInstructionCount` | 3000 | 单方法指令数超过该值时 warn |
| `warnHelperCount` / `IFixWarnHelperCount` | 128 | helper 数超过该值时 warn |

helper 数和指令数是工具的警告阈值，不是 VM 硬限额。
递归 helper 无法静态定界，工具对相应入口警告，并继续检查其他有界入口。
类型图构建还会提示虚派发、委托回调、初始化及迭代器恢复未被直接调用链度量覆盖，
并将 `chainBounded` 设为 false。
`source compile` 遇 `fail` 返回 2，`source generate` 拒绝继续生成；离线 `patch verify` 不检查运行时栈深度。

## 泛型引用证据

`GenericInstanceProbe` 扫描目标程序集的基类、接口、字段、方法签名、属性和事件：

- 找到实例时，报告 `proven: true` 及元数据出处（表示目标元数据中存在该泛型签名引用）。
- 未找到时，报告 `proven: false` 并给出警告（DummyDll 无原始方法体，方法体内的实例化无法由此扫描发现）。

泛型方法实例不做这项自动扫描。类型与方法的 AOT 可用性需结合目标运行时核对，
参见 [Unity 的 AOT 限制](https://docs.unity3d.com/2023.2/Documentation/Manual/ScriptingRestrictions.html)。

## 元数据壳处理

目标程序集身份取自元数据，输出和编译引用不限定为 `Assembly-CSharp`。
注入布局按固定上游的类型全名及结构契约识别；不根据短类型名取第一个匹配项。
IDMAP 必须为从 `IDMAP0` 开始连续的 Int32 枚举分段，索引限制为固定上游运行时支持的 0..99；
冲突映射及未知注入结构会拒绝。清理覆盖识别出的所有分段和 redirect 类型。
工具不识别任意重命名或混淆后的注入布局，也不生成或扩充目标桥接器。

clean shell 移除既有类型、方法和字段上的 `CompilerGeneratedAttribute`，
避免 DummyDll getter 或状态机空体被误翻译为 VM 内部方法。
compile reference 放宽访问权限；同名 event 与后备字段冲突时仅放宽 event accessor，避免 C# 绑定歧义。

## 类型图与生成报告

只有实际参与源码调用或显式类型绑定的类型进入移植；泛型定义和原生继承会提前拒绝。
`build-report.json` 记录 `hasTypeGraph`、`newTypes`、`addedFields`、`addedProperties` 和成员清单。
类型图可能使上游额外生成初始化方法，不能用源码 helper 数推算最终内部方法数。
`generate` 在验证 fix list 和新类型清单后输出 `*.generation.json`。
`verify` 对类型图补丁要求该报告的补丁哈希、构建报告哈希和实际方法数相符。
