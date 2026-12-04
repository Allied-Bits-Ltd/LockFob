// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.Host.Maui;

public partial class App : Application
{
    public App()
    {
        InitializeComponent();
    }

    /// <summary>One small window in the top-left corner of the screen.</summary>
    protected override Window CreateWindow(IActivationState? activationState) =>
        new(new MainPage()) { Title = "LockFob MAUI host", X = 0, Y = 0, Width = 360, Height = 160 };
}
