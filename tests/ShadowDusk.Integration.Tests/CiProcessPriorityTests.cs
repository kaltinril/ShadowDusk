#nullable enable

using System.Diagnostics;
using Shouldly;
using Xunit;

namespace ShadowDusk.Integration.Tests;

/// <summary>
/// On a Windows CI runner every test process must run at Normal priority (PR #539). GitHub's
/// Windows runner starts the whole job at BelowNormal, and MSBuild raises only its WORKER nodes to
/// Normal, so `dotnet test` on the solution used to run one test host at BelowNormal beside the
/// others at Normal. Windows schedules strictly by priority: while ShadowDusk.Integration.Tests kept
/// the four cores busy, the BelowNormal host and every child it started (slangc, the probes) got no
/// CPU for a minute at a time, and slangc hit its 60 s timeout (SD0645). The workflows' first
/// Windows step raises Runner.Worker to Normal; this fails if that step goes missing or stops
/// working. Linked into ShadowDusk.Slang.Tests too: the two assemblies run side by side in the
/// integration step, and either can be the one MSBuild runs in-process.
/// </summary>
[Trait("Category", "Integration")]
public sealed class CiProcessPriorityTests
{
    [Fact]
    public void OnAWindowsCiRunner_TheTestProcessRunsAtNormalPriority()
    {
        Assert.SkipUnless(
            OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("CI") == "true",
            "only a Windows CI runner starts the job below Normal priority");

        using Process self = Process.GetCurrentProcess();
        self.PriorityClass.ShouldBe(ProcessPriorityClass.Normal,
            "the job's processes must run at Normal priority on Windows CI, or a test host at BelowNormal starves beside "
            + "one MSBuild raised to Normal (see the 'Run the rest of the job at Normal priority' step in ci.yml and release.yml)");
    }
}
