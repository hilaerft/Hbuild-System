using System.Text.RegularExpressions;

namespace HBuild.Config;

public enum ValueKind
{
    Scalar,
    Map,
    List,
}

/// <summary>一个键的规格。对应 SPEC §3.8 字段表。</summary>
internal sealed class KeySpec
{
    public ValueKind Kind;

    public bool Required;

    public SectionSchema? Child;

    public SectionSchema? ItemSchema;

    public string[]? Allowed;

    public bool IsBool;

    public bool IsInteger;

    /// <summary>列表也可写成平台分支映射（如 add_flags 下 MSVC/GCC），见 SPEC §4.2。</summary>
    public bool AlsoPlatformMap;

    /// <summary>
    /// 该键的等价写法。例如 <c>Build.System</c> 与 <c>system</c> 等义（SPEC §3.4）。
    /// 错误提示只显示主名，不列别名。
    /// </summary>
    public string[] Aliases = Array.Empty<string>();

    public static KeySpec Scalar(
        bool required = false,
        string[]? allowed = null,
        bool isBool = false,
        bool isInteger = false,
        string[]? aliases = null) => new()
        {
            Kind = ValueKind.Scalar,
            Required = required,
            Allowed = allowed,
            IsBool = isBool,
            IsInteger = isInteger,
            Aliases = aliases ?? Array.Empty<string>(),
        };

    public static KeySpec Map(SectionSchema child, bool required = false) => new()
    {
        Kind = ValueKind.Map,
        Required = required,
        Child = child,
    };

    public static KeySpec List(
        bool required = false,
        SectionSchema? itemSchema = null,
        bool alsoPlatformMap = false) => new()
        {
            Kind = ValueKind.List,
            Required = required,
            ItemSchema = itemSchema,
            AlsoPlatformMap = alsoPlatformMap,
        };
}

/// <summary>一节（或列表项）允许的键集合。</summary>
internal sealed class SectionSchema
{
    public string Name = "";

    /// <summary>
    /// 进入该节的子结构时跳过 required 检查（键名仍会校验）。
    /// 用于 if.&lt;工具链&gt;：它只写部分键，但拼错键名应当报错。
    /// </summary>
    public bool LenientChildren;

    public Dictionary<string, KeySpec> Keys = new(StringComparer.OrdinalIgnoreCase);

    public List<(Regex Pattern, string Label, KeySpec Spec)> Patterns = new();

    /// <summary>子键名任意，但每个值按此 schema 校验（如 <c>config.&lt;name&gt;</c>）。</summary>
    public SectionSchema? AnyChild;

    /// <summary>该节可用的键名清单，用于错误提示。</summary>
    public IEnumerable<string> AvailableKeys()
    {
        foreach (string key in Keys.Keys) yield return key;
        foreach (var pattern in Patterns) yield return pattern.Label;
    }
}

/// <summary>内置 schema v1（SPEC §3.8）。改字段名就改这里。</summary>
internal static class Schemas
{
    private static readonly Regex ConfigBinPattern = new(@"^[A-Za-z0-9_\-]+\.bin$", RegexOptions.Compiled);

    /// <summary>&lt;配置名&gt;.bin.name：该配置的产物文件名（不含目录）。</summary>
    private static readonly Regex ConfigBinNamePattern = new(@"^[A-Za-z0-9_\-]+\.bin\.name$", RegexOptions.Compiled);
    private static readonly Regex ConfigNamePattern = new(@"^[A-Za-z0-9_\-]+$", RegexOptions.Compiled);

    public static SectionSchema BuildRoot()
    {
        SectionSchema targetItem = new()
        {
            Name = "target 列表项",
            Keys =
            {
                ["name"] = KeySpec.Scalar(required: true),
                ["type"] = KeySpec.Scalar(allowed: new[] { "exe", "dll", "static", "custom" }),
                ["output"] = KeySpec.Scalar(),
                ["source"] = KeySpec.List(),
                ["include"] = KeySpec.List(),
                ["define"] = KeySpec.List(),
                ["depends"] = KeySpec.List(),
                ["deploy"] = KeySpec.List(),
                ["link_lib"] = KeySpec.List(),
                ["link_flag"] = KeySpec.List(),
            },
        };

        SectionSchema actionItem = new()
        {
            Name = "action 列表项",
            Keys =
            {
                ["name"] = KeySpec.Scalar(required: true),
                ["input"] = KeySpec.List(required: true),
                ["output"] = KeySpec.List(required: true),
                ["command"] = KeySpec.List(required: true),
                ["depends"] = KeySpec.List(),
            },
        };

        SectionSchema configBody = new()
        {
            Name = "config 配置体",
            Keys =
            {
                ["add_flags"] = KeySpec.List(alsoPlatformMap: true),
                ["remove_flags"] = KeySpec.List(alsoPlatformMap: true),
                ["link_flags"] = KeySpec.List(alsoPlatformMap: true),
            },
        };

        SectionSchema configSection = new()
        {
            Name = "config",
            AnyChild = configBody,
        };

        SectionSchema publishFiles = new()
        {
            Name = "publish.files 列表项",
            Keys =
            {
                ["from"] = KeySpec.Scalar(required: true),
                ["to"] = KeySpec.Scalar(required: true),
            },
        };

        SectionSchema buildBody = new()
        {
            Name = "build",
            Keys =
            {
                ["type"] = KeySpec.Scalar(allowed: new[] { "exe", "dll", "static", "custom" }),
                ["system"] = KeySpec.Scalar(required: true, aliases: new[] { "Build.System" }),
                ["name"] = KeySpec.Scalar(),
                ["build_dir"] = KeySpec.Scalar(),
                ["out_dir"] = KeySpec.Scalar(),
                ["output"] = KeySpec.Scalar(),
                ["common_flags"] = KeySpec.List(alsoPlatformMap: true),
                ["cxx_std"] = KeySpec.Scalar(),
                ["thread"] = KeySpec.Scalar(isInteger: true, aliases: new[] { "jobs" }),
                // 全局链接库（每个 target 都会链接）。注意与占位符 {lib}（输出目录）不同义。
                ["lib"] = KeySpec.List(),
            },
        };
        buildBody.Patterns.Add((ConfigBinPattern, "<config>.bin", KeySpec.Scalar()));
        buildBody.Patterns.Add((ConfigBinNamePattern, "<config>.bin.name", KeySpec.Scalar()));

        SectionSchema msvcBody = new()
        {
            Name = "toolchain.msvc",
            Keys =
            {
                ["vs_buildtools"] = KeySpec.Scalar(),
                ["toolset"] = KeySpec.Scalar(),
                ["msvc_version"] = KeySpec.Scalar(),
                ["host_arch"] = KeySpec.Scalar(),
                ["target_arch"] = KeySpec.Scalar(),
                ["sdk_root"] = KeySpec.Scalar(),
                ["sdk_version"] = KeySpec.Scalar(),
            },
        };

        SectionSchema gccBody = new()
        {
            Name = "toolchain.gcc",
            Keys =
            {
                ["cc"] = KeySpec.Scalar(),
                ["cxx"] = KeySpec.Scalar(),
                ["ar"] = KeySpec.Scalar(),
                ["target_arch"] = KeySpec.Scalar(),
            },
        };

        SectionSchema toolchainBody = new()
        {
            Name = "toolchain",
            Keys =
            {
                ["default"] = KeySpec.Scalar(),
                ["msvc"] = KeySpec.Map(msvcBody),
                ["gcc"] = KeySpec.Map(gccBody),
            },
        };

        SectionSchema projectBody = new()
        {
            Name = "project",
            Keys =
            {
                ["name"] = KeySpec.Scalar(),
            },
        };

        SectionSchema publishBody = new()
        {
            Name = "publish",
            Keys =
            {
                ["files"] = KeySpec.List(itemSchema: publishFiles),
            },
        };

        var root = new SectionSchema
        {
            Name = "顶层",
            Keys =
            {
                ["project"] = KeySpec.Map(projectBody),
                ["build"] = KeySpec.Map(buildBody, required: true),
                ["toolchain"] = KeySpec.Map(toolchainBody),
                ["config"] = KeySpec.Map(configSection),
                ["target"] = KeySpec.List(itemSchema: targetItem),
                ["action"] = KeySpec.List(itemSchema: actionItem),
                ["publish"] = KeySpec.Map(publishBody),
                ["dependency"] = KeySpec.List(),
                // 全局编译选项（对所有 target 生效）
                ["additionalOptions"] = KeySpec.List(),
            },
        };

        // if.<工具链> 是「部分覆盖」：天然不满足顶层 schema 的 required 约束
        // （例如只写 build.name 不写 build.system）。
        // 因此键名照常校验（拼错会报错，并给出最近似建议），但 required 检查对整棵子树跳过。
        var conditional = new SectionSchema
        {
            Name = "if",
            AnyChild = root,
            LenientChildren = true,
        };
        root.Keys["if"] = KeySpec.Map(conditional);

        return root;
    }

    public static bool IsConfigName(string name) => ConfigNamePattern.IsMatch(name);
}
