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
    Simulator,
    Emulator,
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

    /// <summary>
    /// Scenarios this host may report as skipped (a skip of any other scenario is a failure). Empty everywhere today:
    /// every host runs every scenario of its catalog entry.
    /// </summary>
    public IReadOnlySet<string> SkippableScenarios { get; init; } = s_noSkips;

    /// <summary>Concurrent requests of each burst load scenario (*.KeyedBurst, *.ReaderWriterBurst, *.StarvedPool).</summary>
    public int BurstRequests { get; init; } = 200;

    private static readonly IReadOnlySet<string> s_noSkips = new HashSet<string>(StringComparer.Ordinal);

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
    private const string MauiIosContext = "UIKit.UIKitSynchronizationContext";
    private const string MauiAndroidContext = "Android.App.SyncContext";
    private const string AspNetContext = "System.Web.AspNetSynchronizationContext";
    private const string NetCoreTarget = ".NETCoreApp,Version=v10.0";
    private const string NetStandardTarget = ".NETStandard,Version=v2.0";

    private static string[] Common(params string[] own) => [.. CommonScenarios.Names, .. own];

    /// <summary>Scenarios of the UI hosts (UiScenarios in tests/hosts/Shared).</summary>
    private static string[] Ui() => Common("Ui.TimerKeepsTicking", "Ui.BackgroundReleaseResumesOnUi", "Ui.HoldAcrossUiAwaits");

    private static readonly HostEntry[] s_all =
    [
        new("Console", "default", null, null, Common("Console.ParallelContention"), LibraryTarget(NetCoreTarget), LauncherKind.Process),
        new("Console", "servergc", null, null, Common("Console.ParallelContention"), LibraryTarget(NetCoreTarget), LauncherKind.Process),
        new("Console", "restricted-pool", null, null, Common("Console.ParallelContention"), LibraryTarget(NetCoreTarget), LauncherKind.Process),
        new("Aot", "default", null, null, Common(), AotCheck, LauncherKind.Process),
        new("Worker", "default", null, null, Common("Worker.ContendingServices", "Worker.ShutdownCancelsWaits"),
            LibraryTarget(NetCoreTarget), LauncherKind.Process),
        new("AspNetCore", "default", null, null,
            Common("AspNetCore.KeyedBurst", "AspNetCore.ReaderWriterBurst", "AspNetCore.StarvedPool", "AspNetCore.AbortedRequests"),
            LibraryTarget(NetCoreTarget), LauncherKind.Server),
        new("WinForms", "net10", Windows, WinFormsContext, Ui(), LibraryTarget(NetCoreTarget), LauncherKind.Process),
        new("WinForms", "net481", Windows, WinFormsContext, Ui(), NetFramework(NetStandardTarget), LauncherKind.Process),
        new("Wpf", "net10", Windows, WpfContext, Ui(), LibraryTarget(NetCoreTarget), LauncherKind.Process),
        new("Wpf", "net481", Windows, WpfContext, Ui(), NetFramework(NetStandardTarget), LauncherKind.Process),
        new("ClassicAspNet", "net481", Windows, AspNetContext,
            Common("Classic.KeyedBurst", "Classic.ReaderWriterBurst", "Classic.AbortedRequests"),
            NetFramework(NetStandardTarget), LauncherKind.IisExpress) { BurstRequests = 100 },
        new("Maui", "windows", Windows, MauiWindowsContext, Ui(), NoExtraCheck, LauncherKind.Process),
        new("Maui", "maccatalyst", MacOS, MauiMacCatalystContext, Ui(), NoExtraCheck, LauncherKind.MacApp),
        new("Maui", "iossimulator", MacOS, MauiIosContext, Ui(), NoExtraCheck, LauncherKind.Simulator),
        new("Maui", "android", MacOS, MauiAndroidContext, Ui(), NoExtraCheck, LauncherKind.Emulator),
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

    /// <summary>A net481 row: the library target, and a .NET Framework runtime.</summary>
    private static Func<HostReport, string?> NetFramework(string expectedTarget)
    {
        Func<HostReport, string?> target = LibraryTarget(expectedTarget);
        return r => target(r)
            ?? (r.Framework.StartsWith(".NET Framework", StringComparison.Ordinal) ? null : $"framework '{r.Framework}', expected '.NET Framework ...'");
    }

    private static string? AotCheck(HostReport r)
    {
        if (!r.Framework.Contains(".NET", StringComparison.Ordinal))
            return $"framework '{r.Framework}' does not contain '.NET'";
        // Native AOT has no JIT: dynamic code must be reported as unsupported (null = not reported, also a failure).
        return r.DynamicCode == false ? null : $"dynamicCode {Show(r.DynamicCode)}, expected false (Native AOT)";
    }

    private static string Show(bool? value) => value switch { true => "true", false => "false", _ => "null" };
}
