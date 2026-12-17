#nullable enable

using System.Diagnostics;
using System.Globalization;
using System.Reflection;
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
        try
        {
            (int exitCode, _, string stderr) = SlangCompiler.RunSlangc(
                slangc, directory, Source, arguments, FirstRunTimeout, CancellationToken.None);
            return string.Format(
                CultureInfo.InvariantCulture,
                "took {0:0.00} s (exit {1}; module cache {2} before it){3}",
                clock.Elapsed.TotalSeconds,
                exitCode,
                cached ? "present" : "absent",
                exitCode == 0 ? "" : ": " + stderr.Trim());
        }
        catch (TimeoutException ex)
        {
            // Not a failure by itself: every test that runs slangc still checks its own run.
            return string.Format(
                CultureInfo.InvariantCulture,
                "did not finish in {0:0} s: {1}", FirstRunTimeout.TotalSeconds, ex.Message);
        }
    }
}
