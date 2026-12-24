// Copyright (c) 2025 Contributors to the Eclipse Foundation
//
// See the NOTICE file(s) distributed with this work for additional
// information regarding copyright ownership.
//
// This program and the accompanying materials are made available under the
// terms of the Apache Software License 2.0 which is available at
// https://www.apache.org/licenses/LICENSE-2.0, or the MIT license
// which is available at https://opensource.org/licenses/MIT.
//
// SPDX-License-Identifier: Apache-2.0 OR MIT

using Iceoryx2.ErrorHandling;
using Iceoryx2.Native;
using Iceoryx2.SafeHandles;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Iceoryx2;

/// <summary>
/// A listener that can receive event notifications from notifiers.
/// Listeners receive lightweight event IDs without payload data.
/// </summary>
/// <remarks>
/// <para>
/// Every notification is returned as one <see cref="EventId"/>: an id that was notified
/// N times is returned N times.
/// </para>
/// <para>
/// A wait drains all pending notifications of the native listener into this object and
/// returns one of them; the following waits return the buffered ones before asking the
/// native listener again. Therefore, inside a <see cref="WaitSet"/> callback, call
/// <see cref="TryWait"/> until it returns null: the WaitSet does not wake again for
/// events that are already buffered here.
/// </para>
/// <para>
/// Only one thread at a time waits on the native listener; concurrent waits queue behind
/// it and also receive the events it buffers. <see cref="TryWait"/> never queues.
/// </para>
/// </remarks>
public sealed class Listener : IDisposable
{
    // Held in a static field so the delegate cannot be collected while native code uses it.
    private static readonly Iox2NativeMethods.iox2_listener_wait_all_callback CollectCallback = Collect;

    // Drained but not yet returned events. Guarded by locking the queue itself;
    // the lock is never held during a native call.
    private readonly Queue<PendingEvent> _pending = new();

    // Serializes native waits, so that no thread blocks in native code while another one
    // is about to buffer events. Neither this nor _disposing is ever disposed, because
    // waiting threads may still use them after Dispose().
    private readonly SemaphoreSlim _waitGate = new(1, 1);
    private readonly CancellationTokenSource _disposing = new();
    private SafeListenerHandle _handle;
    private volatile bool _disposed;

    internal Listener(SafeListenerHandle handle)
    {
        _handle = handle ?? throw new ArgumentNullException(nameof(handle));
    }

    /// <summary>
    /// Tries to receive an event without blocking.
    /// </summary>
    /// <remarks>
    /// A wait drains the native listener into this object. Inside a <see cref="WaitSet"/>
    /// callback, call this method until it returns null, because the WaitSet does not wake
    /// again for events that are already buffered here.
    /// <para>
    /// If another thread is currently waiting on this listener and nothing is buffered,
    /// this method returns null instead of waiting for that thread. The events which that
    /// thread buffers do not wake a <see cref="WaitSet"/>, so do not combine a WaitSet with
    /// other threads waiting on the same listener.
    /// </para>
    /// </remarks>
    /// <returns>
    /// On success, returns the EventId if one was received, or null if no event was available.
    /// On error, returns an error code.
    /// </returns>
    public Result<EventId?, Iox2Error> TryWait()
    {
        ThrowIfDisposed();

        return Wait(
            TimeSpan.Zero,
            static (ref IntPtr handle, out ulong count, IntPtr context, TimeSpan _) =>
                Iox2NativeMethods.iox2_listener_try_wait(ref handle, out count, CollectCallback, context));
    }

    /// <summary>
    /// Waits for an event with a timeout.
    /// </summary>
    /// <param name="timeout">
    /// The maximum time to wait for an event, including the time spent queued behind other
    /// waiting threads. Negative values are treated as zero.
    /// </param>
    /// <returns>
    /// On success, returns the EventId if one was received, or null if the timeout elapsed.
    /// On error, returns an error code.
    /// </returns>
    public Result<EventId?, Iox2Error> TimedWait(TimeSpan timeout)
    {
        ThrowIfDisposed();

        return Wait(
            timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout,
            static (ref IntPtr handle, out ulong count, IntPtr context, TimeSpan remaining) =>
                Iox2NativeMethods.iox2_listener_timed_wait(
                    ref handle,
                    out count,
                    CollectCallback,
                    context,
                    (ulong)(remaining.Ticks / TimeSpan.TicksPerSecond),
                    (uint)(remaining.Ticks % TimeSpan.TicksPerSecond * 100)));
    }

    /// <summary>
    /// Asynchronously waits for an event with a timeout.
    /// This method offloads the blocking native call to a background thread.
    /// </summary>
    /// <param name="timeout">
    /// The maximum time to wait for an event. Negative values are treated as zero.
    /// </param>
    /// <param name="cancellationToken">Optional cancellation token to cancel the wait operation.</param>
    /// <returns>
    /// On success, returns the EventId if one was received, or null if the timeout elapsed.
    /// On error, returns an error code.
    /// </returns>
    public Task<Result<EventId?, Iox2Error>> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return TimedWait(timeout);
        }, cancellationToken);
    }

    /// <summary>
    /// Asynchronously waits for an event indefinitely.
    /// This method offloads the blocking native call to a background thread.
    /// </summary>
    /// <param name="cancellationToken">Optional cancellation token to cancel the wait operation.</param>
    /// <returns>
    /// On success, returns the received EventId.
    /// On error, returns an error code.
    /// </returns>
    public Task<Result<EventId, Iox2Error>> WaitAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return BlockingWait();
        }, cancellationToken);
    }

    /// <summary>
    /// Blocks until an event is received.
    /// Consider using WaitAsync() for better thread pool utilization.
    /// </summary>
    /// <returns>
    /// On success, returns the received EventId.
    /// On error, returns an error code.
    /// </returns>
    public Result<EventId, Iox2Error> BlockingWait()
    {
        ThrowIfDisposed();

        while (true)
        {
            var result = Wait(
                null,
                static (ref IntPtr handle, out ulong count, IntPtr context, TimeSpan _) =>
                    Iox2NativeMethods.iox2_listener_blocking_wait(ref handle, out count, CollectCallback, context));

            if (!result.IsOk)
                return Result<EventId, Iox2Error>.Err(result.Match(_ => Iox2Error.WaitFailed, error => error));

            // The native wait may wake up without any event; wait again in that case.
            var eventId = result.Unwrap();
            if (eventId.HasValue)
                return Result<EventId, Iox2Error>.Ok(eventId.Value);
        }
    }

    /// <summary>
    /// Gets the internal handle (for internal use by WaitSet).
    /// </summary>
    internal IntPtr GetHandle()
    {
        ThrowIfDisposed();
        return _handle.DangerousGetHandle();
    }

    /// <summary>
    /// Disposes of the resources used by the Listener instance.
    /// </summary>
    /// <remarks>
    /// Waits queued behind another thread end with <see cref="ObjectDisposedException"/>.
    /// Dispose does not wake a thread that is already blocked in a native wait; the native
    /// listener is released once that wait returns.
    /// </remarks>
    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _disposing.Cancel();
            _handle?.Dispose();
        }
    }

    /// <summary>
    /// Returns a buffered event if there is one; otherwise drains the native listener
    /// with <paramref name="nativeWait"/> and returns the first drained event.
    /// </summary>
    /// <param name="timeout">
    /// Non-negative limit for queuing and native wait together; null waits indefinitely.
    /// </param>
    /// <param name="nativeWait">The native wait; receives the time left of the timeout.</param>
    private Result<EventId?, Iox2Error> Wait(TimeSpan? timeout, NativeWait nativeWait)
    {
        try
        {
            if (TryTakeBuffered(out var buffered))
                return Result<EventId?, Iox2Error>.Ok(buffered);

            var clock = Stopwatch.StartNew();
            if (!TryEnterGate(timeout, clock))
            {
                return Result<EventId?, Iox2Error>.Ok(
                    TryTakeBuffered(out buffered) ? buffered : null);
            }

            try
            {
                // The previous gate holder may have buffered events.
                if (TryTakeBuffered(out buffered))
                    return Result<EventId?, Iox2Error>.Ok(buffered);

                ThrowIfDisposed();

                var remaining = (timeout ?? TimeSpan.Zero) - clock.Elapsed;
                return DrainNative(nativeWait, remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            }
            finally
            {
                _waitGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // Only Dispose() cancels the gate wait.
            throw new ObjectDisposedException(nameof(Listener));
        }
        catch (ObjectDisposedException)
        {
            throw;
        }
        catch (Exception)
        {
            return Result<EventId?, Iox2Error>.Err(Iox2Error.WaitFailed);
        }
    }

    private bool TryEnterGate(TimeSpan? timeout, Stopwatch clock)
    {
        if (timeout is not { } limit)
        {
            _waitGate.Wait(_disposing.Token);
            return true;
        }

        while (true)
        {
            // SemaphoreSlim accepts at most int.MaxValue ms, so long timeouts take several rounds.
            var remaining = Math.Ceiling((limit - clock.Elapsed).TotalMilliseconds);
            var milliseconds = (int)Math.Clamp(remaining, 0, int.MaxValue);
            if (_waitGate.Wait(milliseconds, _disposing.Token))
                return true;
            if (clock.Elapsed >= limit)
                return false;
        }
    }

    // Must be called while holding the gate.
    private Result<EventId?, Iox2Error> DrainNative(NativeWait nativeWait, TimeSpan remaining)
    {
        var drain = new Drain();
        var context = CallbackContext.Pin(drain);
        var referenced = false;
        int result;
        ulong notifications;
        try
        {
            // Keeps a concurrent Dispose() from dropping the listener during the call.
            _handle.DangerousAddRef(ref referenced);
            var listenerHandle = _handle.DangerousGetHandle();
            result = nativeWait(ref listenerHandle, out notifications, context, remaining);
        }
        finally
        {
            if (referenced)
                _handle.DangerousRelease();
            CallbackContext.Unpin<Drain>(context);
        }

        var failed = result != Iox2NativeMethods.IOX2_OK || drain.Failure != null;

        // Events delivered before a failure stay queued.
        EventId? first = null;
        lock (_pending)
        {
            foreach (var pending in drain.Events)
                _pending.Enqueue(pending);

            if (!failed && _pending.Count > 0)
                first = TakeFirst(_pending);
        }

        if (drain.Failure != null)
        {
            return Result<EventId?, Iox2Error>.Err(
                Iox2Error.FromKind(Iox2ErrorKind.WaitFailed, drain.Failure.Message));
        }

        // Notifications without any delivered event mean the callback lost them.
        if (failed || (notifications > 0 && drain.Events.Count == 0))
            return Result<EventId?, Iox2Error>.Err(Iox2Error.WaitFailed);

        return Result<EventId?, Iox2Error>.Ok(first);
    }

    private bool TryTakeBuffered(out EventId eventId)
    {
        lock (_pending)
        {
            var available = _pending.Count > 0;
            eventId = available ? TakeFirst(_pending) : default;
            return available;
        }
    }

    // Must be called while holding the lock of a non-empty queue.
    private static EventId TakeFirst(Queue<PendingEvent> queue)
    {
        var head = queue.Peek();
        if (--head.Remaining == 0)
            queue.Dequeue();
        return head.Id;
    }

    private static void Collect(IntPtr eventIdPtr, ulong count, IntPtr context)
    {
        Drain? drain = null;
        try
        {
            drain = CallbackContext.Peek<Drain>(context);
            if (drain is null || count == 0)
                return;

            var nativeEventId = Marshal.PtrToStructure<Iox2NativeMethods.iox2_event_id_t>(eventIdPtr);
            drain.Events.Add(new PendingEvent(EventId.FromNative(nativeEventId), count));
        }
        catch (Exception ex)
        {
            // Must not cross the FFI boundary; Wait turns it into an error.
            if (drain != null)
                drain.Failure = ex;
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(Listener));
    }

    private delegate int NativeWait(
        ref IntPtr listenerHandle, out ulong notifications, IntPtr context, TimeSpan remaining);

    private sealed class Drain
    {
        public List<PendingEvent> Events { get; } = new();

        public Exception? Failure { get; set; }
    }

    private sealed class PendingEvent
    {
        public PendingEvent(EventId id, ulong remaining)
        {
            Id = id;
            Remaining = remaining;
        }

        public EventId Id { get; }

        public ulong Remaining { get; set; }
    }
}