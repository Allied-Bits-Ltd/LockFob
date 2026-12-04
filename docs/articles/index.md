# Intro

LockFob is a small .NET library of asynchronous locks for code that awaits while it holds a lock. The C# `lock`
statement and `Monitor` cannot be held across an `await`, and `SemaphoreSlim` has no notion of a reader, a key or a
nested acquisition; LockFob provides four primitives with one shared, documented set of rules.

| Primitive | What it is | Read more |
| --- | --- | --- |
| <xref:LockFob.AsyncLock> | A non-reentrant FIFO mutex. | [AsyncLock](async-lock.md) |
| <xref:LockFob.AsyncKeyedLock`1> | One FIFO mutex per key; different keys never wait for each other. | [AsyncKeyedLock](async-keyed-lock.md) |
| <xref:LockFob.AsyncReaderWriterLock> | Shared read, exclusive write, upgradeable read with atomic upgrade, and downgrade. | [AsyncReaderWriterLock](async-reader-writer-lock.md) |
| <xref:LockFob.ReentrantAsyncLock> | A FIFO mutex whose reentrancy is explicit and hierarchical, through scope handles. | [ReentrantAsyncLock](reentrant-async-lock.md) |

## Table of Contents

* [Getting Started](getting-started.md): Installing the package and protecting a critical section
* [AsyncLock](async-lock.md), [AsyncKeyedLock](async-keyed-lock.md),
  [AsyncReaderWriterLock](async-reader-writer-lock.md), [ReentrantAsyncLock](reentrant-async-lock.md): One page per
  primitive, with examples and the rules specific to it
* [Cancellation, Timeouts and TimeProvider](cancellation-and-timeouts.md): Giving up on a wait, the throwing and
  non-throwing overloads, and testing with a fake clock
* [Fairness and Semantics](fairness-and-semantics.md): FIFO order, direct hand-off, continuations, handles and the
  deadlocks the library cannot detect
* [Semantics](../semantics.md): The complete behaviour contract of LockFob 1.0, in one document
* [Testing and Platform Support](testing-and-platforms.md): Target frameworks, the test layers and the platforms the
  tests have been run on
* [Building, Signing and Packing](../building.md): Building the library from source
* [Change log](../../CHANGELOG.md)

The [API Reference](xref:LockFob) documents every public type and member. Each member's XML documentation states
its own part of the contract; [Semantics](../semantics.md) restates it in one place.
