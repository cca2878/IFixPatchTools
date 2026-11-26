# C# 源码构建模板

本例展示实例目标、显式 `this` 参数和静态 helper 的布局。目标契约为自定义类型：

```csharp
namespace Example
{
    public class Calculator
    {
        public int Offset;
        public int Add(int value) => Offset + value;
    }
}
```

本目录只提供 replacement 源码和配置，不包含注入后的目标程序集或 IFix runtime。
将同版本 `DummyDll/` 放到本地目录后，可直接用 `ifixpatch source pack <DummyDll目录> samples/sourcebuilder/patch.json -o out.patch.bytes` 构建，或通过 `profile.json` 显式指定目标程序集与 `knownPatchPath`。

详见 [IFixPatch.Build 文档](../../IFixPatch.Build/README.md) 与 [IFixPatch.Cli 命令参考](../../IFixPatch.Cli/README.md)。
无需目标程序集的可运行示例见 [roundtrip](../roundtrip/README.md)。
