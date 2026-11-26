# IFixPatch.Core

InjectFix 补丁的纯核心库（仅依赖 `Mono.Cecil`），承载二进制读写、元数据读取、IR/IL 往返、差异对比与通用离线验证。

## 包含

- `PatchModel` / `PatchReader` / `PatchWriter` — 13 节二进制布局，完整解析与尾随字节统计
- `OpCodeMap` / `OpCodeTable` — 181 个 `IFix.Core.Code` 映射与 Shuffle 还原
- `IMetadataSource` / `DummyDllSource` / `DumpCsIndex` — `DummyDll` / `dump.cs` 元数据
- `PatchValidation` / `PatchVerifier` / `PatchHazardCheck` / `PatchMetadataAudit` / `StackBalanceCheck` / `PatchDiff`
- `IR/PatchDocument` — `patch.ir.json` 自包含规范 IR（1:1 映射全表）
- `IR/PatchTextAssembly` + `Disassembler` — `patch.il` 可编辑汇编文本（一等分支标签/`Switch`/`Ldc_I8`/`Ldc_R8`/`Ldc_R4` 操作数、按方法局部反汇编与 `; fix:` 标注、可编辑 `.intern_strings`）

## 构建

```bash
dotnet build IFixPatch.Core -c Release
dotnet test IFixPatch.Core/tests -c Release
```
