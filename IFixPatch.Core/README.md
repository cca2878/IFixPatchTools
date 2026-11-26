# IFixPatch.Core

InjectFix 补丁的纯核心库（仅依赖 `Mono.Cecil`），承载二进制读写、元数据读取、IR/IL 往返、差异对比与通用离线验证。

## 包含

- `PatchModel` / `PatchReader` / `PatchWriter` — 13 节二进制布局，完整解析与尾随字节统计
- `OpCodeMap` / `OpCodeTable` — 181 个 `IFix.Core.Code` 映射与 Shuffle 还原
- `IMetadataSource` / `DummyDllSource` / `DumpCsIndex` — `DummyDll` / `dump.cs` 元数据
- `PatchValidation` / `PatchVerifier` / `PatchHazardCheck` / `PatchMetadataAudit` / `StackBalanceCheck` / `PatchDiff` / `PatchMerger`
- `IR/PatchDocument` — `patch.ir.json` 自包含规范 IR（1:1 映射全表）
- `IR/PatchTextAssembly` + `Disassembler` — `patch.il` 单一规范覆盖文本（仅含可编辑的 `.method` / `.intern_strings`，无陈旧 PC 前缀与只读伪头部，支持语义化 `StackSpace`/`Call*`/`Ldfld`/`Ldsfld`/`Ldstr` 字面量自动 intern/`Ldc_R4`/`Ldc_I8`/`Ldc_R8`/`Switch`/标签操作数与按方法过滤）

## 构建

```bash
dotnet build IFixPatch.Core -c Release
dotnet test IFixPatch.Core/tests -c Release
```
