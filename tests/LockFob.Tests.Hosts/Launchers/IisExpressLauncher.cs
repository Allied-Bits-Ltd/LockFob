// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;

namespace LockFob.Tests.Hosts.Launchers;

/// <summary>
/// Runs a classic ASP.NET site under IIS Express: <c>"%ProgramFiles%\IIS Express\iisexpress.exe" /path:&lt;site dir&gt;
/// /port:&lt;free port&gt; /systray:false</c>, then behaves as <see cref="ServerLauncher"/>. The manifest path is the
/// site directory (Web.config, Global.asax, bin\). IIS Express binds <c>localhost</c> only and does not exit on
/// <c>/shutdown</c>: its process tree is killed after <c>/report</c> was fetched, and the report's exit code is used.
/// </summary>
internal sealed class IisExpressLauncher(string repoRoot, TimeSpan? timeout = null) : IHostLauncher
{
    /// <summary>The IIS Express executable of the machine (it may not exist).</summary>
    /// <remarks>Only <c>%ProgramFiles%</c> is searched (the default location of the 64-bit IIS Express); the
    /// prerequisite check in build/test-hosts.ps1 looks at the same path.</remarks>
    public static string Executable =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "IIS Express", "iisexpress.exe");

    public Task<HostRun> RunAsync(HostEntry entry, ManifestHost built, CancellationToken ct)
    {
        string exe = Executable;
        if (!File.Exists(exe))
            return Task.FromResult(new HostRun(null, -1, "", $"{entry.Id}: IIS Express not installed ({exe} not found)"));
        var server = new ServerLauncher(repoRoot, timeout, start: Start, exitsOnShutdown: false, loopbackHost: "localhost",
            siteDirectory: true);
        return server.RunAsync(entry, built, ct);
    }

    private static ProcessStartInfo Start(HostEntry entry, string path, Uri baseUrl, IReadOnlyDictionary<string, string> extraEnvironment)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = path,
        };
        psi.ArgumentList.Add("/path:" + path);
        psi.ArgumentList.Add("/port:" + baseUrl.Port.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("/systray:false");
        // The site reads LOCKFOB_HOST_VARIANT from the IIS Express process it runs in.
        ServerLauncher.SetHostEnvironment(psi, entry, baseUrl, extraEnvironment);
        return psi;
    }
}
