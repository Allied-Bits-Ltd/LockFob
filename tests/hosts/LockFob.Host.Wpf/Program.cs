// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Windows.Threading;
using LockFob.Host.Ui;
using LockFob.HostScenarios;

namespace LockFob.Host.Wpf;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        HostSettings settings = HostSettings.FromEnvironment();
        if (settings.ResultsPath is null)
        {
            Console.Error.WriteLine(UiHost.Usage("Wpf"));
            return 2;
        }

        var host = new UiHost("Wpf", typeof(DispatcherSynchronizationContext), settings);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Environment.Exit(host.ReportHarnessError("unhandled exception: " + e.ExceptionObject));
        try
        {
            new App(host).Run();
            return host.ExitCode;
        }
        catch (Exception ex)
        {
            return host.ReportHarnessError("WPF application failed: " + ex);
        }
    }
}
