// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using LockFob.Tests.Hosts.Launchers;

namespace LockFob.Tests.Hosts.Self;

public class BrowserProfileTests
{
    [Fact]
    public void SnapName_OfSnapBinPath_IsTheFileName()
    {
        Assert.Equal("firefox", BrowserLauncher.SnapName("/snap/bin/firefox"));
    }

    [Fact]
    public void SnapName_OfWrapperScript_IsTheSnapItRuns()
    {
        // The shape of Ubuntu's /usr/bin/firefox: a shell script that execs the snap.
        string script = Path.Combine(Path.GetTempPath(), "lockfob-snap-wrapper-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(script, "#!/bin/sh\nif ! [ -x /snap/bin/firefox ]; then exit 1; fi\nexec /snap/bin/firefox \"$@\"\n");
        try
        {
            Assert.Equal("firefox", BrowserLauncher.SnapName(script));
        }
        finally
        {
            File.Delete(script);
        }
    }

    [Fact]
    public void SnapName_OfOtherFiles_IsNull()
    {
        string plain = Path.Combine(Path.GetTempPath(), "lockfob-not-snap-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(plain, "#!/bin/sh\nexec /usr/lib/firefox/firefox \"$@\"\n");
        try
        {
            Assert.Null(BrowserLauncher.SnapName(plain));
            Assert.Null(BrowserLauncher.SnapName(plain + ".missing"));
        }
        finally
        {
            File.Delete(plain);
        }
    }
}
