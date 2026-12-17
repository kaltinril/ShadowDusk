#nullable enable

using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using Xunit;
using Xunit.v3;

[assembly: ShadowDusk.Slang.Tests.SlangcFirstRun]

namespace ShadowDusk.Slang.Tests;

/// <summary>
/// Runs the restored slangc once, alone, before the first integration test of this assembly
/// starts.
/// </summary>
/// <remarks>
/// <para>A slangc that has never run on the machine does its one-time work on its first run:
/// the operating system loads the 25 MB compiler library for the first time, and slangc compiles
/// its GLSL module and writes <c>slang-glsl-module.bin</c> next to itself (see
/// <c>SlangNativeCache</c>). Under xunit.v3 the assembly opens with as many slangc-launching
/// tests at once as it has worker threads, so on a fresh <c>windows-latest</c> runner three cold
/// slangc runs started in the same instant. All three sat with their source written, under a
/// second of CPU used and nothing read back, until about 59 s (passing by a hair, CI run
/// 50172673418) or past the 60 s <c>SlangcTimeout</c> (SD0645, run 50174482933). Under xunit
/// 2.9.3 the assembly opened with one slangc-launching test (5 of 5 Windows runs checked), and
/// no later run ever stalled. Neither shape reproduces on a desktop.</para>
/// <para>This restores that solitary first run. The tests that launch slangc at the same time are
/// unchanged; what they no longer do is share slangc's first run on the machine: every test waits
/// here until that run has ended. It runs only before an integration test, so the unit lane still
/// starts no process. The run's time, and whether the module cache was already there, go to the
/// diagnostic log (<c>diagnosticMessages</c> in xunit.runner.json), so a CI log says what the
/// first run cost. A host with no bundled slangc does nothing here: the tests that need one say
/// so themselves.</para>
/// </remarks>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class SlangcFirstRunAttribute : BeforeAfterTestAttribute
{
    /// <summary>Generous on purpose: this is the run that pays the machine's first-use cost.</summary>
    private static readonly TimeSpan FirstRunTimeout = TimeSpan.FromMinutes(3);

    private const string Source = "float4 PSMain(float4 color : COLOR0) : SV_Target { return color; }";

    private static readonly Lazy<string> FirstRun = new(Run, LazyThreadSafetyMode.ExecutionAndPublication);

    private static int _reported;

    public override void Before(MethodInfo methodUnderTest, IXunitTest test)
    {
        if (!test.Traits.TryGetValue("Category", out var categories) || !categories.Contains("Integration"))
            return;

        string outcome = FirstRun.Value;
        if (Interlocked.Exchange(ref _reported, 1) == 0)
            TestContext.Current.SendDiagnosticMessage("[slangc first run] {0}", outcome);
    }

    private static string Run()
    {
        if (SlangToolPath.Resolve() is not { } packaged)
            return "no bundled slangc on this host; nothing to run first";

        string slangc = SlangNativeCache.EnsureRunnableSlangc(packaged);
        string directory = Path.GetDirectoryName(slangc)!;
        bool cached = File.Exists(Path.Combine(directory, "slang-glsl-module.bin"));
        string[] arguments = ["-lang", "slang", "-target", "hlsl", "-entry", "PSMain", "-stage", "fragment", "--", "-"];

        var clock = Stopwatch.StartNew();
        var samples = new StringBuilder();
        using var done = new ManualResetEventSlim();
        var sampler = new Thread(() => SampleWhileSlow(clock, done, samples)) { IsBackground = true, Name = "slangc first-run sampler" };
        sampler.Start();
        try
        {
            (int exitCode, _, string stderr) = SlangCompiler.RunSlangc(
                slangc, directory, Source, arguments, FirstRunTimeout, CancellationToken.None);
            done.Set();
            sampler.Join();
            return string.Format(
                CultureInfo.InvariantCulture,
                "took {0:0.00} s (exit {1}; module cache {2} before it){3}{4}",
                clock.Elapsed.TotalSeconds,
                exitCode,
                cached ? "present" : "absent",
                exitCode == 0 ? "" : ": " + stderr.Trim(),
                samples);
        }
        catch (TimeoutException ex)
        {
            done.Set();
            sampler.Join();
            // Not a failure by itself: every test that runs slangc still checks its own run.
            return string.Format(
                CultureInfo.InvariantCulture,
                "did not finish in {0:0} s: {1}{2}", FirstRunTimeout.TotalSeconds, ex.Message, samples);
        }
    }

    /// <summary>
    /// While a first run is still going after 5 s, every 5 s: the machine's top CPU users over
    /// the interval, and slangc's threads and whether its compiler library is loaded yet. A slow
    /// first run then says whether slangc was starved, waiting, or still loading.
    /// </summary>
    private static void SampleWhileSlow(Stopwatch clock, ManualResetEventSlim done, StringBuilder samples)
    {
        Dictionary<int, (string Name, TimeSpan Cpu)> previous = CpuByProcess();
        while (!done.Wait(TimeSpan.FromSeconds(5)))
        {
            Dictionary<int, (string Name, TimeSpan Cpu)> now = CpuByProcess();
            var busiest = now
                .Where(p => previous.ContainsKey(p.Key))
                .Select(p => (p.Value.Name, Pid: p.Key, Seconds: (p.Value.Cpu - previous[p.Key].Cpu).TotalSeconds))
                .OrderByDescending(p => p.Seconds)
                .Take(6)
                .Select(p => string.Format(CultureInfo.InvariantCulture, "{0}({1}) {2:0.0}s", p.Name, p.Pid, p.Seconds));
            samples.AppendLine().Append(string.Format(
                CultureInfo.InvariantCulture,
                "  at {0:0} s: {1} logical cores; CPU since the last sample: {2}",
                clock.Elapsed.TotalSeconds, Environment.ProcessorCount, string.Join(", ", busiest)));
            foreach (Process child in Process.GetProcessesByName("slangc"))
            {
                using (child)
                    samples.AppendLine().Append("    ").Append(DescribeSlangc(child));
            }
            foreach (Process host in Process.GetProcesses().Where(p => p.ProcessName.StartsWith("ShadowDusk.", StringComparison.Ordinal) || p.ProcessName == "testhost"))
            {
                using (host)
                    samples.AppendLine().Append("    ").Append(DescribeScheduling(host));
            }
            previous = now;
        }
    }

    private static Dictionary<int, (string Name, TimeSpan Cpu)> CpuByProcess()
    {
        var result = new Dictionary<int, (string, TimeSpan)>();
        foreach (Process process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    result[process.Id] = (process.ProcessName, process.TotalProcessorTime);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // Exited, or not ours to read.
                }
            }
        }
        return result;
    }

    /// <summary>A process's priority class and base priority, and how many of its threads are
    /// runnable, at which priorities: says whether slangc lost the CPU to load or to priority.</summary>
    private static string DescribeScheduling(Process process)
    {
        try
        {
            ProcessThread[] threads = process.Threads.Cast<ProcessThread>().ToArray();
            var runnable = threads.Where(t => t.ThreadState is System.Diagnostics.ThreadState.Running or System.Diagnostics.ThreadState.Ready).ToArray();
            return string.Format(
                CultureInfo.InvariantCulture,
                "{0}({1}) class {2}, base {3}, {4} threads, {5} running or ready at priorities [{6}]",
                process.ProcessName, process.Id, process.PriorityClass, process.BasePriority, threads.Length, runnable.Length,
                string.Join(",", runnable.Select(t => t.CurrentPriority)));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return $"{process.ProcessName}({process.Id}): unreadable ({ex.Message})";
        }
    }

    private static string DescribeSlangc(Process slangc)
    {
        try
        {
            string threads = string.Join(", ", slangc.Threads.Cast<ProcessThread>().Select(t =>
                (t.ThreadState == System.Diagnostics.ThreadState.Wait ? $"{t.Id}:Wait/{t.WaitReason}" : $"{t.Id}:{t.ThreadState}")
                + $"@{t.CurrentPriority}/{t.BasePriority}"));
            bool library = slangc.Modules.Cast<ProcessModule>().Any(m =>
                m.ModuleName.StartsWith("slang-compiler", StringComparison.OrdinalIgnoreCase) || m.ModuleName.StartsWith("libslang-compiler", StringComparison.Ordinal));
            return string.Format(
                CultureInfo.InvariantCulture,
                "slangc({0}) class {5}, up {1:0.0} s, CPU {2:0.00} s, compiler library loaded: {3}, threads (current/base priority): {4}",
                slangc.Id, (DateTime.Now - slangc.StartTime).TotalSeconds, slangc.TotalProcessorTime.TotalSeconds, library, threads, slangc.PriorityClass);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return $"slangc({slangc.Id}): unreadable ({ex.Message})";
        }
    }
}
