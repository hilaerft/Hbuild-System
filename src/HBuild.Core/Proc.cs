using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace HBuild.Core;

public readonly record struct ProcResult(int ExitCode, string Output, double Seconds);

/// <summary>
/// 外部进程执行：合并 stdout/stderr，避免管道死锁。
///
/// 编码：MSVC 的诊断输出跟随系统 ANSI 代码页（中文机器上是 GBK/936）。
/// .NET 在非 Windows 上默认 UTF-8，因此这里先按严格 UTF-8 解码，
/// 失败则用 Win32 MultiByteToWideChar(CP_ACP) 重新解码原始字节——
/// 这样既能读懂中文诊断，又不引入 System.Text.Encoding.CodePages 包。
/// </summary>
public static class Proc
{
    private const uint CpAcp = 0;

    public static ProcResult Run(string fileName, IReadOnlyList<string> arguments,
                                 IReadOnlyDictionary<string, string>? environment, string workingDirectory)
    {
        var info = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
        };

        foreach (string argument in arguments) info.ArgumentList.Add(argument);

        if (environment is not null)
        {
            info.Environment.Clear();
            foreach (var pair in environment) info.Environment[pair.Key] = pair.Value;
        }

        var clock = Stopwatch.StartNew();

        using var process = new Process { StartInfo = info };
        if (!process.Start())
            return new ProcResult(-1, "进程无法启动: " + fileName, 0);

        // 读原始字节而不是文本，才能自行决定按 UTF-8 还是系统代码页解码
        Task<byte[]> stdout = ReadAllBytesAsync(process.StandardOutput.BaseStream);
        Task<byte[]> stderr = ReadAllBytesAsync(process.StandardError.BaseStream);

        process.WaitForExit();
        Task.WaitAll(stdout, stderr);
        clock.Stop();

        string output = Decode(stdout.Result) + Decode(stderr.Result);
        return new ProcResult(process.ExitCode, output, clock.Elapsed.TotalSeconds);
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private static string Decode(byte[] bytes)
    {
        if (bytes.Length == 0) return "";

        // link.exe 在 Windows 上输出 UTF-16LE（cl.exe 输出 GBK），先认这个
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);

        if (LooksLikeUtf16Le(bytes))
            return Encoding.Unicode.GetString(bytes);

        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return DecodeWithSystemCodePage(bytes);

            return Encoding.UTF8.GetString(bytes);
        }
    }

    /// <summary>ASCII 文本的 UTF-16LE 编码特征是奇数位大量为 0。</summary>
    private static bool LooksLikeUtf16Le(byte[] bytes)
    {
        if (bytes.Length < 4 || bytes.Length % 2 != 0) return false;

        int samples = Math.Min(bytes.Length / 2, 4096);
        int zeros = 0;

        for (int i = 0; i < samples; i++)
            if (bytes[i * 2 + 1] == 0) zeros++;

        // 阈值放宽到 0.25：MSVC 工具的混合输出（ASCII 结构 + 本地化文本）
        // 往往达不到 0.7，但只要有四分之一高位是 0 就足以判定为 UTF-16LE。
        return zeros > samples * 0.25;
    }

    private static string DecodeWithSystemCodePage(byte[] bytes)
    {
        try
        {
            int needed = MultiByteToWideChar(CpAcp, 0, bytes, bytes.Length, null, 0);
            if (needed <= 0) return Encoding.UTF8.GetString(bytes);

            var chars = new char[needed];
            int written = MultiByteToWideChar(CpAcp, 0, bytes, bytes.Length, chars, needed);
            return written <= 0 ? Encoding.UTF8.GetString(bytes) : new string(chars, 0, written);
        }
        catch (Exception)
        {
            return Encoding.UTF8.GetString(bytes);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int MultiByteToWideChar(
        uint codePage, uint dwFlags,
        byte[] lpMultiByteStr, int cbMultiByte,
        [Out] char[]? lpWideCharStr, int cchWideChar);

    /// <summary>把编译器输出里逐行的依赖采集噪音过滤掉（保留诊断）。</summary>
    public static string TrimIncludeNoise(string output, string sourceAbsolute)
    {
        if (output.Length == 0) return output;

        var kept = new List<string>();
        foreach (string line in output.Replace("\r\n", "\n").Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            if (trimmed.Contains("包含文件:", StringComparison.Ordinal)) continue;
            if (trimmed.StartsWith("Note: including file:", StringComparison.OrdinalIgnoreCase)) continue;
            kept.Add(line);
        }

        return string.Join(Environment.NewLine, kept);
    }
}
