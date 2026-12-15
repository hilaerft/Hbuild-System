using HBuild.Config;

namespace HBuild.Core;

/// <summary>
/// 跨工程合并后的构建图（SPEC §2.2 + §3.13 的 S2 连带构建）。
/// dependency 里的工程与本工程合并到同一命名空间，target 名必须全局唯一。
/// </summary>
public sealed class BuildPlan
{
    public List<TargetModel> Ordered { get; } = new();

    public Dictionary<string, TargetModel> ByName { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>发起本次构建的根工程（compile_commands.json 落在它的目录）。</summary>
    public ProjectModel? Root { get; private set; }

    public static BuildPlan Create(ProjectModel root)
    {
        var byName = new Dictionary<string, TargetModel>(StringComparer.OrdinalIgnoreCase);
        var all = new List<TargetModel>();

        Collect(root, byName, all);

        foreach (TargetModel target in all)
        {
            foreach (string dependency in target.Depends)
            {
                if (!byName.ContainsKey(dependency))
                {
                    throw new ConfigException(Path.GetFileName(target.Project.ConfigFile), 1, 1,
                        $"target \"{target.Name}\" 依赖了不存在的目标 \"{dependency}\"（跨工程的目标需要在被依赖工程的 Config.hbuild 中定义）");
                }
            }
        }

        var plan = new BuildPlan();
        plan.Root = root;
        foreach (var entry in byName) plan.ByName[entry.Key] = entry.Value;
        plan.Ordered.AddRange(TopoSort(all, byName));
        return plan;
    }

    private static void Collect(ProjectModel project, Dictionary<string, TargetModel> byName, List<TargetModel> all)
    {
        foreach (TargetModel target in project.Targets)
        {
            if (byName.TryGetValue(target.Name, out TargetModel? existing))
            {
                throw new ConfigException(Path.GetFileName(target.Project.ConfigFile), 1, 1,
                    $"target 名重复: \"{target.Name}\"（已定义于 {existing.Project.ConfigFile}）");
            }

            byName[target.Name] = target;
            all.Add(target);
        }

        foreach (ProjectModel dependency in project.Dependencies)
            Collect(dependency, byName, all);
    }

    private static List<TargetModel> TopoSort(List<TargetModel> targets, Dictionary<string, TargetModel> byName)
    {
        var state = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);  // 1=访问中 2=完成
        var ordered = new List<TargetModel>();

        void Visit(TargetModel target)
        {
            if (state.TryGetValue(target.Name, out int mark))
            {
                if (mark == 2) return;
                if (mark == 1)
                {
                    throw new ConfigException(Path.GetFileName(target.Project.ConfigFile), 1, 1,
                        $"target 依赖成环: {target.Name}");
                }
            }

            state[target.Name] = 1;
            foreach (string dependency in target.Depends) Visit(byName[dependency]);
            state[target.Name] = 2;
            ordered.Add(target);
        }

        foreach (TargetModel target in targets) Visit(target);
        return ordered;
    }
}
