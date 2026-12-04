// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Windows;
using System.Windows.Threading;
using LockFob.Host.Ui;

namespace LockFob.Host.Wpf;

public partial class App : Application
{
    private readonly UiHost _host;

    internal App(UiHost host)
    {
        _host = host;
        InitializeComponent();
        DispatcherUnhandledException += OnDispatcherUnhandledException;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        new MainWindow(_host).Show();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        Shutdown(_host.ReportHarnessError("unhandled dispatcher exception: " + e.Exception));
    }
}
