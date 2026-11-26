# 编写实践

命令从仓库根目录执行；能力边界见 [Capabilities.md](Capabilities.md)。

## 查询目标签名、字段与桥接能力

`prepare` 输出的 `catalog.json`、`field-catalog.json` 与 `injection-layout.json` 可直接用 `inspect` 和 `scaffold` 查询：

```bash
# 查看宿主目标概览（可直接传 DummyDll 目录或 prepared-profile.json）
dotnet run --no-build -c Release --project IFixPatch.Cli -- target inspect DummyDll

# 搜索方法（含 IDMAP slot）、字段、可用接口桥与委托包装器签名
dotnet run --no-build -c Release --project IFixPatch.Cli -- \
  target inspect DummyDll --methods Example.Calculator::Add --fields Offset --bridges --wrappers

# 生成带正确显式 self 参数的 C# 替换桩与 patch.json 绑定片段
dotnet run --no-build -c Release --project IFixPatch.Cli -- \
  source scaffold DummyDll --signature "System.Int32 Example.Calculator::Add(System.Int32)"
```

加 `--json` 可输出结构化 JSON 供脚本消费。字段可见性来自未改动的输入程序集；编译引用会放宽访问权限。
自动属性后备字段按元数据名字 `<Prop>k__BackingField` 识别。

## 核对目标 API

每个 API 的可用性都应针对具体版本记录证据：

| 证据 | 能说明什么 |
| --- | --- |
| 元数据中找到类型或签名 | 存在元数据引用 |
| 找到同版本 Native 实现或 AOT 实例 | 具备进一步核对调用的依据 |
| 补丁离线生成并通过 `patch verify` | 通过工具的静态结构、轮转与风险检查 |
| 客户端实际执行相应路径 | 该版本与调用场景已完成运行时验证 |

泛型类型与方法还需核对 AOT 实例，见 [泛型引用证据](Capabilities.md#泛型引用证据)。
格式化数值时应显式考虑区域设置和分隔符；使用 `InvariantCulture` 等 API 前，
同样需要检查它在目标运行时是否可用。

## 组织源码

推荐直接使用标准 C# `.csproj` 组织补丁工程：

- 在 `.csproj` 中加入 `<Import Project="$(IFixTargetProps)" Condition="'$(IFixTargetProps)' != ''" />`，即可复用 `target prepare` 产出的 `compile-ref`、`DummyDll`、`net471` 契约与 `IFixPatch.Annotations`。
- 用 `[PatchTarget(typeof(T), nameof(T.M))]` 声明替换入口、`[PatchExtension(typeof(T))]` 声明类型扩展；单程序集或多 `<ProjectReference>` 组合包可用 `Override = true`、`[assembly: PatchExclude(...)]` 与零转发的 `[assembly: PatchBind(...)]` 管理绑定。
- 构建期字符串常量用 `<IFixConstant Include="Ns.Type.Member" Value="$(Prop)" />` 声明，并通过 `ifixpatch source compile/pack ... -p Prop=Value` 传入。
- `IFixTarget.props` 默认在 `CoreCompile` 前按相对路径 Ordinal 排序 `@(Compile)` 并记录完整编译输入（含纯常量文件）。

清单模式（`patch.json`）继续支持：`sources` 与 `excludeSources` 支持相对路径及绝对路径通配，按稳定顺序展开；不要在源码目录中混入 `obj/`、`bin/` 或无关文件。

`source generate` 会核对构建报告中记录的每个源文件的 SHA-256。
源码改变后必须重新 `source compile`，否则会收到 `Patch source changed after build` 错误。

## 规模与运行验证

查看 `build-report.json` 的 `size` 和 `diagnostics`。
递归调用不能静态定界，工具会给出警告；阈值及其含义见 [规模限额](Capabilities.md#规模限额)。
先排查意外生成的 helper、递归或过大的方法，再决定是否调整警告阈值。

每个新增业务入口、API 组合或复杂 IL 都应在目标客户端执行相应路径。
记录目标版本、输入及产物 SHA-256、离线结果和客户端观察结果，避免将单个入口的成功推广到整个补丁。
