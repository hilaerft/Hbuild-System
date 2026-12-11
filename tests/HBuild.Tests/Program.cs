using HBuild.Config;

// 零依赖自测程序：不用 xunit（避免引入 NuGet 包，符合 SPEC §1.1 第 4 条）。

int passed = 0;
var failures = new List<string>();

void Ok(string name, Action body)
{
    try
    {
        body();
        passed++;
        Console.WriteLine("  ok   " + name);
    }
    catch (Exception ex)
    {
        failures.Add(name + " :: " + ex.Message);
        Console.WriteLine("  FAIL " + name);
        Console.WriteLine("       " + ex.Message);
    }
}

void Eq(string expected, string? actual, string what)
{
    if (!string.Equals(expected, actual, StringComparison.Ordinal))
        throw new Exception($"{what}: 期望 [{expected}]，实际 [{actual}]");
}

Node Parse(string text) => HbuildParser.Parse(text, "Config.hbuild");

// 从输出目录向上找仓库根（含 docs/SPEC.md 的那层），避免依赖当前工作目录。
string RepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "docs", "SPEC.md")))
            return dir.FullName;
        dir = dir.Parent;
    }

    throw new Exception("找不到仓库根（向上未发现 docs/SPEC.md）");
}

void ExpectErr(string name, string text, int line, string contains)
{
    try
    {
        Parse(text);
        failures.Add(name + " :: 没有报错");
        Console.WriteLine("  FAIL " + name + " :: 没有报错");
    }
    catch (ConfigException ex)
    {
        bool lineOk = ex.Line == line;
        bool msgOk = ex.Detail.Contains(contains, StringComparison.Ordinal);
        if (lineOk && msgOk)
        {
            passed++;
            Console.WriteLine("  ok   " + name);
        }
        else
        {
            string m = $"{name} :: 期望 行{line}/含[{contains}]，实际 {ex.Format()}";
            failures.Add(m);
            Console.WriteLine("  FAIL " + m);
        }
    }
}

Console.WriteLine("== 解析器正向用例 ==");

string userSample = """
build:
  # exe : 可执行文件
  # dll : 动态库
  # lib : "憧?"
  type: exe
  # 编译器
  Build.System: MSVC
  #产出目录
  debug.bin: ./bin/Debug/
  release.bin : ./bin/Release/
""";

Ok("用户原始样例：build 下 4 个键（注释与含点键名都要正确）", () =>
{
    Node root = Parse(userSample);
    Member? build = root.FindMember("build");
    if (build is null) throw new Exception("找不到 build");
    if (build.Value.Kind != NodeKind.Map) throw new Exception("build 不是映射");
    if (build.Value.Members.Count != 4)
        throw new Exception($"build 成员数 {build.Value.Members.Count}，应为 4");
    Eq("exe", build.Value.FindMember("type")!.Value.Scalar, "type");
    Eq("MSVC", build.Value.FindMember("Build.System")!.Value.Scalar, "Build.System");
    Eq("./bin/Debug/", build.Value.FindMember("debug.bin")!.Value.Scalar, "debug.bin");
    Eq("./bin/Release/", build.Value.FindMember("release.bin")!.Value.Scalar, "release.bin");
});

Ok("键名大小写不敏感查找（Build.System ≡ build.system）", () =>
{
    Node root = Parse(userSample);
    Node b = root.FindMember("build")!.Value;
    Eq("MSVC", b.FindMember("build.system")!.Value.Scalar, "build.system");
});

Ok("列表：标量项 + 映射项", () =>
{
    string text = """
target:
  - name: hello
    type: exe
    source:
      - src/main.cpp
      - src/util.cpp
""";
    Node root = Parse(text);
    Node target = root.FindMember("target")!.Value;
    if (target.Kind != NodeKind.List) throw new Exception("target 不是列表");
    if (target.Items.Count != 1) throw new Exception($"列表长度 {target.Items.Count}");
    Node item = target.Items[0];
    if (item.Kind != NodeKind.Map) throw new Exception("列表项不是映射");
    Eq("hello", item.FindMember("name")!.Value.Scalar, "name");
    Node source = item.FindMember("source")!.Value;
    if (source.Kind != NodeKind.List) throw new Exception("source 不是列表");
    if (source.Items.Count != 2) throw new Exception($"source 长度 {source.Items.Count}");
    Eq("src/main.cpp", source.Items[0].Scalar, "source[0]");
    Eq("src/util.cpp", source.Items[1].Scalar, "source[1]");
});

Ok("行内注释被剥离（type: exe   # 注释）", () =>
{
    Node root = Parse("build:\n  type: exe   # 注释\n");
    Eq("exe", root.FindMember("build")!.Value.FindMember("type")!.Value.Scalar, "type");
});

Ok("双引号字符串：Windows 路径与 \\\" 转义", () =>
{
    Node root = Parse("build:\n  out: \"C:\\Program Files\\HBuild\"\n  q: \"he said \\\"hi\\\"\"\n");
    Node b = root.FindMember("build")!.Value;
    Eq(@"C:\Program Files\HBuild", b.FindMember("out")!.Value.Scalar, "out");
    Eq("he said \"hi\"", b.FindMember("q")!.Value.Scalar, "q");
});

Ok("单引号字符串与 # 内容", () =>
{
    Node root = Parse("build:\n  note: 'a # b'\n");
    Eq("a # b", root.FindMember("build")!.Value.FindMember("note")!.Value.Scalar, "note");
});

Ok("非 ASCII 内容原样保留（不嗅探字符集）", () =>
{
    Node root = Parse("build:\n  note: 憧憬?\n");
    Eq("憧憬?", root.FindMember("build")!.Value.FindMember("note")!.Value.Scalar, "note");
});

Ok("唯一「- 」列表项后接映射成员对齐", () =>
{
    string text = """
action:
  - name: gen
    command:
      - python
      - gen.py
""";
    Node a = Parse(text).FindMember("action")!.Value;
    if (a.Items[0].Members.Count != 2) throw new Exception("映射成员数不对");
    Eq("gen", a.Items[0].FindMember("name")!.Value.Scalar, "name");
});

Ok("dependency：列表项含 Windows 盘符路径，不得误判为「键: 值」", () =>
{
    string text = """
dependency:
  # 示范：必须指向其他项目的 Config.hbuild
  - ../Demo/Config.hbuild
  - D:\Backup\Demo-2\Config.hbuild
""";
    Node dep = Parse(text).FindMember("dependency")!.Value;
    if (dep.Kind != NodeKind.List) throw new Exception("dependency 不是列表");
    if (dep.Items.Count != 2) throw new Exception($"dependency 长度 {dep.Items.Count}");
    Eq("../Demo/Config.hbuild", dep.Items[0].Scalar, "dependency[0]");
    Eq(@"D:\Backup\Demo-2\Config.hbuild", dep.Items[1].Scalar, "dependency[1]");
});

Ok("可选依赖 _：文件不存在时跳过且不报错（examples/crossdep/app）", () =>
{
    string app = Path.Combine(RepoRoot(), "examples", "crossdep", "app", "Config.hbuild");
    ProjectConfig cfg = ConfigLoader.Load(app);
    if (cfg.Dependencies.Count != 1)
        throw new Exception($"已加载依赖数 {cfg.Dependencies.Count}，应为 1");
    if (cfg.SkippedDependencies.Count != 1)
        throw new Exception($"跳过数 {cfg.SkippedDependencies.Count}，应为 1");
    Eq("lib", Path.GetFileName(cfg.Dependencies[0].Directory), "被依赖工程目录");
});

Ok("必需依赖 -：文件缺失必须报错并给出绝对路径", () =>
{
    string dir = Path.Combine(RepoRoot(), ".scratch", "tests", "hbuild-t-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        File.WriteAllText(Path.Combine(dir, "a.hbuild"), "dependency:\n  - missing.hbuild\n");
        try
        {
            ConfigLoader.Load(Path.Combine(dir, "a.hbuild"));
            throw new Exception("没有报错");
        }
        catch (ConfigException ex)
        {
            if (!ex.Detail.Contains("不存在", StringComparison.Ordinal)) throw;
            if (!ex.Detail.Contains(dir, StringComparison.OrdinalIgnoreCase)) throw;
        }
    }
    finally
    {
        try { Directory.Delete(dir, true); } catch { /* 清理失败不算测试失败 */ }
    }
});

Ok("循环依赖 A → B → A 必须报错", () =>
{
    string dir = Path.Combine(RepoRoot(), ".scratch", "tests", "hbuild-t-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        File.WriteAllText(Path.Combine(dir, "a.hbuild"), "dependency:\n  - b.hbuild\n");
        File.WriteAllText(Path.Combine(dir, "b.hbuild"), "dependency:\n  - a.hbuild\n");
        try
        {
            ConfigLoader.Load(Path.Combine(dir, "a.hbuild"));
            throw new Exception("没有报错");
        }
        catch (ConfigException ex)
        {
            if (!ex.Detail.Contains("循环", StringComparison.Ordinal)) throw;
        }
    }
    finally
    {
        try { Directory.Delete(dir, true); } catch { /* 清理失败不算测试失败 */ }
    }
});

Console.WriteLine();
Console.WriteLine("== 解析器错误用例（行号 + 原因必须精确）==");

ExpectErr("Tab 缩进", "build:\n\ttype: exe\n", 2, "Tab");
ExpectErr("缩进宽度 3", "build:\n   type: exe\n", 2, "2 的倍数");
ExpectErr("重复键（大小写不敏感）", "build:\n  type: exe\n  Type: dll\n", 3, "重复键");
ExpectErr("缺冒号", "build\n  type: exe\n", 1, "缺少");
ExpectErr("引号未闭合", "build:\n  out: \"abc\n", 2, "未闭合");
ExpectErr("空块", "build:\ntarget:\n  - name: x\n", 2, "子级缩进应为 2");
ExpectErr("裸值含 #", "build:\n  x: a#b\n", 2, "必须加引号");
ExpectErr("键名为空", "build:\n  : value\n", 2, "键名为空");

Ok("解析真实文件 examples/hello/Config.hbuild（严格 UTF-8 解码路径）", () =>
{
    string path = Path.Combine(RepoRoot(), "examples", "hello", "Config.hbuild");
    Node root = HbuildParser.ParseFile(path);
    Node build = root.FindMember("build")!.Value;
    Eq("exe", build.FindMember("type")!.Value.Scalar, "type");
    Eq("MSVC", build.FindMember("Build.System")!.Value.Scalar, "Build.System");
    Eq("./bin/Debug/", build.FindMember("debug.bin")!.Value.Scalar, "debug.bin");
});

Console.WriteLine();
Console.WriteLine("== schema 严格校验 ==");

void ValidateText(string text)
{
    var project = new ProjectConfig
    {
        FilePath = Path.Combine("probe", "Config.hbuild"),
        Root = Parse(text),
    };
    SchemaValidator.Validate(project);
}

void ExpectSchemaErr(string name, string text, string contains)
{
    try
    {
        ValidateText(text);
        failures.Add(name + " :: 没有报错");
        Console.WriteLine("  FAIL " + name + " :: 没有报错");
    }
    catch (ConfigException ex)
    {
        if (ex.Detail.Contains(contains, StringComparison.Ordinal))
        {
            passed++;
            Console.WriteLine("  ok   " + name + "  →  " + ex.Detail);
        }
        else
        {
            string m = $"{name} :: 期望含[{contains}]，实际 {ex.Format()}";
            failures.Add(m);
            Console.WriteLine("  FAIL " + m);
        }
    }
}

Ok("用户样例通过 schema 校验", () => ValidateText(userSample));

Ok("examples/hello 通过 schema 校验（真实文件）", () =>
    SchemaValidator.Validate(ConfigLoader.Load(
        Path.Combine(RepoRoot(), "examples", "hello", "Config.hbuild"))));

Ok("examples/crossdep/app 通过 schema 校验（含依赖递归）", () =>
    SchemaValidator.Validate(ConfigLoader.Load(
        Path.Combine(RepoRoot(), "examples", "crossdep", "app", "Config.hbuild"))));

ExpectSchemaErr("未知键 + 最近似建议（soruce → source）", """
build:
  system: MSVC

target:
  - name: hello
    output: {out}/hello.exe
    soruce:
      - a.cpp
""", "是否想写 \"source\"");

ExpectSchemaErr("类型不符：该列表却给了单值", """
build:
  system: MSVC
  common_flags: oops
""", "应为列表");

ExpectSchemaErr("缺少必需键 system", """
build:
  type: exe
""", "缺少必需键 \"system\"");

ExpectSchemaErr("枚举值非法（type: foo）", """
build:
  system: MSVC
  type: foo
""", "非法");

Ok("build.thread 并行度字段（整数）", () => ValidateText("""
build:
  system: MSVC
  thread: 4
"""));

ExpectSchemaErr("build.thread 必须是整数", """
build:
  system: MSVC
  thread: many
""", "必须是整数");

Ok("examples/threaddep/app 通过 schema 校验（dependency + depends + thread）", () =>
    SchemaValidator.Validate(ConfigLoader.Load(
        Path.Combine(RepoRoot(), "examples", "threaddep", "app", "Config.hbuild"))));

Console.WriteLine();
Console.WriteLine($"通过 {passed}，失败 {failures.Count}");
foreach (string f in failures) Console.WriteLine("  - " + f);
return failures.Count == 0 ? 0 : 1;
