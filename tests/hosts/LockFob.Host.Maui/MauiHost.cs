// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.Host.Ui;
using LockFob.HostScenarios;

namespace LockFob.Host.Maui;

/// <summary>
/// Process-wide harness state of the MAUI host: the platform entry points (WinUI application, Mac Catalyst and
/// iOS app delegates) and the page share one <see cref="UiHost"/>.
/// </summary>
internal static class MauiHost
{
#if WINDOWS
    /// <summary>The variant is the platform this build targets.</summary>
    public const string Variant = "windows";

    /// <summary>The WinUI UI thread's context (installed by the Windows App SDK).</summary>
    public const string ExpectedContextType = "Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext";
#elif MACCATALYST
    /// <summary>The variant is the platform this build targets.</summary>
    public const string Variant = "maccatalyst";

    /// <summary>The UIKit main thread's context (installed by the .NET for Mac Catalyst runtime).</summary>
    public const string ExpectedContextType = "UIKit.UIKitSynchronizationContext";
#elif IOS
    /// <summary>The variant: this build targets the iOS Simulator.</summary>
    public const string Variant = "iossimulator";

    /// <summary>The UIKit main thread's context (installed by the .NET for iOS runtime).</summary>
    public const string ExpectedContextType = "UIKit.UIKitSynchronizationContext";
#endif

    private static UiHost? s_host;

    public static UiHost Host => s_host ?? throw new InvalidOperationException("The MAUI host was not initialized.");

    /// <summary>
    /// Reads the settings; without a report path prints the usage and exits with 2. From then on an unhandled exception
    /// on any thread becomes a harness-error report and exit code 2.
    /// </summary>
    public static void Initialize()
    {
        HostSettings settings = HostSettings.FromEnvironment();
        if (settings.ResultsPath is null)
        {
            Console.Error.WriteLine(UiHost.Usage("Maui", Variant));
            Environment.Exit(2);
        }

        s_host = new UiHost("Maui", Variant, ExpectedContextType, settings, static () => MainThread.IsMainThread);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Fail("unhandled exception: " + e.ExceptionObject);
    }

    /// <summary>Writes a harness-error report (unless one was written already) and exits with 2.</summary>
    public static void Fail(string error) => Exit(Host.ReportHarnessError(error));

    /// <summary>
    /// Ends the process with the report's exit code. <c>Application.Current.Quit()</c> carries no exit code: on WinUI it
    /// ends the message loop and the XAML-generated <c>Main</c> returns 0; on Mac Catalyst UIKit terminates the app with
    /// 0. The report is complete on disk when this runs (the writer renames a flushed temporary file into place), so
    /// exiting at once loses nothing.
    /// </summary>
    public static void Exit(int exitCode) => Environment.Exit(exitCode);
}
