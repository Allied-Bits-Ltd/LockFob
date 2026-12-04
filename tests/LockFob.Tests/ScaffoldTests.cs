// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

namespace LockFob.Tests;

public class ScaffoldTests
{
    [Fact]
    public void Library_AssemblyName_IsLockFob()
    {
        Assert.Equal("LockFob", typeof(LockFob.Internal.Validation).Assembly.GetName().Name);
    }

    [Fact]
    public void StrongName_PublicKeyToken_IsSet()
    {
        Assert.NotEmpty(typeof(AsyncLock).Assembly.GetName().GetPublicKeyToken()!);
    }
}
