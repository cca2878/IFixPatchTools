# 补丁往返示例

本例为自建 IR，包含返回常量 `42` 的方法、示例类型名和 opcode 映射。
magic 和侧表均为合成数据，不用于加载到目标客户端。
以下命令在仓库根目录执行，只需 .NET 10 SDK：

```bash
mkdir -p .work/roundtrip
dotnet run -c Release --project IFixPatch.Cli -- patch validate samples/roundtrip/sample.ir.json
dotnet run -c Release --project IFixPatch.Cli -- patch repatch --ir samples/roundtrip/sample.ir.json -o .work/roundtrip/sample.bytes
dotnet run -c Release --project IFixPatch.Cli -- patch info .work/roundtrip/sample.bytes --opcode-map samples/roundtrip/opcodes.txt
dotnet run -c Release --project IFixPatch.Cli -- patch disasm .work/roundtrip/sample.bytes --opcode-map samples/roundtrip/opcodes.txt -o .work/roundtrip/sample.il
dotnet run -c Release --project IFixPatch.Cli -- patch assemble .work/roundtrip/sample.il --base .work/roundtrip/sample.bytes --opcode-map samples/roundtrip/opcodes.txt -o .work/roundtrip/rebuilt.bytes
cmp .work/roundtrip/sample.bytes .work/roundtrip/rebuilt.bytes
```

可修改 IR 或 `.il` 中的 `Ldc_I4` 操作数，再重建为另一个文件并用 `patch info` / `patch diff` 检查。
C# 反编译还需要声明目标成员的 `DummyDll`，本例不包含该输入。
