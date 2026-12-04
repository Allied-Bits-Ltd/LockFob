// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using LockFob.HostScenarios;

namespace LockFob.Tests.Hosts.Launchers;

/// <summary>
/// Runs a server host: starts it listening on a free loopback port (LOCKFOB_HOST_URL), polls <c>/ready</c>, drives the
/// server contract (<see cref="ServerContractDriver"/>), fetches <c>/report</c> and posts <c>/shutdown</c>. A server
/// that outlives the overall timeout is killed with its whole process tree.
/// </summary>
/// <remarks>
/// Starting the process is the only host-specific part: a server that is not a self-hosted executable (classic
/// ASP.NET under IIS Express) passes its own <see cref="ServerStart"/> and, when its process does not exit on
/// <c>/shutdown</c>, <c>exitsOnShutdown: false</c>; one that only answers to a host name (IIS Express binds
/// <c>localhost</c>) passes it as <c>loopbackHost</c>; one whose manifest path is a site directory rather than an
/// executable passes <c>siteDirectory: true</c>.
/// </remarks>
internal sealed class ServerLauncher : IHostLauncher
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan DefaultReadyTimeout = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReadyAttemptTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReadyPollInterval = TimeSpan.FromMilliseconds(100);

    private static readonly string[] HostVariables =
        ["LOCKFOB_HOST_URL", "LOCKFOB_HOST_RESULTS", "LOCKFOB_HOST_VARIANT", "LOCKFOB_HOST_FILTER", "LOCKFOB_HOST_DIAG"];

    /// <summary>Creates the start info of the process that serves the built host at <c>path</c> on <c>baseUrl</c>.</summary>
    public delegate ProcessStartInfo ServerStart(HostEntry entry, string path, Uri baseUrl, IReadOnlyDictionary<string, string> extraEnvironment);

    private readonly string _repoRoot;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _readyTimeout;
    private readonly IReadOnlyDictionary<string, string> _extraEnvironment;
    private readonly ServerStart _start;
    private readonly bool _exitsOnShutdown;
    private readonly string _loopbackHost;
    private readonly bool _siteDirectory;

    /// <param name="timeout">Watchdog for the whole run; default 5 minutes.</param>
    /// <param name="readyTimeout">How long <c>/ready</c> is polled; default 60 s.</param>
    /// <param name="extraEnvironment">Additional variables for the server process (self-tests).</param>
    /// <param name="start">How the server process is started; default <see cref="SelfHostedStart"/>.</param>
    /// <param name="exitsOnShutdown">Whether the process exits by itself after <c>/shutdown</c> with the report's exit
    /// code; when false it is killed after <c>/shutdown</c> and the report's own exit code is used.</param>
    /// <param name="loopbackHost">Host name of the base URL; default <c>127.0.0.1</c>.</param>
    /// <param name="siteDirectory">Whether the manifest path is a site directory (site launchers such as IIS Express)
    /// instead of an executable file.</param>
    public ServerLauncher(string repoRoot, TimeSpan? timeout = null, TimeSpan? readyTimeout = null,
        IReadOnlyDictionary<string, string>? extraEnvironment = null, ServerStart? start = null, bool exitsOnShutdown = true,
        string loopbackHost = "127.0.0.1", bool siteDirectory = false)
    {
        _repoRoot = repoRoot;
        _timeout = timeout ?? DefaultTimeout;
        _readyTimeout = readyTimeout ?? DefaultReadyTimeout;
        _extraEnvironment = extraEnvironment ?? new Dictionary<string, string>();
        _start = start ?? SelfHostedStart;
        _exitsOnShutdown = exitsOnShutdown;
        _loopbackHost = loopbackHost;
        _siteDirectory = siteDirectory;
    }

    /// <summary>Process id of the most recent run (for self-tests).</summary>
    public int? LastProcessId { get; private set; }

    /// <summary>Runs the host executable (<c>.dll</c> via <c>dotnet</c>) with LOCKFOB_HOST_URL and LOCKFOB_HOST_VARIANT.</summary>
    public static ProcessStartInfo SelfHostedStart(HostEntry entry, string path, Uri baseUrl, IReadOnlyDictionary<string, string> extraEnvironment)
    {
        var psi = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(path)!,
        };
        if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = ProcessLauncher.DotnetExecutable;
            psi.ArgumentList.Add(path);
        }
        else
        {
            psi.FileName = path;
        }
        SetHostEnvironment(psi, entry, baseUrl, extraEnvironment);
        return psi;
    }

    /// <summary>
    /// Replaces any inherited host variables with LOCKFOB_HOST_URL and LOCKFOB_HOST_VARIANT of this run, plus the
    /// extra variables.
    /// </summary>
    public static void SetHostEnvironment(ProcessStartInfo psi, HostEntry entry, Uri baseUrl, IReadOnlyDictionary<string, string> extraEnvironment)
    {
        foreach (string name in HostVariables)
            psi.Environment.Remove(name);
        psi.Environment["LOCKFOB_HOST_URL"] = baseUrl.GetLeftPart(UriPartial.Authority);
        psi.Environment["LOCKFOB_HOST_VARIANT"] = entry.Variant;
        foreach (KeyValuePair<string, string> kv in extraEnvironment)
            psi.Environment[kv.Key] = kv.Value;
    }

    /// <summary>A loopback base URL (host <c>loopbackHost</c>) on a port that was free a moment ago.</summary>
    private Uri FreeLoopbackUrl()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            return new Uri(string.Create(CultureInfo.InvariantCulture, $"http://{_loopbackHost}:{port}/"));
        }
        finally
        {
            listener.Stop();
        }
    }

    public async Task<HostRun> RunAsync(HostEntry entry, ManifestHost built, CancellationToken ct)
    {
        string id = entry.Id;
        if (string.IsNullOrEmpty(built.Path))
            return new HostRun(null, -1, "", $"{id} has no path in the manifest");
        string path = Path.GetFullPath(Path.IsPathRooted(built.Path) ? built.Path : Path.Combine(_repoRoot, built.Path));
        if (_siteDirectory ? !Directory.Exists(path) : !File.Exists(path))
            return new HostRun(null, -1, "", $"{id} {(_siteDirectory ? "site directory" : "executable")} not found: {path}");

        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
        watchdog.CancelAfter(_timeout);
        // A server that exits before it is ready most likely lost the race for its free port: retry once on a new one.
        (HostRun? run, string? firstAttempt) = await RunAttemptAsync(entry, path, null, watchdog, ct).ConfigureAwait(false);
        if (run is null)
            (run, _) = await RunAttemptAsync(entry, path, firstAttempt, watchdog, ct).ConfigureAwait(false);
        return run!;
    }

    /// <summary>
    /// Starts the server once and drives it. Returns no run (and why) when the server exited before it became ready
    /// and <paramref name="firstAttempt"/> is null, so that the caller may retry once.
    /// </summary>
    private async Task<(HostRun? Run, string? NotReady)> RunAttemptAsync(HostEntry entry, string path, string? firstAttempt,
        CancellationTokenSource watchdog, CancellationToken ct)
    {
        string id = entry.Id;
        Uri baseUrl = FreeLoopbackUrl();
        ProcessStartInfo psi = _start(entry, path, baseUrl, _extraEnvironment);
        var tail = new OutputTail(ProcessLauncher.TailLines);
        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => tail.Add(e.Data);
        process.ErrorDataReceived += (_, e) => tail.Add(e.Data);
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return (new HostRun(null, -1, "", $"{id} could not be started ({psi.FileName}): {ex.Message}"), null);
        }
        LastProcessId = process.Id;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var handler = new SocketsHttpHandler { MaxConnectionsPerServer = 1024, UseProxy = false };
        using var http = new HttpClient(handler) { BaseAddress = baseUrl, Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            string? notReady = await WaitReadyAsync(http, process, watchdog.Token).ConfigureAwait(false);
            if (notReady is not null)
            {
                bool exited = process.HasExited;
                int code = exited ? process.ExitCode : -1;
                ProcessTree.Kill(process);
                if (exited && firstAttempt is null)
                    return (null, notReady);
                string t = tail.ToString();
                string retried = firstAttempt is null ? "" : $" (retried once on a new port; first attempt: {firstAttempt})";
                return (new HostRun(null, code, t, $"{id} {notReady}{retried}. Output tail:\n{t}"), null);
            }

            var driver = new ServerContractDriver(http, entry);
            string? driveProblems = await driver.RunScenariosAsync(watchdog.Token).ConfigureAwait(false);
            HostReport report = await driver.GetReportAsync(watchdog.Token).ConfigureAwait(false);
            await driver.ShutdownAsync(watchdog.Token).ConfigureAwait(false);

            int exitCode;
            string? stopProblem = null;
            if (!_exitsOnShutdown)
            {
                ProcessTree.Kill(process);
                exitCode = report.ExitCode;
            }
            else
            {
                using var grace = CancellationTokenSource.CreateLinkedTokenSource(watchdog.Token);
                grace.CancelAfter(ShutdownGrace);
                try
                {
                    await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
                    exitCode = process.ExitCode;
                }
                catch (OperationCanceledException) when (!watchdog.IsCancellationRequested)
                {
                    ProcessTree.Kill(process);
                    exitCode = -1;
                    stopProblem = string.Create(CultureInfo.InvariantCulture,
                        $"{id} did not exit within {ShutdownGrace.TotalSeconds:0} s after /shutdown; process tree killed");
                }
            }

            string output = tail.ToString();
            var problems = new List<string>();
            if (driveProblems is not null)
                problems.Add($"{id} server contract problems:\n{driveProblems}");
            if (stopProblem is not null)
                problems.Add(stopProblem);
            string? failure = problems.Count == 0 ? null : string.Join("\n", problems) + "\nOutput tail:\n" + output;
            return (new HostRun(report, exitCode, output, failure), null);
        }
        catch (OperationCanceledException) when (watchdog.IsCancellationRequested)
        {
            ProcessTree.Kill(process);
            ct.ThrowIfCancellationRequested();
            string t = tail.ToString();
            return (new HostRun(null, -1, t, string.Create(CultureInfo.InvariantCulture,
                $"{id} timed out after {_timeout.TotalSeconds:0.###} s; process tree killed. Output tail:\n{t}")), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or IOException)
        {
            // The server went away or answered garbage mid-run.
            ProcessTree.Kill(process);
            int code = process.HasExited ? process.ExitCode : -1;
            string t = tail.ToString();
            return (new HostRun(null, code, t, string.Create(CultureInfo.InvariantCulture,
                $"{id} server request failed ({ex.GetType().Name}: {ex.Message}); exit code {code}. Output tail:\n{t}")), null);
        }
        finally
        {
            if (!process.HasExited)
                ProcessTree.Kill(process);
        }
    }

    /// <summary>Polls <c>/ready</c>; returns null when ready, else why not.</summary>
    private async Task<string?> WaitReadyAsync(HttpClient http, Process process, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (process.HasExited)
            {
                // Let the output readers drain before the tail is read.
                await process.WaitForExitAsync(ct).ConfigureAwait(false);
                return string.Create(CultureInfo.InvariantCulture, $"exited with code {process.ExitCode} before it became ready");
            }
            if (sw.Elapsed > _readyTimeout)
                return string.Create(CultureInfo.InvariantCulture, $"did not become ready within {_readyTimeout.TotalSeconds:0.###} s; process tree killed");
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(ReadyAttemptTimeout);
                using HttpResponseMessage response = await http.GetAsync(new Uri("ready", UriKind.Relative), attempt.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                    return null;
            }
            catch (HttpRequestException)
            {
                // Not listening yet.
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // This attempt timed out; try again.
            }
            await Task.Delay(ReadyPollInterval, ct).ConfigureAwait(false);
        }
    }
}
