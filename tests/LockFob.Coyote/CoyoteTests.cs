// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using Microsoft.Coyote;
using Microsoft.Coyote.SystematicTesting;
using Xunit.Sdk;

namespace LockFob.Coyote;

public sealed class CoyoteTests
{
    private const int Iterations = 100;

    /// <summary>Guard: the Deliberate_Bug test only proves the TEST assembly is controlled. Coyote's rewriter adds an
    /// assembly reference to Microsoft.Coyote to every assembly it rewrites; the unrewritten LockFob.dll has none.</summary>
    [Fact]
    public void LockFob_Assembly_IsRewritten() =>
        Assert.Contains(typeof(AsyncLock).Assembly.GetReferencedAssemblies(), a => a.Name == "Microsoft.Coyote");

    [Fact]
    public void Mutex_ForkJoin_NoOverlap() => Run(Scenarios.MutexForkJoin);

    [Fact]
    public void Keyed_CancelVsGrant_NoLeak() => Run(Scenarios.KeyedCancelVsGrant);

    [Fact]
    public void Timeout_VsGrant_NoLeak() => Run(Scenarios.Timeout_VsGrant);

    /// <summary>Deliberately broken scenario (test double): proves Coyote can find a lost-mutual-exclusion bug.</summary>
    [Fact]
    public void Deliberate_Bug_IsFound()
    {
        var engine = Create(Scenarios.BrokenMutexForkJoin);
        engine.Run();
        Assert.True(engine.TestReport.NumOfFoundBugs > 0, "Coyote did not find the deliberate bug. " + engine.TestReport.GetText(Config));
    }

    private static readonly Configuration Config = Configuration.Create()
            .WithTelemetryEnabled(false)
            .WithTestingIterations(Iterations)
            .WithMaxSchedulingSteps(2000)
            .WithVerbosityEnabled(Environment.GetEnvironmentVariable("COYOTE_VERBOSE") == "1" ? Microsoft.Coyote.Logging.VerbosityLevel.Debug : Microsoft.Coyote.Logging.VerbosityLevel.None)
            .WithRandomGeneratorSeed(12345);

    private static TestingEngine Create(Func<Task> scenario) => TestingEngine.Create(Config, scenario);

    private static void Run(Func<Task> scenario)
    {
        var engine = Create(scenario);
        engine.Run();
        var report = engine.TestReport.GetText(Config);
        Console.WriteLine(report);
        foreach (var u in engine.TestReport.UncontrolledInvocations) Console.WriteLine("UNCONTROLLED: " + u);
        if (engine.TestReport.NumOfFoundBugs > 0)
            throw new XunitException(report + string.Join(Environment.NewLine, engine.TestReport.BugReports));
    }
}
