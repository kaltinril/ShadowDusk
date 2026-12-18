#nullable enable

using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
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
        AppendDesktopState(samples);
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
            AppendDesktopState(samples);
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

    /// <summary>
    /// Windows only: which process owns the foreground window, and for every test process and
    /// slangc whether it has a window and whether Windows throttles it (EcoQoS, the power
    /// throttling a process without a visible window can get). Under xunit.v3 each test process
    /// runs in its own app host and gets its own console window.
    /// </summary>
    private static void AppendDesktopState(StringBuilder samples)
    {
        if (!OperatingSystem.IsWindows())
            return;
        nint foreground = GetForegroundWindow();
        _ = GetWindowThreadProcessId(foreground, out uint foregroundPid);
        string owner;
        try
        {
            using Process p = Process.GetProcessById((int)foregroundPid);
            owner = $"{p.ProcessName}({foregroundPid})";
        }
        catch (ArgumentException)
        {
            owner = $"pid {foregroundPid}";
        }
        samples.AppendLine().Append("    desktop: foreground window 0x").Append(foreground.ToString("X", CultureInfo.InvariantCulture))
            .Append(" owned by ").Append(owner);
        // Where this process's priority class comes from: every ancestor, with its own class.
        int pid = Environment.ProcessId;
        for (int depth = 0; depth < 8 && pid > 4; depth++)
        {
            try
            {
                using Process ancestor = Process.GetProcessById(pid);
                samples.AppendLine().Append("    ancestor ").Append(depth).Append(": ")
                    .Append(ancestor.ProcessName).Append('(').Append(pid).Append(") class ").Append(ancestor.PriorityClass)
                    .Append(", started ").Append(ancestor.StartTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
                pid = ParentOf(ancestor);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                samples.AppendLine().Append("    ancestor ").Append(depth).Append(": pid ").Append(pid).Append(" unreadable (").Append(ex.Message).Append(')');
                break;
            }
        }
        foreach (Process process in Process.GetProcesses().Where(p =>
                     p.ProcessName.StartsWith("ShadowDusk.", StringComparison.Ordinal) || p.ProcessName is "testhost" or "slangc" or "WindowsTerminal" or "OpenConsole" or "conhost"))
        {
            using (process)
            {
                try
                {
                    samples.AppendLine().Append("    ").Append(string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}({1}): window 0x{2:X} '{3}', power throttling {4}",
                        process.ProcessName, process.Id, process.MainWindowHandle, process.MainWindowTitle, PowerThrottling(process)));
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    samples.AppendLine().Append("    ").Append(process.ProcessName).Append(": unreadable (").Append(ex.Message).Append(')');
                }
            }
        }
    }

    private static string PowerThrottling(Process process)
    {
        var state = new PROCESS_POWER_THROTTLING_STATE { Version = 1 };
        return GetProcessInformation(process.Handle, ProcessPowerThrottling, ref state, Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>())
            ? $"control 0x{state.ControlMask:X} state 0x{state.StateMask:X}"
            : $"unreadable (Win32 error {Marshal.GetLastPInvokeError()})";
    }

    private static int ParentOf(Process process)
    {
        var info = new PROCESS_BASIC_INFORMATION();
        int status = NtQueryInformationProcess(process.Handle, 0, ref info, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _);
        return status == 0 ? (int)info.InheritedFromUniqueProcessId : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public nint ExitStatus;
        public nint PebBaseAddress;
        public nint AffinityMask;
        public nint BasePriority;
        public nint UniqueProcessId;
        public nint InheritedFromUniqueProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint process, int informationClass, ref PROCESS_BASIC_INFORMATION information, int length, out int returnLength);

    private const int ProcessPowerThrottling = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessInformation(nint process, int informationClass, ref PROCESS_POWER_THROTTLING_STATE information, int size);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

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
