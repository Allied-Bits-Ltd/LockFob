// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.HostScenarios;

namespace LockFob.Tests.Hosts.Self;

public class RunnerTests
{
    private static readonly ScenarioEnvironment Env = new(() => { }, isSingleThreaded: false, canBlockThreads: true);

    private sealed class CustomContext : SynchronizationContext { }

    private static Task<HostReport> Run(IReadOnlyList<IScenario> s, IReadOnlyCollection<string>? filter = null, TimeSpan? timeout = null) =>
        ScenarioRunner.RunAsync("Test", "default", Env, s, filter, timeout);

    [Fact]
    public async Task PassingScenario_IsPassed()
    {
        HostReport r = await Run([new Scenario("A", async (_, _) => await Task.Yield())]);
        Assert.Equal(ScenarioStatus.Passed, Assert.Single(r.Scenarios).Status);
        Assert.Equal(0, r.ExitCode);
    }

    [Fact]
    public async Task CheckFailure_IsFailedWithMessage()
    {
        HostReport r = await Run([new Scenario("A", (_, _) => { Check.True(false, "x held"); return Task.CompletedTask; })]);
        ScenarioResult s = Assert.Single(r.Scenarios);
        Assert.Equal(ScenarioStatus.Failed, s.Status);
        Assert.Equal("x held", s.Message);
        Assert.Equal(1, r.ExitCode);
    }

    [Fact]
    public async Task OtherException_IsFailedWithTypeName()
    {
        HostReport r = await Run([new Scenario("A", (_, _) => throw new InvalidOperationException("boom"))]);
        ScenarioResult s = Assert.Single(r.Scenarios);
        Assert.Equal(ScenarioStatus.Failed, s.Status);
        Assert.Equal("InvalidOperationException: boom", s.Message);
    }

    [Fact]
    public async Task HungScenario_TimesOutAndRunnerContinues()
    {
        HostReport r = await Run(
            [new Scenario("Hung", (_, _) => new TaskCompletionSource<bool>().Task),
             new Scenario("Ok", (_, _) => Task.CompletedTask)],
            timeout: TimeSpan.FromMilliseconds(200));
        Assert.Equal([ScenarioStatus.Failed, ScenarioStatus.Passed], r.Scenarios.Select(s => s.Status));
        Assert.StartsWith("timed out", r.Scenarios[0].Message);
    }

    [Fact]
    public async Task SkipWhen_IsSkipped()
    {
        HostReport r = await Run([new Scenario("A", (_, _) => Task.CompletedTask, _ => "needs threads")]);
        ScenarioResult s = Assert.Single(r.Scenarios);
        Assert.Equal(ScenarioStatus.Skipped, s.Status);
        Assert.Equal("needs threads", s.Message);
        Assert.Equal(0, r.ExitCode);
    }

    [Fact]
    public async Task ThrowingSkipWhen_IsFailed()
    {
        HostReport r = await Run(
            [new Scenario("A", (_, _) => Task.CompletedTask, _ => throw new InvalidOperationException("bad skip")),
             new Scenario("B", (_, _) => Task.CompletedTask)]);
        Assert.Equal([ScenarioStatus.Failed, ScenarioStatus.Passed], r.Scenarios.Select(s => s.Status));
        Assert.Equal("InvalidOperationException: bad skip", r.Scenarios[0].Message);
    }

    [Fact]
    public async Task Filter_RunsOnlyNamed()
    {
        HostReport r = await Run(
            [new Scenario("A", (_, _) => Task.CompletedTask), new Scenario("B", (_, _) => Task.CompletedTask)],
            filter: ["B"]);
        Assert.Equal("B", Assert.Single(r.Scenarios).Name);
    }

    [Fact]
    public async Task ContextType_IsCapturedOnEntry()
    {
        SynchronizationContext? old = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new CustomContext());
        try
        {
            HostReport r = await Run([new Scenario("A", (_, _) => Task.CompletedTask)]);
            Assert.Equal(typeof(CustomContext).FullName, r.ContextType);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(old);
        }
    }
}
