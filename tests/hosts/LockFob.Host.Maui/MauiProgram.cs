// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.Host.Maui;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        MauiHost.Initialize();
        MauiAppBuilder builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>();
        return builder.Build();
    }
}
