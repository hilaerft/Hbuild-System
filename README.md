# HBuild.System

一个用 C# 编写的 **C/C++ 构建系统**。配置文件是自定义的 `Config.hbuild` 格式，工具链以接口抽象（MSVC / GCC），支持精确增量、跨工程依赖与多架构隔离。

> 目标环境：Windows 7 SP1 及以上；本身以 .NET 10 构建，可 NativeAOT 发布为单文件。

---

## 快速开始

```bat
:: 1) 编译工具本身（FDD，需要机器上有 dotnet）
dotnet build src\HBuild.Cli\HBuild.Cli.csproj -c Release

:: 2) 或发布成单文件（不需要目标机装 dotnet）
tools\build-aot.cmd

:: 3) 构建工程
hbuild --project examples\hello
hbuild --project examples\hello --jobs 8 --verbose
```

退出码：`0` 成功 / `1` 构建失败 / `2` 配置或用法错误。

---

## Config.hbuild

### 语法规则

- **缩进只能是空格，每层 2 个**；Tab 直接报错。
- 层级**只由缩进决定**。键名里的点号是名字的一部分，不是层级分隔符（`debug.bin` 是一个键名）。
- `#` 到行尾是注释；引号内的 `#` 不算。
- 列表项用 `- `（必需）或 `_ `（可选，缺失不报错）。
- **未知键会报错**，并给出最近似建议；错误定位精确到 `文件:行:列`。
- 文件必须是 **UTF-8**（不做 GBK 猜测）。

### 最小示例

```
build:
  type: exe
  Build.System: MSVC
  thread: 4
  release.bin: ./out/

target:
  - name: hello
    type: exe
    output: {out}/hello.exe
    source:
      - src/main.cpp
    include:
      - include
```

单产物工程可以省略 `target` 节，由 `build` 节直接描述。

### 跨工程依赖

```
dependency:
  # 必需依赖：文件不存在会报错
  - ../lib/Config.hbuild
  # 可选依赖（"_" 开头）：不存在就跳过
  _ ../notyet/Config.hbuild
```

被依赖工程的 target 会并入同一张构建图（先构建它，它变了本项目相应重编）。

### 字段速查

| 节 | 键 | 说明 |
|---|---|---|
| `build` | `type` / `system` / `thread` | 默认目标类型 / 工具链（`MSVC`、`GCC`，`*` = 任意可用）/ 并行线程数 |
| `build` | `name` | 产物基名；target 省略 `output` 时用它拼文件名 |
| `build` | `<配置名>.bin` | **既声明配置名又给出该配置输出目录**，如 `release.bin: ./out/` |
| `build` | `<配置名>.bin.name` | 该配置的产物文件名（优先级高于 `build.name`） |
| `build` | `build_dir` / `out_dir` / `cxx_std` | 中间目录 / 输出目录 / 语言标准 |
| `build` | `<配置名>.bin` | **既声明配置名又给出该配置输出目录**，如 `release.bin: ./out/` |
| `build` | `lib` | 全局链接库（每个 target 都链） |
| `additionalOptions` | （列表） | 全局编译选项 |
| `target` | `name` / `type` / `output` / `source` / `include` / `define` / `depends` / `deploy` / `link_lib` | 产物定义 |
| `action` | `name` / `input` / `output` / `command` | 自定义命令节点（`{in}` `{out}` 代表本 action 的输入/输出文件） |
| `toolchain` | `msvc.*` / `gcc.*` | 工具链路径覆盖（不写则自动探测） |
| `if` | `<工具链>` | 按工具链覆盖配置（深合并，未匹配则忽略） |

### 按工具链分发配置

```
build:
  name: Demo
  type: exe
  Build.System: MSVC
  release.bin: ./out/
  release.bin.name: RelDemo

if:
  msvc:
    build:
      name: DemoMsvc      # 只覆盖这一项，type/release.bin 等沿用顶层
  gcc:
    build:
      name: DemoGcc
```

产物名优先级：`<配置名>.bin.name` > `build.name` > 工程目录名。

### 占位符

`{root}` `{build}` `{out}` `{obj}` `{lib}` `{arch}` `{config}` `{system}`

展开在加载期一次完成，**不做递归替换**（防止 `{a}` → `{b}` 链式展开）。

---

## 命令行

```
hbuild [build] [选项]

  --project <目录|文件>   工程目录（含 Config.hbuild）或配置文件路径
  --config <名称>         构建配置，默认 release
  --jobs <N>              并行线程数（覆盖 build.thread）
  --verbose               打印每个文件的编译结果与重编理由
  --keep-going            编译失败后继续编译其余文件（默认 fail-fast）
  --help                  显示帮助
```

---

## 能力

| 能力 | 说明 |
|---|---|
| **增量** | 命令哈希 + 头文件依赖（MSVC `/sourceDependencies` JSON，GCC `-MMD`）+ `.hbst` 状态文件；每次重跑都会打印理由 |
| **并行** | 全局编译队列，固定 worker 线程 + `Interlocked` 取任务，**并发峰值精确等于 `thread`** |
| **多工具链** | `IToolchain` 抽象；MSVC 与 GCC 实现，内核不认具体编译器 |
| **跨工程依赖** | 被依赖工程并入同一张图，dll 产物自动部署到消费方目录 |
| **action** | 通用自定义命令节点，参与拓扑与增量 |
| **deploy** | 附属文件（如 `plugin.ini`）自动跟随产物 |
| **多架构** | `build/<config>/<arch>/`，x86 与 x64 的中间文件与产物互不覆盖 |
| **日志** | 每次编译/链接/action 的完整命令行与输出落到 `build/<config>/<arch>/logs/<target>.log` |
| **IDE 集成** | 每次构建在根工程目录写出 `compile_commands.json`（JSON Compilation Database），clangd / IDE 直接可用；增量跳过的文件同样收录 |

---

## 发布为单文件

```bat
tools\build-aot.cmd
```

产出 `src\HBuild.Cli\bin\Release\net10.0\win-x64\publish\hbuild.exe`（约 2.9 MB，无 `coreclr.dll`、零托管 dll，目标机不需要装 .NET）。

脚本会自己处理 NativeAOT 需要的四个条件：`PublishAot` + `UsingTask` 覆盖（躲开 x86 task host 的 MSB4216）、`DOTNET_ROOT`、`TEMP` 指向工作区。

---

## 目录结构

```
src/
  HBuild.Config/      Config.hbuild 解析器、schema 校验、依赖加载
  HBuild.Core/        模型、构建图、执行器、工具链实现
  HBuild.Cli/         命令行入口
tests/HBuild.Tests/   零依赖自测程序（31 项用例）
examples/             示例工程（hello / threaddep / crossdep / gcc）
tools/build-aot.cmd   NativeAOT 发布脚本
docs/SPEC.md          设计规格
```

---

## 实现状态

| 阶段 | 内容 | 状态 |
|---|---|---|
| P0 | 配置加载 + schema 严格校验 | ✅ |
| P1 | MSVC 编译链接 + 跨工程依赖 | ✅ |
| P2 | 增量（命令哈希 + 头依赖 + 状态文件） | ✅ |
| P3 | 并行 + 日志 + fail-fast / keep-going | ✅ |
| P4 | action / deploy / 多架构隔离 | ✅ |
| P5 | GCC 工具链 | ✅ Windows/MinGW 已验证；**Linux 未验证** |

实测数据（`pluginkit`，5 target / 41 文件 / 4 核）：

- 全量 **9.05 s** → 增量 no-op **0.09 s**
- `thread` 1/2/4 → 33.41 / 21.31 / 18.30 s（并发峰值精确等于设定值）

---

## 已知限制

- **Linux 未验证**：GCC 实现只在 Windows MinGW（GCC 16.2.0）上跑过，产出 PE。Linux 下的 ELF、库名约定、`-l` 写法均未实测。
- **不做包管理**：无 vcpkg / conan 集成。
- **无远程缓存**：不做分布式构建。
- **单产物工程的 `output` 可省略**：省略时默认 `<工程名>.exe`。

---

## 文档

- 设计规格与决策记录：[`docs/SPEC.md`](docs/SPEC.md)
- 示例工程：[`examples/`](examples/)
