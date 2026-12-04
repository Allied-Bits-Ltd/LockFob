// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using LockFob.HostScenarios;

namespace LockFob.Tests.Hosts.Launchers;

/// <summary>
/// Runs a macOS app bundle host (Mac Catalyst); the manifest path is the <c>.app</c> directory. The bundle is started
/// through LaunchServices, as a GUI app must be:
/// <c>open -W -n --env LOCKFOB_HOST_RESULTS=&lt;report&gt; --env LOCKFOB_HOST_VARIANT=&lt;variant&gt; --stdout &lt;log&gt; --stderr &lt;log&gt; &lt;app&gt;</c>.
/// <c>-W</c> waits until the app exits, <c>-n</c> starts a new instance even if one is running. The exit code of
/// <c>open</c> is not the app's, so the report's own exit code is used (as for browser hosts); the app's stdout and
/// stderr go to temporary files that form the output tail. On timeout <c>open</c> is killed, then the app itself:
/// its process is not a child of <c>open</c>, so it is found by its bundle identifier (CFBundleIdentifier read from the
/// bundle's Info.plist), whose running instances are listed with <c>lsappinfo</c> and killed with SIGKILL.
/// Runs only on macOS.
/// </summary>
internal sealed class MacAppLauncher : IHostLauncher
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(30);

    private readonly string _repoRoot;
    private readonly TimeSpan _timeout;

    /// <param name="timeout">Watchdog for the whole run; default 5 minutes.</param>
    public MacAppLauncher(string repoRoot, TimeSpan? timeout = null)
    {
        _repoRoot = repoRoot;
        _timeout = timeout ?? DefaultTimeout;
    }

    public async Task<HostRun> RunAsync(HostEntry entry, ManifestHost built, CancellationToken ct)
    {
        string id = entry.Id;
        if (!OperatingSystem.IsMacOS())
            return new HostRun(null, -1, "", $"{id}: app bundles can only be launched on macOS");
        if (string.IsNullOrEmpty(built.Path))
            return new HostRun(null, -1, "", $"{id} has no path in the manifest");
        string app = Path.GetFullPath(Path.IsPathRooted(built.Path) ? built.Path : Path.Combine(_repoRoot, built.Path));
        if (!Directory.Exists(app) || !app.EndsWith(".app", StringComparison.Ordinal))
            return new HostRun(null, -1, "", $"{id} app bundle not found: {app}");
        string? bundleId = await ReadBundleIdAsync(app, ct).ConfigureAwait(false);
        if (bundleId is null)
            return new HostRun(null, -1, "", $"{id}: CFBundleIdentifier not found in {app}/Contents/Info.plist");

        string stem = Path.Combine(Path.GetTempPath(), $"lockfob-host-{entry.Host}-{entry.Variant}-{Guid.NewGuid():N}");
        string reportPath = stem + ".json";
        string stdoutPath = stem + ".out.log";
        string stderrPath = stem + ".err.log";
        var psi = new ProcessStartInfo
        {
            FileName = "/usr/bin/open",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string arg in (string[])["-W", "-n",
            "--env", "LOCKFOB_HOST_RESULTS=" + reportPath,
            "--env", "LOCKFOB_HOST_VARIANT=" + entry.Variant,
            "--stdout", stdoutPath, "--stderr", stderrPath, app])
        {
            psi.ArgumentList.Add(arg);
        }

        var openTail = new OutputTail(ProcessLauncher.TailLines);
        using var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => openTail.Add(e.Data);
        process.ErrorDataReceived += (_, e) => openTail.Add(e.Data);
        try
        {
            try
            {
                process.Start();
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                return new HostRun(null, -1, "", $"{id} could not run {psi.FileName}: {ex.Message}");
            }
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
                ProcessTree.Kill(process);
                string killNote = await KillByBundleIdAsync(bundleId, app).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                string t = Tail(openTail, stdoutPath, stderrPath);
                string timedOut = string.Create(CultureInfo.InvariantCulture,
                    $"{id} timed out after {_timeout.TotalSeconds:0.###} s; app {bundleId}: {killNote}.");
                // The app may have finished its work and written the report before it hung on exit: attach a complete
                // report for diagnosis, but a host that does not exit is a failure.
                if (File.Exists(reportPath))
                {
                    try
                    {
                        string lateJson = await File.ReadAllTextAsync(reportPath, ct).ConfigureAwait(false);
                        HostReportArchive.Save(entry, lateJson);
                        HostReport late = HostReportReader.Parse(lateJson);
                        string hung = string.Create(CultureInfo.InvariantCulture,
                            $"{id} did not exit within the timeout ({_timeout.TotalSeconds:0.###} s) although it wrote a complete report; app {bundleId}: {killNote}. Output tail:\n{t}");
                        return new HostRun(late, late.ExitCode, t, hung);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or IOException)
                    {
                        timedOut += $" The report it left is unreadable ({ex.Message}).";
                    }
                }
                return new HostRun(null, -1, t, $"{timedOut} Output tail:\n{t}");
            }

            string output = Tail(openTail, stdoutPath, stderrPath);
            if (!File.Exists(reportPath))
            {
                return new HostRun(null, process.ExitCode, output, string.Create(CultureInfo.InvariantCulture,
                    $"{id} exited (open exit code {process.ExitCode}) without writing a report. Output tail:\n{output}"));
            }
            try
            {
                string json = await File.ReadAllTextAsync(reportPath, ct).ConfigureAwait(false);
                HostReportArchive.Save(entry, json);
                HostReport report = HostReportReader.Parse(json);
                return new HostRun(report, report.ExitCode, output, null);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                return new HostRun(null, -1, output, $"{id} wrote an unreadable report: {ex.Message}. Output tail:\n{output}");
            }
        }
        finally
        {
            foreach (string path in (string[])[reportPath, reportPath + ".tmp", stdoutPath, stderrPath])
                TryDelete(path);
        }
    }

    /// <summary>CFBundleIdentifier of the bundle (PlistBuddy reads both XML and binary plists), or null.</summary>
    private static async Task<string?> ReadBundleIdAsync(string app, CancellationToken ct)
    {
        (int code, string output) = await RunToolAsync("/usr/libexec/PlistBuddy",
            ["-c", "Print :CFBundleIdentifier", Path.Combine(app, "Contents", "Info.plist")], ct).ConfigureAwait(false);
        string bundleId = output.Trim();
        return code == 0 && bundleId.Length > 0 ? bundleId : null;
    }

    /// <summary>
    /// SIGKILLs every running instance of the app and describes what happened. First <c>lsappinfo find bundleid=&lt;id&gt;</c>
    /// lists the application serial numbers (ASNs) of the running instances, and <c>lsappinfo info -only pid &lt;ASN&gt;</c>
    /// prints each one's <c>"pid"=N</c>; when that finds nothing (or lsappinfo fails), <c>pkill -9 -f "&lt;app&gt;/Contents/MacOS/"</c>
    /// matches the executable path instead.
    /// </summary>
    private static async Task<string> KillByBundleIdAsync(string bundleId, string app)
    {
        var pids = new List<int>();
        (int findCode, string found) = await RunToolAsync("/usr/bin/lsappinfo", ["find", "bundleid=" + bundleId], CancellationToken.None)
            .ConfigureAwait(false);
        foreach (string asn in found.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            (_, string output) = await RunToolAsync("/usr/bin/lsappinfo", ["info", "-only", "pid", asn], CancellationToken.None)
                .ConfigureAwait(false);
            foreach (string line in output.Split('\n'))
            {
                int eq = line.IndexOf('=', StringComparison.Ordinal);
                if (eq >= 0 && int.TryParse(line.AsSpan(eq + 1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
                    pids.Add(pid);
            }
        }

        int killed = 0;
        foreach (int pid in pids)
        {
            try
            {
                using Process p = Process.GetProcessById(pid);
                ProcessTree.Kill(p);
                killed++;
            }
            catch (ArgumentException)
            {
                // Already gone.
            }
        }
        if (killed > 0)
            return string.Create(CultureInfo.InvariantCulture, $"killed {killed} instance(s) found with lsappinfo (pid {string.Join(", ", pids)})");

        (int pkillCode, _) = await RunToolAsync("/usr/bin/pkill", ["-9", "-f", "^" + EscapeEre(app.TrimEnd('/')) + "/Contents/MacOS/"], CancellationToken.None)
            .ConfigureAwait(false);
        if (pkillCode == 0)
            return "killed with pkill (lsappinfo found no pid)";
        return pids.Count > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{pids.Count} pid(s) listed by lsappinfo but none killable, and pkill matched nothing (exit code {pkillCode})")
            : string.Create(CultureInfo.InvariantCulture, $"no pid found (lsappinfo find exit code {findCode}; pkill exit code {pkillCode})");
    }

    /// <summary>Escapes POSIX extended-regex metacharacters so a path matches literally in <c>pkill -f</c>.</summary>
    private static string EscapeEre(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length + 8);
        foreach (char c in text)
        {
            if ("\\.[]{}()*+?^$|".Contains(c, StringComparison.Ordinal))
                sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Runs a short macOS tool and returns its exit code and stdout (-1 when it failed to run or hung).</summary>
    private static async Task<(int ExitCode, string Output)> RunToolAsync(string tool, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo { FileName = tool, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return (-1, "");
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ToolTimeout);
        try
        {
            Task<string> stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            string output = await process.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return (process.ExitCode, output);
        }
        catch (OperationCanceledException)
        {
            ProcessTree.Kill(process);
            ct.ThrowIfCancellationRequested();
            return (-1, "");
        }
    }

    /// <summary>The last lines of the app's stdout, then its stderr, then the output of <c>open</c> itself.</summary>
    private static string Tail(OutputTail openTail, string stdoutPath, string stderrPath)
    {
        var tail = new OutputTail(ProcessLauncher.TailLines);
        foreach (string path in (string[])[stdoutPath, stderrPath])
        {
            try
            {
                if (File.Exists(path))
                    foreach (string line in File.ReadLines(path))
                        tail.Add(line);
            }
            catch (IOException)
            {
                // Still held by a dying app; the remaining sources still count.
            }
        }
        string fromOpen = openTail.ToString();
        if (fromOpen.Length > 0)
            foreach (string line in fromOpen.Split('\n'))
                tail.Add(line);
        return tail.ToString();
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
}
