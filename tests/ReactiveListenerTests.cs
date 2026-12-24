// Copyright (c) 2026 Contributors to the Eclipse Foundation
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

using Iceoryx2.Reactive;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Iceoryx2.Tests;

public class ReactiveListenerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task AsAsyncEnumerable_YieldsNotifiedEvents()
    {
        using var fixture = new EventFixture();
        fixture.Notify(1);
        fixture.Notify(2);

        var received = await Take(fixture.Listener, 2);

        Assert.Equal(new ulong[] { 1, 2 }, received);
    }

    [Fact]
    public async Task AsObservable_EmitsNotifiedEvents()
    {
        using var fixture = new EventFixture();
        var received = new List<ulong>();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Notify(1);
        fixture.Notify(2);

        using var subscription = fixture.Listener.AsObservable().Subscribe(new CallbackObserver(
            eventId =>
            {
                received.Add(eventId.Value);
                if (received.Count == 2)
                    completion.TrySetResult();
            },
            error => completion.TrySetException(error)));

        await completion.Task.WaitAsync(Timeout);

        Assert.Equal(new ulong[] { 1, 2 }, received.OrderBy(id => id));
    }

    [Fact]
    public async Task AsAsyncEnumerable_WorksAfterCreatingNodeDisposed()
    {
        using var fixture = new EventFixture();
        fixture.DisposeNode();
        fixture.Notify(3);

        var received = await Take(fixture.Listener, 1);

        Assert.Equal(new ulong[] { 3 }, received);
    }

    [Fact]
    public async Task AsObservable_DisposedSubscription_StopsConsumingEvents()
    {
        using var fixture = new EventFixture();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscription = fixture.Listener.AsObservable().Subscribe(new CallbackObserver(
            _ => received.TrySetResult(),
            error => received.TrySetException(error)));
        fixture.Notify(1);
        await received.Task.WaitAsync(Timeout);

        subscription.Dispose();
        fixture.Notify(2);
        // Give a worker which wrongly survived the subscription time to take the event.
        await Task.Delay(200);

        var pending = fixture.Listener.TryWait();
        Assert.True(pending.IsOk);
        Assert.Equal(new EventId(2), pending.Unwrap());
    }

    [Fact]
    public async Task AsAsyncEnumerable_ReEnumerated_YieldsTheEventLeftBuffered()
    {
        using var fixture = new EventFixture();
        fixture.Notify(1);
        fixture.Notify(2);

        var first = await Take(fixture.Listener, 1);
        var second = await Take(fixture.Listener, 1);

        Assert.Equal(new ulong[] { 1, 2 }, first.Concat(second).OrderBy(id => id));
    }

    [Fact]
    public async Task AsObservable_EventAlreadyBuffered_EmitsItWithoutNewNotification()
    {
        using var fixture = new EventFixture();
        fixture.Notify(1);
        fixture.Notify(2);
        var first = fixture.TryWait();
        var received = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var subscription = fixture.Listener.AsObservable().Subscribe(new CallbackObserver(
            eventId => received.TrySetResult(eventId.Value),
            error => received.TrySetException(error)));

        var second = await received.Task.WaitAsync(Timeout);

        Assert.Equal(new ulong[] { 1, 2 }, new[] { first!.Value.Value, second }.OrderBy(id => id));
    }

    [Fact]
    public async Task AsObservable_TakeOne_LeavesTheSecondEventPending()
    {
        using var fixture = new EventFixture();
        fixture.Notify(1);
        fixture.Notify(2);
        var received = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var subscription = fixture.Listener.AsObservable().Take(1).Subscribe(new CallbackObserver(
            eventId => received.TrySetResult(eventId.Value),
            error => received.TrySetException(error)));

        var first = await received.Task.WaitAsync(Timeout);
        // Give the worker time to take the second event if it wrongly continues, which
        // includes the up to 1 s Dispose can block for.
        await Task.Delay(1500);
        var second = fixture.TryWait();

        Assert.NotNull(second);
        Assert.Equal(new ulong[] { 1, 2 }, new[] { first, second.Value.Value }.OrderBy(id => id));
    }

    [Fact]
    public async Task AsObservable_DisposedInsideOnNext_DoesNotWaitForItself()
    {
        using var fixture = new EventFixture();
        var duration = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var assigned = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var subscription = fixture.Listener.AsObservable().Subscribe(new CallbackObserver(
            _ =>
            {
                var own = assigned.Task.Result;
                var stopwatch = Stopwatch.StartNew();
                own.Dispose();
                duration.TrySetResult(stopwatch.Elapsed);
            },
            error => duration.TrySetException(error)));
        assigned.SetResult(subscription);
        fixture.Notify(1);

        var elapsed = await duration.Task.WaitAsync(Timeout);

        Assert.True(elapsed < TimeSpan.FromMilliseconds(500), $"Dispose took {elapsed}");
    }

    [Fact]
    public async Task AsAsyncEnumerable_CancelledWhileIdle_EndsTheStream()
    {
        using var fixture = new EventFixture();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var enumeration = Task.Run(async () =>
        {
            var count = 0;
            await foreach (var _ in fixture.Listener.AsAsyncEnumerable(cancellationToken: cancellation.Token))
                count++;
            return count;
        });

        try
        {
            Assert.Equal(0, await enumeration.WaitAsync(Timeout));
        }
        finally
        {
            // A worker which ignores cancellation must end before the listener is disposed.
            if (!enumeration.IsCompleted)
                fixture.Notify(1);
        }
    }

    [Fact]
    public async Task AsObservable_OnNextThrows_ReachesOnError()
    {
        using var fixture = new EventFixture();
        var failure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thrown = new InvalidOperationException("boom");
        fixture.Notify(1);

        using var subscription = fixture.Listener.AsObservable().Subscribe(new CallbackObserver(
            _ => throw thrown,
            error => failure.TrySetResult(error)));

        Assert.Same(thrown, await failure.Task.WaitAsync(Timeout));
    }

    [Fact]
    public async Task AsObservable_Deadline_DeliversEventAfterMissedDeadline()
    {
        using var fixture = new EventFixture();
        var received = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = fixture.Listener.AsObservable(TimeSpan.FromMilliseconds(50)).Subscribe(
            new CallbackObserver(
                eventId => received.TrySetResult(eventId.Value),
                error => received.TrySetException(error)));

        await Task.Delay(300);
        Assert.False(received.Task.IsCompleted);
        fixture.Notify(4);

        Assert.Equal(4UL, await received.Task.WaitAsync(Timeout));
    }

    [Fact]
    public async Task AsAsyncEnumerable_Deadline_DeliversEventAfterMissedDeadline()
    {
        using var fixture = new EventFixture();
        using var cancellation = new CancellationTokenSource(Timeout);
        var enumeration = Task.Run(async () =>
        {
            await foreach (var eventId in fixture.Listener.AsAsyncEnumerable(
                TimeSpan.FromMilliseconds(50), cancellation.Token))
            {
                return (ulong?)eventId.Value;
            }

            return null;
        });

        await Task.Delay(300);
        Assert.False(enumeration.IsCompleted);
        fixture.Notify(4);

        Assert.Equal(4UL, await enumeration.WaitAsync(Timeout + Timeout));
    }

    [Fact]
    public async Task AsObservable_TokenCancelled_Completes()
    {
        using var fixture = new EventFixture();
        using var cancellation = new CancellationTokenSource();
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = fixture.Listener.AsObservable(cancellationToken: cancellation.Token)
            .Subscribe(new CallbackObserver(
                _ => { },
                error => completed.TrySetException(error),
                () => completed.TrySetResult()));

        cancellation.Cancel();

        await completed.Task.WaitAsync(Timeout);
    }

    [Fact]
    public async Task AsObservable_Disposed_SendsNoCompletion()
    {
        using var fixture = new EventFixture();
        var completed = false;
        var subscription = fixture.Listener.AsObservable().Subscribe(new CallbackObserver(
            _ => { },
            _ => { },
            () => completed = true));
        await Task.Delay(200);

        subscription.Dispose();

        Assert.False(completed);
    }

    // The enumeration blocks its thread while waiting, so it runs on the thread
    // pool to let the timeout fire.
    private static async Task<List<ulong>> Take(Listener listener, int count)
    {
        // Cancelling ends the worker, so that it cannot outlive the listener.
        using var cancellation = new CancellationTokenSource(Timeout);
        return await Task.Run(async () =>
        {
            var received = new List<ulong>();
            await foreach (var eventId in listener.AsAsyncEnumerable(cancellationToken: cancellation.Token))
            {
                received.Add(eventId.Value);
                if (received.Count == count)
                    break;
            }

            received.Sort();
            return received;
        }).WaitAsync(Timeout + TimeSpan.FromSeconds(2));
    }

    private sealed class CallbackObserver : IObserver<EventId>
    {
        private readonly Action<EventId> _onNext;
        private readonly Action<Exception> _onError;

        private readonly Action? _onCompleted;

        public CallbackObserver(Action<EventId> onNext, Action<Exception> onError, Action? onCompleted = null)
        {
            _onNext = onNext;
            _onError = onError;
            _onCompleted = onCompleted;
        }

        public void OnNext(EventId value) => _onNext(value);

        public void OnError(Exception error) => _onError(error);

        public void OnCompleted() => _onCompleted?.Invoke();
    }

    private sealed class EventFixture : IDisposable
    {
        private readonly Node _node;
        private readonly EventService _service;
        private readonly Notifier _notifier;

        public EventFixture()
        {
            _node = NodeBuilder.New().Create().Expect("Failed to create node");
            _service = _node.ServiceBuilder()
                .Event()
                .Open($"reactive_listener_test_{Guid.NewGuid():N}")
                .Expect("Failed to open event service");
            Listener = _service.CreateListener().Expect("Failed to create listener");
            _notifier = _service.CreateNotifier().Expect("Failed to create notifier");
        }

        public Listener Listener { get; }

        public void Notify(ulong eventId) =>
            _notifier.Notify(new EventId(eventId)).Expect("Failed to notify");

        public void DisposeNode() => _node.Dispose();

        public EventId? TryWait()
        {
            var result = Listener.TryWait();
            Assert.True(result.IsOk, "TryWait failed");
            return result.Unwrap();
        }

        public void Dispose()
        {
            _notifier.Dispose();
            Listener.Dispose();
            _service.Dispose();
            _node.Dispose();
        }
    }
}