// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using LockFob.HostScenarios;

namespace LockFob.Tests.Hosts.Launchers;

/// <summary>
/// Runs an iOS app bundle host in the iOS Simulator; the manifest path is the <c>.app</c> directory built for the
/// simulator. Every step goes through <c>xcrun simctl</c>:
/// <list type="number">
/// <item>the simulator device named <see cref="DeviceName"/> is used, or created with the newest available iOS runtime
/// and the newest iPhone device type it supports (so a run never touches the user's own simulators);</item>
/// <item><c>bootstatus -b</c> boots it (if needed) and waits until it has finished booting;</item>
/// <item><c>install</c> installs the bundle, and <c>launch --console-pty --terminate-running-process</c> starts it and
/// waits until it exits. The settings reach the app as <c>SIMCTL_CHILD_LOCKFOB_HOST_RESULTS</c> and
/// <c>SIMCTL_CHILD_LOCKFOB_HOST_VARIANT</c> (simctl passes <c>SIMCTL_CHILD_*</c> variables to the app without the
/// prefix). Simulator apps run as ordinary processes of the Mac's user, so the app writes its report straight to the
/// host path;</item>
/// <item>the app is uninstalled, and a device this launcher booted is shut down again.</item>
/// </list>
/// The exit code of <c>simctl launch</c> is not the app's, so the report's own exit code is used (as for browser hosts).
/// On timeout the launch is killed and <c>simctl terminate</c> stops the app. Runs only on macOS.
/// </summary>
internal sealed class SimulatorLauncher : IHostLauncher
{
    /// <summary>Name of the simulator device the host runs on; created on first use.</summary>
    public const string DeviceName = "LockFob host (iPhone)";

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan ToolTimeout = TimeSpan.FromMinutes(5);

    private readonly string _repoRoot;
    private readonly TimeSpan _timeout;

    /// <param name="timeout">Watchdog for the app run (booting and installing have their own limits); default 5 minutes.</param>
    public SimulatorLauncher(string repoRoot, TimeSpan? timeout = null)
    {
        _repoRoot = repoRoot;
        _timeout = timeout ?? DefaultTimeout;
    }

    public async Task<HostRun> RunAsync(HostEntry entry, ManifestHost built, CancellationToken ct)
    {
        string id = entry.Id;
        if (!OperatingSystem.IsMacOS())
            return new HostRun(null, -1, "", $"{id}: the iOS Simulator runs only on macOS");
        if (string.IsNullOrEmpty(built.Path))
            return new HostRun(null, -1, "", $"{id} has no path in the manifest");
        string app = Path.GetFullPath(Path.IsPathRooted(built.Path) ? built.Path : Path.Combine(_repoRoot, built.Path));
        if (!Directory.Exists(app) || !app.EndsWith(".app", StringComparison.Ordinal))
            return new HostRun(null, -1, "", $"{id} app bundle not found: {app}");

        (int plistCode, string plistOut) = await RunToolAsync("/usr/libexec/PlistBuddy",
            ["-c", "Print :CFBundleIdentifier", Path.Combine(app, "Info.plist")], ct).ConfigureAwait(false);
        string bundleId = plistOut.Trim();
        if (plistCode != 0 || bundleId.Length == 0)
            return new HostRun(null, -1, "", $"{id}: CFBundleIdentifier not found in {app}/Info.plist");

        (string? udid, bool wasBooted, string? deviceProblem) = await FindOrCreateDeviceAsync(ct).ConfigureAwait(false);
        if (udid is null)
            return new HostRun(null, -1, "", $"{id}: {deviceProblem}");

        string reportPath = Path.Combine(Path.GetTempPath(), $"lockfob-host-{entry.Host}-{entry.Variant}-{Guid.NewGuid():N}.json");
        var tail = new OutputTail(ProcessLauncher.TailLines);
        try
        {
            (int bootCode, string bootOut) = await RunSimctlAsync(["bootstatus", udid, "-b"], ct).ConfigureAwait(false);
            if (bootCode != 0)
                return new HostRun(null, -1, bootOut, $"{id}: simctl bootstatus -b failed (exit code {bootCode}): {bootOut}");
            (int installCode, string installOut) = await RunSimctlAsync(["install", udid, app], ct).ConfigureAwait(false);
            if (installCode != 0)
                return new HostRun(null, -1, installOut, $"{id}: simctl install failed (exit code {installCode}): {installOut}");

            var psi = new ProcessStartInfo { FileName = "/usr/bin/xcrun", UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string arg in (string[])["simctl", "launch", "--console-pty", "--terminate-running-process", udid, bundleId])
                psi.ArgumentList.Add(arg);
            psi.Environment["SIMCTL_CHILD_LOCKFOB_HOST_RESULTS"] = reportPath;
            psi.Environment["SIMCTL_CHILD_LOCKFOB_HOST_VARIANT"] = entry.Variant;

            using var process = new Process { StartInfo = psi };
            process.OutputDataReceived += (_, e) => tail.Add(e.Data);
            process.ErrorDataReceived += (_, e) => tail.Add(e.Data);
            try
            {
                process.Start();
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                return new HostRun(null, -1, "", $"{id} could not run xcrun: {ex.Message}");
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
                (int termCode, _) = await RunSimctlAsync(["terminate", udid, bundleId], CancellationToken.None).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                string t = tail.ToString();
                return new HostRun(null, -1, t, string.Create(CultureInfo.InvariantCulture,
                    $"{id} timed out after {_timeout.TotalSeconds:0.###} s; simctl terminate exit code {termCode}. Output tail:\n{t}"));
            }

            string output = tail.ToString();
            if (!File.Exists(reportPath))
            {
                return new HostRun(null, process.ExitCode, output, string.Create(CultureInfo.InvariantCulture,
                    $"{id} exited (simctl launch exit code {process.ExitCode}) without writing a report. Output tail:\n{output}"));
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
            await RunSimctlAsync(["uninstall", udid, bundleId], CancellationToken.None).ConfigureAwait(false);
            if (!wasBooted)
                await RunSimctlAsync(["shutdown", udid], CancellationToken.None).ConfigureAwait(false);
            foreach (string path in (string[])[reportPath, reportPath + ".tmp"])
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
    }

    /// <summary>
    /// The UDID of the <see cref="DeviceName"/> device (created when missing) and whether it was already booted, or a
    /// problem description.
    /// </summary>
    private static async Task<(string? Udid, bool WasBooted, string? Problem)> FindOrCreateDeviceAsync(CancellationToken ct)
    {
        (int code, string json) = await RunSimctlAsync(["list", "-j", "devices", "available"], ct).ConfigureAwait(false);
        if (code != 0)
            return (null, false, $"simctl list devices failed (exit code {code}): {json}");
        using (JsonDocument doc = JsonDocument.Parse(json))
        {
            foreach (JsonProperty runtime in doc.RootElement.GetProperty("devices").EnumerateObject())
            {
                if (!runtime.Name.Contains(".iOS-", StringComparison.Ordinal))
                    continue;
                foreach (JsonElement device in runtime.Value.EnumerateArray())
                {
                    if (device.GetProperty("name").GetString() == DeviceName)
                        return (device.GetProperty("udid").GetString(), device.GetProperty("state").GetString() == "Booted", null);
                }
            }
        }

        (code, json) = await RunSimctlAsync(["list", "-j", "runtimes", "available"], ct).ConfigureAwait(false);
        if (code != 0)
            return (null, false, $"simctl list runtimes failed (exit code {code}): {json}");
        string? runtimeId = null;
        string? deviceTypeId = null;
        Version newest = new(0, 0);
        using (JsonDocument doc = JsonDocument.Parse(json))
        {
            foreach (JsonElement runtime in doc.RootElement.GetProperty("runtimes").EnumerateArray())
            {
                if (runtime.GetProperty("platform").GetString() != "iOS"
                    || !Version.TryParse(runtime.GetProperty("version").GetString(), out Version? version)
                    || version <= newest)
                {
                    continue;
                }
                string? iphone = null;
                if (runtime.TryGetProperty("supportedDeviceTypes", out JsonElement types))
                {
                    foreach (JsonElement type in types.EnumerateArray())
                    {
                        if (type.GetProperty("productFamily").GetString() == "iPhone")
                            iphone = type.GetProperty("identifier").GetString();
                    }
                }
                if (iphone is null)
                    continue;
                newest = version;
                runtimeId = runtime.GetProperty("identifier").GetString();
                deviceTypeId = iphone;
            }
        }
        if (runtimeId is null || deviceTypeId is null)
            return (null, false, "no available iOS simulator runtime with an iPhone device type (install one in Xcode > Settings > Components)");

        (code, string created) = await RunSimctlAsync(["create", DeviceName, deviceTypeId, runtimeId], ct).ConfigureAwait(false);
        string udid = created.Trim();
        return code == 0 && udid.Length > 0
            ? (udid, false, null)
            : (null, false, $"simctl create {deviceTypeId} {runtimeId} failed (exit code {code}): {created}");
    }

    private static Task<(int ExitCode, string Output)> RunSimctlAsync(string[] args, CancellationToken ct) =>
        RunToolAsync("/usr/bin/xcrun", ["simctl", .. args], ct);

    /// <summary>Runs a macOS tool and returns its exit code and stdout, or its stderr when it failed (-1 when it did not run or hung).</summary>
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
            return (-1, ex.Message);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ToolTimeout);
        try
        {
            Task<string> stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            string output = await process.StandardOutput.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
            string error = await stderr.ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return (process.ExitCode, process.ExitCode == 0 ? output : (error + output).Trim());
        }
        catch (OperationCanceledException)
        {
            ProcessTree.Kill(process);
            ct.ThrowIfCancellationRequested();
            return (-1, string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileName(tool)} {string.Join(' ', args)} did not finish within {ToolTimeout.TotalMinutes:0} minutes"));
        }
    }
}
