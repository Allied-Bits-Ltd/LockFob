// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.Host.Maui.WinUI;

/// <summary>The WinUI application; an exception that reaches the UI dispatcher becomes a harness error (exit code 2).</summary>
public partial class App : MauiWinUIApplication
{
    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            e.Handled = true;
            MauiHost.Fail("unhandled UI thread exception: " + e.Exception);
        };
    }

    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
}
