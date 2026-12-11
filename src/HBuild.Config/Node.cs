namespace HBuild.Config;

public enum NodeKind
{
    Scalar,
    Map,
    List,
}

/// <summary>源码位置，1-based。用于错误定位与后续 schema 校验。</summary>
public readonly record struct Span(int Line, int Column);

/// <summary>
/// 配置语法树节点。层级只由缩进决定：键名里的点号是名字的一部分（SPEC §3.4），
/// 不参与分层。
/// </summary>
public sealed class Node
{
    public NodeKind Kind { get; private init; }

    /// <summary>Kind == Scalar 时的文本值（已去引号、已解转义）。</summary>
    public string? Scalar { get; private init; }

    public Span Span { get; private init; }

    /// <summary>
    /// 列表项标记：<c>'-'</c> = 必需，<c>'_'</c> = 可选（如可选依赖，缺失不报错）。
    /// 仅当节点是列表项时有意义；非列表项恒为 <c>'-'</c>。
    /// </summary>
    public char ItemMarker { get; internal set; } = '-';

    /// <summary>Kind == Map 时的有序成员（保序，便于按原样回显与校验）。</summary>
    public List<Member> Members { get; } = new();

    /// <summary>Kind == List 时的元素。</summary>
    public List<Node> Items { get; } = new();

    public static Node NewScalar(string value, Span span) =>
        new() { Kind = NodeKind.Scalar, Scalar = value, Span = span };

    public static Node NewMap(Span span) => new() { Kind = NodeKind.Map, Span = span };

    public static Node NewList(Span span) => new() { Kind = NodeKind.List, Span = span };

    /// <summary>大小写不敏感地查成员（SPEC §3.4）。未找到返回 null。</summary>
    public Member? FindMember(string key)
    {
        foreach (Member member in Members)
            if (string.Equals(member.Key, key, StringComparison.OrdinalIgnoreCase))
                return member;
        return null;
    }

    public bool HasMember(string key) => FindMember(key) is not null;

    public IEnumerable<string> KeyNames
    {
        get
        {
            foreach (Member member in Members) yield return member.Key;
        }
    }
}

public sealed class Member
{
    public required string Key { get; init; }
    public required Span KeySpan { get; init; }
    public required Node Value { get; init; }
}
