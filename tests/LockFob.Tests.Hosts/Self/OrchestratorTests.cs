// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using LockFob.HostScenarios;
using LockFob.Tests.Hosts.Launchers;

namespace LockFob.Tests.Hosts.Self;

/// <summary>Orchestrator self-tests. They need no manifest: the Console host is taken from artifacts or built on demand.</summary>
public sealed class OrchestratorTests(ConsoleHostFixture console) : IClassFixture<ConsoleHostFixture>
{
    private const string FastScenario = "AsyncLock.TryLockWhileHeld";

    private static HostEntry ConsoleDefault => HostCatalog.Find("Console", "default");

    private static ManifestFile ManifestWith(params ManifestHost[] hosts) => new(1, "local-test", hosts);

    private ProcessLauncher Launcher(TimeSpan? timeout = null, string? diag = null, string? filter = null)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (diag is not null)
            env["LOCKFOB_HOST_DIAG"] = diag;
        if (filter is not null)
            env["LOCKFOB_HOST_FILTER"] = filter;
        return new ProcessLauncher(console.RepoRoot, timeout, env);
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using Process p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    [Fact]
    public void NoManifest_AllRowsSkipWithBuildHint()
    {
        Assert.NotEmpty(HostCatalog.All);
        foreach (HostEntry entry in HostCatalog.All)
        {
            RowDecision d = HostDecision.Decide(entry, manifest: null);
            Assert.Equal(RowAction.Skip, d.Action);
            Assert.Equal("host apps not built; run build/test-hosts.ps1", d.Message);
        }
    }

    [Fact]
    public void ExpectedButNotBuilt_Fails()
    {
        RowDecision d = HostDecision.Decide(ConsoleDefault, ManifestWith(new ManifestHost("Aot", "default", "built", "x", null)));
        Assert.Equal(RowAction.Fail, d.Action);
        Assert.StartsWith("Console/default expected on this machine but not built (", d.Message);
        Assert.Contains("build/test-hosts.ps1", d.Message);
    }

    [Fact]
    public void FailedBuild_FailsWithReason()
    {
        RowDecision d = HostDecision.Decide(ConsoleDefault, ManifestWith(new ManifestHost("Console", "default", "failed", null, "dotnet publish exited with code 1")));
        Assert.Equal(RowAction.Fail, d.Action);
        Assert.Equal("Console/default expected on this machine but not built (dotnet publish exited with code 1); run build/test-hosts.ps1", d.Message);
    }

    [Fact]
    public void AllowListedSkip_SkipsWithReason()
    {
        RowDecision d = HostDecision.Decide(ConsoleDefault, ManifestWith(new ManifestHost("Console", "default", "skipped", null, "no runtime here")));
        Assert.Equal(RowAction.Skip, d.Action);
        Assert.Equal("no runtime here", d.Message);
    }

    [Fact]
    public void OtherOsEntry_SkipsWithOsName()
    {
        OSPlatform other = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? OSPlatform.OSX : OSPlatform.Windows;
        HostEntry entry = ConsoleDefault with { Platforms = [other] };
        RowDecision d = HostDecision.Decide(entry, ManifestWith());
        Assert.Equal(RowAction.Skip, d.Action);
        Assert.Equal("Console/default runs only on " + (other == OSPlatform.Windows ? "Windows" : "macOS"), d.Message);
    }

    [Fact]
    public void BuiltEntry_Runs()
    {
        var built = new ManifestHost("Console", "default", "built", "artifacts/hosts/Console/default/LockFob.Host.Console.dll", null);
        RowDecision d = HostDecision.Decide(ConsoleDefault, ManifestWith(built));
        Assert.Equal(RowAction.Run, d.Action);
        Assert.Same(built, d.Built);
    }

    [Fact]
    public void ManifestParse_ReadsSchema1()
    {
        ManifestFile m = Manifest.Parse("""
            { "schema": 1, "environment": "local-windows",
              "hosts": [ { "host": "Console", "variant": "default", "status": "built", "path": "a/b.dll", "reason": null } ] }
            """);
        Assert.Equal("local-windows", m.Environment);
        ManifestHost h = Assert.Single(m.Hosts);
        Assert.Equal(("Console", "default", "built", "a/b.dll", (string?)null), (h.Host, h.Variant, h.Status, h.Path, h.Reason));
        Assert.Throws<InvalidDataException>(() => Manifest.Parse("""{ "schema": 2, "environment": "x", "hosts": [] }"""));
    }

    [Fact]
    public void UnimplementedLauncher_FailsClearly()
    {
        HostEntry entry = ConsoleDefault with { Launcher = LauncherKind.MacApp };
        NotSupportedException ex = Assert.Throws<NotSupportedException>(() => HostRunCache.CreateLauncher(entry, console.RepoRoot));
        Assert.Contains("Console/default", ex.Message);
        Assert.Contains("MacApp", ex.Message);
    }

    [Fact]
    public async Task NoBrowser_FailsWithMessage()
    {
        HostEntry entry = HostCatalog.Find("BlazorWasm", "default");
        string site = Path.Combine(Path.GetTempPath(), "lockfob-no-browser-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(site);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(site, "index.html"), "<!DOCTYPE html>", TestContext.Current.CancellationToken);
            var launcher = new BrowserLauncher(console.RepoRoot, browsers: []);
            HostRun run = await launcher.RunAsync(entry, new ManifestHost("BlazorWasm", "default", "built", site, null),
                TestContext.Current.CancellationToken);
            Assert.Null(run.Report);
            Assert.Equal("BlazorWasm/default: no supported browser found (Edge, Chrome, Firefox)", run.Failure);
            Assert.Null(launcher.LastProcessId);
            Assert.Contains(run.Failure, Expectations.Verify(entry, run));
        }
        finally
        {
            Directory.Delete(site, recursive: true);
        }
    }

    [Fact]
    public async Task SilentPage_BrowserIsKilledAndFails()
    {
        if (BrowserLauncher.Find(BrowserLauncher.DefaultBrowsers()) is null)
            Assert.Skip(BrowserLauncher.NoBrowserMessage);
        HostEntry entry = HostCatalog.Find("BlazorWasm", "default");
        string site = Path.Combine(Path.GetTempPath(), "lockfob-silent-page-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(site);
        try
        {
            // A page that never posts its report.
            await File.WriteAllTextAsync(Path.Combine(site, "index.html"), "<!DOCTYPE html><p>silent</p>", TestContext.Current.CancellationToken);
            var launcher = new BrowserLauncher(console.RepoRoot, TimeSpan.FromSeconds(10));
            HostRun run = await launcher.RunAsync(entry, new ManifestHost("BlazorWasm", "default", "built", site, null),
                TestContext.Current.CancellationToken);
            Assert.Null(run.Report);
            Assert.NotNull(run.Failure);
            Assert.StartsWith("BlazorWasm/default timed out after 10 s", run.Failure);
            Assert.NotNull(launcher.LastProcessId);
            Assert.False(IsAlive(launcher.LastProcessId.Value), "browser still alive after the timeout");
        }
        finally
        {
            Directory.Delete(site, recursive: true);
        }
    }

    [Fact]
    public async Task HangingHost_IsKilledAndFails()
    {
        ProcessLauncher launcher = Launcher(TimeSpan.FromSeconds(5), diag: "hang");
        HostRun run = await launcher.RunAsync(ConsoleDefault, console.Built, TestContext.Current.CancellationToken);
        Assert.NotNull(run.Failure);
        Assert.StartsWith("Console/default timed out", run.Failure);
        Assert.Null(run.Report);
        Assert.NotNull(launcher.LastProcessId);
        Assert.False(IsAlive(launcher.LastProcessId.Value), "host process still alive after timeout");
    }

    [Fact]
    public async Task ServerExitsBeforeReady_FailsWithExitCodeAndTail()
    {
        // The Console host is no server: without LOCKFOB_HOST_RESULTS it prints its usage and exits with code 2.
        HostEntry entry = HostCatalog.Find("AspNetCore", "default");
        HostRun run = await new ServerLauncher(console.RepoRoot).RunAsync(entry, console.Built, TestContext.Current.CancellationToken);
        Assert.Null(run.Report);
        Assert.Equal(2, run.ExitCode);
        Assert.NotNull(run.Failure);
        Assert.StartsWith("AspNetCore/default exited with code 2 before it became ready", run.Failure);
        Assert.Contains("retried once on a new port", run.Failure, StringComparison.Ordinal);
        Assert.Contains("Usage", run.Failure, StringComparison.Ordinal);
        Assert.Contains(run.Failure, Expectations.Verify(entry, run));
    }

    [Fact]
    public async Task ServerNeverReady_IsKilledAndFails()
    {
        HostEntry entry = HostCatalog.Find("AspNetCore", "default");
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["LOCKFOB_HOST_RESULTS"] = Path.Combine(Path.GetTempPath(), $"lockfob-never-ready-{Guid.NewGuid():N}.json"),
            ["LOCKFOB_HOST_DIAG"] = "hang",
        };
        var launcher = new ServerLauncher(console.RepoRoot, readyTimeout: TimeSpan.FromSeconds(3), extraEnvironment: env);
        HostRun run = await launcher.RunAsync(entry, console.Built, TestContext.Current.CancellationToken);
        Assert.Null(run.Report);
        Assert.NotNull(run.Failure);
        Assert.StartsWith("AspNetCore/default did not become ready within 3 s", run.Failure);
        Assert.NotNull(launcher.LastProcessId);
        Assert.False(IsAlive(launcher.LastProcessId.Value), "server process still alive after the ready timeout");
    }

    [Fact]
    public async Task CrashingHost_FailsWithOutputTail()
    {
        HostRun run = await Launcher(diag: "crash", filter: FastScenario).RunAsync(ConsoleDefault, console.Built, TestContext.Current.CancellationToken);
        Assert.NotEqual(0, run.ExitCode);
        Assert.NotNull(run.Failure);
        Assert.Contains(run.ExitCode.ToString(CultureInfo.InvariantCulture), run.Failure);
        Assert.False(string.IsNullOrWhiteSpace(run.OutputTail));
        Assert.Contains(run.OutputTail, run.Failure);
        Assert.Contains(run.Failure, Expectations.Verify(ConsoleDefault, run));
    }

    [Fact]
    public async Task MissingScenario_Fails()
    {
        HostRun run = await Launcher(diag: "drop:AsyncLock.Contention", filter: "AsyncLock.Contention;" + FastScenario)
            .RunAsync(ConsoleDefault, console.Built, TestContext.Current.CancellationToken);
        Assert.Null(run.Failure);
        IReadOnlyList<string> problems = Expectations.Verify(ConsoleDefault, run);
        Assert.Contains(problems, p => p.Contains("missing scenario AsyncLock.Contention", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WrongContextType_Fails()
    {
        HostRun run = await Launcher(filter: FastScenario).RunAsync(ConsoleDefault, console.Built, TestContext.Current.CancellationToken);
        Assert.Null(run.Failure);
        HostEntry expectsUi = ConsoleDefault with { ExpectedContextType = "X.Y" };
        IReadOnlyList<string> problems = Expectations.Verify(expectsUi, run);
        Assert.Contains(problems, p => p.Contains("contextType", StringComparison.Ordinal) && p.Contains("X.Y", StringComparison.Ordinal) && p.Contains("null", StringComparison.Ordinal));
    }

    [Fact]
    public void WrongContextType_NamesBothTypes()
    {
        var report = new HostReport { Host = "Console", Variant = "default", ContextType = "A.B" };
        foreach (string name in ConsoleDefault.Scenarios)
            report.Scenarios.Add(new ScenarioResult { Name = name, Status = ScenarioStatus.Passed });
        IReadOnlyList<string> problems = Expectations.Verify(ConsoleDefault with { ExpectedContextType = "X.Y" }, new HostRun(report, 0, "", null));
        string p = Assert.Single(problems);
        Assert.Contains("A.B", p);
        Assert.Contains("X.Y", p);
    }

    [Fact]
    public void ExitCodeMismatch_And_UnexpectedScenario_AreProblems()
    {
        var report = new HostReport { Host = "Console", Variant = "default" };
        foreach (string name in ConsoleDefault.Scenarios)
            report.Scenarios.Add(new ScenarioResult { Name = name, Status = ScenarioStatus.Passed });
        report.Scenarios.Add(new ScenarioResult { Name = "Extra.One", Status = ScenarioStatus.Passed });
        IReadOnlyList<string> problems = Expectations.Verify(ConsoleDefault, new HostRun(report, 3, "tail", null));
        Assert.Contains(problems, p => p.Contains("exit code 3", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("unexpected scenario Extra.One", StringComparison.Ordinal));
    }

    [Fact]
    public void DuplicateScenario_IsProblem()
    {
        var report = new HostReport { Host = "Console", Variant = "default" };
        foreach (string name in ConsoleDefault.Scenarios)
            report.Scenarios.Add(new ScenarioResult { Name = name, Status = ScenarioStatus.Passed });
        report.Scenarios.Add(new ScenarioResult { Name = FastScenario, Status = ScenarioStatus.Passed });
        string p = Assert.Single(Expectations.Verify(ConsoleDefault, new HostRun(report, 0, "", null)));
        Assert.Equal("Console/default duplicate scenario " + FastScenario, p);
    }

    [Fact]
    public async Task ConsoleDefault_FullRun_HasNoProblems()
    {
        HostRun run = await Launcher().RunAsync(ConsoleDefault, console.Built, TestContext.Current.CancellationToken);
        Assert.Empty(Expectations.Verify(ConsoleDefault, run));
        Assert.All(run.Report!.Scenarios, s => Assert.Equal(ScenarioStatus.Passed, s.Status));
    }

    [Fact]
    public async Task ServerGcVariant_GetsServerGc()
    {
        // The Console host reports a harness error for servergc when server GC is off, so a clean report proves DOTNET_gcServer=1 was applied.
        HostEntry entry = HostCatalog.Find("Console", "servergc");
        HostRun run = await Launcher(filter: FastScenario).RunAsync(entry, console.Built, TestContext.Current.CancellationToken);
        Assert.Null(run.Failure);
        Assert.Null(run.Report!.HarnessError);
        Assert.Equal("servergc", run.Report.Variant);
    }

    [Fact]
    public async Task UnknownVariant_IsHarnessError()
    {
        HostEntry entry = ConsoleDefault with { Variant = "bogus" };
        HostRun run = await Launcher(filter: FastScenario).RunAsync(entry, console.Built, TestContext.Current.CancellationToken);
        Assert.Equal(2, run.ExitCode);
        Assert.NotNull(run.Report?.HarnessError);
        Assert.Contains(Expectations.Verify(entry, run), p => p.Contains("harness error", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnknownDiag_IsHarnessError()
    {
        HostRun run = await Launcher(diag: "explode", filter: FastScenario).RunAsync(ConsoleDefault, console.Built, TestContext.Current.CancellationToken);
        Assert.Equal(2, run.ExitCode);
        Assert.Contains("explode", run.Report?.HarnessError, StringComparison.Ordinal);
    }
}
