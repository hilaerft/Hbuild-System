using HBuild.Config;

namespace HBuild.Core;

/// <summary>工具链参数覆盖（SPEC §4）。未配置时由 <see cref="Toolchain.MsvcLocator"/> 自动探测。</summary>
public sealed class ToolchainOptions
{
    // MSVC
    public string? VsBuildTools;
    public string? MsvcVersion;
    public string? HostArch;
    public string? TargetArch;
    public string? SdkRoot;
    public string? SdkVersion;

    // GCC / MinGW
    public string? GccCxx;
    public string? GccAr;
    public string? GccTargetArch;
}

public sealed class TargetModel
{
    public required string Name { get; init; }
    public required string Type { get; init; }

    /// <summary>产物绝对路径（占位符已展开）。</summary>
    public required string Output { get; init; }

    public required ProjectModel Project { get; init; }

    public List<string> Sources { get; } = new();
    public List<string> Includes { get; } = new();
    public List<string> Defines { get; } = new();
    public List<string> Depends { get; } = new();
    public List<string> LinkLibs { get; } = new();
    public List<string> LinkFlags { get; } = new();

    /// <summary>产物构建后要复制到输出目录的附属文件（如 plugin.ini），SPEC §2.1。</summary>
    public List<string> Deploy { get; } = new();

    /// <summary>type: custom —— 由 action 规则产生的节点，跑自定义命令而非编译。</summary>
    public bool IsCustom => Type.Equals("custom", StringComparison.OrdinalIgnoreCase);

    /// <summary>自定义命令的 argv（含 {in}/{out} 占位符）。</summary>
    public List<string> ActionCommand { get; } = new();

    /// <summary>该 action 声明的全部输出文件。</summary>
    public List<string> ActionOutputs { get; } = new();

    public bool IsStatic => Type.Equals("static", StringComparison.OrdinalIgnoreCase);
    public bool IsDll => Type.Equals("dll", StringComparison.OrdinalIgnoreCase);
    public bool IsExe => Type.Equals("exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>dll 的导入库路径（link /IMPLIB 生成）；非 dll 返回空。</summary>
    public string ImportLib => Path.ChangeExtension(Output, ".lib");

    /// <summary>该 target 的中间文件目录（含 config 与 arch 两级隔离）。</summary>
    public string ObjDir => Path.Combine(Project.BuildDir, Project.ConfigName, Project.Arch, "obj", Name);

    public string ObjPathFor(string sourceAbs) =>
        Path.Combine(ObjDir, FlatName(sourceAbs) + ".obj");

    public static string FlatName(string path)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full) ?? "";
        string rest = full.Substring(root.Length);
        foreach (char c in Path.GetInvalidFileNameChars()) rest = rest.Replace(c, '_');
        return rest.Replace('\\', '_').Replace('/', '_');
    }
}

public sealed class ProjectModel
{
    public required string Root { get; init; }
    public required string ConfigFile { get; init; }
    public required string Name { get; init; }
    public required string System { get; init; }
    public required string ConfigName { get; init; }
    public required int Thread { get; init; }
    public required string BuildDir { get; init; }
    public required string OutDir { get; init; }

    /// <summary>产物基名：&lt;配置&gt;.bin.name 优先，其次 build.name，缺省取工程目录名。</summary>
    public string ProductName { get; set; } = "";

    /// <summary>目标架构（来自 toolchain.*.target_arch），用于 build/&lt;config&gt;/&lt;arch&gt; 隔离。</summary>
    public string Arch { get; set; } = "x86";

    /// <summary>完整构建日志目录（每个 target 一个 .log）。</summary>
    public string LogDir => Path.Combine(BuildDir, ConfigName, Arch, "logs");

    public string? CxxStd;

    /// <summary>build 节的 common_flags。</summary>
    public List<string> CommonFlags { get; } = new();

    /// <summary>顶层 additionalOptions：全局编译选项，对所有 target 生效。</summary>
    public List<string> AdditionalOptions { get; } = new();

    /// <summary>build 节的 lib：全局链接库，每个 target 都会链接。</summary>
    public List<string> GlobalLibs { get; } = new();

    public ToolchainOptions Toolchain { get; set; } = new();
    public List<TargetModel> Targets { get; } = new();
    public List<ProjectModel> Dependencies { get; } = new();
}

/// <summary>把已校验的配置树转成强类型模型（SPEC §2）。</summary>
public static class ProjectModelLoader
{
    public const string DefaultConfig = "release";

    public static ProjectModel Load(string configFile, string configName)
    {
        ProjectConfig raw = ConfigLoader.Load(configFile);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return Convert(raw, configName, seen);
    }

    private static ProjectModel Convert(ProjectConfig raw, string configName, HashSet<string> seen)
    {
        if (!seen.Add(raw.FilePath))
            throw new ConfigException(Path.GetFileName(raw.FilePath), 1, 1, "依赖重复或成环");

        Node root = raw.Root;
        string file = Path.GetFileName(raw.FilePath);

        Member? buildMember = root.FindMember("build");
        if (buildMember is null) throw new ConfigException(file, 1, 1, "缺少 build 节");

        Node build = buildMember.Value;
        string system = Scalar(build, "system", "Build.System") ?? "MSVC";

        // if.<工具链>：按当前工具链覆盖配置；未匹配的分支直接忽略（回退到顶层 build）
        root = ApplyConditional(root, ToolKeyOf(system));
        build = root.FindMember("build")?.Value ?? build;

        // <config>.bin 同时声明配置名与输出目录（SPEC §3.6）
        var configured = new List<(string Name, string Dir)>();
        var configProductNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (Member member in build.Members)
        {
            // <配置>.bin.name —— 该配置的产物文件名（先判，避免被 .bin 规则吞掉）
            if (member.Key.EndsWith(".bin.name", StringComparison.OrdinalIgnoreCase))
            {
                configProductNames[member.Key[..^9]] = member.Value.Scalar ?? "";
                continue;
            }

            if (!member.Key.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)) continue;
            configured.Add((member.Key[..^4], member.Value.Scalar ?? "."));
        }

        if (configured.Count == 0)
            throw new ConfigException(file, build.Span.Line, build.Span.Column,
                "build 节没有定义任何配置（需要形如 release.bin: ./bin/Release/）");

        (string Name, string Dir) selected = configured[0];
        bool found = false;
        foreach (var entry in configured)
        {
            if (!entry.Name.Equals(configName, StringComparison.OrdinalIgnoreCase)) continue;
            selected = entry;
            found = true;
            break;
        }

        if (!found && configured.Count > 1)
            throw new ConfigException(file, build.Span.Line, build.Span.Column,
                $"没有名为 \"{configName}\" 的配置。可用: {string.Join(", ", configured.ConvertAll(c => c.Name))}");

        // 先确定架构：输出目录里的 {arch} 占位符要靠它展开
        var toolchainOptions = new ToolchainOptions();
        LoadToolchain(root.FindMember("toolchain")?.Value, toolchainOptions);
        string arch = string.IsNullOrEmpty(toolchainOptions.TargetArch) ? "x86" : toolchainOptions.TargetArch!;

        string buildDirRaw = Scalar(build, "build_dir") ?? "build";

        string productName =
            (configProductNames.TryGetValue(selected.Name, out string? configuredName) && configuredName.Length > 0)
                ? configuredName
                : (Scalar(build, "name") ?? Path.GetFileName(raw.Directory));

        var model = new ProjectModel
        {
            Root = raw.Directory,
            ConfigFile = raw.FilePath,
            Name = Scalar(root.FindMember("project")?.Value, "name")
                   ?? Path.GetFileName(raw.Directory),
            System = system,
            ProductName = productName,
            ConfigName = selected.Name,
            Arch = arch,
            Thread = Integer(build, "thread") ?? Environment.ProcessorCount,
            BuildDir = Abs(raw.Directory, Expand(buildDirRaw, raw.Directory, selected.Name, system, arch)),
            OutDir = Abs(raw.Directory, Expand(selected.Dir, raw.Directory, selected.Name, system, arch)),
        };
        model.Toolchain = toolchainOptions;

        model.CxxStd = Scalar(build, "cxx_std");
        model.CommonFlags.AddRange(Strings(build, "common_flags"));
        model.AdditionalOptions.AddRange(Strings(root, "additionalOptions"));
        model.GlobalLibs.AddRange(Strings(build, "lib"));

        foreach (Node item in List(root.FindMember("target")?.Value))
            model.Targets.Add(ConvertTarget(item, model, file));

        // action 与 target 共用同一命名空间，一起进入构建图（SPEC §3.12）
        foreach (Node item in List(root.FindMember("action")?.Value))
            model.Targets.Add(ConvertAction(item, model, file));

        foreach (ProjectConfig dependency in raw.Dependencies)
            model.Dependencies.Add(Convert(dependency, configName, seen));

        return model;
    }

    private static TargetModel ConvertTarget(Node item, ProjectModel project, string file)
    {
        if (item.Kind != NodeKind.Map)
            throw new ConfigException(file, item.Span.Line, item.Span.Column, "target 列表项必须是映射");

        string name = Scalar(item, "name")
            ?? throw new ConfigException(file, item.Span.Line, item.Span.Column, "target 缺少 name");

        string type = Scalar(item, "type") ?? "exe";
        string? outputRaw = Scalar(item, "output");

        var vars = new Vars(project);

        string outputAbsolute;

        if (!string.IsNullOrEmpty(outputRaw))
        {
            outputAbsolute = Abs(project.Root, vars.Expand(outputRaw));
        }
        else if (type.Equals("custom", StringComparison.OrdinalIgnoreCase))
        {
            throw new ConfigException(file, item.Span.Line, item.Span.Column,
                $"target \"{name}\" 是 custom，必须显式写 output");
        }
        else
        {
            // 省略 output：{out}/<产物基名>.<扩展名>
            outputAbsolute = Abs(project.Root,
                Path.Combine(vars.Expand("{out}"), project.ProductName + ExtensionFor(type)));
        }

        var target = new TargetModel
        {
            Name = name,
            Type = type,
            Output = outputAbsolute,
            Project = project,
        };

        foreach (string source in Strings(item, "source"))
            target.Sources.Add(Abs(project.Root, vars.Expand(source)));

        foreach (string include in Strings(item, "include"))
            target.Includes.Add(Abs(project.Root, vars.Expand(include)));

        target.Defines.AddRange(Strings(item, "define"));
        target.Depends.AddRange(Strings(item, "depends"));
        target.LinkFlags.AddRange(Strings(item, "link_flag"));

        foreach (string deployItem in Strings(item, "deploy"))
            target.Deploy.Add(Abs(project.Root, vars.Expand(deployItem)));

        foreach (string lib in Strings(item, "link_lib"))
        {
            string expanded = vars.Expand(lib);

            // 纯库名（如 psapi.lib）交给链接器在 LIB 搜索路径里找，不能绝对化；
            // 只有写了路径（含分隔符）或确实存在的文件才转成绝对路径。
            bool looksLikePath = expanded.Contains('/') || expanded.Contains('\\') || File.Exists(expanded);
            target.LinkLibs.Add(looksLikePath ? Abs(project.Root, expanded) : expanded);
        }

        return target;
    }

    /// <summary>把 action 节转成 type:custom 的节点，进入同一张构建图。</summary>
    private static TargetModel ConvertAction(Node item, ProjectModel project, string file)
    {
        if (item.Kind != NodeKind.Map)
            throw new ConfigException(file, item.Span.Line, item.Span.Column, "action 列表项必须是映射");

        string name = Scalar(item, "name")
            ?? throw new ConfigException(file, item.Span.Line, item.Span.Column, "action 缺少 name");

        var vars = new Vars(project);

        var outputs = new List<string>();
        foreach (string output in Strings(item, "output"))
            outputs.Add(Abs(project.Root, vars.Expand(output)));

        if (outputs.Count == 0)
        {
            throw new ConfigException(file, item.Span.Line, item.Span.Column,
                $"action \"{name}\" 至少需要一个 output");
        }

        var command = new List<string>();
        foreach (string argument in Strings(item, "command"))
            command.Add(vars.ExpandCommand(argument));

        if (command.Count == 0)
        {
            throw new ConfigException(file, item.Span.Line, item.Span.Column,
                $"action \"{name}\" 缺少 command");
        }

        var action = new TargetModel
        {
            Name = name,
            Type = "custom",
            Output = outputs[0],
            Project = project,
        };

        foreach (string input in Strings(item, "input"))
            action.Sources.Add(Abs(project.Root, vars.Expand(input)));

        action.ActionOutputs.AddRange(outputs);
        action.ActionCommand.AddRange(command);
        action.Depends.AddRange(Strings(item, "depends"));

        return action;
    }

    // ------------------------------------------------------------ 条件配置 / 命名
    /// <summary>把配置里的工具链名映射成 if 分支的键。</summary>
    private static string ToolKeyOf(string system) => system.Trim().ToLowerInvariant() switch
    {
        "gcc" or "mingw" or "gnu" => "gcc",
        "clang" => "clang",
        _ => "msvc",
    };

    /// <summary>
    /// 应用 <c>if.&lt;工具链&gt;</c> 分支：深合并到顶层配置。
    /// 未找到匹配分支时原样返回（回退到普通 build 配置）。
    /// </summary>
    private static Node ApplyConditional(Node root, string toolKey)
    {
        Member? ifMember = root.FindMember("if");
        if (ifMember is null || ifMember.Value.Kind != NodeKind.Map) return root;

        Member? branch = ifMember.Value.FindMember(toolKey);
        if (branch is null || branch.Value.Kind != NodeKind.Map) return root;

        return MergeNodes(root, branch.Value);
    }

    /// <summary>深合并两个映射：patch 的键覆盖 base；映射递归合并，其余整体替换。</summary>
    private static Node MergeNodes(Node baseNode, Node patch)
    {
        if (baseNode.Kind != NodeKind.Map || patch.Kind != NodeKind.Map) return patch;

        var result = Node.NewMap(baseNode.Span);

        foreach (Member member in baseNode.Members)
            result.Members.Add(member);

        foreach (Member patchMember in patch.Members)
        {
            Member? existing = result.FindMember(patchMember.Key);

            if (existing is null)
            {
                result.Members.Add(patchMember);
                continue;
            }

            int index = result.Members.IndexOf(existing);
            result.Members[index] = new Member
            {
                Key = existing.Key,
                KeySpan = existing.KeySpan,
                Value = MergeNodes(existing.Value, patchMember.Value),
            };
        }

        return result;
    }

    private static string ExtensionFor(string type) => type.ToLowerInvariant() switch
    {
        "dll" => ".dll",
        "static" => ".lib",
        _ => ".exe",
    };

    private static void LoadToolchain(Node? toolchain, ToolchainOptions options)
    {
        Node? msvc = toolchain?.FindMember("msvc")?.Value;

        if (msvc is not null)
        {
            options.VsBuildTools = Scalar(msvc, "vs_buildtools");
            options.MvcVersionCompat(msvc);
            options.HostArch = Scalar(msvc, "host_arch");
            options.TargetArch = Scalar(msvc, "target_arch");
            options.SdkRoot = Scalar(msvc, "sdk_root");
            options.SdkVersion = Scalar(msvc, "sdk_version");
        }

        Node? gcc = toolchain?.FindMember("gcc")?.Value;

        if (gcc is not null)
        {
            options.GccCxx = Scalar(gcc, "cxx");
            options.GccAr = Scalar(gcc, "ar");
            options.GccTargetArch = Scalar(gcc, "target_arch");

            if (string.IsNullOrEmpty(options.TargetArch))
                options.TargetArch = options.GccTargetArch;
        }
    }

    // ------------------------------------------------------------------ 取值
    /// <summary>
    /// 读标量。aliases 用于 schema 里声明过的等价写法——schema 的别名与模型层必须同步，
    /// 否则会出现「校验通过但模型读不到」的静默降级（例如 Build.System 被当成没写）。
    /// </summary>
    private static string? Scalar(Node? map, string key, params string[] aliases)
    {
        string? value = map?.FindMember(key)?.Value.Scalar;
        if (value is not null) return value;

        foreach (string alias in aliases)
        {
            value = map?.FindMember(alias)?.Value.Scalar;
            if (value is not null) return value;
        }

        return null;
    }

    private static int? Integer(Node? map, string key)
    {
        string? text = Scalar(map, key);
        return int.TryParse(text, out int value) ? value : null;
    }

    private static List<string> Strings(Node? map, string key)
    {
        var result = new List<string>();
        Node? node = map?.FindMember(key)?.Value;
        if (node is null) return result;

        if (node.Kind == NodeKind.Scalar)
        {
            if ((node.Scalar ?? "").Length > 0) result.Add(node.Scalar!);
            return result;
        }

        if (node.Kind != NodeKind.List) return result;

        foreach (Node item in node.Items)
            if (item.Kind == NodeKind.Scalar && (item.Scalar ?? "").Length > 0)
                result.Add(item.Scalar!);

        return result;
    }

    private static IEnumerable<Node> List(Node? node) =>
        node is { Kind: NodeKind.List } ? node.Items : Enumerable.Empty<Node>();

    internal static string Abs(string root, string path) =>
        Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));

    private static string Expand(string text, string root, string config, string system, string arch) =>
        text.Replace("{root}", root)
            .Replace("{arch}", arch)
            .Replace("{config}", config)
            .Replace("{system}", system);

    /// <summary>占位符展开的完整视图（target 阶段使用）。</summary>
    internal sealed class Vars
    {
        private readonly ProjectModel _project;

        public Vars(ProjectModel project) => _project = project;

        public string Expand(string text) =>
            text.Replace("{root}", _project.Root)
                .Replace("{build}", _project.BuildDir)
                .Replace("{out}", _project.OutDir)
                .Replace("{obj}", Path.Combine(_project.BuildDir, _project.ConfigName, _project.Arch, "obj"))
                .Replace("{lib}", Path.Combine(_project.BuildDir, _project.ConfigName, _project.Arch, "lib"))
                .Replace("{arch}", _project.Arch)
                .Replace("{config}", _project.ConfigName)
                .Replace("{system}", _project.System);

        /// <summary>
        /// action 的 command 专用：只展开目录类占位符，**保留 {in} / {out}**。
        /// 二者在命令里表示「本 action 的输入/输出文件」，必须由执行期按 target 替换；
        /// 若在这里就展开成目录，命令会拿到输出目录而不是输出文件。
        /// </summary>
        public string ExpandCommand(string text) =>
            text.Replace("{root}", _project.Root)
                .Replace("{build}", _project.BuildDir)
                .Replace("{config}", _project.ConfigName)
                .Replace("{system}", _project.System);
    }
}

internal static class ToolchainOptionsExtensions
{
    public static void MvcVersionCompat(this ToolchainOptions options, Node msvc)
    {
        options.MsvcVersion = msvc.FindMember("msvc_version")?.Value.Scalar
                              ?? msvc.FindMember("toolset")?.Value.Scalar;
    }
}
