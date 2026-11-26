# IFixPatch.Cli (`ifixpatch`)

IFixPatchTools 的唯一命令行封装（`ToolCommandName = ifixpatch`），按操作对象组织为三组命令：

## `target` — 宿主目标与元数据

- `ifixpatch target prepare <target> -o <dir> [--assembly NAME] [--known-patch FILE]`
- `ifixpatch target inspect <target> [--methods PATTERN] [--fields PATTERN] [--bridges] [--wrappers] [--limit N] [--json] [--cache-dir DIR]`
- `ifixpatch target adapter <target> -o <dir> [--project FILE] [--injectfix-root DIR] [--cache-dir DIR]`
- `ifixpatch target diff <left-target> <right-target> [--manifest patch.json] [--json] [-o FILE] [--cache-dir DIR]`

## `patch` — 补丁分析、反编译与底层无损重建

- `ifixpatch patch info <patch> [--target DIR|FILE] [--dump FILE] [--opcode-map FILE] [--json] [-o FILE]`
- `ifixpatch patch verify <patch> --target <DIR|FILE> [--build-report FILE] [--metadata-dir DIR]... [--json] [-o FILE]`
- `ifixpatch patch diff <left> <right> [--target DIR|FILE] [--dump FILE] [--opcode-map FILE] [--json] [-o FILE]`
- `ifixpatch patch merge <patch1> <patch2> [...] -o <out.bytes> [--target DIR|FILE] [--dump FILE] [--opcode-map FILE] [--on-conflict fail|prefer-later]`
- `ifixpatch patch decompile <patch> --target <DIR|FILE> [--opcode-map FILE] -o <out.cs>`
- `ifixpatch patch disasm <patch> [--target DIR|FILE] [--dump FILE] [--opcode-map FILE] [--method ID_OR_SIG]... [-o FILE]`
- `ifixpatch patch assemble <il|-> --base <patch> -o <out.bytes> [--target DIR|FILE] [--dump FILE] [--opcode-map FILE]`
- `ifixpatch patch export <patch> -o <out.ir.json> [--target DIR|FILE] [--dump FILE] [--opcode-map FILE]`
- `ifixpatch patch repatch (--ir <file> | --patch <file>) -o <out.bytes> [--target DIR|FILE]`
- `ifixpatch patch validate <ir>`

## `source` — C# 源码正向构建

- `ifixpatch source pack <target> <project.csproj|patch.json> -o <out.bytes> [--work-dir DIR] [--injectfix FILE] [--injectfix-root DIR] [--project FILE] [--metadata-dir DIR]... [-p KEY=VALUE]...`
- `ifixpatch source compile <target> <project.csproj|patch.json> -o <dir> [--cache-dir DIR] [-p KEY=VALUE]...`
- `ifixpatch source generate <target> <build-report> -o <out.bytes> [--injectfix FILE] [--injectfix-root DIR] [--project FILE] [--cache-dir DIR]`
- `ifixpatch source scaffold <target> --signature <cecil-sig> [--namespace NS] [--class CLS] [--name METHOD] [--cache-dir DIR]`
- `ifixpatch source diff <left-report> <right-report> [--json] [-o FILE]`

所有 `<target>` / `--target` 均统一接受 `DummyDll/` 目录、`target.json`/`profile.json` 或 `prepared-profile.json`。
设置环境变量 `IFIXPATCH_TRACE=1` 可在失败时输出完整异常堆栈。
