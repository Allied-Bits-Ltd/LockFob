---
uid: LockFob
summary: *content
---
Asynchronous locks for .NET: <xref:LockFob.AsyncLock> (a FIFO mutex), <xref:LockFob.AsyncKeyedLock`1> (one FIFO mutex
per key), <xref:LockFob.AsyncReaderWriterLock> (a FIFO reader/writer lock with upgrade and downgrade) and
<xref:LockFob.ReentrantAsyncLock> (a FIFO mutex with explicit, hierarchical reentrancy).

Every waiting call supports cancellation and timeouts measured with an injectable <xref:System.TimeProvider>, and every
acquisition returns a small disposable handle. The behaviour contract is described in [Semantics](../semantics.md).
