using System.Text;

namespace HBuild.Config;

/// <summary>
/// Config.hbuild 解析器（SPEC §3.2 ~ §3.5）。
/// 行式格式：层级只由缩进决定，键名含点号也视为整体名字。
/// 原则：宁可报错，不做猜测。
/// </summary>
public static class HbuildParser
{
    public const string DefaultFileName = "Config.hbuild";

    public static Node ParseFile(string path)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (FileNotFoundException)
        {
            throw new ConfigException(Path.GetFileName(path), 1, 1, "找不到配置文件");
        }
        catch (DirectoryNotFoundException)
        {
            throw new ConfigException(Path.GetFileName(path), 1, 1, "找不到配置文件");
        }
        catch (IOException ex)
        {
            throw new ConfigException(Path.GetFileName(path), 1, 1, "读取失败: " + ex.Message);
        }

        int offset = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            offset = 3;

        string text;
        try
        {
            // throwOnInvalidBytes: 非法字节直接失败，绝不替换成 U+FFFD
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes, offset, bytes.Length - offset);
        }
        catch (DecoderFallbackException)
        {
            throw new ConfigException(Path.GetFileName(path), 1, 1, "文件不是合法 UTF-8（不做 GBK 猜测）");
        }

        return Parse(text, Path.GetFileName(path));
    }

    public static Node Parse(string text, string displayPath) => new Impl(text, displayPath).Run();

    private sealed class Impl
    {
        private readonly string _path;
        private readonly List<(int No, string Raw)> _lines = new();
        private int _index;

        public Impl(string text, string path)
        {
            _path = path;
            string[] raw = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (int i = 0; i < raw.Length; i++)
                _lines.Add((i + 1, raw[i]));
        }

        // ------------------------------------------------------------------ 入口
        public Node Run()
        {
            Node root = Node.NewMap(new Span(1, 1));
            ParseMapInto(root, 0);

            if (Peek(out (int No, string Raw) line, out int indent))
                throw Err(line.No, indent + 1, "多余的缩进：文件顶层不应再有缩进内容");

            return root;
        }

        // ------------------------------------------------------------------ 扫描
        private static bool IsBlankOrComment(string raw)
        {
            int i = 0;
            while (i < raw.Length && (raw[i] == ' ' || raw[i] == '\t')) i++;
            return i >= raw.Length || raw[i] == '#';
        }

        /// <summary>取下一个内容行（跳过空行与注释行）。</summary>
        private bool Peek(out (int No, string Raw) line, out int indent)
        {
            while (_index < _lines.Count)
            {
                (int No, string Raw) candidate = _lines[_index];
                if (IsBlankOrComment(candidate.Raw))
                {
                    _index++;
                    continue;
                }

                line = candidate;
                indent = IndentOf(candidate);
                return true;
            }

            line = default;
            indent = 0;
            return false;
        }

        private int IndentOf((int No, string Raw) line)
        {
            string raw = line.Raw;
            int i = 0;
            while (i < raw.Length && (raw[i] == ' ' || raw[i] == '\t'))
            {
                if (raw[i] == '\t')
                    throw Err(line.No, i + 1, "缩进只能用空格，禁止 Tab");
                i++;
            }

            if (i % 2 != 0)
                throw Err(line.No, 1, $"缩进宽度 {i} 非法，本层应为 2 的倍数");

            return i;
        }

        // ------------------------------------------------------------------ 映射
        private void ParseMapInto(Node map, int indent)
        {
            while (true)
            {
                if (!Peek(out (int No, string Raw) line, out int indentActual))
                    return;

                if (indentActual < indent)
                    return;

                if (indentActual > indent)
                    throw Err(line.No, indentActual + 1,
                        $"缩进宽度 {indentActual} 非法，本层应为 {indent}");

                if (IsListMarker(line.Raw, indentActual))
                    throw Err(line.No, indentActual + 1, "此处不允许列表项（此处需要 \"键: 值\"）");

                _index++;

                Member member = ParseMember(line.Raw, indentActual, line.No, indentActual + 1);

                Member? duplicate = map.FindMember(member.Key);
                if (duplicate is not null)
                    throw Err(member.KeySpan.Line, member.KeySpan.Column,
                        $"重复键 \"{member.Key}\"（首次出现在第 {duplicate.KeySpan.Line} 行）");

                map.Members.Add(member);
            }
        }

        /// <summary>解析一行「键: 值」或「键:」+ 子块。keyOffset 指明键起始的字符偏移。</summary>
        private Member ParseMember(string raw, int keyOffset, int lineNo, int keyColumn)
        {
            int colon = IndexOfKeyColon(raw, keyOffset);
            if (colon < 0)
                throw Err(lineNo, keyColumn, "缺少 \":\"：此行既不是 \"键: 值\" 也不是列表项");

            string key = raw.Substring(keyOffset, colon - keyOffset).TrimEnd();
            if (key.Length == 0)
                throw Err(lineNo, keyColumn, "键名为空");

            ValidateKey(key, lineNo, keyColumn);

            string rest = raw.Substring(colon + 1);
            string value = StripComment(rest).Trim();

            if (value.Length == 0)
            {
                Node block = ParseBlock(keyOffset + 2, lineNo, key);
                return new Member { Key = key, KeySpan = new Span(lineNo, keyColumn), Value = block };
            }

            string scalar = ParseScalar(value, lineNo, colon + 2);
            return new Member
            {
                Key = key,
                KeySpan = new Span(lineNo, keyColumn),
                Value = Node.NewScalar(scalar, new Span(lineNo, colon + 2)),
            };
        }

        private Node ParseBlock(int indent, int lineNo, string key)
        {
            if (!Peek(out (int No, string Raw) line, out int indentActual))
                throw Err(lineNo, 1, $"键 \"{key}\" 后面没有内容（空块）");

            if (indentActual < indent)
                throw Err(line.No, indentActual + 1,
                    $"键 \"{key}\" 的子级缩进应为 {indent}，实际 {indentActual}");

            if (indentActual > indent)
                throw Err(line.No, indentActual + 1,
                    $"缩进跳层：键 \"{key}\" 的子级应为 {indent} 个空格，实际 {indentActual}");

            if (IsListMarker(line.Raw, indentActual))
                return ParseList(indentActual);

            Node map = Node.NewMap(new Span(line.No, indentActual + 1));
            ParseMapInto(map, indentActual);
            return map;
        }

        // ------------------------------------------------------------------ 列表
        /// <summary>列表项标记：'-' = 必需，'_' = 可选。</summary>
        private static bool IsListMarker(string raw, int indent)
        {
            if (indent >= raw.Length) return false;
            char c = raw[indent];
            if (c != '-' && c != '_') return false;
            if (indent + 1 >= raw.Length) return true;          // 单独一个标记字符
            return raw[indent + 1] == ' ';
        }

        private Node ParseList(int indent)
        {
            (int No, string Raw) first = _lines[_index];
            Node list = Node.NewList(new Span(first.No, indent + 1));

            while (Peek(out (int No, string Raw) line, out int indentActual)
                   && indentActual == indent
                   && IsListMarker(line.Raw, indentActual))
            {
                _index++;

                char marker = line.Raw[indentActual];
                string content = line.Raw.Substring(indentActual + 2);
                string body = StripComment(content).Trim();
                if (body.Length == 0)
                    throw Err(line.No, indentActual + 3, "列表项内容为空");

                if (LooksLikeKey(content))
                {
                    Node item = Node.NewMap(new Span(line.No, indentActual + 3));
                    item.ItemMarker = marker;
                    // content 已剥掉 "- " 前缀，故键从偏移 0 开始
                    item.Members.Add(ParseMember(content, 0, line.No, indentActual + 3));
                    ParseMapInto(item, indentActual + 2);
                    list.Items.Add(item);
                }
                else
                {
                    string scalar = ParseScalar(body, line.No, indentActual + 3);
                    Node node = Node.NewScalar(scalar, new Span(line.No, indentActual + 3));
                    node.ItemMarker = marker;
                    list.Items.Add(node);
                }
            }

            // 列表结束后若同缩进处还有内容却不是列表项，多半是 "-" 敲错了（如写成 "_"）。
            if (Peek(out (int No, string Raw) next, out int nextIndent)
                && nextIndent == indent
                && !IsListMarker(next.Raw, nextIndent))
            {
                string sample = next.Raw.Substring(nextIndent);
                throw Err(next.No, nextIndent + 1,
                    $"此处应为列表项（以 \"- \" 开头），实际是 \"{Truncate(sample)}\"");
            }

            return list;
        }

        private static string Truncate(string text) =>
            text.Length <= 24 ? text : text.Substring(0, 24) + "…";

        /// <summary>判断 "- " 之后的内容是「键: 值」还是标量。</summary>
        private static bool LooksLikeKey(string content)
        {
            int colon = content.IndexOf(':');
            if (colon <= 0) return false;

            string candidate = content.Substring(0, colon).TrimEnd();
            if (candidate.Length == 0) return false;
            if (!IsLegalKey(candidate)) return false;

            // 冒号后必须是行尾或空白，否则 "D:\Backup\Demo\Config.hbuild" 会被误判为键。
            if (colon + 1 < content.Length)
            {
                char after = content[colon + 1];
                if (after != ' ' && after != '\t') return false;
            }

            return true;
        }

        // ------------------------------------------------------------------ 词法
        private static int IndexOfKeyColon(string raw, int start)
        {
            bool inDouble = false;
            bool inSingle = false;

            for (int i = start; i < raw.Length; i++)
            {
                char c = raw[i];

                if (inDouble)
                {
                    if (c == '\\') i++;
                    else if (c == '"') inDouble = false;
                    continue;
                }

                if (inSingle)
                {
                    if (c == '\'') inSingle = false;
                    continue;
                }

                if (c == '"') { inDouble = true; continue; }
                if (c == '\'') { inSingle = true; continue; }

                if (c == '#')
                {
                    bool isComment = i == start || raw[i - 1] == ' ' || raw[i - 1] == '\t';
                    if (isComment) return -1;
                }

                if (c == ':') return i;
            }

            return -1;
        }

        /// <summary>剥掉引号外的注释。行首 # 或「空白 + #」才算注释起点。</summary>
        private static string StripComment(string text)
        {
            bool inDouble = false;
            bool inSingle = false;

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];

                if (inDouble)
                {
                    if (c == '\\') i++;
                    else if (c == '"') inDouble = false;
                    continue;
                }

                if (inSingle)
                {
                    if (c == '\'') inSingle = false;
                    continue;
                }

                if (c == '"') { inDouble = true; continue; }
                if (c == '\'') { inSingle = true; continue; }

                if (c == '#')
                {
                    if (i == 0) return "";
                    if (text[i - 1] == ' ' || text[i - 1] == '\t') return text.Substring(0, i);
                }
            }

            return text;
        }

        private static bool IsLegalKey(string key)
        {
            foreach (char c in key)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-' && c != '.')
                    return false;
            }

            return key.Length > 0;
        }

        private void ValidateKey(string key, int lineNo, int column)
        {
            foreach (char c in key)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-' && c != '.')
                    throw Err(lineNo, column, $"键名含非法字符 '{c}'，只允许字母、数字、下划线、连字符、点号");
            }
        }

        private string ParseScalar(string body, int lineNo, int column)
        {
            if (body.Length == 0) return "";

            char quote = body[0];

            if (quote == '"')
            {
                var sb = new StringBuilder();
                for (int i = 1; i < body.Length; i++)
                {
                    char c = body[i];

                    if (c == '\\' && i + 1 < body.Length)
                    {
                        char next = body[i + 1];
                        if (next == '"' || next == '\\')
                        {
                            sb.Append(next);
                            i++;
                            continue;
                        }

                        // 其余反斜杠原样保留：Windows 路径（C:\Program Files）是高频场景，
                        // 强制双写反斜杠不实用。只把 \\ 与 \" 当转义。
                    }

                    if (c == '"')
                    {
                        string tail = body.Substring(i + 1).Trim();
                        if (tail.Length != 0)
                            throw Err(lineNo, column + i + 1, "引号字符串后面还有内容");
                        return sb.ToString();
                    }

                    sb.Append(c);
                }

                throw Err(lineNo, column, "引号未闭合");
            }

            if (quote == '\'')
            {
                int end = body.IndexOf('\'', 1);
                if (end < 0)
                    throw Err(lineNo, column, "引号未闭合");

                string tail = body.Substring(end + 1).Trim();
                if (tail.Length != 0)
                    throw Err(lineNo, column + end + 1, "引号字符串后面还有内容");

                return body.Substring(1, end - 1);
            }

            if (body.Contains('#'))
                throw Err(lineNo, column, "值中含 \"#\"，必须加引号");

            return body;
        }

        private ConfigException Err(int line, int column, string detail) =>
            new(_path, line, column, detail);
    }
}
