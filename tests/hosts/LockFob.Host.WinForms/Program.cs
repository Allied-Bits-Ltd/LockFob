// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Windows.Forms;
using LockFob.Host.Ui;
using LockFob.HostScenarios;

namespace LockFob.Host.WinForms;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        HostSettings settings = HostSettings.FromEnvironment();
        if (settings.ResultsPath is null)
        {
            Console.Error.WriteLine(UiHost.Usage("WinForms"));
            return 2;
        }

        var host = new UiHost("WinForms", typeof(WindowsFormsSynchronizationContext), settings);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Environment.Exit(host.ReportHarnessError("unhandled exception: " + e.ExceptionObject));
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            host.ReportHarnessError("unhandled UI thread exception: " + e.Exception);
            Application.Exit();
        };

        try
        {
            Application.EnableVisualStyles();
            using var form = new MainForm(host);
            Application.Run(form);
        }
        catch (Exception ex)
        {
            return host.ReportHarnessError("message loop failed: " + ex);
        }
        return host.ExitCode;
    }
}
