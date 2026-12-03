// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Diagnostics;
using LockFob.Tests.Hosts.Launchers;

namespace LockFob.Tests.Hosts.Self;

/// <summary>
/// Provides a runnable Console host for self-tests: <c>artifacts/hosts/Console/default</c> when test-hosts.ps1 built it
/// from the current sources (its manifest row's source stamp matches), otherwise a build of tests/hosts/LockFob.Host.Console
/// into a temporary directory (once per test class run).
/// </summary>
public sealed class ConsoleHostFixture : IAsyncLifetime
{
    private const string Dll = "LockFob.Host.Console.dll";
    private string? _tempDir;

#if DEBUG
    private const string Configuration = "Debug";
#else
    private const string Configuration = "Release";
#endif

    public string RepoRoot { get; private set; } = "";

    internal ManifestHost Built { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        RepoRoot = Manifest.FindRepoRoot()
            ?? throw new InvalidOperationException("Repository root (LockFob.slnx) not found; set LOCKFOB_REPO_ROOT.");
        string artifact = Path.Combine(RepoRoot, "artifacts", "hosts", "Console", "default", Dll);
        if (File.Exists(artifact) && IsCurrentBuild(RepoRoot))
        {
            Built = new ManifestHost("Console", "default", "built", artifact, null);
            return;
        }

        _tempDir = Path.Combine(Path.GetTempPath(), "lockfob-console-host-" + Guid.NewGuid().ToString("N"));
        string project = Path.Combine(RepoRoot, "tests", "hosts", "LockFob.Host.Console", "LockFob.Host.Console.csproj");
        var psi = new ProcessStartInfo(ProcessLauncher.DotnetExecutable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = RepoRoot,
        };
        // No node reuse / shared compiler server: lingering build servers would keep our redirected pipes open.
        foreach (string a in new[] { "build", project, "-c", Configuration, "-o", _tempDir, "--nologo", "-v", "q", "-nodeReuse:false", "-p:UseSharedCompilation=false" })
            psi.ArgumentList.Add(a);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("dotnet build could not be started");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(ProcessLauncher.DefaultTimeout);
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Building the Console host timed out.");
        }
        string output = await stdout + await stderr;
        string path = Path.Combine(_tempDir, Dll);
        if (process.ExitCode != 0 || !File.Exists(path))
            throw new InvalidOperationException($"Building the Console host failed (exit code {process.ExitCode}):\n{output}");
        Built = new ManifestHost("Console", "default", "built", path, null);
    }

    /// <summary>Whether the manifest's Console/default row is built from the current sources.</summary>
    private static bool IsCurrentBuild(string repoRoot)
    {
        try
        {
            ManifestFile? manifest = Manifest.TryLoad(repoRoot);
            ManifestHost? row = manifest?.Find("Console", "default");
            return manifest is not null && row is { Status: "built" } && row.Stamp == manifest.CurrentStamp(repoRoot);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_tempDir is not null)
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        return ValueTask.CompletedTask;
    }
}
