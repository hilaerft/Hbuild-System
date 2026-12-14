using HBuild.Config;
using HBuild.Core;

try
{
    string? project = null;
    string configName = ProjectModelLoader.DefaultConfig;
    int? jobs = null;
    bool verbose = false;
    bool keepGoing = false;

    for (int i = 0; i < args.Length; i++)
    {
        string argument = args[i];

        switch (argument)
        {
            case "build":
                break;

            case "--project":
                project = Next(args, ref i);
                break;

            case "--config":
                configName = Next(args, ref i);
                break;

            case "--jobs":
                jobs = int.Parse(Next(args, ref i));
                break;

            case "--verbose":
                verbose = true;
                break;

            case "--keep-going":
                keepGoing = true;
                break;

            case "--help":
            case "-h":
                PrintHelp();
                return 0;

            default:
                Console.Error.WriteLine($"错误: 未知参数 {argument}");
                PrintHelp();
                return 2;
        }
    }

    string configFile = ResolveConfigFile(project);

    ProjectConfig raw = ConfigLoader.Load(configFile);
    SchemaValidator.Validate(raw);

    ProjectModel model = ProjectModelLoader.Load(configFile, configName);

    IToolchain toolchain;

    if (model.System.Equals("*", StringComparison.Ordinal))
    {
        // system: * —— 任何编译器都可用，按 MSVC → GCC 顺序取第一个能用的
        try
        {
            toolchain = MsvcToolchain.Locate(model.Toolchain);
        }
        catch (InvalidOperationException)
        {
            toolchain = GccToolchain.Locate(model.Toolchain);
        }
    }
    else if (model.System.Equals("GCC", StringComparison.OrdinalIgnoreCase) ||
             model.System.Equals("MinGW", StringComparison.OrdinalIgnoreCase))
    {
        toolchain = GccToolchain.Locate(model.Toolchain);
    }
    else
    {
        toolchain = MsvcToolchain.Locate(model.Toolchain);
    }

    BuildPlan plan = BuildPlan.Create(model);

    int threads = jobs ?? model.Thread;

    Console.WriteLine($"工程 {model.Name}  ·  配置 {model.ConfigName}  ·  target {plan.Ordered.Count}  ·  thread {threads}");
    Console.WriteLine($"工具链 {toolchain.Name}  {toolchain.Tag}  arch {toolchain.TargetArch}");
    Console.WriteLine($"输出目录 {model.OutDir}");
    Console.WriteLine();

    // cl.exe 的 _CL_* 临时文件必须落工作区：C 盘 Temp 会 Permission denied
    string compilerTemp = Path.Combine(model.BuildDir, "tmp");
    var runner = new BuildRunner(toolchain, Console.Out, verbose, compilerTemp, keepGoing);
    int code = runner.Run(plan, threads);

    Console.WriteLine();
    Console.WriteLine(code == 0 ? "构建成功" : "构建失败");
    return code;
}
catch (ConfigException ex)
{
    Console.Error.WriteLine(ex.Format());
    return 2;
}
catch (Exception ex)
{
    Console.Error.WriteLine("错误: " + ex.Message);
    return 2;
}

static string Next(string[] argv, ref int index)
{
    if (index + 1 >= argv.Length)
        throw new ArgumentException($"参数 {argv[index]} 缺少值");

    return argv[++index];
}

static string ResolveConfigFile(string? project)
{
    string path = project ?? Directory.GetCurrentDirectory();

    if (Directory.Exists(path))
        path = Path.Combine(path, HbuildParser.DefaultFileName);

    if (!File.Exists(path))
        throw new ConfigException(Path.GetFileName(path), 1, 1, "找不到配置文件: " + Path.GetFullPath(path));

    return path;
}

static void PrintHelp()
{
    Console.WriteLine("""
        用法: hbuild [build] [选项]

          --project <目录|文件>   工程目录（含 Config.hbuild）或配置文件路径
          --config <名称>         构建配置，默认 release
          --jobs <N>              并行线程数（覆盖 build.thread）
          --verbose               打印每个文件的编译结果
          --keep-going            编译失败后继续编译其余文件（默认 fail-fast）
          --help                  显示本帮助

        退出码: 0 成功 / 1 构建失败 / 2 配置或用法错误
        """);
}
