using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace HBuild.Core;

/// <summary>
/// 执行器（SPEC §5/§6）。
///
/// 调度：**全局编译队列 + 拓扑链接**。
///   旧实现按 target 串行、target 内并行，每个 target 收尾时 worker 填不满
///   （pluginkit 4 核只到 1.83×）。现在所有 target 的编译任务共享一个队列，
///   worker 始终满载；链接仍按依赖拓扑串行（链接很快，且必须等上游产物）。
///
/// 增量：每个文件与每个 target 的链接都有状态文件（.hbst），
/// 判定「命令哈希 + 依赖 mtime」，命中的跳过并给出理由。
/// 并行度严格等于 threads：固定 worker 线程 + Interlocked 取任务。
/// </summary>
public sealed class BuildRunner
{
    private readonly IToolchain _toolchain;
    private readonly TextWriter _out;
    private readonly bool _verbose;
    private readonly Dictionary<string, string> _environment;
    private readonly string _toolchainTag;

    private int _activeCompiles;
    private int _peakCompiles;
    private int _doneCompiles;
    private int _totalCompiles;

    private readonly bool _keepGoing;
    private readonly object _logGate = new();
    private volatile bool _abort;

    public BuildRunner(IToolchain toolchain, TextWriter output, bool verbose,
                       string? compilerTemp = null, bool keepGoing = false)
    {
        _toolchain = toolchain;
        _out = output;
        _verbose = verbose;
        _keepGoing = keepGoing;
        _environment = toolchain.BuildEnvironment(compilerTemp);
        _toolchainTag = toolchain.Tag;
    }

    public int Run(BuildPlan plan, int threads)
    {
        threads = Math.Max(1, threads);
        var clock = Stopwatch.StartNew();

        // ---- 1. 收集全部编译任务（跨 target 共享一个队列）----
        var jobs = new List<CompileJob>();

        foreach (TargetModel target in plan.Ordered)
        {
            // custom 节点的 Sources 是 action 的输入文件，不能当 C++ 源文件编译
            if (target.IsCustom) continue;

            foreach (string source in target.Sources)
                jobs.Add(new CompileJob { Target = target, Source = source });
        }

        _totalCompiles = jobs.Count;

        if (jobs.Count > 0)
        {
            WriteCompileCommands(plan, jobs);

            int next = -1;

            void Worker()
            {
                while (true)
                {
                    if (_abort) break;

                    int index = Interlocked.Increment(ref next);
                    if (index >= jobs.Count) break;
                    CompileOne(jobs[index]);
                }
            }

            int workers = Math.Max(1, Math.Min(threads, jobs.Count));
            var pool = new List<Thread>(workers);

            for (int i = 0; i < workers; i++)
            {
                var thread = new Thread(Worker) { IsBackground = true };
                thread.Start();
                pool.Add(thread);
            }

            foreach (Thread thread in pool) thread.Join();

            // fail-fast 中止后，队列里没被处理的任务要算「跳过」，不能算「失败」
            if (_abort)
            {
                foreach (CompileJob job in jobs)
                    if (!job.Executed) job.Skipped = true;
            }
        }

        double compileSeconds = clock.Elapsed.TotalSeconds;

        // ---- 2. 按 target 汇总编译结果 ----
        var byTarget = new Dictionary<TargetModel, List<CompileJob>>();

        foreach (CompileJob job in jobs)
        {
            if (!byTarget.TryGetValue(job.Target, out List<CompileJob>? list))
            {
                list = new List<CompileJob>();
                byTarget[job.Target] = list;
            }

            list.Add(job);
        }

        // ---- 3. 拓扑链接 ----
        int failedTargets = 0;
        int blockedTargets = 0;
        var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int index = 0;
        int total = plan.Ordered.Count;

        foreach (TargetModel target in plan.Ordered)
        {
            index++;

            // custom 节点（action 规则）：跑自定义命令，不参与编译
            if (target.IsCustom)
            {
                LinkOutcome action = RunAction(target);

                if (!action.Ok)
                {
                    failed.Add(target.Name);
                    failedTargets++;

                    lock (_out)
                    {
                        _out.WriteLine($"[{index}/{total}] {target.Name,-8}  FAIL    action 失败 [{action.Action}]");
                        foreach (string line in action.Errors) _out.WriteLine("  " + line);
                    }

                    continue;
                }

                lock (_out)
                {
                    string act = action.Action == "no-op" ? "" : $"  [{action.Action}]";
                    _out.WriteLine(
                        $"[{index}/{total}] {target.Name,-8}  ok      action  {action.Seconds,5:F2}s  " +
                        $"→ {Path.GetFileName(target.Output)}{act}");
                }

                continue;
            }

            if (target.Sources.Count == 0)
            {
                lock (_out) _out.WriteLine($"[{index}/{total}] {target.Name,-8}  跳过（没有 source）");
                continue;
            }

            byTarget.TryGetValue(target, out List<CompileJob>? own);
            own ??= new List<CompileJob>();

            int compiled = 0;
            int skipped = 0;
            var bad = new List<CompileJob>();

            foreach (CompileJob job in own)
            {
                if (job.Skipped) skipped++;
                else if (job.Ok) compiled++;
                else bad.Add(job);
            }

            string status = skipped == 0
                ? $"{compiled}/{own.Count} 重编"
                : $"{compiled}/{own.Count} 重编 {skipped} 跳过";

            if (bad.Count > 0)
            {
                failed.Add(target.Name);
                failedTargets++;

                lock (_out)
                {
                    _out.WriteLine($"[{index}/{total}] {target.Name,-8}  FAIL    {bad.Count} 个文件失败");
                    foreach (CompileJob job in bad)
                    {
                        _out.WriteLine($"      ---- 编译失败: {Path.GetFileName(job.Source)}");

                        foreach (string line in Proc.TrimIncludeNoise(job.Output, job.Source).Split('\n'))
                        {
                            string trimmed = line.Trim();
                            if (trimmed.Length > 0) _out.WriteLine("  | " + trimmed);
                        }
                    }
                }

                continue;
            }

            var badDependencies = new List<string>();
            foreach (string dependency in target.Depends)
                if (failed.Contains(dependency) || blocked.Contains(dependency))
                    badDependencies.Add(dependency);

            if (badDependencies.Count > 0)
            {
                blocked.Add(target.Name);
                blockedTargets++;

                lock (_out)
                {
                    _out.WriteLine($"[{index}/{total}] {target.Name,-8}  blocked  上游失败: {string.Join(", ", badDependencies)}");
                }

                continue;
            }

            LinkOutcome link = LinkTarget(target, plan, compiled);
            int deployed = DeployDependencies(target, plan);
            int extras = DeployExtras(target);

            if (!link.Ok)
            {
                failed.Add(target.Name);
                failedTargets++;

                lock (_out)
                {
                    _out.WriteLine($"[{index}/{total}] {target.Name,-8}  FAIL    链接失败 [{link.Action}]");
                    foreach (string line in link.Errors) _out.WriteLine("  " + line);
                }

                continue;
            }

            lock (_out)
            {
                string action = link.Action == "no-op" ? "" : $"  [{link.Action}]";
                _out.WriteLine(
                    $"[{index}/{total}] {target.Name,-8}  ok      {status}  " +
                    $"{link.Seconds,5:F2}s  → {Path.GetFileName(target.Output)}" +
                    (deployed > 0 ? $"  (+{deployed} dll)" : "") +
                    (extras > 0 ? $"  (+{extras} 文件)" : "") +
                    action);
            }
        }

        clock.Stop();

        lock (_out)
        {
            _out.WriteLine();
            int skippedFiles = 0;
            int compiledFiles = 0;

            foreach (CompileJob job in jobs)
            {
                if (job.Skipped) skippedFiles++;
                else if (job.Ok) compiledFiles++;
            }

            _out.WriteLine(
                $"总计: {total} target, {compiledFiles} 文件重编, " +
                $"{skippedFiles} 文件跳过, {failedTargets} 失败, {blockedTargets} 阻塞, " +
                $"{clock.Elapsed.TotalSeconds:F2}s (编译阶段 {compileSeconds:F2}s), thread {threads}");
            _out.WriteLine($"并发峰值 {_peakCompiles}（thread 上限 {threads}）");
        }

        return failedTargets + blockedTargets == 0 ? 0 : 1;
    }

    private static int CountSkipped(List<CompileJob> jobs)
    {
        int skipped = 0;
        foreach (CompileJob job in jobs) if (job.Skipped) skipped++;
        return skipped;
    }

    // ------------------------------------------------------------------ IDE 集成
    /// <summary>
    /// 生成 compile_commands.json（JSON Compilation Database），供 clangd / IDE 索引。
    ///
    /// 关键点：它描述的是**本轮计划要执行的编译命令**，而不是"真正跑过"的命令。
    /// 所以必须在编译阶段之前、由 jobs 全量生成——增量命中而被跳过的文件也要出现在里面，
    /// 否则改一个头文件之后 clangd 就丢掉大半个工程。
    ///
    /// 落点是根工程目录（Config.hbuild 所在处）。多工程连带构建时，
    /// 依赖工程的源文件也一并写进这一个文件，路径全部是绝对路径。
    /// 写失败只警告：IDE 体验不应让构建失败。
    /// </summary>
    private void WriteCompileCommands(BuildPlan plan, List<CompileJob> jobs)
    {
        ProjectModel? root = plan.Root;
        if (root is null) return;

        string path = Path.Combine(root.Root, "compile_commands.json");

        try
        {
            using var buffer = new MemoryStream();

            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartArray();

                foreach (CompileJob job in jobs)
                {
                    TargetModel target = job.Target;
                    string objectPath = target.ObjPathFor(job.Source);
                    string dependencyJson = objectPath + _toolchain.DependencyFileExtension;

                    List<string> arguments = _toolchain.CompileArguments(
                        target.Project, target, job.Source, objectPath, dependencyJson);

                    writer.WriteStartObject();
                    writer.WriteString("directory", target.Project.Root);
                    writer.WriteString("file", job.Source);
                    writer.WriteString("output", objectPath);

                    writer.WriteStartArray("arguments");
                    writer.WriteStringValue(_toolchain.CompilerPath);
                    foreach (string argument in arguments) writer.WriteStringValue(argument);
                    writer.WriteEndArray();

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            File.WriteAllBytes(path, buffer.ToArray());

            if (_verbose)
            {
                lock (_out) _out.WriteLine($"compile_commands.json: {jobs.Count} 条 → {path}");
            }
        }
        catch (Exception ex)
        {
            lock (_out) _out.WriteLine($"      警告  compile_commands.json 写入失败: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ 编译
    private sealed class CompileJob
    {
        public required TargetModel Target { get; init; }
        public required string Source { get; init; }
        public bool Ok;
        public bool Skipped;

        /// <summary>是否真的尝试过编译。用于区分「执行后失败」与「中止后从未执行」。</summary>
        public bool Executed;
        public string Output = "";
    }

    private void CompileOne(CompileJob job)
    {
        TargetModel target = job.Target;
        string source = job.Source;

        // fail-fast：前面已有失败，本任务不再启动（记为跳过，不算失败）
        if (_abort)
        {
            job.Skipped = true;
            Interlocked.Increment(ref _doneCompiles);
            return;
        }

        job.Executed = true;

        string objectPath = target.ObjPathFor(source);
        string statePath = objectPath + ".hbst";
        string dependencyJson = objectPath + _toolchain.DependencyFileExtension;

        List<string> arguments = _toolchain.CompileArguments(
            target.Project, target, source, objectPath, dependencyJson);
        string commandHash = Incremental.HashCommand(_toolchainTag, arguments);

        string? reason = Incremental.CompileReason(objectPath, statePath, source, commandHash);

        if (reason is null)
        {
            job.Skipped = true;
            Interlocked.Increment(ref _doneCompiles);

            if (_verbose)
            {
                lock (_out) _out.WriteLine($"      skip {Path.GetFileName(source),-18} 最新");
            }

            return;
        }

        string? directory = Path.GetDirectoryName(objectPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        int active = Interlocked.Increment(ref _activeCompiles);
        UpdatePeak(active);

        try
        {
            ProcResult run = Proc.Run(_toolchain.CompilerPath, arguments, _environment, target.Project.Root);
            job.Output = run.Output;
            WriteLog(target, "compile", arguments, run);

            bool ok = run.ExitCode == 0 && File.Exists(objectPath);
            job.Ok = ok;

            // fail-fast：默认一有编译失败就停掉未启动的任务；--keep-going 则继续
            if (!ok && !_keepGoing) _abort = true;

            if (ok)
            {
                List<string> dependencies = _toolchain.ParseDependencies(dependencyJson);
                Incremental.WriteState(statePath, commandHash, dependencies);

                if (_verbose)
                {
                    lock (_out)
                    {
                        _out.WriteLine(
                            $"      ok   {Path.GetFileName(source),-18} {run.Seconds,5:F2}s  " +
                            $"[{reason}] {dependencies.Count} 依赖 [并发 {active}]");
                    }
                }
            }
            else if (_verbose)
            {
                lock (_out) _out.WriteLine($"      FAIL {Path.GetFileName(source),-18} [{reason}]");
            }
        }
        finally
        {
            Interlocked.Decrement(ref _activeCompiles);
            Interlocked.Increment(ref _doneCompiles);
        }
    }

    // ------------------------------------------------------------------ 日志
    /// <summary>把一次编译/链接/action 的完整输出追加到 build/&lt;config&gt;/&lt;arch&gt;/logs/&lt;target&gt;.log。</summary>
    private void WriteLog(TargetModel target, string kind, IReadOnlyList<string> arguments, ProcResult run)
    {
        try
        {
            string directory = target.Project.LogDir;
            Directory.CreateDirectory(directory);

            string path = Path.Combine(directory, target.Name + ".log");

            var builder = new StringBuilder();
            builder.Append("==== ").Append(kind)
                   .Append(" (exit=").Append(run.ExitCode).Append(") ")
                   .Append(DateTime.Now.ToString("HH:mm:ss")).Append('\n');
            builder.Append("cmd: ").Append(string.Join(" ", arguments)).Append('\n');
            builder.Append(run.Output).Append('\n');

            lock (_logGate)
            {
                File.AppendAllText(path, builder.ToString(), new UTF8Encoding(false));
            }
        }
        catch (Exception)
        {
            // 日志写不进去不应该让构建失败
        }
    }

    /// <summary>记录编译并发峰值，用于验证「并发严格不超过 thread」。</summary>
    private void UpdatePeak(int value)
    {
        int current = Volatile.Read(ref _peakCompiles);

        while (value > current)
        {
            int observed = Interlocked.CompareExchange(ref _peakCompiles, value, current);
            if (observed == current) return;
            current = observed;
        }
    }

    // ------------------------------------------------------------------ action
    /// <summary>执行 action 规则产生的 custom 节点（SPEC §3.12）。</summary>
    private LinkOutcome RunAction(TargetModel target)
    {
        var outcome = new LinkOutcome();

        string statePath = Path.Combine(target.ObjDir, "_action.hbst");
        var hashInputs = new List<string>(target.ActionCommand);
        hashInputs.AddRange(target.ActionOutputs);
        string commandHash = Incremental.HashCommand(_toolchainTag, hashInputs);

        string? reason = ActionReason(target, statePath, commandHash);

        if (reason is null)
        {
            outcome.Ok = true;
            outcome.Action = "no-op";
            return outcome;
        }

        string? directory = Path.GetDirectoryName(target.Output);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        string executable = Substitute(target.ActionCommand[0], target);
        var arguments = new List<string>();

        for (int i = 1; i < target.ActionCommand.Count; i++)
            arguments.Add(Substitute(target.ActionCommand[i], target));

        ProcResult run = Proc.Run(executable, arguments, _environment, target.Project.Root);
        outcome.Seconds = run.Seconds;
        outcome.Action = reason;
        WriteLog(target, "action", arguments, run);

        bool produced = run.ExitCode == 0;
        foreach (string output in target.ActionOutputs)
            if (!File.Exists(output)) produced = false;

        if (!produced)
        {
            outcome.Ok = false;
            outcome.Errors.Add("命令: " + executable + " " + string.Join(" ", arguments));
            outcome.Errors.Add("退出码: " + run.ExitCode);

            foreach (string line in run.Output.Replace("\r\n", "\n").Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.Length > 0) outcome.Errors.Add("  | " + trimmed);
            }

            return outcome;
        }

        Incremental.WriteState(statePath, commandHash, target.ActionOutputs);
        outcome.Ok = true;
        return outcome;
    }

    private static string Substitute(string text, TargetModel target)
    {
        string result = text.Replace("{out}", target.Output);

        if (target.Sources.Count > 0)
            result = result.Replace("{in}", target.Sources[0]);

        return result;
    }

    private static string? ActionReason(TargetModel target, string statePath, string commandHash)
    {
        foreach (string output in target.ActionOutputs)
            if (!File.Exists(output)) return "输出缺失: " + Path.GetFileName(output);

        (string? hash, _) = Incremental.ReadState(statePath);
        if (hash is null) return "状态文件缺失";
        if (!string.Equals(hash, commandHash, StringComparison.OrdinalIgnoreCase)) return "命令已变";

        long oldest = long.MaxValue;
        foreach (string output in target.ActionOutputs)
            oldest = Math.Min(oldest, File.GetLastWriteTimeUtc(output).Ticks);

        foreach (string input in target.Sources)
        {
            if (!File.Exists(input)) return "输入缺失: " + Path.GetFileName(input);
            if (File.GetLastWriteTimeUtc(input).Ticks > oldest) return "输入已更新: " + Path.GetFileName(input);
        }

        return null;
    }

    // ------------------------------------------------------------------ 链接
    private sealed class LinkOutcome
    {
        public bool Ok;
        public string Action = "";
        public double Seconds;
        public List<string> Errors = new();
    }

    private LinkOutcome LinkTarget(TargetModel target, BuildPlan plan, int compiledFiles)
    {
        var outcome = new LinkOutcome();

        var objects = new List<string>();
        foreach (string source in target.Sources) objects.Add(target.ObjPathFor(source));

        List<string> arguments;
        string executable;

        if (target.IsStatic)
        {
            arguments = _toolchain.ArchiveArguments(target, objects);
            executable = _toolchain.ArchiverPath;
        }
        else
        {
            var dependencyTargets = new List<TargetModel>();
            foreach (string dependency in target.Depends)
            {
                if (plan.ByName.TryGetValue(dependency, out TargetModel? dependencyTarget))
                    dependencyTargets.Add(dependencyTarget);
            }

            arguments = _toolchain.LinkArguments(target.Project, target, objects, dependencyTargets);
            executable = _toolchain.CompilerPath;
        }

        string statePath = Path.Combine(target.ObjDir, "_link.hbst");
        string commandHash = Incremental.HashCommand(_toolchainTag, arguments);

        var inputs = new List<string>(objects);

        // 只把真实文件当链接输入；纯库名（psapi.lib）由链接器在 LIB 路径里搜
        foreach (string lib in target.LinkLibs)
            if (File.Exists(lib)) inputs.Add(lib);

        string? reason = Incremental.LinkReason(target.Output, statePath, inputs, commandHash);

        if (reason is null && compiledFiles > 0) reason = "源文件重编";

        if (reason is null)
        {
            outcome.Ok = true;
            outcome.Action = "no-op";
            return outcome;
        }

        string? directoryPath = Path.GetDirectoryName(target.Output);
        if (!string.IsNullOrEmpty(directoryPath)) Directory.CreateDirectory(directoryPath);

        ProcResult run = Proc.Run(executable, arguments, _environment, target.Project.Root);
        outcome.Seconds = run.Seconds;
        outcome.Action = reason;
        WriteLog(target, "link", arguments, run);

        bool produced = File.Exists(target.Output) &&
                        (!target.IsDll || !_toolchain.ExpectImportLibrary || File.Exists(target.ImportLib));

        if (run.ExitCode != 0 || !produced)
        {
            outcome.Ok = false;
            outcome.Errors.Add("命令: " + executable + " " + string.Join(" ", arguments));
            outcome.Errors.Add("退出码: " + run.ExitCode);

            foreach (string line in run.Output.Replace("\r\n", "\n").Split('\n'))
            {
                string trimmed = line.Trim();
                if (trimmed.Length > 0) outcome.Errors.Add("  | " + trimmed);
            }

            return outcome;
        }

        Incremental.WriteState(statePath, commandHash, inputs);
        outcome.Ok = true;
        return outcome;
    }

    // -------------------------------------------------------------- 附属文件部署
    /// <summary>把 target 的 deploy 列表复制到产物目录（如 plugin.ini），幂等。</summary>
    private static int DeployExtras(TargetModel target)
    {
        if (target.Deploy.Count == 0) return 0;

        string? outputDirectory = Path.GetDirectoryName(target.Output);
        if (string.IsNullOrEmpty(outputDirectory)) return 0;

        int deployed = 0;

        foreach (string file in target.Deploy)
        {
            if (!File.Exists(file)) continue;

            string destination = Path.Combine(outputDirectory, Path.GetFileName(file));
            bool stale = !File.Exists(destination) ||
                         File.GetLastWriteTimeUtc(destination) < File.GetLastWriteTimeUtc(file);

            if (!stale) continue;

            File.Copy(file, destination, overwrite: true);
            deployed++;
        }

        return deployed;
    }

    // -------------------------------------------------------------- 依赖部署
    /// <summary>把 depends 里 dll target 的产物复制到本产物目录，供运行时加载（SPEC §3.13）。</summary>
    private static int DeployDependencies(TargetModel target, BuildPlan plan)
    {
        string? outputDirectory = Path.GetDirectoryName(target.Output);
        if (string.IsNullOrEmpty(outputDirectory)) return 0;

        int deployed = 0;

        foreach (string dependency in target.Depends)
        {
            if (!plan.ByName.TryGetValue(dependency, out TargetModel? dependencyTarget)) continue;
            if (!dependencyTarget.IsDll) continue;
            if (!File.Exists(dependencyTarget.Output)) continue;

            string destination = Path.Combine(outputDirectory, Path.GetFileName(dependencyTarget.Output));
            if (string.Equals(destination, dependencyTarget.Output, StringComparison.OrdinalIgnoreCase))
                continue;

            bool stale = !File.Exists(destination) ||
                         File.GetLastWriteTimeUtc(destination) < File.GetLastWriteTimeUtc(dependencyTarget.Output);

            if (!stale) continue;

            File.Copy(dependencyTarget.Output, destination, overwrite: true);
            deployed++;
        }

        return deployed;
    }
}
