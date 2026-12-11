using System.Text;

namespace HBuild.Core;

/// <summary>
/// 工具链抽象（SPEC §4.1）。内核只依赖这个接口，不认具体编译器。
/// 平台差异（命令行语法、依赖采集、导入库、库文件命名）全部收束在实现里。
/// </summary>
public interface IToolchain
{
    /// <summary>显示名，如 MSVC / GCC。</summary>
    string Name { get; }

    /// <summary>参与命令哈希的版本指纹（换编译器版本必须让产物失效）。</summary>
    string Tag { get; }

    string TargetArch { get; }

    string CompilerPath { get; }

    string ArchiverPath { get; }

    /// <summary>依赖文件的扩展名：MSVC 用 .deps.json，GCC 用 .d。</summary>
    string DependencyFileExtension { get; }

    /// <summary>dll 是否会产生同名导入库（MSVC 有，MinGW 默认无）。</summary>
    bool ExpectImportLibrary { get; }

    Dictionary<string, string> BuildEnvironment(string? tempDirectory);

    List<string> CompileArguments(ProjectModel project, TargetModel target,
                                  string sourceAbsolute, string objectAbsolute, string dependencyFile);

    List<string> LinkArguments(ProjectModel project, TargetModel target,
                               IReadOnlyList<string> objects, IReadOnlyList<TargetModel> dependencyTargets);

    List<string> ArchiveArguments(TargetModel target, IReadOnlyList<string> objects);

    /// <summary>解析依赖文件，返回头文件绝对路径列表。</summary>
    List<string> ParseDependencies(string dependencyFile);
}

/// <summary>
/// GCC 工具链（MinGW-w64 / Linux 同源）。
///
/// 与 MSVC 的差异：
///   - 依赖采集用 <c>-MMD -MF</c> 产出 make 格式 .d 文件（MSVC 用 /sourceDependencies JSON）
///   - 静态库用 <c>ar rcs</c>（MSVC 用 lib.exe）
///   - dll 用 <c>-shared</c>，默认**不**产生导入库
/// </summary>
public sealed class GccToolchain : IToolchain
{
    public required string BinDir { get; init; }
    public required string Cxx { get; init; }
    public required string Ar { get; init; }
    public required string Version { get; init; }
    public required string TargetArch { get; init; }

    public string Name => "GCC";

    public string Tag => $"gcc {Version}|{TargetArch}";

    public string CompilerPath => Cxx;

    public string ArchiverPath => Ar;

    public string DependencyFileExtension => ".d";

    public bool ExpectImportLibrary => false;

    private static readonly string[] CommonBins =
    {
        @"D:\Backup\MinGW\w64devkit\bin",
        @"D:\Backup\MinGW\bin",
        @"C:\msys64\mingw64\bin",
    };

    public static GccToolchain Locate(ToolchainOptions options)
    {
        string? explicitCxx = options.GccCxx;

        if (!string.IsNullOrEmpty(explicitCxx) && File.Exists(explicitCxx))
            return Build(Path.GetDirectoryName(explicitCxx)!, explicitCxx, options.GccAr);

        foreach (string candidate in CommonBins)
        {
            string cxx = Path.Combine(candidate, "g++.exe");
            if (File.Exists(cxx)) return Build(candidate, cxx, options.GccAr);
        }

        string cxxLinux = "g++";
        if (OperatingSystem.IsLinux()) return Build("", cxxLinux, options.GccAr);

        throw new InvalidOperationException(
            "找不到 GCC。请在 Config.hbuild 的 toolchain.gcc.cxx 指定 g++.exe 路径。");
    }

    private static GccToolchain Build(string binDir, string cxx, string? arOverride)
    {
        string? ar = arOverride;
        if (string.IsNullOrEmpty(ar))
        {
            string guess = Path.Combine(binDir, "ar.exe");
            ar = File.Exists(guess) ? guess : "ar";
        }

        return new GccToolchain
        {
            BinDir = binDir,
            Cxx = cxx,
            Ar = ar,
            Version = ProbeVersion(cxx),
            TargetArch = "x64",
        };
    }

    private static string ProbeVersion(string cxx)
    {
        try
        {
            ProcResult run = Proc.Run(cxx, new[] { "-dumpversion" }, null, Directory.GetCurrentDirectory());
            return run.ExitCode == 0 ? run.Output.Trim() : "unknown";
        }
        catch (Exception)
        {
            return "unknown";
        }
    }

    public Dictionary<string, string> BuildEnvironment(string? tempDirectory)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is not string key) continue;
            env[key] = entry.Value?.ToString() ?? "";
        }

        if (!string.IsNullOrEmpty(BinDir))
            env["PATH"] = BinDir + Path.PathSeparator + (Environment.GetEnvironmentVariable("PATH") ?? "");

        if (!string.IsNullOrEmpty(tempDirectory))
        {
            Directory.CreateDirectory(tempDirectory);
            env["TEMP"] = tempDirectory;
            env["TMP"] = tempDirectory;
        }

        return env;
    }

    public List<string> CompileArguments(ProjectModel project, TargetModel target,
                                         string sourceAbsolute, string objectAbsolute, string dependencyFile)
    {
        var args = new List<string> { "-c" };

        args.AddRange(project.CommonFlags);
        args.AddRange(project.AdditionalOptions);

        if (!string.IsNullOrEmpty(project.CxxStd))
            args.Add("-std=" + project.CxxStd.Replace("c++", "c++", StringComparison.OrdinalIgnoreCase));

        foreach (string define in target.Defines) args.Add("-D" + define);
        foreach (string include in target.Includes) args.Add("-I" + include);

        // 头文件依赖：make 格式 sidecar 文件
        args.Add("-MMD");
        args.Add("-MF");
        args.Add(dependencyFile);

        args.Add("-o");
        args.Add(objectAbsolute);
        args.Add(sourceAbsolute);
        return args;
    }

    public List<string> LinkArguments(ProjectModel project, TargetModel target,
                                      IReadOnlyList<string> objects, IReadOnlyList<TargetModel> dependencyTargets)
    {
        var args = new List<string>();

        args.AddRange(project.CommonFlags);
        args.AddRange(project.AdditionalOptions);

        if (target.IsDll) args.Add("-shared");

        args.Add("-o");
        args.Add(target.Output);
        args.AddRange(objects);

        foreach (TargetModel dependency in dependencyTargets)
            if (dependency.IsStatic)
                args.Add(dependency.Output);

        args.AddRange(target.LinkLibs);
        args.AddRange(project.GlobalLibs);
        return args;
    }

    public List<string> ArchiveArguments(TargetModel target, IReadOnlyList<string> objects)
    {
        var args = new List<string> { "rcs", target.Output };
        args.AddRange(objects);
        return args;
    }

    /// <summary>解析 make 格式 depfile：<c>obj: a.h b.h \</c> 续行。</summary>
    public List<string> ParseDependencies(string dependencyFile)
    {
        var result = new List<string>();
        if (!File.Exists(dependencyFile)) return result;

        string text;
        try
        {
            text = File.ReadAllText(dependencyFile);
        }
        catch (Exception)
        {
            return result;
        }

        // 拼接续行（反斜杠 + 换行）。注意不要误伤路径里的普通反斜杠。
        text = text.Replace("\\\r\n", " ").Replace("\\\n", " ").Replace("\r\n", " ").Replace('\n', ' ');

        // 分隔符必须是「冒号 + 空格」。盘符 D:\ 后面不是空格，
        // 若用第一个冒号就会切在盘符上（Windows 路径下必然踩）。
        int colon = text.IndexOf(": ", StringComparison.Ordinal);
        if (colon < 0) return result;

        string rest = text.Substring(colon + 2);

        // make 的两个转义：空格 → "\ "，井号 → "\#"
        // （路径里带 C# 这种目录名时，'#' 不加转义会被 make 当注释）
        const char spaceToken = '\u0001';
        const char hashToken = '\u0002';
        rest = rest.Replace("\\ ", spaceToken.ToString()).Replace("\\#", hashToken.ToString());

        foreach (string token in rest.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string path = token
                .Replace(spaceToken.ToString(), " ")
                .Replace(hashToken.ToString(), "#")
                .Trim();

            if (path.Length == 0) continue;
            if (path.EndsWith("\\", StringComparison.Ordinal)) continue;
            result.Add(path);
        }

        return result;
    }
}
