# 实现说明

## 二进制与元数据

补丁按 .NET `BinaryWriter` 的顺序布局读写：小端整数、7-bit 长度字符串，无节目录。
类型、方法、字段和字符串通过侧表索引引用；类型及成员名字用于运行时反射定位。

接口匿名类的 slot 表长度由接口声明方法数决定，需要 `DummyDll` 或 `dump.cs` 元数据。
`DummyDllSource` 保留程序集和类型身份，并为 Cecil IL 构建提供方法定义；
`DumpCsIndex` 适合解析和反汇编，但短名可能有歧义。
`DummyDllSource` 的解析器把程序集引用按短名绑定到集合内已加载的定义，与 AQN 查询一致；
Il2Cpp DummyDll 的签名可以通过不同版本的 AssemblyRef 引用同一程序集（如 mscorlib 4.0.0.0 引用 2.0.0.0）。
外部方法按参数类型选重载时比较绑定后的定义及其程序集身份，无法绑定的引用按字面身份比较。
重载选择与 IFix 加载器（`FileVirtualMachineBuilder.readMethod`）一致：方法泛型参数的 `!!N` 位置令牌先换成候选方法的泛型参数名，
多个候选匹配时按声明顺序取第一个；只差返回类型的重载（如 `op_Implicit`）同样绑定到先声明者。
DummyDll 签名可能把枚举或结构体编码为 CLASS；导入到合成模块的方法、字段和推断类型按绑定后的定义改正值类型标记。

## IL 转译与签名推断

CLI 在转译前用 `PatchValidation` 拒绝未完整解析、尾随字节和无效侧表引用。
直接调用 `PatchDecompiler.Run` 时也应先完成同样的校验；调用方保留元数据源的所有权。

- 先声明全部修复方法和内部方法桩，再填充方法体，以支持方法间的前向引用。
- 内部方法元数来自调用指令的参数数、`Ldarg` 下标及委托的 `Invoke` 契约。
- 有无返回值直接读取 VM `Ret` 的操作数；具体返回类型再由调用契约和方法体恢复。
- 参数、局部变量、返回值和闭包字段通过类型栈模拟及不动点迭代推断。
- 泛型发射保留 MemberRef 定义的开放签名；推断侧用声明类型和方法实参具体化形参。
- 合并类型时保留具体信息，对整数族、浮点族和引用类型公共基类分别处理。
- 负数字段操作数按实例字段与 VM 静态字段分流；新增字段使用旁表访问器表示。
- `StackBalanceCheck` 根据 Cecil 的 `StackBehaviour` 检查栈深度与返回匹配。

`SeedAnonStoreys` 默认关闭。接口契约可能降低方法体推断的类型精度，
该选项仅用于接口签名推断；VM 虚调用的目标派发独立按补丁 vtable 处理。

## 信息边界

- VM 虚调用使用补丁内 `AnonStoreys.VTable`，按接收者类型派发；未知签名明确报错。
- 无法收窄接收者且同槽候选签名不兼容时拒绝生成，避免混用无关类型的虚方法。
- 没有调用、委托或其他引用现场的内部方法，其签名可能无法恢复。
- 没有读写现场的闭包字段，其类型可能只能保留为 `object`。
- `magic` 从输入读取，解析器不验证它是否适合目标运行时。
- opcode literal 缺失时需要补充映射来源；未知指令的转译应检查诊断。

完整解析、零尾随字节、字节往返和栈检查验证二进制布局、编码与静态 IL 栈平衡；
运行时业务行为需结合 VM 或目标客户端验证，验证记录应同时说明输入、工具版本和执行路径。

## 相关实现

| 文件 | 职责 |
| --- | --- |
| `IFixPatch.Core/PatchReader.cs`、`PatchWriter.cs` | 补丁读写 |
| `IFixPatch.Core/OpCodeMap.cs` | opcode 映射提取 |
| `IFixPatch.Core/DummyDllSource.cs`、`DumpCsIndex.cs` | 元数据来源 |
| `ILTranspiler.cs`、`ILTranspiler.Metadata.cs`、`ILTranspiler.Analysis.cs`、`ILTranspiler.Emit.cs`、`VirtualDispatch.cs`、`IFixPatch.Core/InternalSignatures.cs` | IL 解码、元数据解析、签名与类型推断、虚派发恢复与 CIL 发射 |
| `PatchDecompiler.cs` | 合成程序集并调用 C# 反编译器 |
| `IFixPatch.Core/StackBalanceCheck.cs` | 栈检查 |
