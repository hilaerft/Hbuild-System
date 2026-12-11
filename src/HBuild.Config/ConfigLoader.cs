namespace HBuild.Config;

/// <summary>一个已加载的工程，含其递归依赖（SPEC §3.13）。</summary>
public sealed class ProjectConfig
{
    /// <summary>配置文件的绝对路径。</summary>
    public required string FilePath { get; init; }

    public required Node Root { get; init; }

    /// <summary>递归加载的依赖工程，按 dependency 声明顺序。</summary>
    public List<ProjectConfig> Dependencies { get; } = new();

    /// <summary>以 <c>_</c> 声明、但文件不存在因而被跳过的可选依赖（绝对路径）。</summary>
    public List<string> SkippedDependencies { get; } = new();

    public string Directory => Path.GetDirectoryName(FilePath) ?? ".";
}

/// <summary>
/// 配置加载器：解析文件 → 解析 dependency 路径（相对本文件目录）→ 递归加载 → 环检测。
/// 不做 schema 校验（那是 Validator 的职责），只保证「文件存在、结构可读、无环」。
/// </summary>
public sealed class ConfigLoader
{
    public const string DependencyKey = "dependency";

    private readonly Dictionary<string, ProjectConfig> _cache =
        new(StringComparer.OrdinalIgnoreCase);

    public static ProjectConfig Load(string configPath) => new ConfigLoader().LoadRoot(configPath);

    private ProjectConfig LoadRoot(string configPath)
    {
        string fullPath = Path.GetFullPath(configPath);
        return LoadRecursive(fullPath, new List<string>());
    }

    private ProjectConfig LoadRecursive(string fullPath, List<string> stack)
    {
        int cyclic = stack.FindIndex(
            p => string.Equals(p, fullPath, StringComparison.OrdinalIgnoreCase));

        if (cyclic >= 0)
        {
            IEnumerable<string> loop = stack.Skip(cyclic)
                .Append(fullPath)
                .Select(p => Path.GetFileName(Path.GetDirectoryName(p)) is { Length: > 0 } dir
                    ? dir + "/" + Path.GetFileName(p)
                    : Path.GetFileName(p));

            throw new ConfigException(
                Path.GetFileName(fullPath), 1, 1,
                "循环依赖: " + string.Join(" → ", loop));
        }

        if (_cache.TryGetValue(fullPath, out ProjectConfig? cached))
            return cached;

        stack.Add(fullPath);

        Node root = HbuildParser.ParseFile(fullPath);
        var project = new ProjectConfig { FilePath = fullPath, Root = root };

        if (root.FindMember(DependencyKey) is { } dependency)
            LoadDependencies(project, dependency, stack);

        stack.RemoveAt(stack.Count - 1);
        _cache[fullPath] = project;
        return project;
    }

    private void LoadDependencies(ProjectConfig project, Member dependency, List<string> stack)
    {
        string file = Path.GetFileName(project.FilePath);

        if (dependency.Value.Kind != NodeKind.List)
        {
            throw new ConfigException(file, dependency.Value.Span.Line, dependency.Value.Span.Column,
                "dependency 必须是列表（每项一行 \"- 路径\"）");
        }

        string baseDir = project.Directory;

        foreach (Node item in dependency.Value.Items)
        {
            if (item.Kind != NodeKind.Scalar)
            {
                throw new ConfigException(file, item.Span.Line, item.Span.Column,
                    "dependency 的列表项必须是路径字符串");
            }

            string raw = (item.Scalar ?? "").Trim();
            if (raw.Length == 0)
            {
                throw new ConfigException(file, item.Span.Line, item.Span.Column,
                    "dependency 路径为空");
            }

            string resolved = Path.GetFullPath(Path.Combine(baseDir, raw));
            bool optional = item.ItemMarker == '_';

            if (!File.Exists(resolved))
            {
                // "_" 开头 = 可选依赖：文件不存在就跳过，不报错（SPEC §3.13）。
                if (optional)
                {
                    project.SkippedDependencies.Add(resolved);
                    continue;
                }

                throw new ConfigException(file, item.Span.Line, item.Span.Column,
                    $"dependency 指向的文件不存在: {resolved}（相对本文件所在目录解析，不是当前目录）");
            }

            project.Dependencies.Add(LoadRecursive(resolved, stack));
        }
    }
}
