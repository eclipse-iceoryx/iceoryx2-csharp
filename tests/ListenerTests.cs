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
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Iceoryx2.Tests;

public class ListenerTests
{
    [Fact]
    public void TryWait_NoEvent_ReturnsNull()
    {
        using var fixture = new EventFixture();

        Assert.Null(TryWait(fixture.Listener));
    }

    [Fact]
    public void TryWait_SameIdNotifiedThreeTimes_ReturnsItThreeTimesThenNull()
    {
        using var fixture = new EventFixture();

        for (var i = 0; i < 3; i++)
            fixture.Notify(7);

        for (var i = 0; i < 3; i++)
            Assert.Equal(new EventId(7), TryWait(fixture.Listener));
        Assert.Null(TryWait(fixture.Listener));
    }

    [Fact]
    public void TryWait_DistinctIds_ReturnsAllThenNull()
    {
        using var fixture = new EventFixture();

        fixture.Notify(1);
        fixture.Notify(2);
        fixture.Notify(3);

        var received = Enumerable.Range(0, 3)
            .Select(_ => TryWait(fixture.Listener)!.Value.Value)
            .ToHashSet();

        Assert.True(received.SetEquals(new ulong[] { 1, 2, 3 }));
        Assert.Null(TryWait(fixture.Listener));
    }

    [Fact]
    public void TimedWait_Timeout_ReturnsNull()
    {
        using var fixture = new EventFixture();
        var stopwatch = Stopwatch.StartNew();

        var result = fixture.Listener.TimedWait(TimeSpan.FromMilliseconds(50));

        stopwatch.Stop();
        Assert.True(result.IsOk);
        Assert.Null(result.Unwrap());
        Assert.True(stopwatch.ElapsedMilliseconds >= 40, $"Returned after {stopwatch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void TimedWait_PendingEvent_ReturnsItWithoutWaiting()
    {
        using var fixture = new EventFixture();
        fixture.Notify(5);
        var stopwatch = Stopwatch.StartNew();

        var result = fixture.Listener.TimedWait(TimeSpan.FromSeconds(30));

        stopwatch.Stop();
        Assert.True(result.IsOk);
        Assert.Equal(new EventId(5), result.Unwrap());
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"Returned after {stopwatch.Elapsed}");
    }

    [Fact]
    public void TimedWait_DrainsBufferedEventsBeforeWaiting()
    {
        using var fixture = new EventFixture();
        fixture.Notify(1);
        fixture.Notify(2);
        var stopwatch = Stopwatch.StartNew();

        var first = fixture.Listener.TimedWait(TimeSpan.FromSeconds(30));
        var second = fixture.Listener.TimedWait(TimeSpan.FromSeconds(30));

        stopwatch.Stop();
        Assert.True(first.IsOk);
        Assert.True(second.IsOk);
        Assert.NotNull(first.Unwrap());
        Assert.NotNull(second.Unwrap());
        Assert.NotEqual(first.Unwrap(), second.Unwrap());
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"Returned after {stopwatch.Elapsed}");
    }

    [Fact]
    public void BlockingWait_PendingEvent_ReturnsIt()
    {
        using var fixture = new EventFixture();
        fixture.Notify(9);

        var result = fixture.Listener.BlockingWait();

        Assert.True(result.IsOk);
        Assert.Equal(new EventId(9), result.Unwrap());
    }

    [Fact]
    public async Task WaitAsync_NotifiedLater_ReturnsEvent()
    {
        using var fixture = new EventFixture();
        var notifying = Task.Run(() =>
        {
            Thread.Sleep(50);
            fixture.Notify(11);
        });

        var result = await fixture.Listener.WaitAsync(TimeSpan.FromSeconds(5));
        await notifying;

        Assert.True(result.IsOk);
        Assert.Equal(new EventId(11), result.Unwrap());
    }

    [Fact]
    public void BlockingWait_TwoThreadsTwoNotifications_BothReturn()
    {
        AssertTwoWaitersBothReceive(
            listener => listener.BlockingWait().Expect("BlockingWait failed"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TimedWait_TwoThreadsTwoNotifications_BothReturnBeforeTimeout(bool maximumTimeout)
    {
        var timeout = maximumTimeout ? TimeSpan.MaxValue : TimeSpan.FromSeconds(10);

        AssertTwoWaitersBothReceive(
            listener => listener.TimedWait(timeout).Expect("TimedWait failed"));
    }

    [Fact]
    public void TryWait_WhileAnotherThreadWaits_ReturnsNullImmediately()
    {
        using var fixture = new EventFixture();
        var holder = Waiter.Start(() => fixture.Listener.TimedWait(TimeSpan.FromSeconds(2)));
        Thread.Sleep(100);
        var stopwatch = Stopwatch.StartNew();

        var received = TryWait(fixture.Listener);

        stopwatch.Stop();
        Assert.Null(received);
        Assert.True(stopwatch.ElapsedMilliseconds < 500, $"Returned after {stopwatch.ElapsedMilliseconds} ms");
        fixture.Notify(1);
        Assert.True(holder.Join(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void TimedWait_WhileAnotherThreadWaits_HonorsOwnTimeout()
    {
        using var fixture = new EventFixture();
        var holder = Waiter.Start(() => fixture.Listener.TimedWait(TimeSpan.FromSeconds(3)));
        Thread.Sleep(100);
        var stopwatch = Stopwatch.StartNew();

        var result = fixture.Listener.TimedWait(TimeSpan.FromMilliseconds(100));

        stopwatch.Stop();
        Assert.True(result.IsOk);
        Assert.Null(result.Unwrap());
        Assert.InRange(stopwatch.ElapsedMilliseconds, 80, 1500);
        fixture.Notify(1);
        Assert.True(holder.Join(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void TimedWait_TimeSpentBehindAnotherWaiter_CountsAgainstTimeout()
    {
        using var fixture = new EventFixture();
        var holder = Waiter.Start(() => fixture.Listener.TimedWait(TimeSpan.FromMilliseconds(600)));
        Thread.Sleep(50);
        var stopwatch = Stopwatch.StartNew();

        var result = fixture.Listener.TimedWait(TimeSpan.FromMilliseconds(800));

        stopwatch.Stop();
        Assert.True(result.IsOk);
        Assert.Null(result.Unwrap());
        // Without the deduction this takes about 550 + 800 ms.
        Assert.InRange(stopwatch.ElapsedMilliseconds, 750, 1200);
        Assert.True(holder.Join(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Dispose_WhileAnotherThreadIsInTimedWait_WaiterFinishes()
    {
        using var fixture = new EventFixture();
        var waiter = Waiter.Start(() => fixture.Listener.TimedWait(TimeSpan.FromMilliseconds(300)));
        Thread.Sleep(50);

        fixture.Listener.Dispose();

        Assert.True(waiter.Join(TimeSpan.FromSeconds(5)), "Waiter did not finish");
        Assert.Null(waiter.Exception);
        Assert.True(waiter.Result.IsOk);
    }

    [Fact]
    public void Dispose_WhileAnotherThreadIsQueuedBehindAWait_EndsTheQueuedWait()
    {
        using var fixture = new EventFixture();
        var holder = Waiter.Start(() => fixture.Listener.TimedWait(TimeSpan.FromSeconds(1)));
        Thread.Sleep(50);
        var queued = Waiter.Start(() => fixture.Listener.TimedWait(TimeSpan.FromSeconds(30)));
        Thread.Sleep(50);

        fixture.Listener.Dispose();

        Assert.True(queued.Join(TimeSpan.FromMilliseconds(500)), "Queued waiter did not finish");
        Assert.IsType<ObjectDisposedException>(queued.Exception);
        Assert.True(holder.Join(TimeSpan.FromSeconds(5)), "Holder did not finish");
    }

    [Theory]
    [InlineData(-1L)]
    [InlineData(-50_000_000L)]
    [InlineData(long.MinValue)]
    public void TimedWait_NegativeTimeout_DoesNotWait(long ticks)
    {
        using var fixture = new EventFixture();
        var stopwatch = Stopwatch.StartNew();

        var result = fixture.Listener.TimedWait(TimeSpan.FromTicks(ticks));

        stopwatch.Stop();
        Assert.True(result.IsOk);
        Assert.Null(result.Unwrap());
        Assert.True(stopwatch.ElapsedMilliseconds < 1000, $"Returned after {stopwatch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void TimedWait_MaximumTimeoutWithPendingEvent_ReturnsIt()
    {
        using var fixture = new EventFixture();
        fixture.Notify(3);

        var result = fixture.Listener.TimedWait(TimeSpan.MaxValue);

        Assert.True(result.IsOk);
        Assert.Equal(new EventId(3), result.Unwrap());
    }

    private static void AssertTwoWaitersBothReceive(Func<Listener, object?> wait)
    {
        for (var iteration = 0; iteration < 20; iteration++)
        {
            using var fixture = new EventFixture();
            var first = Waiter.Start(() => wait(fixture.Listener));
            var second = Waiter.Start(() => wait(fixture.Listener));
            Thread.Sleep(20);

            fixture.Notify(1);
            fixture.Notify(2);

            var finished = first.Join(TimeSpan.FromSeconds(2)) && second.Join(TimeSpan.FromSeconds(2));

            // Never leave a thread blocked on a listener that is about to be disposed.
            for (var i = 0; i < 100 && !(first.Join(TimeSpan.Zero) && second.Join(TimeSpan.Zero)); i++)
            {
                fixture.Notify(3);
                Thread.Sleep(10);
            }

            Assert.True(finished, $"A waiter stayed blocked in iteration {iteration}");
            Assert.Null(first.Exception);
            Assert.Null(second.Exception);
            Assert.NotNull(first.Result);
            Assert.NotNull(second.Result);
        }
    }

    private static class Waiter
    {
        public static Waiter<T> Start<T>(Func<T> wait) => new(wait);
    }

    private sealed class Waiter<T>
    {
        private readonly Thread _thread;

        public Waiter(Func<T> wait)
        {
            _thread = new Thread(() =>
            {
                try
                {
                    Result = wait();
                }
                catch (Exception ex)
                {
                    Exception = ex;
                }
            })
            { IsBackground = true };
            _thread.Start();
        }

        public T Result { get; private set; } = default!;

        public Exception? Exception { get; private set; }

        public bool Join(TimeSpan timeout) => _thread.Join(timeout);
    }

    private static EventId? TryWait(Listener listener)
    {
        var result = listener.TryWait();
        Assert.True(result.IsOk, "TryWait failed");
        return result.Unwrap();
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
                .Open($"listener_test_{Guid.NewGuid():N}")
                .Expect("Failed to open event service");
            Listener = _service.CreateListener().Expect("Failed to create listener");
            _notifier = _service.CreateNotifier().Expect("Failed to create notifier");
        }

        public Listener Listener { get; }

        public void Notify(ulong eventId) =>
            _notifier.Notify(new EventId(eventId)).Expect("Failed to notify");

        public void Dispose()
        {
            _notifier.Dispose();
            Listener.Dispose();
            _service.Dispose();
            _node.Dispose();
        }
    }
}