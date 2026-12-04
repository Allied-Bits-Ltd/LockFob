// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using System.Web;
using LockFob.HostScenarios;

namespace LockFob.Host.ClassicAspNet;

/// <summary>The site's application class (Global.asax): creates the server state once per app domain.</summary>
public class SiteApplication : HttpApplication
{
    private static ServerState? s_state;

    /// <summary>The state shared by all requests; created in Application_Start.</summary>
    internal static ServerState State => s_state ?? throw new InvalidOperationException("Application_Start has not run.");

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "ASP.NET binds Application_Start only as an instance method.")]
    protected void Application_Start()
    {
        HostSettings settings = HostSettings.FromEnvironment();
        var state = new ServerState("ClassicAspNet", settings.Variant);
        if (settings.Variant != "net481")
            state.SetHarnessError($"unknown LOCKFOB_HOST_VARIANT '{settings.Variant}' (expected net481)");
        s_state = state;
    }
}
