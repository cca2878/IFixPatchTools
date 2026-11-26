# IFixPatchTools

[InjectFix](https://github.com/Tencent/InjectFix) 热更新补丁的分析、反编译、底层重建与 C# 源码构建工具集，基于 .NET 10。

## 项目结构

核心逻辑按领域拆为 5 个纯库，命令行统一由单一工具 `IFixPatch.Cli`（`ifixpatch`）封装：

| 项目 | 类型 | 用途 |
| --- | --- | --- |
| `IFixPatch.Annotations` | 纯标注库 (`net471`) | 编译期补丁绑定特性（`[PatchTarget]`、`[assembly: PatchBind]`、`[PatchExtension]`、`[assembly: PatchExclude]`），嫁接后零运行时残留 |
| `IFixPatch.Core` | 纯库 | 补丁二进制读写、元数据解析、`PatchVerifier`、`PatchHazardCheck`、`PatchMetadataAudit`、`PatchDiff`、`PatchMerger`、`PatchDocument`（`.ir.json`）与 `PatchTextAssembly`（`.il`） |
| `IFixPatch.Decompile` | 纯库 | VM→CIL 转译与 C# 反编译（`ILTranspiler`、`PatchDecompiler`） |
| `IFixPatch.Build` | 纯库 | 宿主 `DummyDll` 自动发现与缓存（`TargetResolver`）、`IFixTarget.props` 目标引用、标准 `.csproj` + `<ProjectReference>` 多程序集嫁接、跨版本 `TargetDiff`、泛型静态 Helper 单态化与增量打包（`PatchPacker`） |
| `IFixPatch.VmHarness` | 纯库 | 基于未修改上游 `VirtualMachine.cs` 的通用离线 VM 执行与只读探针库 |
| `IFixPatch.Cli` | CLI (`ifixpatch`) | 统一命令行封装，分 `target` / `patch` / `source` 三组子命令 |
| `tools/InjectFix.Cli` | 适配工程 | 版本匹配的 InjectFix 补丁生成适配器（需 `vendor/InjectFix` 或 `--injectfix-root`） |

两条构建路径正交分工、在 `patch verify` 汇合：
- **补丁级无损重建（`patch` 组）**：`patch.bytes ↔ .il / .ir.json`，字节级可控，适用于修改已有补丁；`.il` 采用单一规范覆盖格式（仅含可编辑的 `.method` / `.intern_strings`，语义化操作数与符号标签，适合无状态 shell 与自动化微调）。
- **C# 源码正向构建（`source` 组）**：支持标准 C# `.csproj`（`[PatchTarget]`/`[PatchExtension]` + `<ProjectReference>`）与 `patch.json` 两种输入，适用于编写新补丁与静态安全审计。
- **`patch decompile`**：面向阅读与分析的启发式 C# 反编译输出。

## 构建与测试

安装 [.NET 10 SDK](https://dotnet.microsoft.com/download)，在仓库根目录执行：

```bash
dotnet build IFixPatchTools.slnx -c Release
dotnet test IFixPatchTools.slnx -c Release
```

打包为全局/本地 `dotnet tool`（命令名 `ifixpatch`）：

```bash
dotnet pack IFixPatch.Cli -c Release
```

## 快速开始

无需游戏文件的往返示例见 [samples/roundtrip](samples/roundtrip/README.md)。
日常操作支持直接传入 `DummyDll/` 目录作为 `--target` / `<target>`（自动发现 `IFix.Core` 与注入目标并缓存准备产物），也可传入 `target.json`/`profile.json` 或 `prepared-profile.json`：

```bash
# 1. 宿主元数据查询
dotnet run -c Release --project IFixPatch.Cli -- target inspect DummyDll --methods Compute

# 2. 补丁分析、离线验证与反编译
dotnet run -c Release --project IFixPatch.Cli -- patch info patch.bytes --target DummyDll
dotnet run -c Release --project IFixPatch.Cli -- patch verify patch.bytes --target DummyDll --json
dotnet run -c Release --project IFixPatch.Cli -- patch decompile patch.bytes --target DummyDll -o decompiled.cs
dotnet run -c Release --project IFixPatch.Cli -- patch diff old.bytes new.bytes --target DummyDll

# 3. 补丁级无损往返（.ir.json 与 .il）
dotnet run -c Release --project IFixPatch.Cli -- patch export patch.bytes --target DummyDll -o patch.ir.json
dotnet run -c Release --project IFixPatch.Cli -- patch validate patch.ir.json
dotnet run -c Release --project IFixPatch.Cli -- patch repatch --ir patch.ir.json -o patch.rebuilt.bytes

dotnet run -c Release --project IFixPatch.Cli -- patch disasm patch.bytes --target DummyDll --method 0 -o m0.il
dotnet run -c Release --project IFixPatch.Cli -- patch assemble m0.il --base patch.bytes --target DummyDll -o patch.assembled.bytes

# 4. C# 源码正向构建与验证（支持标准 .csproj 或 patch.json）
dotnet run -c Release --project IFixPatch.Cli -- source scaffold DummyDll --signature "System.Int32 Example.Calculator::Compute()"
dotnet run -c Release --project IFixPatch.Cli -- source pack DummyDll MyPatch.csproj -o out.patch.bytes
```

## 文档

- [IFixPatch.Cli](IFixPatch.Cli/README.md)：统一 CLI `target` / `patch` / `source` 命令参考。
- [IFixPatch.Core](IFixPatch.Core/README.md)：二进制模型、IR/IL 格式与离线审计库。
- [IFixPatch.Decompile](IFixPatch.Decompile/README.md)：VM→CIL 转译与反编译库。
- [IFixPatch.Build](IFixPatch.Build/README.md)：C# 源码构建库、能力矩阵与实践说明。
- [IFixPatch.VmHarness](IFixPatch.VmHarness/README.md)：基于上游 `VirtualMachine.cs` 的通用离线 VM 执行与探针库。
- [贡献说明](CONTRIBUTING.md)：验证要求、文档注释规范与提交规范。

## 许可证

本项目代码采用 [MIT 许可证](LICENSE)，版权归 cca2878 所有。
第三方组件及其许可证见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。
目标程序集、DummyDll、原始补丁及用户提供的其他输入不包含在本项目的授权范围内。
