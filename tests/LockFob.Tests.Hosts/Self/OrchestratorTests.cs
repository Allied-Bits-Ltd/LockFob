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

    /// <summary>The source stamp the manifest rows of these tests were built from (and the sources still hash to).</summary>
    private const string Stamp = "CURRENT";

    private static ManifestFile ManifestWith(params ManifestHost[] hosts) => new(1, "local-test", hosts);

    /// <summary>A report of <paramref name="entry"/> on which every check passes.</summary>
    private static HostReport CleanReport(HostEntry entry)
    {
        var report = new HostReport { Host = entry.Host, Variant = entry.Variant, LibraryTarget = ".NETCoreApp,Version=v10.0" };
        foreach (string name in entry.Scenarios)
            report.Scenarios.Add(new ScenarioResult { Name = name, Status = ScenarioStatus.Passed });
        return report;
    }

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
            RowDecision d = HostDecision.Decide(entry, manifest: null, sourceStamp: "");
            Assert.Equal(RowAction.Skip, d.Action);
            Assert.Equal("host apps not built; run build/test-hosts.ps1", d.Message);
        }
    }

    [Fact]
    public void ExpectedButNotBuilt_Fails()
    {
        RowDecision d = HostDecision.Decide(ConsoleDefault, ManifestWith(new ManifestHost("Aot", "default", "built", "x", null)), Stamp);
        Assert.Equal(RowAction.Fail, d.Action);
        Assert.StartsWith("Console/default expected on this machine but not built (", d.Message);
        Assert.Contains("build/test-hosts.ps1", d.Message);
    }

    [Fact]
    public void FailedBuild_FailsWithReason()
    {
        RowDecision d = HostDecision.Decide(ConsoleDefault, ManifestWith(new ManifestHost("Console", "default", "failed", null, "dotnet publish exited with code 1", Stamp)), Stamp);
        Assert.Equal(RowAction.Fail, d.Action);
        Assert.Equal("Console/default expected on this machine but not built (dotnet publish exited with code 1); run build/test-hosts.ps1", d.Message);
    }

    [Fact]
    public void AllowListedSkip_SkipsWithReason()
    {
        RowDecision d = HostDecision.Decide(ConsoleDefault, ManifestWith(new ManifestHost("Console", "default", "skipped", null, "no runtime here", Stamp)), Stamp);
        Assert.Equal(RowAction.Skip, d.Action);
        Assert.Equal("no runtime here", d.Message);
    }

    [Fact]
    public void OtherOsEntry_SkipsWithOsName()
    {
        OSPlatform other = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? OSPlatform.OSX : OSPlatform.Windows;
        HostEntry entry = ConsoleDefault with { Platforms = [other] };
        RowDecision d = HostDecision.Decide(entry, ManifestWith(), Stamp);
        Assert.Equal(RowAction.Skip, d.Action);
        Assert.Equal("Console/default runs only on " + (other == OSPlatform.Windows ? "Windows" : "macOS"), d.Message);
    }

    [Fact]
    public void BuiltEntry_Runs()
    {
        var built = new ManifestHost("Console", "default", "built", "artifacts/hosts/Console/default/LockFob.Host.Console.dll", null, Stamp);
        RowDecision d = HostDecision.Decide(ConsoleDefault, ManifestWith(built), Stamp);
        Assert.Equal(RowAction.Run, d.Action);
        Assert.Same(built, d.Built);
    }

    [Theory]
    [InlineData("built")]
    [InlineData("failed")]
    [InlineData("skipped")]
    public void StaleBuild_FailsTheRow(string status)
    {
        foreach (string? rowStamp in new[] { "OLD", null })
        {
            RowDecision d = HostDecision.Decide(ConsoleDefault, ManifestWith(new ManifestHost("Console", "default", status, "x", null, rowStamp)), Stamp);
            Assert.Equal(RowAction.Fail, d.Action);
            Assert.StartsWith("host builds are stale; re-run build/test-hosts.ps1 (Console/default manifest row has ", d.Message);
            Assert.Contains(Stamp, d.Message);
        }
    }

    [Fact]
    public void ManifestWithoutStampInputs_NeverMatchesARow()
    {
        ManifestFile m = ManifestWith(new ManifestHost("Console", "default", "built", "x", null, null));
        string current = m.CurrentStamp(Path.GetTempPath());
        Assert.Equal(RowAction.Fail, HostDecision.Decide(ConsoleDefault, m, current).Action);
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
        Assert.Null(h.Stamp);
        Assert.Null(m.StampInputs);

        ManifestFile stamped = Manifest.Parse("""
            { "schema": 1, "environment": "local-windows", "stampInputs": [ "src/LockFob", "global.json" ],
              "hosts": [ { "host": "Console", "variant": "default", "status": "built", "path": "a/b.dll", "reason": null, "stamp": "AB12" } ] }
            """);
        Assert.Equal(["src/LockFob", "global.json"], stamped.StampInputs);
        Assert.Equal("AB12", Assert.Single(stamped.Hosts).Stamp);
        Assert.Throws<InvalidDataException>(() => Manifest.Parse("""{ "schema": 2, "environment": "x", "hosts": [] }"""));
    }

    [Fact]
    public void UnimplementedLauncher_FailsClearly()
    {
        HostEntry entry = ConsoleDefault with { Launcher = (LauncherKind)999 };
        NotSupportedException ex = Assert.Throws<NotSupportedException>(() => HostRunCache.CreateLauncher(entry, console.RepoRoot));
        Assert.Contains("Console/default", ex.Message);
        Assert.Contains("999", ex.Message);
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
    public async Task BrowserThatNeverRequestsThePage_IsRetriedOnceThenFails()
    {
        // `dotnet` stands in for a browser that starts but never requests the page: it rejects the browser flags and
        // exits at once, which is the "start-up failure" the launcher retries exactly once.
        string exe = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        string? dotnet = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir.Trim('"'), exe))
            .FirstOrDefault(File.Exists);
        if (dotnet is null)
            Assert.Skip("dotnet not found on PATH");
        HostEntry entry = HostCatalog.Find("BlazorWasm", "default");
        string site = Path.Combine(Path.GetTempPath(), "lockfob-no-request-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(site);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(site, "index.html"), "<!DOCTYPE html>", TestContext.Current.CancellationToken);
            var fake = new BrowserCandidate("FakeBrowser", BrowserKind.Chromium, [dotnet], []);
            var launcher = new BrowserLauncher(console.RepoRoot, TimeSpan.FromSeconds(30), [fake]);
            HostRun run = await launcher.RunAsync(entry, new ManifestHost("BlazorWasm", "default", "built", site, null),
                TestContext.Current.CancellationToken);
            Assert.Null(run.Report);
            Assert.NotNull(run.Failure);
            Assert.StartsWith("BlazorWasm/default FakeBrowser exited with code", run.Failure);
            Assert.Contains("NOTE: attempt 1: FakeBrowser never requested the page", run.Failure);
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
        HostReport report = CleanReport(ConsoleDefault);
        report.ContextType = "A.B";
        IReadOnlyList<string> problems = Expectations.Verify(ConsoleDefault with { ExpectedContextType = "X.Y" }, new HostRun(report, 0, "", null));
        string p = Assert.Single(problems);
        Assert.Contains("A.B", p);
        Assert.Contains("X.Y", p);
    }

    [Fact]
    public void ExitCodeMismatch_And_UnexpectedScenario_AreProblems()
    {
        HostReport report = CleanReport(ConsoleDefault);
        report.Scenarios.Add(new ScenarioResult { Name = "Extra.One", Status = ScenarioStatus.Passed });
        IReadOnlyList<string> problems = Expectations.Verify(ConsoleDefault, new HostRun(report, 3, "tail", null));
        Assert.Contains(problems, p => p.Contains("exit code 3", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("unexpected scenario Extra.One", StringComparison.Ordinal));
    }

    [Fact]
    public void DuplicateScenario_IsProblem()
    {
        HostReport report = CleanReport(ConsoleDefault);
        report.Scenarios.Add(new ScenarioResult { Name = FastScenario, Status = ScenarioStatus.Passed });
        string p = Assert.Single(Expectations.Verify(ConsoleDefault, new HostRun(report, 0, "", null)));
        Assert.Equal("Console/default duplicate scenario " + FastScenario, p);
    }

    [Fact]
    public void CleanReport_HasNoProblems_AndEveryScenarioRowPasses()
    {
        var run = new HostRun(CleanReport(ConsoleDefault), 0, "", null);
        Assert.Empty(Expectations.Verify(ConsoleDefault, run));
        foreach (string name in ConsoleDefault.Scenarios)
            Assert.Equal(RowAction.Run, Expectations.ScenarioOutcome(ConsoleDefault, run, name).Action);
    }

    [Fact]
    public void SkippedScenario_FailsUnlessTheCatalogAllowsIt()
    {
        HostReport report = CleanReport(ConsoleDefault);
        ScenarioResult skipped = report.Scenarios.Single(s => s.Name == FastScenario);
        skipped.Status = ScenarioStatus.Skipped;
        skipped.Message = "not here";
        var run = new HostRun(report, 0, "", null);

        string problem = Assert.Single(Expectations.Verify(ConsoleDefault, run));
        Assert.Equal($"Console/default skipped scenario {FastScenario} (not here), but its catalog entry does not allow skipping it", problem);
        (RowAction action, string message) = Expectations.ScenarioOutcome(ConsoleDefault, run, FastScenario);
        Assert.Equal((RowAction.Fail, problem), (action, message));

        HostEntry allows = ConsoleDefault with { SkippableScenarios = new HashSet<string>(StringComparer.Ordinal) { FastScenario } };
        Assert.Empty(Expectations.Verify(allows, run));
        Assert.Equal((RowAction.Skip, "not here"), Expectations.ScenarioOutcome(allows, run, FastScenario));
    }

    [Fact]
    public void NoCatalogEntryAllowsSkips()
    {
        Assert.All(HostCatalog.All, e => Assert.Empty(e.SkippableScenarios));
    }

    [Fact]
    public void HostProblem_FailsEveryScenarioRow()
    {
        var cases = new (Action<HostReport> Break, int ExitCode, string Expected)[]
        {
            (r => r.ContextType = "A.B", 0, "contextType 'A.B'"),
            (r => r.Variant = "other", 0, "report names variant 'other'"),
            (r => r.HarnessError = "boom", 2, "harness error: boom"),
            (_ => { }, 3, "exit code 3 does not match its report"),
            (r => r.LibraryTarget = ".NETStandard,Version=v2.0", 0, "libraryTarget '.NETStandard,Version=v2.0'"),
        };
        foreach ((Action<HostReport> breakIt, int exitCode, string expected) in cases)
        {
            HostReport report = CleanReport(ConsoleDefault);
            breakIt(report);
            var run = new HostRun(report, exitCode, "", null);
            foreach (string name in ConsoleDefault.Scenarios)
            {
                (RowAction action, string message) = Expectations.ScenarioOutcome(ConsoleDefault, run, name);
                Assert.Equal(RowAction.Fail, action);
                Assert.Contains(expected, message, StringComparison.Ordinal);
            }
        }

        // A launch failure that still carries a report (e.g. a Mac app that wrote it and then hung) fails every row.
        var hung = new HostRun(CleanReport(ConsoleDefault), 0, "", "Console/default did not exit within the timeout");
        Assert.Equal(["Console/default did not exit within the timeout"], Expectations.Verify(ConsoleDefault, hung));
        (RowAction hungAction, string hungMessage) = Expectations.ScenarioOutcome(ConsoleDefault, hung, FastScenario);
        Assert.Equal(RowAction.Fail, hungAction);
        Assert.Contains("did not exit within the timeout", hungMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void AotEntry_RequiresNoDynamicCode()
    {
        HostEntry aot = HostCatalog.Find("Aot", "default");
        foreach ((bool? dynamicCode, bool ok) in new (bool?, bool)[] { (false, true), (true, false), (null, false) })
        {
            HostReport report = CleanReport(aot);
            report.Framework = ".NET 10.0.0";
            report.DynamicCode = dynamicCode;
            IReadOnlyList<string> problems = Expectations.Verify(aot, new HostRun(report, 0, "", null));
            if (ok)
                Assert.Empty(problems);
            else
                Assert.Contains("expected false (Native AOT)", Assert.Single(problems), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Net481Entries_RequireNetFramework()
    {
        foreach (HostEntry e in HostCatalog.All.Where(e => e.Variant == "net481"))
        {
            HostReport report = CleanReport(e);
            report.LibraryTarget = ".NETStandard,Version=v2.0";
            report.ContextType = e.ExpectedContextType;
            report.Framework = ".NET Framework 4.8.9310.0";
            var run = new HostRun(report, 0, "", null);
            Assert.Empty(Expectations.Verify(e, run));
            report.Framework = ".NET 10.0.0";
            Assert.Contains("expected '.NET Framework ...'", Assert.Single(Expectations.Verify(e, run)), StringComparison.Ordinal);
        }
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
