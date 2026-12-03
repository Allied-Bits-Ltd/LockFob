// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using LockFob.HostScenarios;

namespace LockFob.Tests.Hosts.Launchers;

/// <summary>
/// Runs a host as a child process (<c>.dll</c> via <c>dotnet</c>, anything else directly), passes the LOCKFOB_HOST_*
/// settings and variant environment, captures the output tail and reads the report. A host that outlives the timeout
/// is killed with its whole process tree.
/// </summary>
internal sealed class ProcessLauncher : IHostLauncher
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    private const int TailLines = 50;

    private static readonly string[] HostVariables = ["LOCKFOB_HOST_RESULTS", "LOCKFOB_HOST_VARIANT", "LOCKFOB_HOST_FILTER", "LOCKFOB_HOST_DIAG"];

    private static readonly string[] InheritedRuntimeVariables = ["DOTNET_gcServer", "DOTNET_ThreadPool_ForceMaxWorkerThreads"];

    /// <summary>Runtime settings per (host/variant) that the host cannot set for itself after startup.</summary>
    private static readonly Dictionary<string, KeyValuePair<string, string>[]> VariantEnvironment = new(StringComparer.Ordinal)
    {
        ["Console/servergc"] = [new("DOTNET_gcServer", "1")],
        ["Console/restricted-pool"] = [new("DOTNET_ThreadPool_ForceMaxWorkerThreads", "4")],
    };

    private readonly string _repoRoot;
    private readonly TimeSpan _timeout;
    private readonly IReadOnlyDictionary<string, string> _extraEnvironment;

    /// <param name="timeout">Watchdog for the whole run; default 5 minutes.</param>
    /// <param name="extraEnvironment">Additional variables (self-tests use it for LOCKFOB_HOST_DIAG / LOCKFOB_HOST_FILTER).</param>
    public ProcessLauncher(string repoRoot, TimeSpan? timeout = null, IReadOnlyDictionary<string, string>? extraEnvironment = null)
    {
        _repoRoot = repoRoot;
        _timeout = timeout ?? DefaultTimeout;
        _extraEnvironment = extraEnvironment ?? new Dictionary<string, string>();
    }

    /// <summary>The dotnet muxer running the tests (DOTNET_HOST_PATH), else <c>dotnet</c> from PATH.</summary>
    public static string DotnetExecutable
    {
        get
        {
            string? host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
            return !string.IsNullOrEmpty(host) && File.Exists(host) ? host : "dotnet";
        }
    }

    /// <summary>Process id of the most recent run (for self-tests).</summary>
    public int? LastProcessId { get; private set; }

    public async Task<HostRun> RunAsync(HostEntry entry, ManifestHost built, CancellationToken ct)
    {
        string id = entry.Id;
        if (string.IsNullOrEmpty(built.Path))
            return new HostRun(null, -1, "", $"{id} has no path in the manifest");
        string path = Path.GetFullPath(Path.IsPathRooted(built.Path) ? built.Path : Path.Combine(_repoRoot, built.Path));
        if (!File.Exists(path))
            return new HostRun(null, -1, "", $"{id} executable not found: {path}");

        string reportPath = Path.Combine(Path.GetTempPath(), $"lockfob-host-{entry.Host}-{entry.Variant}-{Guid.NewGuid():N}.json");
        var psi = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(path)!,
        };
        if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = DotnetExecutable;
            psi.ArgumentList.Add(path);
        }
        else
        {
            psi.FileName = path;
        }

        foreach (string name in HostVariables)
            psi.Environment.Remove(name);
        // Runtime knobs that variants set for themselves must not leak in from the test runner's environment.
        foreach (string name in InheritedRuntimeVariables)
            psi.Environment.Remove(name);
        psi.Environment["LOCKFOB_HOST_RESULTS"] = reportPath;
        psi.Environment["LOCKFOB_HOST_VARIANT"] = entry.Variant;
        if (VariantEnvironment.TryGetValue(id, out KeyValuePair<string, string>[]? variantEnv))
            foreach (KeyValuePair<string, string> kv in variantEnv)
                psi.Environment[kv.Key] = kv.Value;
        foreach (KeyValuePair<string, string> kv in _extraEnvironment)
            psi.Environment[kv.Key] = kv.Value;

        var tail = new OutputTail(TailLines);
        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => tail.Add(e.Data);
        process.ErrorDataReceived += (_, e) => tail.Add(e.Data);
        try
        {
            try
            {
                process.Start();
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                return new HostRun(null, -1, "", $"{id} could not be started ({psi.FileName}): {ex.Message}");
            }
            LastProcessId = process.Id;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
            watchdog.CancelAfter(_timeout);
            try
            {
                await process.WaitForExitAsync(watchdog.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                KillTree(process);
                ct.ThrowIfCancellationRequested();
                string t = tail.ToString();
                return new HostRun(null, -1, t, string.Create(CultureInfo.InvariantCulture,
                    $"{id} timed out after {_timeout.TotalSeconds:0.###} s; process tree killed. Output tail:\n{t}"));
            }

            int exitCode = process.ExitCode;
            string output = tail.ToString();
            if (!File.Exists(reportPath))
            {
                return new HostRun(null, exitCode, output, string.Create(CultureInfo.InvariantCulture,
                    $"{id} exited with code {exitCode} without writing a report. Output tail:\n{output}"));
            }
            try
            {
                HostReport report = HostReportReader.Parse(await File.ReadAllTextAsync(reportPath, ct).ConfigureAwait(false));
                return new HostRun(report, exitCode, output, null);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                return new HostRun(null, exitCode, output, string.Create(CultureInfo.InvariantCulture,
                    $"{id} exited with code {exitCode} with an unreadable report: {ex.Message}. Output tail:\n{output}"));
            }
        }
        finally
        {
            TryDelete(reportPath);
            TryDelete(reportPath + ".tmp");
        }
    }

    private static void KillTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Already exited, or not killable; the wait below bounds the damage.
        }
        process.WaitForExit(30_000);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Thread-safe ring of the last N output lines.</summary>
    private sealed class OutputTail(int capacity)
    {
        private readonly Queue<string> _lines = new();

        public void Add(string? line)
        {
            if (line is null)
                return;
            lock (_lines)
            {
                if (_lines.Count == capacity)
                    _lines.Dequeue();
                _lines.Enqueue(line);
            }
        }

        public override string ToString()
        {
            lock (_lines)
                return string.Join("\n", _lines);
        }
    }
}
