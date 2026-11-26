# IFixPatch.Build

InjectFix C# 源码到补丁的正向构建纯库（依赖 `IFixPatch.Core` 与 `Mono.Cecil`，无 CLI/控制台耦合）。

## 核心入口

- `TargetResolver` — 支持直接传入 `DummyDll/` 目录（按类型自动发现 `IFix.Core` 与注入目标程序集）、`target.json`/`profile.json` 或 `prepared-profile.json`，并提供内容寻址自动缓存
- `AssemblyPreparer` / `TargetPropsWriter` — 生成 `clean-shell`、`compile-ref`（含同名事件字段保护、参数名归一化、`<>iFixBaseProxy_*` 别名、框架类型对齐）、`IFixTarget.props`（含 `@(Compile)` Ordinal 确定性排序、`<IFixConstant>` 常量生成与完整编译输入记录）、`annotations/IFixPatch.Annotations.dll`、目录与 `injection-layout.json`
- `TargetInspector` — 查询方法/槽位/字段/桥接口/委托包装，生成 C# 补丁脚手架
- `BuildPipeline` / `ProjectCompiler` / `PatchAnnotationReader` — 支持标准 `.csproj`（`<ProjectReference>` 多程序集与单程序集组合嫁接、`[PatchTarget]`/`[assembly: PatchBind]`/`[PatchExtension]`/`[assembly: PatchExclude]` 特性绑定、`-p` MSBuild 属性透传）与 `patch.json`，包含实现图校验、泛型静态 Helper 自动单态化、非 `Int32` 原始实例字段零值初始化、RVA 数组降级、`BodyGrafter` 嫁接与栈/规模/EH 审计
- `PatchGenerator` / `PatchPacker` / `BuildPatchVerifier` / `BuildReportDiff` — 适配器构建、补丁生成、全量增量打包与报告对比

详细能力边界与工程实践见：
- [docs/Capabilities.md](docs/Capabilities.md)
- [docs/Practices.md](docs/Practices.md)
- [docs/Samples.md](docs/Samples.md)
