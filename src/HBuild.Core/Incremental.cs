using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HBuild.Core;

/// <summary>
/// 增量判定与状态文件（SPEC §5）。
///
/// 判定模型：命令哈希 + 依赖 mtime。
///   - 状态文件 (".hbst") 记录本次编译/链接的完整命令哈希，以及源文件头依赖列表。
///   - 依赖来自 MSVC 的 /sourceDependencies（UTF-8 JSON），不解析 /showIncludes，
///     因为后者在中文环境是 GBK 输出，正则匹配易踩编码坑。
/// </summary>
public static class Incremental
{
    public const string Magic = "# hbuild state v1";
    private const string HashPrefix = "# cmdhash ";
    private const string DepsMarker = "# deps";

    /// <summary>命令哈希：工具链标识 + 全部 argv，任一项变化即使产物失效。</summary>
    public static string HashCommand(string toolchainTag, IEnumerable<string> arguments)
    {
        var builder = new StringBuilder();
        builder.Append(toolchainTag).Append('\n');

        foreach (string argument in arguments)
            builder.Append(argument).Append('\n');

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(hash);
    }

    public static (string? Hash, List<string> Dependencies) ReadState(string path)
    {
        var dependencies = new List<string>();

        string[] lines;
        try
        {
            lines = File.ReadAllLines(path, Encoding.UTF8);
        }
        catch (Exception)
        {
            return (null, dependencies);
        }

        if (lines.Length == 0 || !lines[0].StartsWith(Magic, StringComparison.Ordinal))
            return (null, dependencies);

        string? hash = null;
        bool inDeps = false;

        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];

            if (!inDeps)
            {
                if (line.StartsWith(HashPrefix, StringComparison.Ordinal))
                {
                    hash = line.Substring(HashPrefix.Length).Trim();
                    continue;
                }

                if (line.StartsWith(DepsMarker, StringComparison.Ordinal))
                {
                    inDeps = true;
                    continue;
                }

                continue;
            }

            if (line.Trim().Length > 0) dependencies.Add(line);
        }

        return (hash, dependencies);
    }

    public static void WriteState(string path, string hash, IEnumerable<string> dependencies)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var builder = new StringBuilder();
        builder.Append(Magic).Append('\n');
        builder.Append(HashPrefix).Append(hash).Append('\n');
        builder.Append(DepsMarker).Append('\n');

        foreach (string dependency in dependencies)
            builder.Append(dependency).Append('\n');

        // 先写临时文件再改名，避免中断留下半个状态文件
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, builder.ToString(), new UTF8Encoding(false));

        if (File.Exists(path)) File.Delete(path);
        File.Move(temporary, path);
    }

    /// <summary>返回 null 表示最新（无需重编），否则返回中文重编理由。</summary>
    public static string? CompileReason(string objectPath, string statePath, string sourcePath, string commandHash)
    {
        if (!File.Exists(objectPath)) return "obj 缺失";

        (string? hash, List<string> dependencies) = ReadState(statePath);
        if (hash is null) return "状态文件缺失";
        if (!string.Equals(hash, commandHash, StringComparison.OrdinalIgnoreCase)) return "编译命令已变";

        long objectTime = File.GetLastWriteTimeUtc(objectPath).Ticks;

        if (File.GetLastWriteTimeUtc(sourcePath).Ticks > objectTime)
            return "源文件已更新";

        foreach (string dependency in dependencies)
        {
            if (!File.Exists(dependency)) return "依赖消失: " + dependency;

            if (File.GetLastWriteTimeUtc(dependency).Ticks > objectTime)
                return "依赖已更新: " + Path.GetFileName(dependency);
        }

        return null;
    }

    /// <summary>返回 null 表示最新（无需重新链接）。</summary>
    public static string? LinkReason(string outputPath, string statePath,
                                     IEnumerable<string> inputs, string commandHash)
    {
        if (!File.Exists(outputPath)) return "输出缺失";

        (string? hash, _) = ReadState(statePath);
        if (hash is null) return "链接状态缺失";
        if (!string.Equals(hash, commandHash, StringComparison.OrdinalIgnoreCase)) return "链接命令已变";

        long outputTime = File.GetLastWriteTimeUtc(outputPath).Ticks;

        foreach (string input in inputs)
        {
            if (!File.Exists(input)) return "输入缺失: " + input;

            if (File.GetLastWriteTimeUtc(input).Ticks > outputTime)
                return "输入已更新: " + Path.GetFileName(input);
        }

        return null;
    }

    /// <summary>
    /// 解析 cl.exe 的 /sourceDependencies JSON，取头文件列表。
    /// 文件缺失或格式不符时返回空列表（退化为「只看源文件」，不会误判为最新）。
    /// </summary>
    public static List<string> ParseSourceDependencies(string jsonPath)
    {
        var result = new List<string>();

        if (!File.Exists(jsonPath)) return result;

        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(jsonPath));

            if (!document.RootElement.TryGetProperty("Data", out JsonElement data)) return result;
            if (!data.TryGetProperty("Includes", out JsonElement includes)) return result;
            if (includes.ValueKind != JsonValueKind.Array) return result;

            foreach (JsonElement item in includes.EnumerateArray())
            {
                string? path = item.GetString();
                if (!string.IsNullOrEmpty(path)) result.Add(path);
            }
        }
        catch (Exception)
        {
            // JSON 损坏：返回空依赖列表，下次必然重编（安全方向）
        }

        return result;
    }
}
