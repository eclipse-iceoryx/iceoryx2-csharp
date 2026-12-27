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

using System;
using System.Collections.Generic;
using System.Reactive.Disposables;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Iceoryx2.Reactive;

/// <summary>
/// Provides extension methods to integrate iceoryx2 Listener with Reactive Extensions (Rx).
/// Listeners provide truly event-driven notifications using WaitSet with platform-specific mechanisms (epoll/kqueue).
/// </summary>
public static class ListenerExtensions
{
    // How long a wait lasts at most before cancellation is checked again.
    private static readonly TimeSpan CancellationPollInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Converts an iceoryx2 Listener into an IObservable&lt;EventId&gt; stream using WaitSet.
    /// This is truly event-driven using platform-specific mechanisms (epoll/kqueue), providing
    /// low latency and low CPU usage compared to polling-based approaches.
    /// </summary>
    /// <param name="listener">The iceoryx2 listener to observe</param>
    /// <param name="deadline">Optional deadline for receiving events</param>
    /// <param name="cancellationToken">Optional cancellation token to stop the observable stream</param>
    /// <returns>An IObservable&lt;EventId&gt; that emits received event IDs using event-driven WaitSet</returns>
    /// <remarks>
    /// <para>
    /// The events are received and the observer is called on a background thread. Dispose the
    /// subscription before the listener. Disposing waits up to 1 second for that thread to
    /// finish.
    /// </para>
    /// <para>
    /// Dispose returns while the thread is still running if OnNext takes longer than that, or
    /// if it is called from inside OnNext. The listener must then stay alive until OnNext has
    /// returned.
    /// </para>
    /// <para>
    /// A failure to receive, or an exception thrown by OnNext, ends the stream through
    /// OnError. An exception thrown by OnNext reaches OnError only for a direct subscriber,
    /// because Rx operators unsubscribe first.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// using var subscription = listener.AsObservable(
    ///     deadline: TimeSpan.FromSeconds(1))
    ///     .Subscribe(eventId => Console.WriteLine($"Event: {eventId.Value}"));
    /// </code>
    /// </example>
    public static IObservable<EventId> AsObservable(
        this Listener listener,
        TimeSpan? deadline = null,
        CancellationToken cancellationToken = default)
    {
        if (listener == null)
            throw new ArgumentNullException(nameof(listener));

        // Not Observable.Create: its observer wrapper disposes itself when OnNext throws and
        // then drops the OnError which reports the exception.
        return new WorkerObservable<EventId>(observer =>
        {
            var unsubscribed = false;
            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var token = cts.Token;

            var task = Task.Run(() =>
            {
                try
                {
                    // The listener does not expose its node, so the WaitSet gets a private one.
                    using var node = CreateNode();
                    using var waitset = CreateWaitSet(node);
                    using var guard = Attach(waitset, listener, deadline);

                    while (!token.IsCancellationRequested)
                    {
                        // Observers are called here and not in the WaitSet callback, so that
                        // their exceptions do not get lost at the FFI boundary.
                        foreach (var eventId in Drain(listener, token))
                        {
                            observer.OnNext(eventId);
                        }

                        if (!token.IsCancellationRequested)
                        {
                            WaitForNotification(waitset);
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (!Volatile.Read(ref unsubscribed))
                    {
                        observer.OnError(ex);
                    }

                    return;
                }

                // The stream was cancelled through the token and not by unsubscribing.
                if (!Volatile.Read(ref unsubscribed))
                {
                    observer.OnCompleted();
                }
            });

            return Disposable.Create(() =>
            {
                Volatile.Write(ref unsubscribed, true);
                cts.Cancel();

                // Disposing from inside OnNext runs on the worker, which cannot wait for itself.
                if (Task.CurrentId != task.Id)
                {
                    try
                    {
                        task.Wait(TimeSpan.FromSeconds(1));
                    }
                    catch (AggregateException)
                    {
                        // The observer threw from OnError or OnCompleted.
                    }
                }

                cts.Dispose();
            });
        });
    }

    /// <summary>
    /// Converts an iceoryx2 Listener into an async enumerable stream using WaitSet.
    /// This is truly event-driven using platform-specific mechanisms (epoll/kqueue).
    /// </summary>
    /// <param name="listener">The iceoryx2 listener to observe</param>
    /// <param name="deadline">Optional deadline for receiving events</param>
    /// <param name="cancellationToken">Optional cancellation token to stop the stream</param>
    /// <returns>An IAsyncEnumerable&lt;EventId&gt; that yields received event IDs</returns>
    /// <remarks>
    /// Cancelling the token ends the stream normally. The enumeration must be disposed before
    /// the listener.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Waiting for or receiving an event failed.</exception>
    /// <example>
    /// <code>
    /// await foreach (var eventId in listener.AsAsyncEnumerable(
    ///     deadline: TimeSpan.FromSeconds(1), 
    ///     token))
    /// {
    ///     Console.WriteLine($"Event: {eventId.Value}");
    /// }
    /// </code>
    /// </example>
#pragma warning disable CS1998 // Async method lacks 'await' operators (false positive - uses yield return)
    public static async IAsyncEnumerable<EventId> AsAsyncEnumerable(
        this Listener listener,
        TimeSpan? deadline = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
#pragma warning restore CS1998
    {
        if (listener == null)
            throw new ArgumentNullException(nameof(listener));

        // The listener does not expose its node, so the WaitSet gets a private one.
        using var node = CreateNode();
        using var waitset = CreateWaitSet(node);
        using var guard = Attach(waitset, listener, deadline);

        while (!cancellationToken.IsCancellationRequested)
        {
            foreach (var eventId in Drain(listener, cancellationToken))
            {
                yield return eventId;
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                WaitForNotification(waitset);
            }
        }
    }

    private static Node CreateNode()
    {
        return NodeBuilder.New()
            .Create()
            .Expect("Failed to create Node");
    }

    private static WaitSet CreateWaitSet(Node node)
    {
        // Signal handling stays disabled: a WaitSet which handles termination requests
        // consumes them, and the application would never see SIGINT or SIGTERM.
        return node.WaitSetBuilder()
            .SignalHandling(SignalHandlingMode.Disabled)
            .Create()
            .Expect("Failed to create WaitSet");
    }

    private static WaitSetGuard Attach(WaitSet waitset, Listener listener, TimeSpan? deadline)
    {
        return deadline.HasValue
            ? waitset.AttachDeadline(listener, deadline.Value).Expect("Failed to attach listener with deadline")
            : waitset.AttachNotification(listener).Expect("Failed to attach listener");
    }

    // Returns once the listener was notified, a deadline was missed or the poll interval
    // elapsed. The caller drains the listener in all cases.
    private static void WaitForNotification(WaitSet waitset)
    {
        var result = waitset.WaitAndProcessOnce(_ => CallbackProgression.Continue, CancellationPollInterval);
        if (!result.IsOk)
        {
            throw new InvalidOperationException("WaitSet failed");
        }
    }

    // Returns the pending events one by one. The token is checked before each event is
    // taken, so that no event is consumed after cancellation.
    private static IEnumerable<EventId> Drain(Listener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var result = listener.TryWait();
            if (!result.IsOk)
            {
                throw new InvalidOperationException("Failed to receive event");
            }

            if (result.Unwrap() is not { } eventId)
            {
                yield break;
            }

            yield return eventId;
        }
    }

    private sealed class WorkerObservable<T> : IObservable<T>
    {
        private readonly Func<IObserver<T>, IDisposable> _subscribe;

        public WorkerObservable(Func<IObserver<T>, IDisposable> subscribe)
        {
            _subscribe = subscribe;
        }

        public IDisposable Subscribe(IObserver<T> observer)
        {
            if (observer == null)
                throw new ArgumentNullException(nameof(observer));

            return _subscribe(observer);
        }
    }
}