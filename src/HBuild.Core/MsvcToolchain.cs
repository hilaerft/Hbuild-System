using System.Collections;

namespace HBuild.Core;

/// <summary>MSVC 工具链定位与命令行构造（SPEC §4.1）。</summary>
public sealed class MsvcToolchain : IToolchain
{
    public string Name => "MSVC";

    public string Tag => $"{MsvcVersion}|{HostArch}|{TargetArch}|{SdkVersion}";

    public string CompilerPath => ClPath;

    public string ArchiverPath => LibExePath;

    public string DependencyFileExtension => ".deps.json";

    public bool ExpectImportLibrary => true;

    public List<string> ParseDependencies(string dependencyFile) =>
        Incremental.ParseSourceDependencies(dependencyFile);

    public required string VsBuildTools { get; init; }
    public required string MsvcVersion { get; init; }
    public required string HostArch { get; init; }
    public required string TargetArch { get; init; }
    public required string SdkRoot { get; init; }
    public required string SdkVersion { get; init; }

    public string MsvcDir => Path.Combine(VsBuildTools, "VC", "Tools", "MSVC", MsvcVersion);

    public string BinDir => Path.Combine(MsvcDir, "bin", HostArch, TargetArch);

    public string ClPath => Path.Combine(BinDir, "cl.exe");

    public string LibExePath => Path.Combine(BinDir, "lib.exe");

    private static readonly string[] CommonRoots =
    {
        @"D:\Program Files (x86)\Microsoft Visual Studio\2019\BuildTools",
        @"C:\Program Files (x86)\Microsoft Visual Studio\2019\BuildTools",
        @"D:\Program Files\Microsoft Visual Studio\2022\BuildTools",
        @"C:\Program Files\Microsoft Visual Studio\2022\BuildTools",
    };

    public static MsvcToolchain Locate(ToolchainOptions options)
    {
        string vs = options.VsBuildTools ?? FirstExistingDirectory(CommonRoots)
            ?? throw new InvalidOperationException(
                "找不到 Visual Studio BuildTools。请在 Config.hbuild 的 toolchain.msvc.vs_buildtools 指定路径。");

        string msvcRoot = Path.Combine(vs, "VC", "Tools", "MSVC");
        string msvcVersion = options.MsvcVersion ?? LatestChildDirectory(msvcRoot)
            ?? throw new InvalidOperationException($"找不到 MSVC 工具集: {msvcRoot}");

        string sdkRoot = options.SdkRoot ?? @"C:\Program Files (x86)\Windows Kits\10";
        string sdkVersion = options.SdkVersion ?? LatestChildDirectory(Path.Combine(sdkRoot, "include"))
            ?? throw new InvalidOperationException($"找不到 Windows SDK 版本目录: {Path.Combine(sdkRoot, "include")}");

        return new MsvcToolchain
        {
            VsBuildTools = vs,
            MsvcVersion = msvcVersion,
            HostArch = options.HostArch ?? "HostX86",
            TargetArch = options.TargetArch ?? "x86",
            SdkRoot = sdkRoot,
            SdkVersion = sdkVersion,
        };
    }

    private static string? FirstExistingDirectory(string[] candidates)
    {
        foreach (string candidate in candidates)
            if (Directory.Exists(candidate))
                return candidate;

        return null;
    }

    private static string? LatestChildDirectory(string path)
    {
        if (!Directory.Exists(path)) return null;

        string? best = null;
        foreach (string dir in Directory.EnumerateDirectories(path))
        {
            string name = Path.GetFileName(dir);
            if (best is null || string.CompareOrdinal(name, best) > 0) best = name;
        }

        return best;
    }

    /// <summary>自建一份等价 vcvars 的环境（不调用 vcvarsall.bat）。</summary>
    /// <param name="tempDirectory">
    /// cl.exe 会在 TEMP 下创建 _CL_* 临时文件。本机 C: 的 Temp 目录会 Permission denied，
    /// 所以必须显式指向工作区内目录，不能继承调用方环境（SPEC §11 第 5 条）。
    /// </param>
    public Dictionary<string, string> BuildEnvironment(string? tempDirectory = null)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is not string key) continue;
            env[key] = entry.Value?.ToString() ?? "";
        }

        string sdkBin = Path.Combine(SdkRoot, "bin", SdkVersion, TargetArch);
        string sdkBinX64 = Path.Combine(SdkRoot, "bin", SdkVersion, "x64");

        env["PATH"] = string.Join(Path.PathSeparator.ToString(), new[]
        {
            BinDir,
            sdkBin,
            sdkBinX64,
            Environment.GetEnvironmentVariable("PATH") ?? "",
        });

        env["INCLUDE"] = string.Join(Path.PathSeparator.ToString(), new[]
        {
            Path.Combine(MsvcDir, "include"),
            Path.Combine(SdkRoot, "include", SdkVersion, "ucrt"),
            Path.Combine(SdkRoot, "include", SdkVersion, "um"),
            Path.Combine(SdkRoot, "include", SdkVersion, "shared"),
        });

        env["LIB"] = string.Join(Path.PathSeparator.ToString(), new[]
        {
            Path.Combine(MsvcDir, "lib", TargetArch),
            Path.Combine(SdkRoot, "lib", SdkVersion, "ucrt", TargetArch),
            Path.Combine(SdkRoot, "lib", SdkVersion, "um", TargetArch),
        });

        // 外部 CL/_CL_ 会悄悄追加选项，破坏可重复性（SPEC §11 第 1 条）
        env.Remove("CL");
        env.Remove("_CL_");
        env["VSCMD_SKIP_SENDTELEMETRY"] = "1";

        if (!string.IsNullOrEmpty(tempDirectory))
        {
            Directory.CreateDirectory(tempDirectory);
            env["TEMP"] = tempDirectory;
            env["TMP"] = tempDirectory;
        }

        return env;
    }

    public List<string> CompileArguments(ProjectModel project, TargetModel target,
                                         string sourceAbs, string objectAbs, string dependencyJsonPath)
    {
        var args = new List<string> { "/nologo", "/c" };

        args.AddRange(project.CommonFlags);
        args.AddRange(project.AdditionalOptions);

        if (!string.IsNullOrEmpty(project.CxxStd) && !sourceAbs.EndsWith(".c", StringComparison.OrdinalIgnoreCase))
            args.Add("/std:" + project.CxxStd);

        foreach (string define in target.Defines) args.Add("/D" + define);
        foreach (string include in target.Includes) args.Add("/I" + include);

        // 头文件依赖：输出 UTF-8 JSON（比 /showIncludes 的中文 GBK 输出可靠）
        args.Add("/sourceDependencies");
        args.Add(dependencyJsonPath);

        args.Add("/Fo" + objectAbs);
        args.Add(sourceAbs);
        return args;
    }

    public List<string> LinkArguments(ProjectModel project, TargetModel target,
                                      IReadOnlyList<string> objects,
                                      IReadOnlyList<TargetModel> dependencyTargets)
    {
        var args = new List<string> { "/nologo" };

        if (target.IsDll) args.Add("/LD");

        args.AddRange(project.CommonFlags);
        args.AddRange(project.AdditionalOptions);
        args.AddRange(target.LinkFlags);
        args.Add("/Fe:" + target.Output);
        args.AddRange(objects);

        // depends 里的库产物参与链接：
        //   静态库 → 直接链 .lib；dll → 链它的导入库（等价 CMake 的 target_link_libraries）
        foreach (TargetModel dependency in dependencyTargets)
        {
            if (dependency.IsStatic)
                args.Add(dependency.Output);
            else if (dependency.IsDll && File.Exists(dependency.ImportLib))
                args.Add(dependency.ImportLib);
        }

        args.AddRange(target.LinkLibs);
        args.AddRange(project.GlobalLibs);

        if (target.IsDll)
        {
            args.Add("/link");
            args.Add("/IMPLIB:" + target.ImportLib);
        }

        return args;
    }

    public List<string> ArchiveArguments(TargetModel target, IReadOnlyList<string> objects)
    {
        var args = new List<string> { "/nologo", "/OUT:" + target.Output };
        args.AddRange(objects);
        return args;
    }
}
