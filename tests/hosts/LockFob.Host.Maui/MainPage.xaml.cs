// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.Host.Ui;

namespace LockFob.Host.Maui;

/// <summary>Once loaded, the main (UI) thread runs every scenario, writes the report and ends the process.</summary>
public partial class MainPage : ContentPage
{
    public MainPage()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object? sender, EventArgs e)
    {
        Loaded -= OnLoaded;
        int exitCode = await MauiHost.Host.RunAsync(StartTimer);
        MauiHost.Exit(exitCode);
    }

    private IDisposable StartTimer(TimeSpan interval, Action tick)
    {
        IDispatcherTimer timer = Dispatcher.CreateTimer();
        timer.Interval = interval;
        timer.IsRepeating = true;
        timer.Tick += (_, _) => tick();
        timer.Start();
        return new DisposeAction(timer.Stop);
    }
}
