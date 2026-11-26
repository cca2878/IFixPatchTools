# IFixPatch.Decompile

InjectFix VM 字节码到 CIL 的转译与 C# 反编译纯库（依赖 `IFixPatch.Core` 与 `ICSharpCode.Decompiler`）。

## 入口

- `PatchDecompiler.Run(PatchFile patch, OpCodeMap map, DummyDllSource metadata)` — 返回包含 C# 源码、转译统计、栈平衡与降级点清单的 `DecompileReport`
- `ILTranspiler` — 单方法 VM→CIL 转译引擎

内部实现说明见 [docs/Development.md](docs/Development.md)。
