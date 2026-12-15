# HBuild.System —— 设计规格（SPEC）

> 状态：**草案 v0.1**，待审阅。
> 日期：2026-12-08
> 定位：全新的、独立的 C/C++ 构建系统。**不继承** Plugin.System `Tools\PkBuild` 的任何代码与状态文件格式，只继承它踩过的经验教训（见 §11）。

---

## 0. 阅读指引

| 章节 | 内容 | 是否已定 |
|---|---|---|
| §1 | 目标与非目标 | 已定 |
| §2 | 概念模型 | 已定（核心） |
| §3 | 配置文件规范 `Config.hbuild` | 已定（格式已拍板） |
| §4 | 工具链抽象（跨平台关键） | 待审 |
| §5 | 增量与缓存 | 待审 |
| §6 | 调度与并发 | 待审 |
| §7 | CLI 规范 | 待审 |
| §8 | 目录结构与代码组织 | 待审 |
| §9 | 诊断与退出码 | 已定 |
| §10 | 分阶段交付与验收 | 待审 |
| §11 | 继承的经验约束 | 已定（硬约束） |
| §12 | 待确认项 | **需要你拍板** |

**标注约定**：`[假设]` = 我的推断，需你确认；`[待定]` = 尚未设计；`(必须)` = 验收硬条件。

---

## 1. 目标与非目标

### 1.1 目标

1. **(必须) 正确**：增量构建绝不漏编。改了任何影响产物的输入（源文件、头文件、编译/链接命令、工具链版本），对应产物必须重编。
2. **(必须) 快**：全量构建并行推进；增量 no-op 应在百毫秒级返回。
3. **(必须) 可移植**：同一份工程配置，Windows（MSVC）与 Linux（GCC/Clang）都能构建，平台差异收束在工具链抽象层（§4），不污染工程配置。
4. **(必须) 自包含**：零第三方依赖，只用 .NET BCL（含自定义配置格式解析、进程调度、哈希）。可离线构建。
5. **可诊断**：失败时给出「哪条命令、原始输出、依赖链」，而不是只给一个退出码。
6. **可扩展**：除编译/链接外，支持通用「自定义动作」（代码生成、资源打包），避免像 PkBuild 那样把 `cef` 这类特例硬编码进内核。

### 1.2 非目标

- 不做通用包管理（无 vcpkg/conan 集成，第一版）。
- 不做分布式构建（无远程缓存、无多机）。
- 不做 IDE 集成（不生成 `.sln`）。`compile_commands.json` 已实现，见 §5.4。
- 不追求与 PkBuild 增量状态互认（独立系统，`.d` 格式不同）。

---

## 2. 概念模型

核心是**四层模型**，从「声明」到「执行」单向收敛：

```
Project ── 一个工程根（含 Config.hbuild），可被 --project 指定
  └─ Target ── 一个产物单元（exe / dll / static / custom）
       └─ Rule ── 一条执行规则（compile / link / action），描述「输入→输出」
            └─ Node ── 图中的可执行节点（一个 .cpp 的编译、一次链接）
```

### 2.1 Target

一个 Target = 一个产物 + 它的输入集合。

```
target:
  - name: pkembed
    type: dll                        # exe | dll | static | custom
    output: {out}/pkembed.dll
    source:                          # 支持 glob（§3.11）
      - src/embed/*.cpp
    include:
      - include
    define:
      - PK_EMBED_EXPORTS
    depends:                         # 其他 Target（顺序 + 链接输入）
      - sandbox_core
    link_lib:
      - user32.lib
```

### 2.2 Rule / Node

Target 内部由规则实例化为节点：

| 规则 | 输入 | 输出 | 备注 |
|---|---|---|---|
| `compile` | .cpp/.c + 全部头文件 | .o/.obj | 每源文件一个节点 |
| `link` | 本 Target 的 .o + 依赖 Target 的产物 | exe/dll/lib | 每 Target 一个节点 |
| `action` | 声明的输入文件 | 声明的输出文件 | 通用自定义命令（§3.12） |

**关键设计决定（与 PkBuild 的差异）**：PkBuild 是「先全量编译、再按 target 串行链接」的两段式；HBuild 把两者统一成**一张 DAG**，链接只是依赖了若干 compile 节点的一个节点。这样 `--target X` 剪枝、失败影响面、并行度都由 DAG 自然得出，不需要特判。

### 2.3 依赖的两个来源

1. **显式声明**：`depends`（Target 间）、`action` 的 `inputs`。
2. **隐式发现**：编译产出的头文件依赖（§5.2），在首次编译后补进图中。

隐式依赖是增量的正确性来源，**不允许关闭**。

---

## 3. 配置文件规范：`Config.hbuild`

### 3.1 定位

**不使用 YAML**（也不是 YAML 子集）。格式由本规格**自定义**，解析器手写、零依赖。已定三项前提：缩进 + `- ` 列表、未知字段严格报错、文件编码 UTF-8。

### 3.2 词法规则

| 规则 | 规定 |
|---|---|
| 编码 | UTF-8。接受并剥离 BOM；非法字节序**报错**。**不对内容做任何字符集嗅探**——凡是合法 UTF-8 的字符（哪怕看起来像乱码，如 `憧?`）一律原样接受，不猜 GBK、不替换、不警告 |
| 换行 | `LF` 与 `CRLF` 等价 |
| 缩进 | **只允许空格**，每层 **2 空格**；出现 Tab 报错 |
| 注释 | `#` 到行尾；引号内的 `#` 不算注释 |
| 空行 | 忽略（仅含空白的行同等视作空行） |
| 行尾空白 | 忽略 |

### 3.3 三种行

| 形式 | 含义 |
|---|---|
| `key: value` | 标量赋值 |
| `key:` | 开启映射块，其后缩进 **+2** 的行属于它 |
| `- value` 或 `- key: value` | 列表项；`-` 后**恰好 1 个空格** |
| `_ value` 或 `_ key: value` | **可选**列表项（元素缺失时不报错，见 §3.13）；`_` 后同样恰好 1 个空格 |

列表项可以承载映射，此时首字段与 `-` 同行，其余字段与首字段左对齐：

```
target:
  - name: hello
    type: exe
```

**缩进跳层**（0 → 4）、**缩进回退到不存在的层级**、**Tab** 均报错，错误信息指出期望的缩进宽度。

### 3.4 键名

- 字符集：字母、数字、`_`、`-`、`.`。其他字符报错。
- **大小写不敏感匹配**：`Build.System` 与 `build.system` 等义，错误提示中给出规范写法。
- schema 可为一个键声明**别名**（如 `Build.System` ≡ `system`），使写法差异不影响语义；错误提示只列主名，避免噪音。
- **点号是键名的一部分，不表示层级**——层级只由缩进决定。因此 `Build.System` 是一个完整键名，而非 `build` 下的 `System` 子键。
- 同一映射内**重复键报错**。

### 3.5 值类型

| 类型 | 写法 | 说明 |
|---|---|---|
| 裸字符串 | `MSVC`、`./bin/Debug/` | 去首尾空白，内部原样（**保留尾部 `/`**） |
| 引号字符串 | `"C:\Program Files\..."` | 值含首尾空格、`#`、`:` 时**必须**加引号；只有 `\\` 与 `\"` 视为转义，**其余反斜杠原样保留**（避免 Windows 路径必须双写） |
| 布尔 | `true` / `false` | 不区分大小写 |
| 整数 | `0`、`4` | 十进制 |
| 列表 | 缩进 +2 的 `- ` 项 | 见 §3.3 |

**歧义优先报错，不做猜测**——例如值里出现未加引号的 `#`，直接报错而不是当作注释吞掉后半段。

### 3.6 模式键（pattern key）

`build` 节允许**动态键**，名字由用户决定、无法在 schema 中枚举：

```
build:
  debug.bin: ./bin/Debug/
  release.bin: ./bin/Release/
```

约定 `<配置名>.bin`：**既声明一个名为 `<配置名>` 的构建配置，又给出该配置的输出目录**（所以上例声明了 `debug`、`release` 两个配置）。

模式键不与「未知键报错」冲突——只有**既不匹配任何模式、又不在 §3.7 字段表**里的键才报错。

### 3.7 严格校验（必须）

| 情况 | 行为 |
|---|---|
| 未知键 | 报错，附「该节可用键」清单 + 最近似键建议（编辑距离 ≤ 2） |
| 类型不符 | 报错（该要列表给了标量、该要整数给了文本等） |
| 同一映射重复键 | 报错 |
| 缩进非法 / Tab / 跳层 | 报错，指出期望宽度 |
| 引号不配对 | 报错 |
| 必需字段缺失 | 报错，指出缺失键的完整路径 |

统一错误格式，**精确到行:列**：

```
Config.hbuild:12:3: 错误: build 节没有 "sources" 键。该节可用: type, system, build_dir, out_dir, common_flags, cxx_std
Config.hbuild:18:1: 错误: 缩进宽度 3 非法，本层应为 2 或 4
Config.hbuild:25:7: 错误: target 的必需键 "output" 缺失
```

### 3.8 字段表（schema v1）

| 节 | 键 | 类型 | 必填 | 说明 |
|---|---|---|---|---|
| `project` | `name` | 串 | 否 | 工程名，默认取目录名 |
| `dependency` | （列表项） | 列表 | 否 | 其他项目的 `Config.hbuild` 路径（§3.13） |
| `if` | `<工具链>` | 映射 | 否 | 按工具链覆盖配置，深合并（§3.14） |
| `build` | `type` | 枚举 | 否 | `exe`\|`dll`\|`static`\|`custom`，默认目标类型 |
| `build` | `system` | 串 | 是 | 工具链名：`MSVC`\|`GCC`\|`Clang`；`*` 表示任意可用编译器（按 MSVC → GCC 顺序取第一个能用的） |
| `build` | `name` | 串 | 否 | 产物基名；target 省略 `output` 时用它拼出产物文件名 |
| `build` | `build_dir` | 串 | 否 | 中间目录，默认 `build` |
| `build` | `common_flags` | 列表 | 否 | 全目标共用编译选项 |
| `build` | `cxx_std` | 串 | 否 | 如 `c++20` |
| `build` | `thread` | 整数 | 否 | **并行编译线程数**，默认取 CPU 核数；`jobs` 为别名（§6） |
| `build` | `<config>.bin` | 串 | 否 | 模式键：配置名 + 该配置输出目录（§3.6） |
| `build` | `<config>.bin.name` | 串 | 否 | 该配置的产物文件名，优先级高于 `build.name` |
| `toolchain` | `default` | 串 | 否 | 默认工具链名 |
| `toolchain.msvc` | `vs_buildtools` / `toolset` / `host_arch` / `target_arch` | 串 | 视情况 | MSVC 探测参数 |
| `toolchain.gcc` | `cc` / `cxx` / `ar` / `target_arch` | 串 | 视情况 | GCC 命令覆盖 |
| `config.<name>` | `add_flags` / `remove_flags` / `link_flags` | 列表或平台映射 | 否 | 见 §4.2 |
| `target` | `name` | 串 | 是 | 唯一 |
| `target` | `type` | 枚举 | 否 | 默认取 `build.type` |
| `target` | `output` | 串 | 是 | 产物路径（支持占位符） |
| `target` | `source` / `include` / `define` / `depends` / `link_lib` / `link_flag` / `deploy` | 列表 | 否 | 均为列表（§3.9 glob） |
| `action` | `name` | 串 | 是 | |
| `action` | `input` / `output` / `command` | 列表 | 是 | `command` 为 argv 数组 |
| `publish` | `files` | 列表（`from`/`to`） | 否 | 产物收集 |

> 键名一律单数（`source` 而非 `sources`），列表由缩进 `-` 表达，不再靠复数名暗示。

### 3.9 完整示例

```
# HBuild 示例工程
project:
  name: hello
  jobs: 0

build:
  type: exe
  Build.System: MSVC
  cxx_std: c++20
  common_flags:
    - /nologo
    - /W4
    - /EHsc
  debug.bin: ./bin/Debug/
  release.bin: ./bin/Release/

config.release:
  add_flags:
    MSVC:
      - /O2
      - /MD
    GCC:
      - -O2

target:
  - name: hello
    type: exe
    output: {out}/hello.exe
    source:
      - src/main.cpp
      - src/util.cpp
    include:
      - include
    define:
      - HELLO_BUILD
    link_lib:
      - user32.lib
```

单产物工程可省略 `target` 节，由 `build` 节直接描述（此时 `- ` 列表直接挂在 `build.source` 等下）。

### 3.10 占位符

`{root} {build} {out} {obj} {lib} {log} {config} {arch} {system}`。
展开在**加载期一次完成**，**不做递归替换**（防止 `{a}` → `{b}` 的意外链式展开）。

### 3.11 glob 支持

`source` 允许 `dir/*.cpp` 与 `dir/**/*.cpp`。
**(必须)** 展开结果按路径序稳定排序；**(必须)** 空 glob 报错（目录拼错时立刻暴露，而不是悄悄产出空库）。

### 3.12 自定义动作

```
action:
  - name: gen_version
    input:
      - scripts/version.txt
    output:
      - {obj}/version.h
    command:
      - python
      - scripts/gen.py
      - {in}
      - {out}
```

`command` 是 **argv 数组**而非 shell 字符串：跨平台无 shell 差异，也免去引号转义博弈。（PkBuild 没有此能力，原系统靠 `cef` / `cef_link` 两个布尔字段把 CEF 逻辑硬编码进内核，新系统用通用 action 表达。）

### 3.13 跨项目依赖 `dependency`

```
dependency:
  # 必须指向其他项目的 Config.hbuild
  - ../Demo/Config.hbuild
  - ../Demo-2/Config.hbuild
```

这是 PkBuild 完全没有的能力（它只有单工程）。**格式与语义已定（2026-12-09）**：

| 标记 | 含义 |
|---|---|
| `- path` | **必需依赖**：文件不存在 → 报错，错误中给出解析后的绝对路径 |
| `_ path` | **可选依赖**：文件不存在 → 跳过，记入 `SkippedDependencies`，**不报错** |

其余约束：

- 元素必须是字符串路径；**(必须)** 指向一个 `*.hbuild` 文件。
- 相对路径**按本文件所在目录**解析，不按进程 cwd。
- **(必须)** 循环依赖检测：A → B → A 时报错并打印环（`A → B → A`）。
- **(已定)** 语义为 **S2 连带构建**：被依赖项目的 target 纳入同一张 DAG，先构建它；它变了本项目相应重编。`S1 只取产物` 与 `S3 显式引用 target` 不采用。
- **(必须) dll 产物自动部署**：target 的 `depends` 里若有 dll 目标，构建后把该 dll 复制到本 target 的输出目录。**实测依据**：不复制时 `LoadLibraryA("xy.dll")` 返回 `GetLastError=126`（`ERROR_MOD_NOT_FOUND`）。

### 3.14 产物命名与条件配置

**(已实现 2026-12-14)**

产物名优先级（高 → 低）：

1. `<config>.bin.name` —— 该配置专属的产物文件名
2. `build.name` —— 工程级基名
3. 工程目录名

target 省略 `output` 时，产物 = `{out}/<产物名><扩展名>`（exe → `.exe`、dll → `.dll`、static → `.lib`）；`custom` 仍必须显式写 `output`。

`if.<工具链>` 按当前工具链做**深合并覆盖**：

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
      name: DemoMsvc
  gcc:
    build:
      name: DemoGcc
```

- 只覆盖写到的键，其余沿用顶层（上例 msvc 下 `type`、`release.bin` 都保留）
- **未匹配当前工具链时整块忽略**，回退到顶层配置
- `if` 分支**跳过 required 检查但保留键名校验**：只写部分键是合法的（天然不满足顶层 required 约束），但拼错键名仍会报错并给出最近似建议

`system: *` 表示不限编译器，构建时按 MSVC → GCC 顺序取第一个可用的；此情形下 `if` 的工具链键取 `msvc`。

**实测**（`examples/features`）：`release.bin.name: RelDemo` + `system: "*"` → 选中 MSVC、产物 `RelDemo.exe`；去掉 `.bin.name` 后由 `if.msvc.build.name: DemoMsvc` 生效 → `DemoMsvc.exe`。

---

## 4. 工具链抽象（跨平台核心）

### 4.1 分层

```
IToolchain                      ← 内核只依赖这层
  ├─ MsvcToolchain              ← cl.exe / link.exe / lib.exe
  ├─ GccToolchain              ← gcc / g++ / ar（Linux）
  └─ ClangToolchain            ← 后续可加（Windows/Linux 均可）
```

`IToolchain` 契约（最小面）：

| 成员 | 语义 |
|---|---|
| `TargetArch` / `HostArch` | x86 / x64 / arm64；内核据此选输出目录（§8.2） |
| `Probe()` | 探测工具链是否存在、版本号；失败返回**结构化**原因 |
| `CompileCommand(src, obj, flags, includes, defines)` | 返回 `argv[]` |
| `LinkCommand(objs, deps, output, kind)` | 返回 `argv[]` |
| `DepCapture` | 头文件依赖采集方式：`ShowIncludes` \| `SidecarDepfile` |
| `Environment()` | 该工具链需要的环境变量（MSVC 需要自建 INCLUDE/LIB，GCC 不需要） |
| `ObjectExt` / `StaticLibExt` / `SharedLibExt` | 扩展名约定 |

### 4.2 两平台差异收束点

| 关注点 | Windows / MSVC | Linux / GCC |
|---|---|---|
| 依赖采集 | `/showIncludes` + 正则解析 stdout（注意中文/英文前缀） | `-MMD -MF <sidecar.d> -MT <target>`，读文件 |
| 并行 | 内核线程池直接起 `cl.exe` | 同 |
| 环境 | 自建 `PATH` / `INCLUDE` / `LIB`，并剥离外部 `CL` `_CL_` | 继承父环境 |
| 链接静态库 | `lib.exe` | `ar rcs` |
| 输出前缀 | `dll` / `exe` / `lib` | `libX.so` / `X` / `libX.a` |

**(必须)** 上层配置文件中**不出现** `cl.exe`、`/O2` 这类编译器特有写法才能跨平台。为此 `add_flags` 允许按工具链分支：

```
config.release:
  add_flags:
    MSVC:
      - /O2
    GCC:
      - -O2
```

若 `add_flags:` 下直接就是 `- ` 列表项（不分支），则对所有工具链生效。

**实现状态（2026-12-10）**：`IToolchain` 接口 + `MsvcToolchain` / `GccToolchain` 两个实现已落地，内核（`BuildRunner`）只依赖接口。实测 MinGW-w64 **GCC 16.2.0** 全链路通过：编译、链接、运行、增量（no-op 0.02s）。

GCC 侧踩到两个 Windows 特有坑，都在 depfile 解析上：

1. **盘符冒号不能当分隔符**：make 格式是 `target: dep ...`，但路径 `D:\...` 也含冒号。必须找 `": "`（冒号+空格）；用第一个冒号会切在盘符上，把依赖全切碎。
2. **`#` 被 make 转义成 `\#`**：本工程路径含 `C#`，不反转义就会把依赖切碎（与空格转义 `\ ` 同类，需一并处理）。

**另有一个跨层一致性陷阱**：schema 的键别名（如 `Build.System` ≡ `system`）只在 `SchemaValidator` 里生效，若模型层按字面名读取就会**静默降级**为默认值（表现为「校验通过但配置被忽略」）。`ProjectModel` 的取值函数现在支持传入别名列表。

### 4.3 版本指纹

**(必须)** 工具链探测出的版本号参与命令哈希（§5.1）。理由：换编译器版本后产物应失效，否则会用到 ABI 不兼容的旧 .o。

---

## 5. 增量与缓存

### 5.1 判定规则：命令哈希 + 依赖时间

一个节点需要重跑，当且仅当满足任一：

1. 输出文件不存在；
2. 状态文件缺失或损坏；
3. **命令哈希**变化（命令参数 + 工具链版本 + 目标架构的稳定哈希）；
4. 任一显式或隐式依赖的 `mtime` 晚于输出；
5. 任一依赖文件已消失。

这是 PkBuild 已验证的模型，新系统沿用。**不采用**全局内容哈希的理由：C++ 项目头文件数量大，全量哈希读盘成本高于 mtime 比较；mtime 的已知弱点（时间戳回拨）用「命令哈希 + 依赖消失即重编」覆盖主要场景。

`[待定]` 可选 `--stamp=content` 模式：对少数关键输入（如生成的 .h）改用内容哈希，规避 mtime 假阴性。

### 5.2 状态文件

每节点一个状态文件，**与 obj 同目录**：`<obj>.hbst`（链接状态为 `<objdir>/_link.hbst`）：

```
# hbuild state v1
# cmdhash <sha256 hex>
# deps
<abs path>
<abs path>
...
```

**(必须) 头依赖来自 `/sourceDependencies` 的 JSON，不解析 `/showIncludes`。**

理由（实测）：`/showIncludes` 把依赖打到 stdout，在中文机器上是 **GBK(936)** 输出；.NET 按 UTF-8 解码得到乱码，正则匹配 `注意: 包含文件:` 必然失败。
改用 `cl /sourceDependencies <file>.json` 后，依赖是 **UTF-8 JSON**，UTF-8 JSON 不依赖任何代码页，且能精确拿到 `Data.Includes` 数组（实测 `xy.cpp` 解析出 13 个头文件）。

JSON 缺失或损坏时返回**空依赖列表**（退化为只看源文件 mtime）——方向是「宁可多编，不可漏编」。

### 5.3 重编理由必须可见

no-op 之外每次重跑都要记录**原因**（`obj 缺失` / `编译命令已变` / `依赖已更新: xxx.h`），并在 `--verbose` 下打印。这是排查「为什么又全量编译了」的唯一手段。

### 5.4 compile_commands.json（IDE 集成）

每次构建在**根工程目录**（`Config.hbuild` 所在处）写出 `compile_commands.json`，格式为 JSON Compilation Database：

```json
[
  {
    "directory": "<工程目录绝对路径>",
    "file": "<源文件绝对路径>",
    "output": "<.obj 绝对路径>",
    "arguments": ["<cl.exe 绝对路径>", "/nologo", "/c", "...", "<源文件>"]
  }
]
```

三条硬性约定：

1. **描述计划，不描述执行**。条目在编译阶段**之前**由全量任务列表生成，因此增量命中而被跳过的文件同样收录——否则改一个头文件后 clangd 会丢掉大半个工程，索引直接塌掉。
2. **跨工程合并为一个文件**。`dependency:` 连带进来的工程，其源文件也写进根工程这一个文件，`directory`/`output` 各指各的工程与 target 中间目录；路径一律绝对路径，避免相对路径随 cwd 漂移。
3. **写失败只警告，不失败构建**。IDE 体验不应影响构建结果。

`arguments` 是**未经裁剪**的真实编译器命令行（含 `/sourceDependencies` 这类构建专用开关）。理由：裁剪规则会随工具链演进而腐坏，而 clangd 对未知开关是容错的；保持与真实编译一致，索引才和实际行为相符。

---

## 6. 调度与并发

- **图遍历**：拓扑排序 + 分层（同一层的节点无依赖，可全并行）。
- **执行**：**固定数量的 worker 线程**，数量 = `build.thread`（未配置则 `Environment.ProcessorCount`）；CLI `--jobs` 覆盖配置值。
- **(必须) 并发上限必须精确**：用 worker 线程 + `Interlocked.Increment` 从共享计数器取任务，**不要**用 `Task.Run` + `SemaphoreSlim`——后者会因线程池 hill-climbing 注入超额线程，实际并发超过设定值（PkBuild 实测过）。
- **(必须) 并发峰值 = `thread` 上限**：已实测 `--jobs 1/2/4` 时峰值精确为 `1/2/4`（6 个源文件的工程）。

**真实工程实测（2026-12-09，pluginkit：5 target / 41 文件 / 4 核）**：

| thread | 旧：target 串行 | 新：全局编译队列 | 加速比（新） |
|---|---|---|---|
| 1 | 33.41s | 24.33s | 1.00× |
| 2 | 21.31s | 15.08s | 1.61× |
| 4 | 18.30s | **12.78s** | **1.90×** |

调度实现：**全局编译队列 + 拓扑链接**——所有 target 的编译任务共享一个 worker 池（不再按 target 分批，消除每批收尾的 worker 空转），链接按依赖拓扑串行，上游失败的下游标记 `blocked`（实测 `pkcommon` 失败 → 3 个下游 blocked，`pkmgr` 正确列出传递依赖）。

**(剩余瓶颈)** 仍非完整 DAG：链接与后续 target 的编译不重叠。但 4 核只到 1.90× 的主因是 **Amdahl**——`pk_sandbox.cpp`（40 KB）这类大文件的单次编译时间就是下限，worker 再多也无法压缩它。
- **失败语义**（已实现 2026-12-10）：
  - 默认 **fail-fast**：任一编译失败即置 `_abort`，未启动的任务记为 `skipped`，正在跑的跑完。实测 pluginkit 注入 1 个语法错误 → **0.82s 中止**（1 失败 / 37 跳过 / 4 阻塞）。
  - `--keep-going`：不中断，尽量多报。同一场景 → **8.66s**（41 文件全试，1 失败 / 4 阻塞）。
  - 上游失败的 target 标 `blocked` 并列出传递依赖，不跑出无关错误。
- **超时**：`[待定]` 单节点超时（防挂死），默认关闭。
- **(必须)** 进程输出必须完整捕获并落日志文件，终端只显示修剪后的摘要（去掉成百行 `/showIncludes`）。完整日志路径在失败提示里给出。

---

## 7. CLI 规范

```
hbuild [命令] [选项]
```

| 命令 | 语义 |
|---|---|
| `build`（默认） | 构建全部或 `--target` 指定目标的传递闭包 |
| `clean` | 删 build 目录产物；`--all` 连 out 一起 |
| `list` | 列出目标与依赖关系 |
| `doctor` | 环境自检：工具链探测、路径可写性、配置合法性 |
| `graph` | 输出 DAG（dot 格式，可选） |

通用选项：`--project <dir>`、`--config <name>`、`--jobs N`、`--target <name>`（可多次）、`--verbose`、`--keep-going`、`--define K=V`、`--dry-run`。

**退出码**（沿用并固化）：

| 码 | 含义 |
|---|---|
| `0` | 成功 |
| `1` | 构建失败 |
| `2` | 配置/用法错误 |

**`--dry-run` 是新增能力**：只打印将执行的命令与重编原因，不落盘。用于审计增量判定是否正确。

---

## 8. 目录结构与代码组织

### 8.1 源码

`[假设]` 实现语言 C# / .NET 10（同 HBuild.System 所在技术栈与 PkBuild 一致）。若你希望换语言，见 §12 问题 1。

```
HBuild.System\
  HBuild.sln
  src\
    HBuild.Cli\          入口、参数解析、命令分发
    HBuild.Core\         图、节点、调度、增量判定（平台无关）
    HBuild.Config\       Config.hbuild 解析器 + 配置模型 + 严格校验
    HBuild.Toolchain\    IToolchain 与具体实现（Msvc / Gcc）
    HBuild.Diag\         日志、彩色输出、诊断格式化
  tests\
    HBuild.Tests\        单元测试（配置解析、哈希、增量判定）
  examples\
    hello\               最小工程（1 个 exe）
  docs\
    SPEC.md              本文件
    PITFALLS.md          踩坑记录（随开发累积）
```

分层原则：`Cli → Core → (Config, Toolchain, Diag)`；`Core` **不引用**任何具体工具链类型，只面向接口。这样加第三个工具链只需新增一个实现。

### 8.2 产物布局

```
build\<config>\<arch>\obj\<target>\...   中间文件 + 状态文件（.hbst）
build\<config>\tmp\                      cl.exe 的 _CL_* 临时文件（必须落工作区）
out\<arch>\                              最终产物（配置里写 release.bin: ./out/{arch}/）
```

`<arch>` 来自 `toolchain.*.target_arch`（默认 `x86`），并可通过 `{arch}` 占位符用于输出路径。
**(实测 2026-12-10)** 同一工程先后以 x64 / x86 构建，`build\release\{x86,x64}` 与 `out\{x86,x64}` 四者并存互不覆盖；`pkhost.exe` 分别为 258,048 B（x86）与 324,096 B（x64）。

`<arch>` 维度是 PkBuild 没有的——它假设单架构。跨平台 + 多架构（x86/x64 并存，你们的项目实际就有 `demo_life` 与 `demo_life_x64`）需要显式隔离，否则两种架构的 .obj 会互相踩。

### 8.3 自身运行时依赖（公用工具的硬约束）

**实测事实**：本机 `dotnet` **不在 PATH**（`where.exe dotnet` 无结果）；现有两处安装——
`D:\Backup\dotnet`（公用，SDK 5.0.408 ~ 10.0.404，运行时 10.0.15）、
`D:\Backup\Plugin.System\dotnet`（**Plugin.System 专有**）。

由于 HBuild.System 要被多个工程复用，**(必须) 不得硬编码任何项目的局部 dotnet 路径**。启动脚本按以下顺序解析，命中即停：

1. 环境变量 `HBUILD_DOTNET`（指向 dotnet 可执行文件的完整路径）
2. PATH 中的 `dotnet`
3. 已知安装位置探测：`D:\Backup\dotnet`、`%ProgramFiles%\dotnet`

都不命中 → 退出码 `2`，并打印如何设置 `HBUILD_DOTNET`。

启动脚本 `hbuild.cmd`（Windows）/ `hbuild`（POSIX）只做「探测 + 转发」，**(必须)** 不改系统环境变量（§11 第 4 条）。

**(已完成 2026-12-09) 发布形态：NativeAOT。**

`tools/build-aot.cmd` 一键产出 `hbuild.exe`（2.9 MB，**无 coreclr.dll、零托管 dll**），在清空 `DOTNET_ROOT` 的环境下可直接运行并完成一次完整 C++ 构建（实测通过）。

复现所需的 4 个条件，**缺一不可**（全部来自实测）：

| # | 条件 | 不满足时的现象 |
|---|---|---|
| 1 | csproj 里 `PublishAot=true` + `RuntimeIdentifier=win-x64` + `PackageReference runtime.win-x64.Microsoft.DotNet.ILCompiler 10.0.15` | 产物仍是 FDD |
| 2 | **`UsingTask` 覆盖**：csproj 正文重声明 `ComputeManagedAssemblies` / `ILLink`（不带 TaskFactory） | ILLink 另起 x86 task host，命名管道被拒 → `MSB4216` |
| 3 | **`DOTNET_ROOT` / `DOTNET_ROOT_X86`** 指向 dotnet 安装根（仅进程级） | x86 apphost 找不到 hostfxr → `MSB4216` |
| 4 | 环境变量 `TEMP`/`TMP` 指向工作区目录 | `cl.exe` 建 `_CL_*` 失败 → `C1083 Permission denied` |

其他要点：

- **NuGet 必须离线**：`NuGet.config` 用 `<clear/>`（本机 `api.nuget.org` 报 `NU1301`，华为云镜像超时），所需包全部来自 `.scratch\nuget`。
- 需要 **9 个包（约 490 MB）**：`runtime.win-x64/x86.microsoft.dotnet.ilcompiler`、`microsoft.dotnet.ilcompiler`、`microsoft.net.illink.tasks`，加 5 个 `*.app.runtime.win-x64` / `*.app.host.win-x64`。
- 辅助参数：`IlcUseEnvironmentalTools=true`、`IlcHostPackagePath=<ILCPKG>`、`CppLinker`、`CppLibCreator`、`DisableUnsupportedError=true`。

**(必须) 构建器自己钉死 `TEMP`/`TMP`**：`hbuild` 不能继承调用方的 `TEMP`。实测用 AOT 版 `hbuild.exe` 在未设 `TEMP` 的 shell 里构建，`cl.exe` 全部因 `C:\...\Temp\_CL_*` 被拒而失败；`MsvcToolchain.BuildEnvironment(tempDirectory)` 现在显式把 `TEMP`/`TMP` 指向 `<build_dir>/tmp`。

---

## 9. 诊断与退出码

失败输出必须包含（按此顺序）：

1. 目标名 + 状态（`FAIL` / `blocked` / `skipped`）
2. 失败节点与其**重编原因**
3. 完整命令行（可直接复制粘贴复现）
4. 修剪后的编译器诊断（过滤依赖采集噪音）
5. 完整日志路径

---

## 10. 分阶段交付与验收

| 阶段 | 内容 | 验收标准 |
|---|---|---|
| **P0** | 配置加载 + 图构建 + 拓扑排序 | 非法配置（缺字段、环、未知目标）给出**带路径**的明确错误 |
| **P1** | 单平台（MSVC）compile + link，无增量 | `examples/hello` 能产出可运行 exe |
| **P2** ✅ | 增量判定 + 状态文件（**已完成 2026-12-09**） | 实测：二次构建 0 重编 **0.02s**（全量 0.76s）；改 `xy.h`（仅 1 文件引用）→ **1/6** 重编；改 `xy_parts.h`（6 文件引用）→ **6/6**；改 define → **6/6**（命令哈希生效）；依赖头文件消失 → **明确失败**而非静默 no-op |
| **P3** ✅ | 并行 + 日志 + keep-going（**已完成 2026-12-10**） | ✅ `--jobs 4` 并发峰值精确为 4；✅ 每次编译/链接/action 的完整命令与输出追加到 `build/<config>/<arch>/logs/<target>.log`；✅ `--keep-going` 与默认 fail-fast 两种语义均实测（0.82s 中止 vs 8.66s 全跑） |
| **P4** ✅ | action 规则 + deploy + 多架构隔离（**已完成 2026-12-10**） | ✅ `action`：自定义命令节点，命令哈希 + 输入/输出 mtime 增量（删产物→重跑，再跑→no-op）；✅ `deploy`：`plugin.ini` 自动复制到 dll 同目录；✅ 多架构：`build/<config>/<arch>/` 与 `{arch}` 占位符，x86/x64 四目录并存互不覆盖 |
| **P5** | 第二工具链 GCC（**Windows/MinGW 已验，Linux 未验 2026-12-10**） | ✅ `IToolchain` 抽象落地，`GccToolchain` 实现（`-MMD -MF` 依赖、`ar rcs`、`-shared`）；实测 MinGW-w64 **GCC 16.2.0** 编译/链接/运行/增量全部正常（no-op 0.02s）。⏳ **未验证**：Linux 上 ELF 构建——本机无 WSL/容器，MinGW 产出 PE 不能替代 |
| **P6** | doctor / list / graph / dry-run | 四个诊断命令可用 |

**(必须)** P2 的「头文件删除后仍重编」是一个常见错误点，必须单独用例覆盖。

---

## 11. 继承的经验约束（来自 PkBuild 实测）

这些是**硬约束**，不是建议：

1. **外部 `CL` / `_CL_` 环境变量必须剔除**——它们会悄悄追加选项，破坏命令哈希可重复性。
2. **`/showIncludes` 前缀随系统语言变化**（中文 `注意: 包含文件:` / 英文 `Note: including file:`），正则必须同时匹配。
3. **mtime 启发式对「旧时间戳的恢复文件」失效**：从备份/zip 恢复源码会保留原 mtime，导致判定「无需重编」。对策：`--force-touch`（或文档明确要求 touch）。**验证标志是产物大小变化**。
4. **不要写系统环境变量**：`build.cmd` 只做进程级 `set` + `setlocal`，绝不 `setx`。理由是本机 `%TEMP%`、`%APPDATA%\NuGet`、`%USERPROFILE%\.dotnet` 会间歇性拒绝写。
5. **临时目录（`TEMP`/`NUGET_PACKAGES`/`DOTNET_CLI_HOME`）统一放工程内 scratch**，避免 C 盘权限坑。
6. **工具自身重建**是独立入口（PkBuild 的 `rebuild`）：改了内核代码后必须显式重建，否则运行的是旧 DLL。新系统用 `dotnet run --project src/HBuild.Cli` 规避，但需文档写明。
7. **锁文件**：并发构建同一 obj 目录必须互斥（文件锁 + 清晰报错），否则出现 PkBuild 曾遇到的 `C1083 Permission denied` 类问题。

---

## 12. 待确认项（需要你拍板）

| # | 问题 | 我的建议 | 影响 |
|---|---|---|---|
| 1 | 实现语言：C# / .NET 10？ | 是（同技术栈、零依赖可行） | 决定目录结构与工具链 |
| 2 | 代码用 .NET 10 新特性（如 `System.Threading.Lock`）还是保守写？ | 内核保守，便于将来移植 | 兼容性 |
| 3 | `examples/hello` 之外，是否**首期直接对齐你们的真实工程**（CEF/pluginkit）？ | 先做 hello 打通链路，P3 后再接真实工程 | 工期 |
| 4 | ~~配置格式选型~~ | **已定**：自定义 `Config.hbuild`（缩进 + `- ` 列表、UTF-8、未知键严格报错），见 §3 | — |
| 5 | Linux 验证用 WSL 还是容器？ | 需你提供可用环境 | P5 能否验收 |
| 6 | ~~是否需要 `compile_commands.json` 输出（供 clangd/IDE）？~~ | **已完成（2026-12-15）**：每次构建生成，见 §5.4 | — |
| 7 | ~~发布形态~~ | **已完成（2026-12-09）**：NativeAOT，`tools/build-aot.cmd` 一键产出；4 个必需条件见 §8.3 | — |
| 8 | ~~`dependency` 语义~~ | **已定（2026-12-09）**：S2 连带构建；`-` 必需、`_` 可选（§3.13） | — |

### 12.1 已按推断写进规格，请复核

从你的样例反推出的语义，我直接写成了规范，**如果有哪条理解错了，现在改成本最低**：

| # | 我的解读 | 你的样例依据 | 若理解有误的后果 |
|---|---|---|---|
| A | `<配置名>.bin`：既**声明一个构建配置**，又给出该配置的**输出目录** | `debug.bin: ./bin/Debug/` — 键是「debug + .bin」，值是目录 `./bin/Debug/` | **✅ 已确认（2026-12-09）** |
| B | `type` 在 `build` 节是**默认目标类型**；单产物工程可省 `target` 节 | 样例只有 `build.type: exe`，没有 target | **✅ 已确认（2026-12-09）** |
| C | 列表字段用**单数**键名：`source` / `include` / `define` / `link_lib` | 样例未出现列表字段 | 若你习惯复数 `sources`，改字段表即可（不涉及解析器） |
| D | 键名**大小写不敏感**，点号**不是**层级分隔符 | 样例写 `Build.System`（大写） | 若要求大小写严格，则 `Build.System` 需固化为唯一写法 |

---

## 附：与 PkBuild 的关键差异一览

| 维度 | PkBuild（现有） | HBuild.System（本规格） |
|---|---|---|
| 图模型 | 两段式：全量编译 → 按 target 串行链接 | 统一 DAG，链接是普通节点 |
| 平台 | 仅 MSVC/Windows | 工具链抽象，MSVC + GCC |
| 多架构 | 隐含单架构 | `build/<config>/<arch>/` 显式隔离 |
| 自定义动作 | 硬编码 `cef` / `cef_link` 布尔 | 通用 `action` 规则 |
| 状态文件 | `.d`（Magic `# pkbuild depfile v1`） | `.hbst`（Magic `# hbuild state v1`），互不读取 |
| 依赖采集 | `/showIncludes` | 抽象为 `ShowIncludes` / `SidecarDepfile` 两种策略 |
| 干跑 | 无 | `--dry-run` 打印命令与重编原因 |
| 配置校验 | 逐项 `Require`，错误信息偏散 | 加载期集中校验，错误带文件:行:列 |
| 配置格式 | YAML 子集（`build.yml`，`MiniYaml.cs`） | 自定义 `Config.hbuild`，手写解析器 |
