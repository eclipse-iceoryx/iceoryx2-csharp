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

using Iceoryx2.SafeHandles;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Iceoryx2;

/// <summary>
/// WaitSet provides event multiplexing for iceoryx2 ports (Listeners, Subscribers, etc.).
/// Similar to epoll/select/kqueue, it allows waiting on multiple event sources with a single blocking call.
/// Works cross-platform on Windows (via custom implementation), macOS (kqueue), and Linux (epoll).
/// </summary>
public sealed class WaitSet : IDisposable
{
    private SafeWaitSetHandle _handle;
    private bool _disposed;

    private static readonly Native.Iox2NativeMethods.iox2_waitset_run_callback s_singleCallbackTrampoline =
        (attachmentIdHandle, contextPtr) =>
        {
            var callback = Native.CallbackContext.Peek<Func<WaitSetAttachmentId, CallbackProgression>>(contextPtr);
            if (callback is null)
                return Native.Iox2NativeMethods.iox2_callback_progression_e.STOP;
            try
            {
                using var attachmentId = new WaitSetAttachmentId(new SafeWaitSetAttachmentIdHandle(attachmentIdHandle));
                return (Native.Iox2NativeMethods.iox2_callback_progression_e)callback(attachmentId);
            }
            catch
            {
                return Native.Iox2NativeMethods.iox2_callback_progression_e.STOP;
            }
        };

    private sealed record WaitSetRunContext(
        Func<WaitSetAttachmentId, CallbackProgression> Callback,
        bool DisposeAttachments);

    private static readonly Native.Iox2NativeMethods.iox2_waitset_run_callback s_runCallbackTrampoline =
        (attachmentIdHandle, contextPtr) =>
        {
            var ctx = Native.CallbackContext.Peek<WaitSetRunContext>(contextPtr);
            if (ctx is null)
                return Native.Iox2NativeMethods.iox2_callback_progression_e.STOP;
            try
            {
                var attachmentId = new WaitSetAttachmentId(new SafeWaitSetAttachmentIdHandle(attachmentIdHandle));
                if (ctx.DisposeAttachments)
                {
                    using (attachmentId)
                    {
                        return (Native.Iox2NativeMethods.iox2_callback_progression_e)ctx.Callback(attachmentId);
                    }
                }
                return (Native.Iox2NativeMethods.iox2_callback_progression_e)ctx.Callback(attachmentId);
            }
            catch
            {
                return Native.Iox2NativeMethods.iox2_callback_progression_e.STOP;
            }
        };

    internal WaitSet(SafeWaitSetHandle handle)
    {
        _handle = handle ?? throw new ArgumentNullException(nameof(handle));
    }

    /// <summary>
    /// Returns true if the WaitSet has no attachments.
    /// </summary>
    public bool IsEmpty
    {
        get
        {
            ThrowIfDisposed();
            var handle = _handle.DangerousGetHandle();
            return Native.Iox2NativeMethods.iox2_waitset_is_empty(ref handle);
        }
    }

    /// <summary>
    /// Returns the number of current attachments.
    /// </summary>
    public ulong Length
    {
        get
        {
            ThrowIfDisposed();
            var handle = _handle.DangerousGetHandle();
            return (ulong)Native.Iox2NativeMethods.iox2_waitset_len(ref handle);
        }
    }

    /// <summary>
    /// Returns the maximum number of attachments this WaitSet can hold.
    /// </summary>
    public ulong Capacity
    {
        get
        {
            ThrowIfDisposed();
            var handle = _handle.DangerousGetHandle();
            return (ulong)Native.Iox2NativeMethods.iox2_waitset_capacity(ref handle);
        }
    }

    /// <summary>
    /// Returns the signal handling mode configured for this WaitSet: either
    /// <see cref="Iceoryx2.SignalHandlingMode.TerminationAndInterrupt"/> or
    /// <see cref="Iceoryx2.SignalHandlingMode.Disabled"/>.
    /// </summary>
    public SignalHandlingMode SignalHandlingMode
    {
        get
        {
            ThrowIfDisposed();
            var handle = _handle.DangerousGetHandle();
            var mode = Native.Iox2NativeMethods.iox2_waitset_signal_handling_mode(ref handle);
            return mode == Native.Iox2NativeMethods.iox2_signal_handling_mode_e.DISABLED
                ? SignalHandlingMode.Disabled
                : SignalHandlingMode.TerminationAndInterrupt;
        }
    }

    /// <summary>
    /// Attaches a Listener for event notifications.
    /// The WaitSet will wake up when the Listener receives an event.
    /// </summary>
    /// <param name="listener">The listener to attach.</param>
    /// <returns>Result containing the guard on success, or an error.</returns>
    /// <remarks>
    /// Dispose the returned guard and this WaitSet before the listener: first the guard, then
    /// the WaitSet, then the listener. Otherwise the native library can abort the process.
    /// </remarks>
    public Result<WaitSetGuard, Iox2Error> AttachNotification(Listener listener)
    {
        ThrowIfDisposed();
        if (listener == null)
            throw new ArgumentNullException(nameof(listener));

        var waitsetHandle = _handle.DangerousGetHandle();
        var listenerHandle = listener.GetHandle();

        // Get file descriptor from listener
        var fd = Native.Iox2NativeMethods.iox2_listener_get_file_descriptor(ref listenerHandle);
        // Note: fd can be 0 (stdin), which is valid on Unix. Invalid fd is typically -1
        // We check for negative values by casting to long (to handle 64-bit pointers)
        if (fd.ToInt64() < 0)
            return Result<WaitSetGuard, Iox2Error>.Err(Iox2Error.WaitSetAttachmentFailed);

        var result = Native.Iox2NativeMethods.iox2_waitset_attach_notification(
            ref waitsetHandle,
            fd,
            IntPtr.Zero,
            out var guardHandle);

        if (result != Native.Iox2NativeMethods.IOX2_OK)
        {
            return Result<WaitSetGuard, Iox2Error>.Err(Iox2Error.WaitSetAttachmentFailed);
        }

        return Result<WaitSetGuard, Iox2Error>.Ok(new WaitSetGuard(new SafeWaitSetGuardHandle(guardHandle)));
    }

    /// <summary>
    /// Attaches a Listener with a deadline.
    /// The WaitSet will wake up when the Listener receives an event OR when the deadline expires.
    /// </summary>
    /// <param name="listener">The listener to attach.</param>
    /// <param name="deadline">The deadline duration.</param>
    /// <returns>Result containing the guard on success, or an error.</returns>
    /// <remarks>
    /// Dispose the returned guard and this WaitSet before the listener: first the guard, then
    /// the WaitSet, then the listener. Otherwise the native library can abort the process.
    /// </remarks>
    public Result<WaitSetGuard, Iox2Error> AttachDeadline(Listener listener, TimeSpan deadline)
    {
        ThrowIfDisposed();
        if (listener == null)
            throw new ArgumentNullException(nameof(listener));

        var waitsetHandle = _handle.DangerousGetHandle();
        var listenerHandle = listener.GetHandle();

        // Get file descriptor from listener
        var fd = Native.Iox2NativeMethods.iox2_listener_get_file_descriptor(ref listenerHandle);
        // Note: fd can be 0 (stdin), which is valid on Unix. Invalid fd is typically -1
        // We check for negative values by casting to long (to handle 64-bit pointers)
        if (fd.ToInt64() < 0)
            return Result<WaitSetGuard, Iox2Error>.Err(Iox2Error.WaitSetAttachmentFailed);

        var seconds = (ulong)deadline.TotalSeconds;
        var nanoseconds = (uint)((deadline.TotalSeconds - seconds) * 1_000_000_000);

        var result = Native.Iox2NativeMethods.iox2_waitset_attach_deadline(
            ref waitsetHandle,
            fd,
            seconds,
            nanoseconds,
            IntPtr.Zero,
            out var guardHandle);

        if (result != Native.Iox2NativeMethods.IOX2_OK)
        {
            return Result<WaitSetGuard, Iox2Error>.Err(Iox2Error.WaitSetAttachmentFailed);
        }

        return Result<WaitSetGuard, Iox2Error>.Ok(new WaitSetGuard(new SafeWaitSetGuardHandle(guardHandle)));
    }

    /// <summary>
    /// Attaches a periodic interval timer.
    /// The WaitSet will wake up at regular intervals specified by the interval duration.
    /// </summary>
    /// <param name="interval">The interval duration.</param>
    /// <returns>Result containing the guard on success, or an error.</returns>
    public Result<WaitSetGuard, Iox2Error> AttachInterval(TimeSpan interval)
    {
        ThrowIfDisposed();

        var waitsetHandle = _handle.DangerousGetHandle();
        var seconds = (ulong)interval.TotalSeconds;
        var nanoseconds = (uint)((interval.TotalSeconds - seconds) * 1_000_000_000);

        var result = Native.Iox2NativeMethods.iox2_waitset_attach_interval(
            ref waitsetHandle,
            seconds,
            nanoseconds,
            IntPtr.Zero,
            out var guardHandle);

        if (result != Native.Iox2NativeMethods.IOX2_OK)
        {
            return Result<WaitSetGuard, Iox2Error>.Err(Iox2Error.WaitSetAttachmentFailed);
        }

        return Result<WaitSetGuard, Iox2Error>.Ok(new WaitSetGuard(new SafeWaitSetGuardHandle(guardHandle)));
    }

    /// <summary>
    /// Waits for and processes WaitSet events in a loop.
    /// This method blocks until one of the following occurs:
    /// - Stop() is called
    /// - A signal (SIGINT/SIGTERM) is received (if signal handling is enabled)
    /// - The callback returns CallbackProgression.Stop
    /// </summary>
    /// <param name="callback">
    /// Callback invoked for each event. Receives the WaitSetAttachmentId which must be disposed.
    /// Return CallbackProgression.Continue to keep processing, or CallbackProgression.Stop to exit.
    /// </param>
    /// <returns>Result indicating why the wait loop ended, or an error.</returns>
    /// <remarks>
    /// Call this method on the main thread if signals shall end it. On another thread, such as
    /// in Task.Run, SIGINT and SIGTERM are usually noticed only when the next event arrives. There,
    /// call <see cref="WaitAndProcessOnce(Func{WaitSetAttachmentId, CallbackProgression}, TimeSpan)"/>
    /// in a loop instead.
    /// </remarks>
    public Result<WaitSetRunResult, Iox2Error> WaitAndProcess(Func<WaitSetAttachmentId, CallbackProgression> callback)
    {
        return WaitAndProcessInternal(callback, disposeAttachments: true);
    }    /// <summary>
         /// Waits for ONE event and processes it, then returns.
         /// Useful for event loops where you want explicit control over each iteration.
         /// </summary>
         /// <param name="callback">
         /// Callback invoked for the event. Receives the WaitSetAttachmentId which must be disposed.
         /// Return CallbackProgression.Continue to process the event, or CallbackProgression.Stop to skip it.
         /// </param>
         /// <returns>Result indicating the outcome, or an error.</returns>
    public Result<WaitSetRunResult, Iox2Error> WaitAndProcessOnce(Func<WaitSetAttachmentId, CallbackProgression> callback)
    {
        ThrowIfDisposed();
        if (callback == null)
            throw new ArgumentNullException(nameof(callback));

        var waitsetHandle = _handle.DangerousGetHandle();
        var contextPtr = Native.CallbackContext.Pin(callback);

        try
        {
            var result = Native.Iox2NativeMethods.iox2_waitset_wait_and_process_once(
                ref waitsetHandle,
                s_singleCallbackTrampoline,
                contextPtr,
                out var runResult);

            if (result != Native.Iox2NativeMethods.IOX2_OK)
            {
                return Result<WaitSetRunResult, Iox2Error>.Err(Iox2Error.WaitSetRunFailed);
            }

            return Result<WaitSetRunResult, Iox2Error>.Ok((WaitSetRunResult)runResult);
        }
        finally
        {
            Native.CallbackContext.Unpin<Func<WaitSetAttachmentId, CallbackProgression>>(contextPtr);
        }
    }

    /// <summary>
    /// Waits for ONE event with a timeout and processes it, then returns.
    /// Returns immediately if an event is available, or after the timeout if no event arrives.
    /// </summary>
    /// <param name="callback">
    /// Callback invoked for the event if one arrives. Receives the WaitSetAttachmentId which must be disposed.
    /// </param>
    /// <param name="timeout">Maximum time to wait for an event.</param>
    /// <returns>Result indicating the outcome, or an error.</returns>
    public Result<WaitSetRunResult, Iox2Error> WaitAndProcessOnce(
        Func<WaitSetAttachmentId, CallbackProgression> callback,
        TimeSpan timeout)
    {
        ThrowIfDisposed();
        if (callback == null)
            throw new ArgumentNullException(nameof(callback));

        var waitsetHandle = _handle.DangerousGetHandle();
        var seconds = (ulong)timeout.TotalSeconds;
        var nanoseconds = (uint)((timeout.TotalSeconds - seconds) * 1_000_000_000);
        var contextPtr = Native.CallbackContext.Pin(callback);

        try
        {
            var result = Native.Iox2NativeMethods.iox2_waitset_wait_and_process_once_with_timeout(
                ref waitsetHandle,
                s_singleCallbackTrampoline,
                contextPtr,
                seconds,
                nanoseconds,
                out var runResult);

            if (result != Native.Iox2NativeMethods.IOX2_OK)
            {
                return Result<WaitSetRunResult, Iox2Error>.Err(Iox2Error.WaitSetRunFailed);
            }

            return Result<WaitSetRunResult, Iox2Error>.Ok((WaitSetRunResult)runResult);
        }
        finally
        {
            Native.CallbackContext.Unpin<Func<WaitSetAttachmentId, CallbackProgression>>(contextPtr);
        }
    }

    /// <summary>
    /// Provides a modern, async-friendly way to process WaitSet events using IAsyncEnumerable.
    /// The events of attached listeners are not consumed; drain them as in the example below.
    /// </summary>
    /// <param name="cancellationToken">Optional cancellation token to stop event processing.</param>
    /// <returns>An async enumerable stream of WaitSet events.</returns>
    /// <remarks>
    /// <para>
    /// This is the recommended way to process WaitSet events in modern C# code. It provides:
    /// <list type="bullet">
    /// <item>Clean, idiomatic async/await syntax with 'await foreach'</item>
    /// <item>Integration with async LINQ operators (System.Linq.Async)</item>
    /// <item>Proper cancellation support</item>
    /// </list>
    /// </para>
    /// <para>
    /// Example usage:
    /// <code>
    /// var guard1 = waitSet.AttachNotification(listener1).Unwrap();
    /// var guard2 = waitSet.AttachNotification(listener2).Unwrap();
    /// 
    /// await foreach (var evt in waitSet.Events(cancellationToken))
    /// {
    ///     if (evt.IsFrom(guard1))
    ///     {
    ///         // Drain: the WaitSet does not wake again for events the listener has buffered.
    ///         while (listener1.TryWait().Unwrap() is EventId eventId)
    ///         {
    ///             Console.WriteLine($"Listener 1: Event {eventId}");
    ///         }
    ///     }
    ///     else if (evt.IsFrom(guard2))
    ///     {
    ///         while (listener2.TryWait().Unwrap() is EventId eventId)
    ///         {
    ///             Console.WriteLine($"Listener 2: Event {eventId}");
    ///         }
    ///     }
    /// }
    /// </code>
    /// </para>
    /// </remarks>
    public async IAsyncEnumerable<WaitSetEvent> Events(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        while (!cancellationToken.IsCancellationRequested)
        {
            var events = await ProcessEventsOnceAsync(cancellationToken).ConfigureAwait(false);

            foreach (var evt in events)
            {
                if (cancellationToken.IsCancellationRequested)
                    yield break;

                yield return evt;
            }
        }
    }

    /// <summary>
    /// Provides a time-limited async enumerable stream of WaitSet events.
    /// Automatically stops after the specified timeout.
    /// </summary>
    /// <param name="timeout">Maximum duration to process events.</param>
    /// <param name="cancellationToken">Optional cancellation token to stop event processing early.</param>
    /// <returns>An async enumerable stream of WaitSet events.</returns>
    /// <remarks>
    /// This overload is useful when you want to process events for a specific duration.
    /// The enumeration will stop when either the timeout expires or cancellation is requested.
    /// </remarks>
    public async IAsyncEnumerable<WaitSetEvent> Events(
        TimeSpan timeout,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        await foreach (var evt in Events(cts.Token).ConfigureAwait(false))
        {
            yield return evt;
        }
    }

    /// <summary>
    /// Processes one batch of WaitSet events asynchronously.
    /// This is the internal implementation that powers the Events() async enumerable.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token to interrupt waiting.</param>
    /// <returns>A list of events that occurred.</returns>
    private Task<List<WaitSetEvent>> ProcessEventsOnceAsync(CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<List<WaitSetEvent>>();
        var events = new List<WaitSetEvent>();

        // Run the wait operation on a background thread to avoid blocking
        Task.Run(() =>
        {
            try
            {
                ThrowIfDisposed();

                // Use the internal version that doesn't dispose attachment IDs
                // Note: Cancellation is handled by the callback checking cancellationToken
                var result = WaitAndProcessInternal(attachmentId =>
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return CallbackProgression.Stop;
                    }

                    // Create event with the attachment ID
                    // The attachment ID will be disposed when the WaitSetEvent is disposed
                    var evt = new WaitSetEvent(attachmentId);
                    events.Add(evt);

                    // CRITICAL: Stop after collecting one event to allow user to drain it
                    // If we continue, the WaitSet will keep notifying us about the same event
                    // because the user hasn't had a chance to call listener.TryWait() yet.
                    return CallbackProgression.Stop;
                }, disposeAttachments: false);  // Don't dispose - let WaitSetEvent own them

                if (result.IsOk)
                {
                    var runResult = result.Unwrap();

                    // StopRequest is expected when we return Stop from callback after collecting an event
                    // Only treat signals (TerminationRequest/Interrupt) as cancellation
                    if (runResult == WaitSetRunResult.TerminationRequest ||
                        runResult == WaitSetRunResult.Interrupt ||
                        (cancellationToken.IsCancellationRequested && events.Count == 0))
                    {
                        tcs.TrySetCanceled(cancellationToken);
                    }
                    else
                    {
                        // Normal completion - return the events we collected
                        // This includes StopRequest when we deliberately stopped after collecting events
                        tcs.TrySetResult(events);
                    }
                }
                else
                {
                    var errMsg = result.Match(_ => "", err => err.Message);
                    tcs.TrySetException(new InvalidOperationException("WaitSet error: " + errMsg));
                }
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }, cancellationToken);

        return tcs.Task;
    }

    /// <summary>
    /// Internal helper for WaitAndProcess with control over attachment ID disposal.
    /// </summary>
    private Result<WaitSetRunResult, Iox2Error> WaitAndProcessInternal(
        Func<WaitSetAttachmentId, CallbackProgression> callback,
        bool disposeAttachments)
    {
        ThrowIfDisposed();
        if (callback == null)
            throw new ArgumentNullException(nameof(callback));

        var waitsetHandle = _handle.DangerousGetHandle();
        var context = new WaitSetRunContext(callback, disposeAttachments);
        var contextPtr = Native.CallbackContext.Pin(context);

        try
        {
            var result = Native.Iox2NativeMethods.iox2_waitset_wait_and_process(
                ref waitsetHandle,
                s_runCallbackTrampoline,
                contextPtr,
                out var runResult);

            if (result != Native.Iox2NativeMethods.IOX2_OK)
            {
                return Result<WaitSetRunResult, Iox2Error>.Err(Iox2Error.WaitSetRunFailed);
            }

            return Result<WaitSetRunResult, Iox2Error>.Ok((WaitSetRunResult)runResult);
        }
        finally
        {
            Native.CallbackContext.Unpin<WaitSetRunContext>(contextPtr);
        }
    }

    /// <summary>
    /// Stops the WaitSet, causing WaitAndProcess() to return with WaitSetRunResult.StopRequest.
    /// Can be called from another thread or from within a callback.
    /// </summary>
    public void Stop()
    {
        ThrowIfDisposed();
        var handle = _handle.DangerousGetHandle();
        Native.Iox2NativeMethods.iox2_waitset_stop(ref handle);
    }

    /// <summary>
    /// Disposes the WaitSet and releases all resources.
    /// </summary>
    public void Dispose()
    {
        if (!_disposed)
        {
            _handle?.Dispose();
            _disposed = true;
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(WaitSet));
    }
}