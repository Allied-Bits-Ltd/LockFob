// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using LockFob.HostScenarios;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

namespace LockFob.Tests.Hosts.Launchers;

internal enum BrowserKind
{
    Chromium,
    Firefox,
}

/// <summary>A browser the launcher may use: absolute install paths to probe, then executable names looked up in PATH.</summary>
internal sealed record BrowserCandidate(string Name, BrowserKind Kind, IReadOnlyList<string> KnownPaths, IReadOnlyList<string> PathNames);

/// <summary>
/// Runs a browser host (Blazor WebAssembly): serves the published <c>wwwroot</c> (the manifest path) with an
/// in-process Kestrel on a free loopback port, together with <c>POST /report</c>; opens the page in a headless
/// browser with a fresh temporary profile; waits for the page to post its report; kills the browser's process tree
/// and deletes the profile. Browsers are tried in the order Edge, Chrome, Firefox. The report's own exit code is used.
/// </summary>
internal sealed class BrowserLauncher : IHostLauncher
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(3);

    public const string NoBrowserMessage = "no supported browser found (Edge, Chrome, Firefox)";

    private readonly string _repoRoot;
    private readonly TimeSpan _timeout;
    private readonly IReadOnlyList<BrowserCandidate> _browsers;

    /// <param name="timeout">Watchdog for the whole run; default 3 minutes.</param>
    /// <param name="browsers">Browsers to look for, in order; default <see cref="DefaultBrowsers"/>.</param>
    public BrowserLauncher(string repoRoot, TimeSpan? timeout = null, IReadOnlyList<BrowserCandidate>? browsers = null)
    {
        _repoRoot = repoRoot;
        _timeout = timeout ?? DefaultTimeout;
        _startupTimeout = _timeout < StartupTimeout ? _timeout : StartupTimeout;
        _browsers = browsers ?? DefaultBrowsers();
    }

    /// <summary>How long a started browser may take to request the page before the attempt counts as a failed start.</summary>
    public static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(60);

    private readonly TimeSpan _startupTimeout;

    private sealed record AttemptResult(string? Failure, int ExitCode, bool PageNeverRequested);

    /// <summary>Process id of the most recent browser (for self-tests).</summary>
    public int? LastProcessId { get; private set; }

    /// <summary>Name of the browser used by the most recent run.</summary>
    public string? LastBrowser { get; private set; }

    /// <summary>Edge, Chrome, Firefox with the known install locations of the current OS.</summary>
    public static IReadOnlyList<BrowserCandidate> DefaultBrowsers()
    {
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] edge, chrome, firefox;
        if (OperatingSystem.IsWindows())
        {
            edge = [.. Under([pf86, pf, local], @"Microsoft\Edge\Application\msedge.exe")];
            chrome = [.. Under([pf, pf86, local], @"Google\Chrome\Application\chrome.exe")];
            firefox = [.. Under([pf, pf86], @"Mozilla Firefox\firefox.exe")];
        }
        else if (OperatingSystem.IsMacOS())
        {
            edge = [.. Under(["/Applications", home + "/Applications"], "Microsoft Edge.app/Contents/MacOS/Microsoft Edge")];
            chrome = [.. Under(["/Applications", home + "/Applications"], "Google Chrome.app/Contents/MacOS/Google Chrome")];
            firefox = [.. Under(["/Applications", home + "/Applications"], "Firefox.app/Contents/MacOS/firefox")];
        }
        else
        {
            edge = ["/opt/microsoft/msedge/msedge", "/usr/bin/microsoft-edge", "/usr/bin/microsoft-edge-stable"];
            chrome = ["/opt/google/chrome/chrome", "/usr/bin/google-chrome", "/usr/bin/google-chrome-stable",
                "/usr/bin/chromium", "/usr/bin/chromium-browser", "/snap/bin/chromium"];
            firefox = ["/usr/bin/firefox", "/usr/lib/firefox/firefox", "/snap/bin/firefox"];
        }
        return
        [
            new("Edge", BrowserKind.Chromium, edge, ["msedge", "microsoft-edge"]),
            new("Chrome", BrowserKind.Chromium, chrome, ["google-chrome", "chromium"]),
            new("Firefox", BrowserKind.Firefox, firefox, ["firefox"]),
        ];

        static IEnumerable<string> Under(string[] roots, string relative)
        {
            foreach (string root in roots)
                if (!string.IsNullOrEmpty(root))
                    yield return Path.Combine(root, relative);
        }
    }

    /// <summary>The first candidate found (known paths first, then PATH), or null.</summary>
    public static (BrowserCandidate Browser, string Executable)? Find(IReadOnlyList<BrowserCandidate> browsers)
    {
        foreach (BrowserCandidate b in browsers)
        {
            foreach (string p in b.KnownPaths)
                if (File.Exists(p))
                    return (b, p);
            foreach (string name in b.PathNames)
            {
                string? found = FindInPath(name);
                if (found is not null)
                    return (b, found);
            }
        }
        return null;
    }

    private static string? FindInPath(string name)
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path))
            return null;
        string file = OperatingSystem.IsWindows() ? name + ".exe" : name;
        foreach (string dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim('"'), file);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (ArgumentException)
            {
                // Malformed PATH entry.
            }
        }
        return null;
    }

    public async Task<HostRun> RunAsync(HostEntry entry, ManifestHost built, CancellationToken ct)
    {
        string id = entry.Id;
        if (string.IsNullOrEmpty(built.Path))
            return new HostRun(null, -1, "", $"{id} has no path in the manifest");
        string root = Path.GetFullPath(Path.IsPathRooted(built.Path) ? built.Path : Path.Combine(_repoRoot, built.Path));
        if (!File.Exists(Path.Combine(root, "index.html")))
            return new HostRun(null, -1, "", $"{id} published wwwroot not found (no index.html in {root})");

        (BrowserCandidate Browser, string Executable)? browser = Find(_browsers);
        if (browser is null)
            return new HostRun(null, -1, "", $"{id}: {NoBrowserMessage}");
        LastBrowser = browser.Value.Browser.Name;

        var reported = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pageRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WebApplication app = CreateServer(root, reported, pageRequested);
        var tail = new OutputTail(ProcessLauncher.TailLines);
        string? retryNote = null;
        try
        {
            await app.StartAsync(ct).ConfigureAwait(false);
            Uri pageUrl = PageUrl(app, entry.Variant);

            // A headless browser on a CI runner occasionally starts but never requests the page (its network service
            // crashes during start-up). Only that case is retried, once, with a fresh profile: once the page has been
            // requested, a page that fails or never reports fails the run as before.
            for (int attempt = 1; ; attempt++)
            {
                AttemptResult result = await RunBrowserOnceAsync(id, browser.Value, pageUrl, reported, pageRequested, tail, ct)
                    .ConfigureAwait(false);
                if (result.Failure is null)
                    break;
                if (result.PageNeverRequested && attempt == 1)
                {
                    retryNote = string.Create(CultureInfo.InvariantCulture,
                        $"NOTE: attempt 1: {LastBrowser} never requested the page within {_startupTimeout.TotalSeconds:0.###} s; retried once with a fresh profile.");
                    tail.Add(retryNote);
                    continue;
                }
                string t = tail.ToString();
                return new HostRun(null, result.ExitCode, t, result.Failure + (retryNote is null ? "" : "\n" + retryNote) + " Output tail:\n" + t);
            }

            string json = await reported.Task.ConfigureAwait(false);
            string output = tail.ToString();
            try
            {
                HostReportArchive.Save(entry, json);
                HostReport report = HostReportReader.Parse(json);
                return new HostRun(report, report.ExitCode, output, null);
            }
            catch (InvalidDataException ex)
            {
                return new HostRun(null, -1, output, $"{id} posted an unreadable report: {ex.Message}. Output tail:\n{output}");
            }
        }
        finally
        {
            await app.StopAsync(CancellationToken.None).ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// One browser start with a fresh profile, bounded by the run watchdog. Returns null Failure once the page posted
    /// its report; PageNeverRequested marks a start in which the browser never asked the server for anything.
    /// </summary>
    private async Task<AttemptResult> RunBrowserOnceAsync(string id, (BrowserCandidate Browser, string Executable) browser,
        Uri pageUrl, TaskCompletionSource<string> reported, TaskCompletionSource pageRequested, OutputTail tail, CancellationToken ct)
    {
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
        watchdog.CancelAfter(_timeout);
        string profile = Path.Combine(ProfileRoot(browser.Executable), "lockfob-browser-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(profile);
            ProcessStartInfo psi = StartInfo(browser.Browser.Kind, browser.Executable, profile, pageUrl);
            using var process = new Process { StartInfo = psi };
            int browserGroup = 0;   // the browser's own process group (macOS), once its pid line arrived
            process.OutputDataReceived += (_, e) => tail.Add(e.Data);
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is { } line && line.StartsWith(GroupPidPrefix, StringComparison.Ordinal)
                    && int.TryParse(line.AsSpan(GroupPidPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
                {
                    Volatile.Write(ref browserGroup, pid);
                    LastProcessId = pid;
                    return;
                }
                tail.Add(e.Data);
            };
            try
            {
                process.Start();
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                return new AttemptResult($"{id} could not start {LastBrowser} ({psi.FileName}): {ex.Message}.", -1, false);
            }
            LastProcessId = process.Id;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            try
            {
                Task exited = process.WaitForExitAsync(watchdog.Token);
                if (_startupTimeout < _timeout && !pageRequested.Task.IsCompleted)
                {
                    Task startup = Task.Delay(_startupTimeout, watchdog.Token);
                    Task early = await Task.WhenAny(pageRequested.Task, reported.Task, exited, startup).ConfigureAwait(false);
                    if (early == startup && !pageRequested.Task.IsCompleted)
                    {
                        return new AttemptResult(string.Create(CultureInfo.InvariantCulture,
                            $"{id} {LastBrowser} never requested the page within {_startupTimeout.TotalSeconds:0.###} s; browser process tree killed."),
                            -1, PageNeverRequested: true);
                    }
                }
                Task first = await Task.WhenAny(reported.Task, exited).ConfigureAwait(false);
                if (first == exited)
                    await exited.ConfigureAwait(false); // Throws on the watchdog.
                if (!reported.Task.IsCompleted)
                {
                    return new AttemptResult(string.Create(CultureInfo.InvariantCulture,
                        $"{id} {LastBrowser} exited with code {process.ExitCode} before the page posted its report."),
                        process.ExitCode, !pageRequested.Task.IsCompleted);
                }
                return new AttemptResult(null, 0, false);
            }
            catch (OperationCanceledException) when (watchdog.IsCancellationRequested)
            {
                ct.ThrowIfCancellationRequested();
                return new AttemptResult(string.Create(CultureInfo.InvariantCulture,
                    $"{id} timed out after {_timeout.TotalSeconds:0.###} s waiting for the page's report ({LastBrowser}); browser process tree killed."),
                    -1, false);
            }
            finally
            {
                // The browser's own group first (it holds the browser and any helper that stayed in the group, also
                // detached ones), then whatever is left of the process tree started here.
                KillGroup(Volatile.Read(ref browserGroup));
                if (!process.HasExited)
                    ProcessTree.Kill(process);
            }
        }
        finally
        {
            DeleteProfile(profile);
        }
    }

    /// <summary>First stderr line of the macOS launch wrapper: the browser's pid, which is also its process group.</summary>
    private const string GroupPidPrefix = "LOCKFOB_BROWSER_PGID=";

    /// <summary>
    /// macOS launch wrapper (see <see cref="StartInfo"/>): with job control on (<c>set -m</c>), the browser started in the
    /// background becomes the leader of a new process group. The shell prints its pid and waits for it.
    /// </summary>
    private const string GroupLaunchScript =
        "set -m; \"$@\" & pid=$!; echo \"" + GroupPidPrefix + "$pid\" >&2; wait \"$pid\"";

    /// <summary>SIGKILLs the whole process group <paramref name="group"/> (0: none known); best effort, bounded.</summary>
    private static void KillGroup(int group)
    {
        if (group <= 1)
            return;
        try
        {
            using var kill = Process.Start(new ProcessStartInfo("/bin/kill", ["-KILL", "--", "-" + group.ToString(CultureInfo.InvariantCulture)])
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            kill?.WaitForExit(5_000);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // The group is gone already, or kill is unavailable; the process tree kill below still runs.
        }
    }

    private static Uri PageUrl(WebApplication app, string variant)
    {
        IServerAddressesFeature addresses = app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>();
        var bound = new Uri(addresses.Addresses.First());
        return new Uri(string.Create(CultureInfo.InvariantCulture,
            $"http://127.0.0.1:{bound.Port}/?variant={Uri.EscapeDataString(variant)}"));
    }

    /// <summary>
    /// Kestrel on 127.0.0.1 (free port): <c>POST /report</c> completes <paramref name="reported"/>; everything else is a
    /// static file. The first request of any kind completes <paramref name="pageRequested"/>.
    /// </summary>
    private static WebApplication CreateServer(string root, TaskCompletionSource<string> reported, TaskCompletionSource pageRequested)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = root,
            WebRootPath = root,
            EnvironmentName = "Production",
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));
        WebApplication app = builder.Build();
        app.Use((context, next) =>
        {
            pageRequested.TrySetResult();
            return next(context);
        });
        app.MapPost("/report", async (HttpContext context) =>
        {
            using var reader = new StreamReader(context.Request.Body);
            string body = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
            reported.TrySetResult(body);
            return Results.NoContent();
        });
        var types = new FileExtensionContentTypeProvider();
        types.Mappings[".wasm"] = "application/wasm";
        types.Mappings[".dat"] = "application/octet-stream";
        types.Mappings[".blat"] = "application/octet-stream";
        types.Mappings[".dll"] = "application/octet-stream";
        types.Mappings[".pdb"] = "application/octet-stream";
        types.Mappings[".webcil"] = "application/octet-stream";
        types.Mappings[".json"] = "application/json";
        types.Mappings[".js"] = "text/javascript";
        types.Mappings[".mjs"] = "text/javascript";
        var files = new PhysicalFileProvider(root);
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = files,
            ContentTypeProvider = types,
            ServeUnknownFileTypes = true,
            DefaultContentType = "application/octet-stream",
        });
        return app;
    }

    /// <summary>
    /// Where the temporary profile goes: the temp directory, except for a snap-packaged browser on Linux (e.g. Ubuntu's
    /// Firefox, where /usr/bin/firefox is a wrapper script for /snap/bin/firefox). A snap has a private /tmp and may
    /// not read hidden directories of the home folder, so its profile goes to the snap's own ~/snap/&lt;name&gt;/common;
    /// otherwise the browser exits with "Could not find profile folder".
    /// </summary>
    internal static string ProfileRoot(string executable)
    {
        string? snap = OperatingSystem.IsLinux() ? SnapName(executable) : null;
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (snap is null || string.IsNullOrEmpty(home))
            return Path.GetTempPath();
        string root = Path.Combine(home, "snap", snap, "common");
        Directory.CreateDirectory(root);
        return root;
    }

    /// <summary>The snap name if <paramref name="executable"/> is /snap/bin/&lt;name&gt; or a small script that runs it.</summary>
    internal static string? SnapName(string executable)
    {
        const string SnapBin = "/snap/bin/";
        if (executable.StartsWith(SnapBin, StringComparison.Ordinal))
            return Path.GetFileName(executable);
        try
        {
            var info = new FileInfo(executable);
            if (!info.Exists || info.Length > 64 * 1024)
                return null;
            using var reader = new StreamReader(executable);
            char[] head = new char[2];
            if (reader.Read(head, 0, 2) != 2 || head[0] != '#' || head[1] != '!')
                return null;
            string text = reader.ReadToEnd();
            int at = text.IndexOf(SnapBin, StringComparison.Ordinal);
            if (at < 0)
                return null;
            int start = at + SnapBin.Length, end = start;
            while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] is '-' or '_'))
                end++;
            return end > start ? text[start..end] : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <remarks>
    /// On macOS the browser runs in a process group of its own, started through <c>/bin/sh</c> with job control
    /// (<see cref="GroupLaunchScript"/>). Started directly, the browser and its helpers would share the test runner's
    /// process group, and killing a headless Edge then sometimes brought down the test run itself: on hosted macOS CI
    /// runners the run ended with SIGHUP (exit code 129) or hung until the job's time limit, every time while the
    /// self-test that kills a browser was running. In its own group nothing the browser signals reaches the test run,
    /// and the whole group is killed when the run ends.
    /// </remarks>
    private static ProcessStartInfo StartInfo(BrowserKind kind, string executable, string profile, Uri url)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        if (OperatingSystem.IsMacOS())
        {
            psi.FileName = "/bin/sh";
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(GroupLaunchScript);
            psi.ArgumentList.Add("lockfob-browser");   // $0
            psi.ArgumentList.Add(executable);          // $1: the browser; its arguments follow
        }
        if (kind == BrowserKind.Firefox)
        {
            psi.ArgumentList.Add("-headless");
            psi.ArgumentList.Add("-profile");
            psi.ArgumentList.Add(profile);
            // Never hand the URL to an already running Firefox.
            psi.ArgumentList.Add("--new-instance");
        }
        else
        {
            psi.ArgumentList.Add("--headless=new");
            psi.ArgumentList.Add("--disable-gpu");
            psi.ArgumentList.Add("--user-data-dir=" + profile);
            psi.ArgumentList.Add("--no-first-run");
            psi.ArgumentList.Add("--no-default-browser-check");
            if (OperatingSystem.IsLinux()
                && (Environment.UserName == "root"
                    || string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase)))
            {
                // Chromium refuses to run as root with its sandbox (containers, CI images), and containers often have
                // a /dev/shm too small for it. Hosted CI runners also ship Edge with a SUID sandbox helper that is not
                // set up (it aborts with "setuid_sandbox_host ... not configured correctly"). The page is our own
                // loopback test content, so running it unsandboxed on CI is acceptable; developer machines keep it.
                psi.ArgumentList.Add("--no-sandbox");
                psi.ArgumentList.Add("--disable-dev-shm-usage");
            }
            // Page console messages go to stderr, i.e. into the output tail of a failure.
            psi.ArgumentList.Add("--enable-logging=stderr");
            psi.ArgumentList.Add("--v=0");
        }
        psi.ArgumentList.Add(url.AbsoluteUri);
        return psi;
    }

    /// <summary>Deletes the temporary profile; a browser that just died may still hold files briefly.</summary>
    private static void DeleteProfile(string profile)
    {
        for (int attempt = 0; attempt < 10 && Directory.Exists(profile); attempt++)
        {
            try
            {
                Directory.Delete(profile, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(500);
            }
        }
    }
}
