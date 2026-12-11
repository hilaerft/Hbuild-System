namespace HBuild.Config;

/// <summary>
/// 配置错误。位置一律 1-based；文件用相对名以便跨机器稳定。
/// 输出格式固定为 <c>Config.hbuild:12:3: 错误: ...</c>（见 SPEC §3.7）。
/// </summary>
public sealed class ConfigException : Exception
{
    public string FilePath { get; }
    public int Line { get; }
    public int Column { get; }
    public string Detail { get; }

    public ConfigException(string filePath, int line, int column, string detail)
        : base(detail)
    {
        FilePath = filePath;
        Line = line;
        Column = column;
        Detail = detail;
    }

    public string Format() => $"{FilePath}:{Line}:{Column}: 错误: {Detail}";

    public override string ToString() => Format();
}
