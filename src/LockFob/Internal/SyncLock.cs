// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

// The monitor type guarding each primitive's state: the dedicated System.Threading.Lock where
// available (net9+), a plain object (Monitor) elsewhere. `lock (x)` works with either.
#if NET9_0_OR_GREATER
global using SyncLock = System.Threading.Lock;
#else
global using SyncLock = System.Object;
#endif
