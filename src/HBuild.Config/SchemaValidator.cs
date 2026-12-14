namespace HBuild.Config;

/// <summary>
/// schema 严格校验（SPEC §3.7）。未知键报错并给最近似建议，类型不符报错，必需键缺失报错。
/// 只做结构与类型检查，不解释语义。
/// </summary>
public static class SchemaValidator
{
    public static void Validate(ProjectConfig project)
    {
        var root = Schemas.BuildRoot();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ValidateProject(project, root, seen);
    }

    private static void ValidateProject(ProjectConfig project, SectionSchema root, HashSet<string> seen)
    {
        if (!seen.Add(project.FilePath)) return;

        string file = Path.GetFileName(project.FilePath);
        ValidateSection(project.Root, root, file, "");

        foreach (ProjectConfig dependency in project.Dependencies)
            ValidateProject(dependency, root, seen);
    }

    private static void ValidateSection(Node map, SectionSchema schema, string file, string path, bool lenient = false)
    {
        if (map.Kind != NodeKind.Map)
        {
            throw new ConfigException(file, map.Span.Line, map.Span.Column,
                $"{Describe(path, schema)} 应为映射，实际是 {KindName(map.Kind)}");
        }

        string where = Describe(path, schema);

        foreach (Member member in map.Members)
        {
            KeySpec? spec = FindSpec(schema, member.Key);
            if (spec is not null)
            {
                ValidateValue(member, spec, file, Combine(path, member.Key), lenient);
                continue;
            }

            bool matched = false;
            foreach (var pattern in schema.Patterns)
            {
                if (!pattern.Pattern.IsMatch(member.Key)) continue;
                ValidateValue(member, pattern.Spec, file, Combine(path, member.Key), lenient);
                matched = true;
                break;
            }

            if (matched) continue;

            if (schema.AnyChild is not null)
            {
                string childPath = Combine(path, member.Key);
                if (member.Value.Kind != NodeKind.Map)
                {
                    throw new ConfigException(file, member.Value.Span.Line, member.Value.Span.Column,
                        $"\"{childPath}\" 应为映射，实际是 {KindName(member.Value.Kind)}");
                }

                ValidateSection(member.Value, schema.AnyChild, file, childPath, lenient || schema.LenientChildren);
                continue;
            }

            throw new ConfigException(file, member.KeySpan.Line, member.KeySpan.Column,
                UnknownKeyMessage(member.Key, schema, where));
        }

        // lenient：跳过 required 检查（if 分支只写部分键，但键名仍要合法）
        if (lenient) return;

        foreach (var entry in schema.Keys)
        {
            if (!entry.Value.Required) continue;
            if (HasKeyOrAlias(map, entry.Key, entry.Value)) continue;

            throw new ConfigException(file, map.Span.Line, map.Span.Column,
                $"{where} 缺少必需键 \"{entry.Key}\"。可用: {string.Join(", ", schema.AvailableKeys())}");
        }
    }

    private static void ValidateValue(Member member, KeySpec spec, string file, string path, bool lenient = false)
    {
        Node value = member.Value;

        switch (spec.Kind)
        {
            case ValueKind.Scalar:
                if (value.Kind != NodeKind.Scalar)
                {
                    throw new ConfigException(file, value.Span.Line, value.Span.Column,
                        $"\"{path}\" 应为单值，实际是 {KindName(value.Kind)}");
                }

                CheckScalarRules(value.Scalar ?? "", spec, file, path, value);
                break;

            case ValueKind.Map:
                if (value.Kind != NodeKind.Map)
                {
                    throw new ConfigException(file, value.Span.Line, value.Span.Column,
                        $"\"{path}\" 应为映射，实际是 {KindName(value.Kind)}");
                }

                if (spec.Child is not null) ValidateSection(value, spec.Child, file, path, lenient);
                break;

            case ValueKind.List:
                if (value.Kind == NodeKind.Map && spec.AlsoPlatformMap)
                {
                    ValidatePlatformMap(value, file, path);
                    break;
                }

                if (value.Kind != NodeKind.List)
                {
                    throw new ConfigException(file, value.Span.Line, value.Span.Column,
                        $"\"{path}\" 应为列表，实际是 {KindName(value.Kind)}");
                }

                foreach (Node item in value.Items)
                {
                    if (spec.ItemSchema is not null)
                    {
                        if (item.Kind != NodeKind.Map)
                        {
                            throw new ConfigException(file, item.Span.Line, item.Span.Column,
                                $"\"{path}\" 的列表项应为映射，实际是 {KindName(item.Kind)}");
                        }

                        ValidateSection(item, spec.ItemSchema, file, path + "[]", lenient);
                    }
                    else if (item.Kind != NodeKind.Scalar)
                    {
                        throw new ConfigException(file, item.Span.Line, item.Span.Column,
                            $"\"{path}\" 的列表项应为单值，实际是 {KindName(item.Kind)}");
                    }
                }

                break;
        }
    }

    /// <summary>add_flags 之类允许写成平台分支：MSVC: [ ... ] / GCC: [ ... ]。</summary>
    private static void ValidatePlatformMap(Node map, string file, string path)
    {
        foreach (Member branch in map.Members)
        {
            if (branch.Value.Kind is NodeKind.List or NodeKind.Scalar) continue;

            throw new ConfigException(file, branch.Value.Span.Line, branch.Value.Span.Column,
                $"\"{path}.{branch.Key}\" 应为列表或单值，实际是 {KindName(branch.Value.Kind)}");
        }
    }

    private static void CheckScalarRules(string text, KeySpec spec, string file, string path, Node value)
    {
        if (spec.Allowed is not null)
        {
            foreach (string allowed in spec.Allowed)
                if (string.Equals(allowed, text, StringComparison.OrdinalIgnoreCase))
                    return;

            throw new ConfigException(file, value.Span.Line, value.Span.Column,
                $"\"{path}\" 的值 \"{text}\" 非法，只能是: {string.Join(", ", spec.Allowed)}");
        }

        if (spec.IsInteger && !long.TryParse(text, out _))
        {
            throw new ConfigException(file, value.Span.Line, value.Span.Column,
                $"\"{path}\" 必须是整数，实际是 \"{text}\"");
        }

        if (spec.IsBool && !IsBoolText(text))
        {
            throw new ConfigException(file, value.Span.Line, value.Span.Column,
                $"\"{path}\" 必须是布尔（true/false），实际是 \"{text}\"");
        }
    }

    private static bool IsBoolText(string text) =>
        text.Equals("true", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("false", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("no", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("on", StringComparison.OrdinalIgnoreCase) ||
        text.Equals("off", StringComparison.OrdinalIgnoreCase);

    private static string UnknownKeyMessage(string key, SectionSchema schema, string where)
    {
        var candidates = schema.AvailableKeys().ToList();
        string available = string.Join(", ", candidates);
        string? best = Closest(key, candidates);

        return best is null
            ? $"未知键 \"{key}\"。{where} 可用: {available}"
            : $"未知键 \"{key}\"（是否想写 \"{best}\"?）。{where} 可用: {available}";
    }

    /// <summary>编辑距离 ≤ 2 取最近者；并列取字典序靠前者。</summary>
    private static string? Closest(string word, IReadOnlyList<string> candidates)
    {
        string? best = null;
        int bestDistance = int.MaxValue;

        foreach (string candidate in candidates)
        {
            int distance = Levenshtein(word.ToLowerInvariant(), candidate.ToLowerInvariant());
            if (distance > 2) continue;

            if (distance < bestDistance ||
                (distance == bestDistance && string.CompareOrdinal(candidate, best) < 0))
            {
                bestDistance = distance;
                best = candidate;
            }
        }

        return best;
    }

    private static int Levenshtein(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;

        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];

        for (int j = 0; j <= b.Length; j++) previous[j] = j;

        for (int i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(
                    Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }

    /// <summary>按键名或别名查规格。别名机制让 <c>Build.System</c> 与 <c>system</c> 等义。</summary>
    private static KeySpec? FindSpec(SectionSchema schema, string key)
    {
        if (schema.Keys.TryGetValue(key, out KeySpec? spec)) return spec;

        foreach (var entry in schema.Keys)
        {
            foreach (string alias in entry.Value.Aliases)
            {
                if (string.Equals(alias, key, StringComparison.OrdinalIgnoreCase))
                    return entry.Value;
            }
        }

        return null;
    }

    private static bool HasKeyOrAlias(Node map, string canonical, KeySpec spec)
    {
        if (map.HasMember(canonical)) return true;

        foreach (string alias in spec.Aliases)
            if (map.HasMember(alias))
                return true;

        return false;
    }

    private static string Combine(string path, string key) =>
        path.Length == 0 ? key : path + "." + key;

    private static string Describe(string path, SectionSchema schema) =>
        path.Length == 0 ? schema.Name : $"\"{path}\"";

    private static string KindName(NodeKind kind) => kind switch
    {
        NodeKind.Scalar => "单值",
        NodeKind.Map => "映射",
        NodeKind.List => "列表",
        _ => kind.ToString(),
    };
}
