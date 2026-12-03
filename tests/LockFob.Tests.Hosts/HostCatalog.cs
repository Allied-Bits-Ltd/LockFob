// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Runtime.InteropServices;
using LockFob.HostScenarios;

namespace LockFob.Tests.Hosts;

/// <summary>How the orchestrator starts a host.</summary>
internal enum LauncherKind
{
    Process,
    Server,
    IisExpress,
    Browser,
    MacApp,
}

/// <summary>One (host, variant) row of the catalog.</summary>
/// <param name="Platforms">OSes the entry runs on; null = all.</param>
/// <param name="ExpectedContextType">Expected <c>contextType</c> of the report (null = no synchronization context).</param>
/// <param name="Scenarios">Every scenario the report must contain, and no others.</param>
/// <param name="ExtraCheck">Host-specific check of the report; returns a problem or null.</param>
internal sealed record HostEntry(
    string Host,
    string Variant,
    OSPlatform[]? Platforms,
    string? ExpectedContextType,
    IReadOnlyList<string> Scenarios,
    Func<HostReport, string?> ExtraCheck,
    LauncherKind Launcher)
{
    public string Id => Host + "/" + Variant;

    /// <summary>Concurrent requests of each burst load scenario (*.KeyedBurst, *.ReaderWriterBurst, *.StarvedPool).</summary>
    public int BurstRequests { get; init; } = 200;

    public bool RunsOnCurrentOs => Platforms is null || Array.Exists(Platforms, RuntimeInformation.IsOSPlatform);

    public string PlatformNames => Platforms is null ? "all" : string.Join(" or ", Array.ConvertAll(Platforms, Name));

    private static string Name(OSPlatform p) =>
        p == OSPlatform.Windows ? "Windows" : p == OSPlatform.Linux ? "Linux" : p == OSPlatform.OSX ? "macOS" : p.ToString();
}

/// <summary>The fixed host catalog: the orchestrator's source of truth. Adding a host is one entry here.</summary>
internal static class HostCatalog
{
    private static readonly Func<HostReport, string?> NoExtraCheck = _ => null;

    private static readonly OSPlatform[] Windows = [OSPlatform.Windows];

    private static readonly OSPlatform[] MacOS = [OSPlatform.OSX];

    private const string WinFormsContext = "System.Windows.Forms.WindowsFormsSynchronizationContext";
    private const string WpfContext = "System.Windows.Threading.DispatcherSynchronizationContext";
    private const string MauiWindowsContext = "Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext";
    private const string MauiMacCatalystContext = "UIKit.UIKitSynchronizationContext";
    private const string AspNetContext = "System.Web.AspNetSynchronizationContext";
    private const string NetCoreTarget = ".NETCoreApp,Version=v10.0";
    private const string NetStandardTarget = ".NETStandard,Version=v2.0";

    private static string[] Common(params string[] own) => [.. CommonScenarios.Names, .. own];

    /// <summary>Scenarios of the UI hosts (UiScenarios in tests/hosts/Shared).</summary>
    private static string[] Ui() => Common("Ui.TimerKeepsTicking", "Ui.BackgroundReleaseResumesOnUi", "Ui.HoldAcrossUiAwaits");

    private static readonly HostEntry[] s_all =
    [
        new("Console", "default", null, null, Common("Console.ParallelContention"), NoExtraCheck, LauncherKind.Process),
        new("Console", "servergc", null, null, Common("Console.ParallelContention"), NoExtraCheck, LauncherKind.Process),
        new("Console", "restricted-pool", null, null, Common("Console.ParallelContention"), NoExtraCheck, LauncherKind.Process),
        new("Aot", "default", null, null, Common(), AotCheck, LauncherKind.Process),
        new("Worker", "default", null, null, Common("Worker.ContendingServices", "Worker.ShutdownCancelsWaits"), NoExtraCheck, LauncherKind.Process),
        new("AspNetCore", "default", null, null,
            Common("AspNetCore.KeyedBurst", "AspNetCore.ReaderWriterBurst", "AspNetCore.StarvedPool", "AspNetCore.AbortedRequests"),
            NoExtraCheck, LauncherKind.Server),
        new("WinForms", "net10", Windows, WinFormsContext, Ui(), LibraryTarget(NetCoreTarget), LauncherKind.Process),
        new("WinForms", "net481", Windows, WinFormsContext, Ui(), LibraryTarget(NetStandardTarget), LauncherKind.Process),
        new("Wpf", "net10", Windows, WpfContext, Ui(), LibraryTarget(NetCoreTarget), LauncherKind.Process),
        new("Wpf", "net481", Windows, WpfContext, Ui(), LibraryTarget(NetStandardTarget), LauncherKind.Process),
        new("ClassicAspNet", "net481", Windows, AspNetContext,
            Common("Classic.KeyedBurst", "Classic.ReaderWriterBurst", "Classic.AbortedRequests"),
            LibraryTarget(NetStandardTarget), LauncherKind.IisExpress) { BurstRequests = 100 },
        new("Maui", "windows", Windows, MauiWindowsContext, Ui(), NoExtraCheck, LauncherKind.Process),
        new("Maui", "maccatalyst", MacOS, MauiMacCatalystContext, Ui(), NoExtraCheck, LauncherKind.MacApp),
        new("BlazorWasm", "default", null, null, Common(), BrowserCheck, LauncherKind.Browser),
    ];

    public static IReadOnlyList<HostEntry> All => s_all;

    public static HostEntry Find(string host, string variant) =>
        Array.Find(s_all, e => e.Host == host && e.Variant == variant)
        ?? throw new ArgumentException($"No catalog entry {host}/{variant}.", nameof(host));

    private static Func<HostReport, string?> LibraryTarget(string expected) =>
        r => r.LibraryTarget == expected ? null : $"libraryTarget '{r.LibraryTarget}', expected '{expected}'";

    private static string? BrowserCheck(HostReport r) =>
        r.IsBrowser && !r.IsMultithreaded ? null : $"isBrowser {r.IsBrowser}, isMultithreaded {r.IsMultithreaded}; expected isBrowser true, isMultithreaded false";

    private static string? AotCheck(HostReport r) =>
        r.Framework.Contains(".NET", StringComparison.Ordinal) ? null : $"framework '{r.Framework}' does not contain '.NET'";
}
