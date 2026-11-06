# IFixPatch.SourceBuilder

将独立 C# 实现编译为目标版本的 IFix replacement patch。工具使用 DummyDll 元数据壳编译引用，
将方法体移植（IL graft）到目标程序集，再由版本适配器调用 InjectFix 生成补丁。

## 准备与构建

以下命令在仓库根目录执行：

```bash
dotnet build IFixPatch.SourceBuilder -c Release

# 适配器使用已核对的上游版本；vendor/ 默认不进入版本控制。
git clone https://github.com/Tencent/InjectFix.git vendor/InjectFix
git -C vendor/InjectFix checkout --detach 5ba42eb8f63fe37134a3c78690f97d8425e13588
```

需要 .NET 10 SDK；构建会还原 `Microsoft.NETFramework.ReferenceAssemblies.net471`。
补丁实现目前以 `net471` 为目标。工具优先在 `DOTNET_ROOT/sdk` 查找 Roslyn，
再检查 `DOTNET_HOST_PATH` 所在目录和运行中 .NET 的安装目录；同一安装内按版本号排序，同版本优先稳定版。
编译进程遵循 `DOTNET_HOST_PATH`，框架引用使用 `NUGET_PACKAGES` 指定的缓存，未指定时使用用户默认 NuGet 缓存。

目标输入由使用者提供：已注入 IFix 的目标程序集（例如 `Assembly-CSharp.dll`）、同版本 `IFix.Core.dll`
及其依赖程序集。普通的未注入程序集缺少 IDMAP 信息，不能直接作为 replacement 目标。
模板见 [samples/sourcebuilder](../samples/sourcebuilder/README.md)。

目标程序集名字和完整身份从元数据读取；输入文件可改名，`assemblyPath` 指向实际文件即可。
一次构建只替换一个目标程序集，其他程序集作为依赖引用。
manifest 的 `assemblyName` 表示补丁实现程序集，不能与目标程序集同名，且必须为非空简单文件名，不能包含路径分隔符、控制字符或常见非法文件名字符。
目标与补丁实现均要求单模块程序集；模块作用域类型引用会明确拒绝。

使用其他 InjectFix 源码目录时，在 `adapter` 或自动构建适配器的 `generate` 命令中添加
`--injectfix-root /path/to/InjectFix`。直接使用 MSBuild 时，可传 `-p:InjectFixRoot=...`。

## 工作流

```text
profile + 目标元数据 -> prepare -> 版本壳与 catalog
补丁源码 + manifest -> build -> 方法体移植、规模检查与 build-report
prepared-profile + build-report -> generate -> patch.bytes
prepared-profile + patch.bytes -> verify -> 离线校验报告
```

`prepare` 产物可在目标输入不变时复用；修改源码后重新执行 `build`、`generate`、`verify`。

## 快速开始

将版本元数据放入 `inputs/DummyDll/`，并按样例说明核对目标签名后执行：

```bash
dotnet run --no-build -c Release --project IFixPatch.SourceBuilder -- \
  prepare samples/sourcebuilder/profile.json -o .work/prepared

dotnet run --no-build -c Release --project IFixPatch.SourceBuilder -- \
  build .work/prepared/prepared-profile.json samples/sourcebuilder/patch.json -o .work/sample

dotnet run --no-build -c Release --project IFixPatch.SourceBuilder -- \
  generate .work/prepared/prepared-profile.json .work/sample/build-report.json -o .work/sample/patch.bytes

dotnet run --no-build -c Release --project IFixPatch.SourceBuilder -- \
  verify .work/prepared/prepared-profile.json .work/sample/patch.bytes --build-report .work/sample/build-report.json
```

## 命令

| 命令 | 用法 |
| --- | --- |
| `prepare` | `prepare PROFILE -o DIR` |
| `build` | `build PREPARED_PROFILE MANIFEST -o DIR` |
| `adapter` | `adapter PREPARED_PROFILE -o DIR [--project PROJECT] [--injectfix-root DIR]` |
| `generate` | `generate PREPARED_PROFILE BUILD_REPORT [--injectfix IFix.dll \| --injectfix-root DIR] -o PATCH.bytes` |
| `verify` | `verify PREPARED_PROFILE PATCH.bytes [--build-report REPORT] [-o REPORT.json]` |

`generate` 默认构建适配器；也可先用 `adapter` 构建，再以 `--injectfix DIR/IFix.dll` 复用。
从发布目录运行时，先用 `adapter --project IFixPatch.SourceBuilder/tools/InjectFix.Cli/InjectFix.Cli.csproj`
指定源码项目，再向 `generate` 传入 `--injectfix`。
退出码：成功为 0，参数或执行错误为 1，规模检查或 `verify` 校验失败为 2。

## 输入与源码约定

[profile.json](../samples/sourcebuilder/profile.json) 中的路径相对该文件解析；
可选的 `knownPatchPath` 用于核对 magic。
[patch.json](../samples/sourcebuilder/patch.json) 以 Cecil 完整签名绑定目标和实现方法。
实例目标的实现必须是静态方法，显式首参承接 `this`：

```csharp
public static int Add(Example.Calculator self, int value)
{
    return Normalize(self.Offset + value);
}

private static int Normalize(int value) => value < 0 ? 0 : value;
```

同步、静态、非泛型的辅助方法（helper）会沿调用关系收集、去重并移植为内部方法。
helper 可跨类型、跨文件；`sources` 支持 `*.cs`、`Util/*.cs`、`**/*.cs` 等通配。
`**` 只能作为最后一个目录段，其余目录段必须为字面量；展开为空会报错。

## 状态与类型移植

引用类型、静态字段、闭包和 iterator 会按可达类型图移植。
新类型限于非泛型引用类；目标已有接口/委托桥接必须覆盖所需签名。

IFix VM 的新类型静态槽初始为 `null`。`build` 会为新类型的非 literal、非 RVA 静态值类型字段
在 `.cctor` 开头显式初始化默认值；没有 `.cctor` 时生成一个，确保首次 `counter++` 等操作可读取值类型零值。
原有显式初始化在默认初始化之后按原顺序执行。引用字段保持 `null`；绑定到已有目标类型的新增字段沿用 `NewFieldInfo` 默认值路径，不自动替换目标类型初始化器。
默认初始化由 `build` 写入移植程序集，再由 `generate` 生成补丁；`verify` 只校验产物，不补写初始化。

通过 `typeBindings` 将实现程序集扩展类型绑定到现有目标，可声明新增字段和属性。
具体布局见 [状态模板](../samples/sourcebuilder/state/README.md)。

## 产物与校验

`prepare` 输出 `prepared-profile.json`、`injection-layout.json`、`clean-shell/<目标程序集名>.dll`、
`compile-ref/<目标程序集名>.dll`、适配源码、方法与字段 catalog。
`build` 输出实现 DLL/PDB、`<目标程序集名>.grafted.dll`、`process_cfg` 和 `build-report.json`。
报告记录 binding、IDMAP slot、helper、源码 SHA-256、泛型元数据引用证据及规模诊断。
`generate` 会检查产物与源码哈希，并拒绝含 `fail` 诊断的报告。

准备报告记录目标身份及注入布局文件位置。布局文件记录 wrapper、bridge、manager、redirect 类型，
以及各 IDMAP 分段的字段和原始 slot；后续阶段核对其 SHA-256。
prepared 产物必须包含目标身份和注入布局信息；缺少时需要重新执行 `prepare`。
编译引用按程序集元数据身份归集；同名不同身份或依赖内容冲突时拒绝构建。
框架引用优先于目录中的同名框架元数据壳（包括 Unity 的不同公钥版本）。
其他依赖仍拒绝同名不同身份或同身份不同内容；显式指定的目标编译引用、IFix.Core 优先于同身份的目录副本。
签名匹配接受已知框架重定向：微软签名的 mscorlib 2.0/4.0，以及 System.Core 4.0 的桌面／Unity 平台公钥。
编译引用由 `prepare` 生成，并处理 Unity 将 `Stack<T>`／`Queue<T>` 放在 mscorlib、桌面 net471 将其放在 System.dll 的差异：仅对已知签名框架身份调整编译视图，并在 graft 前恢复目标的原始归属。干净壳和运行时 extern 保留目标身份；不放宽同名业务程序集或未签名类型。编译引用缺少该归属映射时，需要重新执行 `prepare`。
这只用于编译后的签名匹配，不改写目标字段身份，也不证明目标运行时的程序集解析或 AOT 可用性。

`verify` 检查完整解析、零尾随字节、字节往返、非空 fix list 和非空方法体；
提供参考补丁时还会核对 magic。含内部方法的补丁必须提供 `--build-report`。普通静态 helper 按数量核对；
类型图补丁使用 `generate` 输出的 `*.generation.json` 核对产物/构建报告哈希及实际方法清单。
通过时 `errors` 为空；结构、索引和 fix list 同时接受校验。
已知补丁和生成补丁的 bridge、manager 及 IDMAP 程序集后缀也会与准备布局交叉核对。

`nativeSlot` 来源于目标元数据的 IDMAP，必要时应与同版本 Native 调用入口核对。
离线校验不覆盖 AOT 代码可用性、目标业务行为或客户端补丁加载。
报告、生成源码和 PDB 可能包含输入路径、符号和版本元数据，发布前应按内容筛选。

## 进一步阅读

- [能力边界](docs/Capabilities.md)
- [编写实践](docs/Practices.md)
- [示例说明](docs/Samples.md)
