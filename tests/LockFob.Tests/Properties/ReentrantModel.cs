// Copyright (c) Allied Bits Ltd.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root.

#if NET
using System.Globalization;

namespace LockFob.Tests.Properties;

/// <summary>
/// Sequential reference of <see cref="ReentrantAsyncLock"/>: a tree of nodes (node 0 is the lock's root). Each
/// node has at most one active child and a FIFO queue of waiters. A request through a node enters immediately
/// iff the node has no active child and no queued waiter; otherwise it queues there. Acquiring through a
/// disposed scope throws <see cref="ObjectDisposedException"/>. Disposing a scope requests its release;
/// <see cref="Advance"/> grants the head waiter of a node without an active child, or else releases a disposed
/// scope and re-examines its parent (deferred release cascade).
/// </summary>
internal sealed class ReentrantModel
{
    public ReentrantModel()
    {
        Nodes.Add(new Node(0, null));
    }

    /// <summary>Gets all nodes ever created, indexed by id; node 0 is the root.</summary>
    public List<Node> Nodes { get; } = [];

    public Node Root => Nodes[0];

    public static bool CanEnter(Node node) => node.Child is null && node.Queue.Count == 0 && !node.Released;

    public Node Enter(Node parent)
    {
        if (!CanEnter(parent))
        {
            throw new InvalidOperationException("Model: enter while not enterable.");
        }

        return CreateChild(parent);
    }

    /// <summary>Requests the release of <paramref name="scope"/>; returns the grant it caused, if any.</summary>
    public (int RequestId, Node Child)? Dispose(Node scope)
    {
        if (scope.Disposed)
        {
            return null;
        }

        scope.Disposed = true;
        return Advance(scope);
    }

    /// <summary>Removes a queued waiter of <paramref name="node"/>; returns the grant that caused, if any.</summary>
    public (int RequestId, Node Child)? Remove(Node node, int requestId)
    {
        if (!node.Queue.Remove(requestId))
        {
            throw new InvalidOperationException("Model: removing a request that is not queued.");
        }

        return Advance(node);
    }

    /// <summary>The grant rule and deferred-release cascade (at most one grant).</summary>
    public (int RequestId, Node Child)? Advance(Node node)
    {
        while (true)
        {
            if (node.Child is not null || node.Released)
            {
                return null;
            }

            if (node.Queue.Count > 0)
            {
                int requestId = node.Queue[0];
                node.Queue.RemoveAt(0);
                return (requestId, CreateChild(node));
            }

            if (node.Parent is { } parent && node.Disposed)
            {
                node.Released = true;
                parent.Child = null;
                node = parent;
                continue;
            }

            return null;
        }
    }

    private Node CreateChild(Node parent)
    {
        var child = new Node(Nodes.Count, parent);
        Nodes.Add(child);
        parent.Child = child;
        return child;
    }

    /// <summary>One node of the model's scope tree.</summary>
    internal sealed class Node(int id, Node? parent)
    {
        public int Id { get; } = id;

        public Node? Parent { get; } = parent;

        public Node? Child { get; set; }

        public List<int> Queue { get; } = [];

        public bool Disposed { get; set; }

        public bool Released { get; set; }

        public bool IsActive => !Disposed && Child is null;

        public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"S{Id}");
    }
}

/// <summary>Drives a real <see cref="ReentrantAsyncLock"/> and a <see cref="ReentrantModel"/> with the same ops.</summary>
internal sealed class ReentrantDriver : DriverBase
{
    public const int AcquireRoot = 0;
    public const int AcquireNested = 1;
    public const int Dispose = 2;
    public const int Cancel = 3;
    public const int Advance = 4;

    private readonly ReentrantModel _model = new();
    private readonly ReentrantAsyncLock _lock;

    /// <summary>Real scopes by model node id (index 0, the root, is never handed out).</summary>
    private readonly Dictionary<int, ReentrantAsyncLock.Scope> _scopes = [];

    /// <summary>Model node created for each granted request id.</summary>
    private readonly Dictionary<int, ReentrantModel.Node> _grantedNode = [];

    public ReentrantDriver()
    {
        _lock = new ReentrantAsyncLock(Time);
    }

    protected override void Apply(Op op)
    {
        switch (op.Kind)
        {
            case AcquireRoot:
                DoAcquire(_model.Root, VariantOf(op.A), op.B);
                break;
            case AcquireNested:
                if (_model.Nodes.Count > 1)
                {
                    // Any scope ever granted, including disposed and released ones (which must throw).
                    DoAcquire(_model.Nodes[1 + (op.A % (_model.Nodes.Count - 1))], VariantOf(op.B), op.B / 8);
                }

                break;
            case Dispose:
                if (_model.Nodes.Count > 1)
                {
                    DoDispose(_model.Nodes[1 + (op.A % (_model.Nodes.Count - 1))]);
                }

                break;
            case Cancel:
                CancelOp(op.A);
                break;
            case Advance:
                AdvanceOp(op.A);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(op));
        }
    }

    protected override void OnAborted(Request r) => ApplyGrant(_model.Remove(_model.Nodes[r.Slot], r.Id));

    protected override void OnGranted(Request r)
    {
        var scope = (ReentrantAsyncLock.Scope)r.Handle!;
        ReentrantModel.Node node = _grantedNode[r.Id];
        _scopes.Add(node.Id, scope);
        if (node.Parent!.Id != 0)
        {
            Expect(ReferenceEquals(_scopes[node.Parent.Id], scope.Parent), "parent of " + node);
        }
    }

    protected override void CheckSnapshot()
    {
        ExpectEqual(_model.Root.Child is not null, _lock.IsHeld, "IsHeld");
        ExpectEqual(_model.Root.Queue.Count, _lock.QueuedCount, "root QueuedCount");
        foreach ((int id, ReentrantAsyncLock.Scope scope) in _scopes)
        {
            ReentrantModel.Node node = _model.Nodes[id];
            ExpectEqual(node.IsActive, scope.IsActive, node + ".IsActive");
            ExpectEqual(node.Queue.Count, scope.QueuedCount, node + ".QueuedCount");
            ExpectEqual(node.Disposed, scope.ReleaseRequested, node + ".ReleaseRequested");
            ExpectEqual(node.Released, scope.Released, node + ".Released");
            int? actualChild = scope.ActiveChild is null ? null : _scopes.Where(s => ReferenceEquals(s.Value, scope.ActiveChild)).Select(s => (int?)s.Key).FirstOrDefault(-1);
            ExpectEqual(node.Child?.Id, actualChild, node + ".ActiveChild");
        }
    }

    private void ApplyGrant((int RequestId, ReentrantModel.Node Child)? grant)
    {
        if (grant is { } g)
        {
            _grantedNode.Add(g.RequestId, g.Child);
            MarkGranted(Requests[g.RequestId]);
        }
    }

    private void DoAcquire(ReentrantModel.Node parent, Variant variant, int b)
    {
        bool isRoot = parent.Id == 0;
        Request r = NewRequest(isRoot ? "root" : "nested in " + parent, variant, b);
        r.Slot = parent.Id;

        if (parent.Disposed)
        {
            // Thrown synchronously, before the cancellation check, by every overload.
            r.Expected = Outcome.NotAcquired;
            ReentrantAsyncLock.Scope scope = _scopes[parent.Id];
            try
            {
                if (variant == Variant.Sync)
                {
                    _ = scope.TryLockNested(out _);
                }
                else
                {
                    CallAndBind(r, scope.LockNestedAsync, scope.LockNestedAsync, scope.TryLockNestedAsync);
                }
            }
            catch (ObjectDisposedException)
            {
                r.BindSync<ReentrantAsyncLock.Scope?>(false, null);
                return;
            }

            throw new InvalidOperationException("Model mismatch: expected ObjectDisposedException from " + r);
        }

        Admit(
            r,
            ReentrantModel.CanEnter(parent),
            () => _grantedNode.Add(r.Id, _model.Enter(parent)),
            () => parent.Queue.Add(r.Id));

        if (isRoot)
        {
            if (variant == Variant.Sync)
            {
                r.BindSync(_lock.TryLock(out ReentrantAsyncLock.Scope? s), s);
            }
            else
            {
                CallAndBind(r, _lock.LockAsync, _lock.LockAsync, _lock.TryLockAsync);
            }
        }
        else
        {
            ReentrantAsyncLock.Scope scope = _scopes[parent.Id];
            if (variant == Variant.Sync)
            {
                r.BindSync(scope.TryLockNested(out ReentrantAsyncLock.Scope? s), s);
            }
            else
            {
                CallAndBind(r, scope.LockNestedAsync, scope.LockNestedAsync, scope.TryLockNestedAsync);
            }
        }
    }

    private void DoDispose(ReentrantModel.Node node)
    {
        Note("dispose " + node);
        ApplyGrant(_model.Dispose(node));
        _scopes[node.Id].Dispose();
    }

    /// <summary>Issues the async call for <paramref name="r"/>; Try* overloads complete with a nullable scope.</summary>
    private static void CallAndBind(
        Request r,
        Func<CancellationToken, ValueTask<ReentrantAsyncLock.Scope>> wait,
        Func<TimeSpan, CancellationToken, ValueTask<ReentrantAsyncLock.Scope>> withTimeout,
        Func<TimeSpan, CancellationToken, ValueTask<ReentrantAsyncLock.Scope?>> tryWithTimeout)
    {
        if (r.Variant is Variant.TryTimeout or Variant.TryZero)
        {
            r.Bind(Invoke(r, _ => throw new InvalidOperationException(), (_, _) => throw new InvalidOperationException(), tryWithTimeout), x => x is not null);
        }
        else
        {
            r.Bind(Invoke(r, wait, withTimeout, (_, _) => throw new InvalidOperationException()), x => x is not null);
        }
    }
}
#endif
