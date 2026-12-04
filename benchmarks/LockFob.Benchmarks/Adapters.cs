// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using DotNextExclusive = DotNext.Threading.AsyncExclusiveLock;
using DotNextRw = DotNext.Threading.AsyncReaderWriterLock;
using FobKeyed = LockFob.AsyncKeyedLock<int>;
using FobMutex = LockFob.AsyncLock;
using FobReentrant = LockFob.ReentrantAsyncLock;
using FobRw = LockFob.AsyncReaderWriterLock;
using NeoLock = NeoSmart.AsyncLock.AsyncLock;
using NitoLock = Nito.AsyncEx.AsyncLock;
using NitoRw = Nito.AsyncEx.AsyncReaderWriterLock;

namespace LockFob.Benchmarks;

/// <summary>A held lock (or a failed timed attempt, <see cref="Acquired"/> false), uniform across libraries.</summary>
/// <remarks>Struct, so LockFob's struct releasers are not boxed by the adapter layer.</remarks>
internal readonly struct Handle : IDisposable
{
    private enum Kind : byte { None, Disposable, Semaphore, DotNextExclusive, DotNextRw, FobMutex, FobKeyed, FobRead, FobWrite, FobScope }

    private readonly object? _o;
    private readonly Kind _kind;
    private readonly FobMutex.Releaser _fm;
    private readonly FobKeyed.Releaser _fk;
    private readonly FobRw.ReadReleaser _fr;
    private readonly FobRw.WriteReleaser _fw;

    private Handle(Kind kind, object? o = null, FobMutex.Releaser fm = default, FobKeyed.Releaser fk = default, FobRw.ReadReleaser fr = default, FobRw.WriteReleaser fw = default)
    {
        _kind = kind;
        _o = o;
        _fm = fm;
        _fk = fk;
        _fr = fr;
        _fw = fw;
    }

    public bool Acquired => _kind != Kind.None;

    public static Handle None => default;

    public static Handle Of(IDisposable d) => new(Kind.Disposable, d);

    public static Handle Sem(SemaphoreSlim s) => new(Kind.Semaphore, s);

    public static Handle DnX(DotNextExclusive l) => new(Kind.DotNextExclusive, l);

    public static Handle DnRw(DotNextRw l) => new(Kind.DotNextRw, l);

    public static Handle Fob(FobMutex.Releaser r) => r.IsAcquired ? new(Kind.FobMutex, fm: r) : default;

    public static Handle Fob(FobKeyed.Releaser r) => r.IsAcquired ? new(Kind.FobKeyed, fk: r) : default;

    public static Handle Fob(FobRw.ReadReleaser r) => r.IsAcquired ? new(Kind.FobRead, fr: r) : default;

    public static Handle Fob(FobRw.WriteReleaser r) => r.IsAcquired ? new(Kind.FobWrite, fw: r) : default;

    public static Handle Fob(FobReentrant.Scope? s) => s is null ? default : new(Kind.FobScope, s);

    public void Dispose()
    {
        switch (_kind)
        {
            case Kind.Disposable: ((IDisposable)_o!).Dispose(); break;
            case Kind.Semaphore: ((SemaphoreSlim)_o!).Release(); break;
            case Kind.DotNextExclusive: ((DotNextExclusive)_o!).Release(); break;
            case Kind.DotNextRw: ((DotNextRw)_o!).Release(); break;
            case Kind.FobMutex: _fm.Dispose(); break;
            case Kind.FobKeyed: _fk.Dispose(); break;
            case Kind.FobRead: _fr.Dispose(); break;
            case Kind.FobWrite: _fw.Dispose(); break;
            case Kind.FobScope: ((FobReentrant.Scope)_o!).Dispose(); break;
            default: break;
        }
    }
}

internal interface IMutexAdapter
{
    ValueTask<Handle> LockAsync(CancellationToken ct);

    /// <summary>Timed attempt; the returned handle has <see cref="Handle.Acquired"/> false on timeout.</summary>
    ValueTask<Handle> TryLockAsync(TimeSpan timeout, CancellationToken ct);
}

internal interface IKeyedAdapter
{
    ValueTask<Handle> LockAsync(int key, CancellationToken ct);

    /// <summary>Returns a description of leaked per-key state after all work completed, or null.</summary>
    string? LeakCheck();
}

internal interface IRwAdapter
{
    ValueTask<Handle> ReadAsync(CancellationToken ct);

    ValueTask<Handle> WriteAsync(CancellationToken ct);
}

// Adapter methods use the pooling builder so that the adapter layer itself adds no steady-state allocation
// (it would otherwise add one state-machine box per suspended acquisition, to every library alike).

internal sealed class FobMutexAdapter : IMutexAdapter
{
    private readonly FobMutex _l = new();

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> LockAsync(CancellationToken ct) => Handle.Fob(await _l.LockAsync(ct).ConfigureAwait(false));

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> TryLockAsync(TimeSpan timeout, CancellationToken ct) => Handle.Fob(await _l.TryLockAsync(timeout, ct).ConfigureAwait(false));
}

internal sealed class FobReentrantAdapter : IMutexAdapter
{
    private readonly FobReentrant _l = new();

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> LockAsync(CancellationToken ct) => Handle.Fob(await _l.LockAsync(ct).ConfigureAwait(false));

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> TryLockAsync(TimeSpan timeout, CancellationToken ct) => Handle.Fob(await _l.TryLockAsync(timeout, ct).ConfigureAwait(false));
}

internal sealed class SemaphoreAdapter : IMutexAdapter
{
    private readonly SemaphoreSlim _s = new(1, 1);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> LockAsync(CancellationToken ct)
    {
        await _s.WaitAsync(ct).ConfigureAwait(false);
        return Handle.Sem(_s);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> TryLockAsync(TimeSpan timeout, CancellationToken ct)
        => await _s.WaitAsync(timeout, ct).ConfigureAwait(false) ? Handle.Sem(_s) : Handle.None;
}

/// <summary>Nito.AsyncEx has no timeout API: the timeout is emulated with a CancellationTokenSource.</summary>
internal sealed class NitoAdapter : IMutexAdapter
{
    private readonly NitoLock _l = new();

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> LockAsync(CancellationToken ct) => Handle.Of(await _l.LockAsync(ct).ConfigureAwait(false));

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> TryLockAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            return Handle.Of(await _l.LockAsync(cts.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Handle.None;
        }
    }
}

internal sealed class DotNextAdapter : IMutexAdapter
{
    private readonly DotNextExclusive _l = new();

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> LockAsync(CancellationToken ct)
    {
        await _l.AcquireAsync(ct).ConfigureAwait(false);
        return Handle.DnX(_l);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> TryLockAsync(TimeSpan timeout, CancellationToken ct)
        => await _l.TryAcquireAsync(timeout, ct).ConfigureAwait(false) ? Handle.DnX(_l) : Handle.None;
}

/// <summary>NeoSmart.AsyncLock's timed API takes a callback; the timeout is emulated with a CancellationTokenSource.</summary>
internal sealed class NeoSmartAdapter : IMutexAdapter
{
    private readonly NeoLock _l = new();

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> LockAsync(CancellationToken ct) => Handle.Of(await _l.LockAsync(ct).ConfigureAwait(false));

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> TryLockAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            return Handle.Of(await _l.LockAsync(cts.Token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Handle.None;
        }
    }
}

internal sealed class FobKeyedAdapter : IKeyedAdapter
{
    private readonly FobKeyed _l = new();

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> LockAsync(int key, CancellationToken ct) => Handle.Fob(await _l.LockAsync(key, ct).ConfigureAwait(false));

    public string? LeakCheck() => _l.Count == 0 ? null : $"AsyncKeyedLock.Count = {_l.Count} after all work completed (leaked entries)";
}

internal sealed class AsyncKeyedLockAdapter : IKeyedAdapter
{
    private readonly AsyncKeyedLock.AsyncKeyedLocker<int> _l;

    public AsyncKeyedLockAdapter(bool pooled)
        => _l = pooled
            ? new AsyncKeyedLock.AsyncKeyedLocker<int>(o => { o.PoolSize = 20; o.PoolInitialFill = 1; })
            : new AsyncKeyedLock.AsyncKeyedLocker<int>();

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> LockAsync(int key, CancellationToken ct) => Handle.Of(await _l.LockAsync(key, ct).ConfigureAwait(false));

    public string? LeakCheck() => null;
}

/// <summary>Hand-rolled baseline: a fixed array of SemaphoreSlim indexed by key hash. Different keys can share a stripe (and block each other).</summary>
internal sealed class StripedSemaphoreAdapter : IKeyedAdapter
{
    private const int Stripes = 64;
    private readonly SemaphoreSlim[] _s = Enumerable.Range(0, Stripes).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> LockAsync(int key, CancellationToken ct)
    {
        var s = _s[(uint)key % Stripes];
        await s.WaitAsync(ct).ConfigureAwait(false);
        return Handle.Sem(s);
    }

    public string? LeakCheck() => null;
}

internal sealed class FobRwAdapter : IRwAdapter
{
    private readonly FobRw _l = new();

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> ReadAsync(CancellationToken ct) => Handle.Fob(await _l.ReadLockAsync(ct).ConfigureAwait(false));

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> WriteAsync(CancellationToken ct) => Handle.Fob(await _l.WriteLockAsync(ct).ConfigureAwait(false));
}

internal sealed class NitoRwAdapter : IRwAdapter
{
    private readonly NitoRw _l = new();

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> ReadAsync(CancellationToken ct) => Handle.Of(await _l.ReaderLockAsync(ct).ConfigureAwait(false));

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> WriteAsync(CancellationToken ct) => Handle.Of(await _l.WriterLockAsync(ct).ConfigureAwait(false));
}

internal sealed class DotNextRwAdapter : IRwAdapter
{
    private readonly DotNextRw _l = new();

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> ReadAsync(CancellationToken ct)
    {
        await _l.EnterReadLockAsync(ct).ConfigureAwait(false);
        return Handle.DnRw(_l);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<Handle> WriteAsync(CancellationToken ct)
    {
        await _l.EnterWriteLockAsync(ct).ConfigureAwait(false);
        return Handle.DnRw(_l);
    }
}

internal sealed record LibInfo<T>(string Name, bool ThirdParty, Func<T> Create);

/// <summary>Library registry. The bracketed text is the semantics label shown in every benchmark's parameter column.</summary>
internal static class Libs
{
    public static readonly LibInfo<IMutexAdapter>[] Mutex =
    [
        new("LockFob [FIFO, non-reentrant]", false, () => new FobMutexAdapter()),
        new("LockFob.Reentrant [FIFO, reentrant via explicit scopes]", false, () => new FobReentrantAdapter()),
        new("SemaphoreSlim(1,1) [FIFO for async-only waiters, non-reentrant]", true, () => new SemaphoreAdapter()),
        new("Nito.AsyncEx [FIFO queue, non-reentrant; timeout emulated by CTS]", true, () => new NitoAdapter()),
        new("DotNext [FIFO queue, non-reentrant]", true, () => new DotNextAdapter()),
        new("NeoSmart [reentrant, ordering unspecified; timeout emulated by CTS]", true, () => new NeoSmartAdapter()),
    ];

    public static readonly LibInfo<IKeyedAdapter>[] Keyed =
    [
        new("LockFob.Keyed [FIFO, exact-key]", false, () => new FobKeyedAdapter()),
        new("AsyncKeyedLock [SemaphoreSlim per key, exact-key, no pooling]", true, () => new AsyncKeyedLockAdapter(false)),
        new("AsyncKeyedLock+pool [SemaphoreSlim per key, exact-key, pooled]", true, () => new AsyncKeyedLockAdapter(true)),
        new("Striped SemaphoreSlim x64 [striped, NOT exact-key, hand-rolled]", true, () => new StripedSemaphoreAdapter()),
    ];

    public static readonly LibInfo<IRwAdapter>[] Rw =
    [
        new("LockFob.RW [FIFO, writer barrier]", false, () => new FobRwAdapter()),
        new("Nito.AsyncEx.RW [queue-based; ordering per library]", true, () => new NitoRwAdapter()),
        new("DotNext.RW [queue-based; ordering per library]", true, () => new DotNextRwAdapter()),
    ];

    public static IEnumerable<string> MutexNames => Mutex.Select(x => x.Name).Where(Selected);

    public static IEnumerable<string> KeyedNames => Keyed.Select(x => x.Name).Where(Selected);

    public static IEnumerable<string> RwNames => Rw.Select(x => x.Name).Where(Selected);

    /// <summary>
    /// Whether a library is timed: all of them, unless LOCKFOB_BENCH_LIBS lists name prefixes (comma-separated, e.g.
    /// "LockFob" for LockFob's own rows only, when comparing versions of LockFob). Validation always covers every library.
    /// </summary>
    public static bool Selected(string name)
    {
        string? only = Environment.GetEnvironmentVariable("LOCKFOB_BENCH_LIBS");
        return string.IsNullOrWhiteSpace(only)
            || only.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal));
    }

    public static T Create<T>(LibInfo<T>[] set, string name) => set.First(x => x.Name == name).Create();
}
