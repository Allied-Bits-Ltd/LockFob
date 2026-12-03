// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Windows;
using System.Windows.Threading;
using LockFob.Host.Ui;

namespace LockFob.Host.Wpf;

/// <summary>A small real window; once rendered, the UI thread runs every scenario, writes the report and shuts down.</summary>
public partial class MainWindow : Window
{
    private readonly UiHost _host;

    internal MainWindow(UiHost host)
    {
        _host = host;
        InitializeComponent();
        ContentRendered += OnContentRendered;
    }

    private async void OnContentRendered(object? sender, EventArgs e)
    {
        ContentRendered -= OnContentRendered;
        int exitCode = await _host.RunAsync(StartTimer);
        Close();
        Application.Current.Shutdown(exitCode);
    }

    private static IDisposable StartTimer(TimeSpan interval, Action tick)
    {
        var timer = new DispatcherTimer { Interval = interval };
        timer.Tick += (_, _) => tick();
        timer.Start();
        return new DisposeAction(timer.Stop);
    }
}
