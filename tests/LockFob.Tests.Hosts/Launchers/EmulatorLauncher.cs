// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using LockFob.HostScenarios;

namespace LockFob.Tests.Hosts.Launchers;

/// <summary>
/// Runs an Android app host on an Android emulator; the manifest path is the signed <c>.apk</c>, named
/// <c>&lt;package&gt;-Signed.apk</c> as the .NET for Android build names it. Steps, all with the Android SDK's tools
/// (found as <c>ANDROID_HOME</c>, <c>ANDROID_SDK_ROOT</c> or the OS's default location):
/// <list type="number">
/// <item>the virtual device <see cref="AvdName"/> is used, or created with <c>avdmanager</c> from the newest installed
/// system image of the machine's ABI (so a run never touches the user's own devices);</item>
/// <item>the emulator is started headless on console port <see cref="ConsolePort"/> with no snapshot and a
/// <see cref="DataPartitionMegabytes"/> MB data partition, and the launcher
/// waits until <c>sys.boot_completed</c> is 1;</item>
/// <item>the app is uninstalled (which clears an old report), installed with <c>adb install</c>, started through its
/// launcher activity (found with <c>cmd package resolve-activity</c>, started with <c>am start -n</c>) and watched with <c>pidof</c> until its
/// process is gone. The app cannot be given an environment, so it writes its report to a fixed file in its own
/// external storage, <c>Android/data/&lt;package&gt;/files/lockfob-host-report.json</c>, read here with
/// <c>adb exec-out cat</c>;</item>
/// <item>the app is uninstalled and the emulator is shut down (<c>adb emu kill</c>, then killed if it lingers).</item>
/// </list>
/// The report's own exit code is used, as for the other app hosts. The output tail is the app's logcat output.
/// </summary>
internal sealed class EmulatorLauncher : IHostLauncher
{
    /// <summary>Name of the Android virtual device the host runs on; created on first use.</summary>
    public const string AvdName = "LockFob_host";

    /// <summary>The emulator's console port; its adb serial is <c>emulator-&lt;port&gt;</c>.</summary>
    public const int ConsolePort = 5584;

    public const string ReportFileName = "lockfob-host-report.json";

    /// <summary>
    /// Size of the emulator's data partition. The system image's default (about 7 GB with the emulator's margin) needs
    /// that much free disk space; the host app needs a small fraction of 2 GB.
    /// </summary>
    public const int DataPartitionMegabytes = 2048;

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan BootTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromMinutes(3);

    private readonly string _repoRoot;
    private readonly TimeSpan _timeout;

    /// <param name="timeout">Watchdog for the app run (booting and installing have their own limits); default 5 minutes.</param>
    public EmulatorLauncher(string repoRoot, TimeSpan? timeout = null)
    {
        _repoRoot = repoRoot;
        _timeout = timeout ?? DefaultTimeout;
    }

    public async Task<HostRun> RunAsync(HostEntry entry, ManifestHost built, CancellationToken ct)
    {
        string id = entry.Id;
        if (string.IsNullOrEmpty(built.Path))
            return new HostRun(null, -1, "", $"{id} has no path in the manifest");
        string apk = Path.GetFullPath(Path.IsPathRooted(built.Path) ? built.Path : Path.Combine(_repoRoot, built.Path));
        const string Suffix = "-Signed.apk";
        string apkName = Path.GetFileName(apk);
        if (!File.Exists(apk) || !apkName.EndsWith(Suffix, StringComparison.Ordinal))
            return new HostRun(null, -1, "", $"{id} signed .apk not found: {apk}");
        string package = apkName[..^Suffix.Length];

        string? sdk = FindSdk();
        if (sdk is null)
            return new HostRun(null, -1, "", $"{id}: Android SDK not found (ANDROID_HOME, ANDROID_SDK_ROOT or the default location)");
        string adb = Path.Combine(sdk, "platform-tools", OperatingSystem.IsWindows() ? "adb.exe" : "adb");
        string emulatorTool = Path.Combine(sdk, "emulator", OperatingSystem.IsWindows() ? "emulator.exe" : "emulator");
        string serial = "emulator-" + ConsolePort.ToString(CultureInfo.InvariantCulture);

        string? avdProblem = await EnsureAvdAsync(sdk, emulatorTool, ct).ConfigureAwait(false);
        if (avdProblem is not null)
            return new HostRun(null, -1, "", $"{id}: {avdProblem}");

        (int busyCode, string devices) = await RunToolAsync(adb, ["devices"], ct).ConfigureAwait(false);
        if (busyCode == 0 && devices.Contains(serial, StringComparison.Ordinal))
            return new HostRun(null, -1, "", $"{id}: {serial} is already running; stop it (adb -s {serial} emu kill) and retry");

        var emulatorOutput = new OutputTail(ProcessLauncher.TailLines);
        var emuPsi = new ProcessStartInfo { FileName = emulatorTool, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in (string[])["-avd", AvdName, "-port", ConsolePort.ToString(CultureInfo.InvariantCulture),
            "-no-window", "-no-audio", "-no-boot-anim", "-no-snapshot", "-gpu", "swiftshader_indirect",
            "-partition-size", DataPartitionMegabytes.ToString(CultureInfo.InvariantCulture)])
        {
            emuPsi.ArgumentList.Add(arg);
        }
        using var emulator = new Process { StartInfo = emuPsi };
        emulator.OutputDataReceived += (_, e) => emulatorOutput.Add(e.Data);
        emulator.ErrorDataReceived += (_, e) => emulatorOutput.Add(e.Data);
        try
        {
            emulator.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return new HostRun(null, -1, "", $"{id} could not start the emulator: {ex.Message}");
        }
        emulator.BeginOutputReadLine();
        emulator.BeginErrorReadLine();

        try
        {
            string? bootProblem = await WaitForBootAsync(adb, serial, emulator, ct).ConfigureAwait(false);
            if (bootProblem is not null)
            {
                string t = emulatorOutput.ToString();
                return new HostRun(null, -1, t, $"{id}: {bootProblem}. Emulator output:\n{t}");
            }

            await RunToolAsync(adb, ["-s", serial, "uninstall", package], ct).ConfigureAwait(false);
            (int installCode, string installOut) = await RunToolAsync(adb, ["-s", serial, "install", "-r", apk], ct).ConfigureAwait(false);
            if (installCode != 0)
                return new HostRun(null, -1, installOut, $"{id}: adb install failed (exit code {installCode}): {installOut}");
            await RunToolAsync(adb, ["-s", serial, "logcat", "-c"], ct).ConfigureAwait(false);
            // The launcher activity's component name ("<package>/<activity>"), the last line of resolve-activity --brief.
            // (monkey -c LAUNCHER would need no lookup, but aborts on emulators without hardware keys.)
            (int resolveCode, string resolved) = await RunToolAsync(adb,
                ["-s", serial, "shell", "cmd", "package", "resolve-activity", "--brief", "-c", "android.intent.category.LAUNCHER", package], ct)
                .ConfigureAwait(false);
            string component = resolved.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
            if (resolveCode != 0 || !component.StartsWith(package + "/", StringComparison.Ordinal))
                return new HostRun(null, -1, resolved, $"{id}: no launcher activity found for {package} (exit code {resolveCode}): {resolved}");
            (int startCode, string startOut) = await RunToolAsync(adb, ["-s", serial, "shell", "am", "start", "-n", component], ct)
                .ConfigureAwait(false);
            if (startCode != 0 || startOut.Contains("Error", StringComparison.Ordinal))
                return new HostRun(null, -1, startOut, $"{id}: am start -n {component} failed (exit code {startCode}): {startOut}");

            string? runProblem = await WaitForAppExitAsync(adb, serial, package, ct).ConfigureAwait(false);
            string output = await LogcatAsync(adb, serial, ct).ConfigureAwait(false);
            if (runProblem is not null)
            {
                await RunToolAsync(adb, ["-s", serial, "shell", "am", "force-stop", package], CancellationToken.None).ConfigureAwait(false);
                return new HostRun(null, -1, output, $"{id}: {runProblem}. Output tail:\n{output}");
            }

            string remote = $"/sdcard/Android/data/{package}/files/{ReportFileName}";
            (int catCode, string json) = await RunToolAsync(adb, ["-s", serial, "exec-out", "cat", remote], ct).ConfigureAwait(false);
            if (catCode != 0 || json.Trim().Length == 0)
                return new HostRun(null, -1, output, $"{id} exited without writing a report ({remote}: {json.Trim()}). Output tail:\n{output}");
            try
            {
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
            await RunToolAsync(adb, ["-s", serial, "uninstall", package], CancellationToken.None).ConfigureAwait(false);
            await RunToolAsync(adb, ["-s", serial, "emu", "kill"], CancellationToken.None).ConfigureAwait(false);
            using var exitWait = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await emulator.WaitForExitAsync(exitWait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                ProcessTree.Kill(emulator);
            }
        }
    }

    /// <summary>ANDROID_HOME, then ANDROID_SDK_ROOT, then the default SDK location of the OS (as build/test-hosts.ps1).</summary>
    internal static string? FindSdk()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string?[] candidates =
        [
            Environment.GetEnvironmentVariable("ANDROID_HOME"),
            Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
            OperatingSystem.IsMacOS() ? Path.Combine(home, "Library", "Android", "sdk")
                : OperatingSystem.IsLinux() ? Path.Combine(home, "Android", "Sdk")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk"),
        ];
        return Array.Find(candidates, c => !string.IsNullOrEmpty(c) && Directory.Exists(c));
    }

    /// <summary>Creates <see cref="AvdName"/> when the emulator does not list it; returns a problem or null.</summary>
    private static async Task<string?> EnsureAvdAsync(string sdk, string emulatorTool, CancellationToken ct)
    {
        (int code, string avds) = await RunToolAsync(emulatorTool, ["-list-avds"], ct).ConfigureAwait(false);
        if (code != 0)
            return $"emulator -list-avds failed (exit code {code}): {avds}";
        if (avds.Split('\n', StringSplitOptions.TrimEntries).Contains(AvdName))
            return null;

        string abi = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64-v8a" : "x86_64";
        // system-images/android-<api>/<tag>/<abi>: the highest API level, preferring the google_apis tag.
        string? image = null;
        int bestApi = -1;
        int bestTagRank = -1;
        string images = Path.Combine(sdk, "system-images");
        if (Directory.Exists(images))
        {
            foreach (string apiDir in Directory.GetDirectories(images))
            {
                string apiName = Path.GetFileName(apiDir);
                if (!apiName.StartsWith("android-", StringComparison.Ordinal)
                    || !int.TryParse(apiName.AsSpan("android-".Length), NumberStyles.None, CultureInfo.InvariantCulture, out int api))
                {
                    continue;
                }
                foreach (string tagDir in Directory.GetDirectories(apiDir))
                {
                    if (!Directory.Exists(Path.Combine(tagDir, abi)))
                        continue;
                    string tag = Path.GetFileName(tagDir);
                    int rank = tag switch { "google_apis" => 2, "default" => 1, _ => 0 };
                    if (api > bestApi || (api == bestApi && rank > bestTagRank))
                    {
                        (bestApi, bestTagRank) = (api, rank);
                        image = $"system-images;{apiName};{tag};{abi}";
                    }
                }
            }
        }
        if (image is null)
            return $"no {abi} system image in {images} (install one with sdkmanager)";

        string? avdmanager = Directory.Exists(Path.Combine(sdk, "cmdline-tools"))
            ? Directory.GetDirectories(Path.Combine(sdk, "cmdline-tools"))
                .Select(d => Path.Combine(d, "bin", OperatingSystem.IsWindows() ? "avdmanager.bat" : "avdmanager"))
                .Where(File.Exists)
                .OrderByDescending(p => p.Contains("latest", StringComparison.Ordinal))
                .ThenByDescending(p => p, StringComparer.Ordinal)
                .FirstOrDefault()
            : null;
        if (avdmanager is null)
            return $"avdmanager not found under {sdk}/cmdline-tools";
        // "no" answers avdmanager's question about a custom hardware profile.
        (code, string created) = await RunToolAsync(avdmanager, ["create", "avd", "-n", AvdName, "-k", image], ct, stdin: "no\n")
            .ConfigureAwait(false);
        return code == 0 ? null : $"avdmanager create avd -k {image} failed (exit code {code}): {created}";
    }

    private static async Task<string?> WaitForBootAsync(string adb, string serial, Process emulator, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < BootTimeout)
        {
            if (emulator.HasExited)
                return string.Create(CultureInfo.InvariantCulture, $"the emulator exited with code {emulator.ExitCode} while booting");
            (int code, string booted) = await RunToolAsync(adb, ["-s", serial, "shell", "getprop", "sys.boot_completed"], ct).ConfigureAwait(false);
            if (code == 0 && booted.Trim() == "1")
                return null;
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }
        return string.Create(CultureInfo.InvariantCulture, $"the emulator did not finish booting within {BootTimeout.TotalMinutes:0} minutes");
    }

    /// <summary>Waits until the app's process has appeared and gone again; returns a problem or null.</summary>
    private async Task<string?> WaitForAppExitAsync(string adb, string serial, string package, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        bool seen = false;
        while (clock.Elapsed < _timeout)
        {
            (int code, string pid) = await RunToolAsync(adb, ["-s", serial, "shell", "pidof", package], ct).ConfigureAwait(false);
            bool running = code == 0 && pid.Trim().Length > 0;
            if (running)
                seen = true;
            else if (seen || clock.Elapsed > StartTimeout)
                return null;   // gone, or never seen (it may have finished between two polls): the report decides
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }
        return string.Create(CultureInfo.InvariantCulture, $"timed out after {_timeout.TotalSeconds:0.###} s; the app was force-stopped");
    }

    /// <summary>The app's runtime output from logcat (the .NET runtime logs under the DOTNET tag), plus crashes.</summary>
    private static async Task<string> LogcatAsync(string adb, string serial, CancellationToken ct)
    {
        (_, string log) = await RunToolAsync(adb, ["-s", serial, "logcat", "-d", "-v", "brief", "DOTNET:V", "mono-rt:V", "AndroidRuntime:E", "*:S"], ct)
            .ConfigureAwait(false);
        var tail = new OutputTail(ProcessLauncher.TailLines);
        foreach (string line in log.Split('\n'))
            tail.Add(line.TrimEnd('\r'));
        return tail.ToString();
    }

    /// <summary>Runs a tool and returns its exit code and stdout, or stderr plus stdout when it failed (-1 when it did not run or hung).</summary>
    private static async Task<(int ExitCode, string Output)> RunToolAsync(string tool, string[] args, CancellationToken ct, string? stdin = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = tool,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin is not null,
        };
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
        if (stdin is not null)
        {
            await process.StandardInput.WriteAsync(stdin).ConfigureAwait(false);
            process.StandardInput.Close();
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
            return (-1, string.Create(CultureInfo.InvariantCulture,
                $"{Path.GetFileName(tool)} {string.Join(' ', args)} did not finish within {ToolTimeout.TotalMinutes:0} minutes"));
        }
    }
}
