# IFixPatch.VmHarness

通用的 InjectFix 离线 VM 执行与只读探针库（纯库，不绑定任何游戏业务，不改写上游 VM 语义）。

## 工作原理

- `VmRuntimeBuilder.BuildRuntimeAsync` 直接编译未修改的上游 `vendor/InjectFix/Source/VSProj/Src/Core/*.cs`（可选仅在 `switch (code)` 前插入单行只读观察回调 `VmObserver.OnStep`），按内容哈希缓存产出 `IFixPatch.VmHarness.Runtime.dll`。
- `VmHarnessSession.Open` 在可回收 `AssemblyLoadContext` 中加载该运行时，载入任意 `PatchFile` / `PatchDocument`，通过 `VmHostBindings` 注入外部类型/方法/字段替代实现，并采集只读探针指标（执行步数、峰值求值栈深度、`NullStaticValueSlots`、`MissingExterns`、有界调用轨迹）。

## 测试

常规 `dotnet test IFixPatchTools.slnx -c Release` 运行全部自包含单测（不依赖外部上游源码）；
传入 `IFIX_UPSTREAM_ROOT=<上游 InjectFix 目录>`（或检出至 `vendor/InjectFix`）时会自动运行真实上游 `VirtualMachine.cs` 端到端执行测试。
