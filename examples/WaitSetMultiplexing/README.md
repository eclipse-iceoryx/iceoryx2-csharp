# WaitSet Event Multiplexing Example

This example demonstrates how to use the `WaitSet` API for efficient
event-driven communication. The WaitSet uses OS-level primitives (epoll on
Linux, kqueue on macOS) to monitor multiple event sources simultaneously.

> **Note**: This example requires the iceoryx2 C library to be built and
> available. See the main iceoryx2 documentation for build instructions.

## Overview

The example consists of two programs:

1. **Waiter**: Monitors multiple event services using a WaitSet
2. **Notifier**: Asynchronously sends events to a specific service

## Key Concepts

### WaitSet

* Event multiplexing mechanism that blocks until events arrive
* No CPU polling - uses OS-level event notification
* The waiter runs the WaitSet on the main thread, with a timeout of 100 ms per wait
* Can monitor multiple listeners, deadlines, and periodic intervals
* Supports graceful shutdown via signal handling (Ctrl+C)

### Critical Pattern: Event Consumption

The callback **must consume ALL pending events**:

```csharp
while (listener.TryWait().Unwrap() is { } eventId)
{
    // Process event
    Console.WriteLine($"Event: {eventId}");
}
```

**Why?** A wait drains all pending notifications into the `Listener` object. The
WaitSet does not wake again for events which are buffered there, so they stay
unprocessed until the next notification arrives. This holds only once `TryWait()`
has been called: a callback which never calls it is woken again and again.

## Building

```bash
dotnet build
```

## Running

> **Note**: Since the project targets multiple frameworks (.NET 8.0 and
> .NET 9.0), you must specify which framework to use with `--framework`.

### Terminal 1: Start the Waiter

Monitor two event services:

```bash
dotnet run --framework net9.0 -- wait service_a service_b
```

Or using .NET 8.0:

```bash
dotnet run --framework net8.0 -- wait service_a service_b
```

Output:

```text
Waiting on services: 'service_a' and 'service_b'
```

### Terminal 2: Send Events to Service A

```bash
dotnet run --framework net9.0 -- notify 123 service_a
```

Output (in Terminal 1):

```text
[service: 'service_a'] event received with id: 123
[service: 'service_a'] event received with id: 123
...
```

### Terminal 3: Send Events to Service B

```bash
dotnet run --framework net9.0 -- notify 456 service_b
```

Output (in Terminal 3):

```text
[service: 'service_b'] event received with id: 456
[service: 'service_b'] event received with id: 456
...
```

## Signal Handling

The waiter uses `SignalHandlingMode.TerminationAndInterrupt` to handle:

* `SIGTERM` (termination request)
* `SIGINT` (interrupt signal, Ctrl+C)

The native library can only switch signal handling on or off: `Termination` and
`Interrupt` behave the same as `TerminationAndInterrupt`, and `Disabled`
switches it off.

Press Ctrl+C to gracefully shut down:

```text
^C
WaitSet completed with result: Ok(TerminationRequest)
```

A signal can also end a single wait early with `Interrupt`. The waiter then waits
again, and after `SIGINT` or `SIGTERM` that call returns `TerminationRequest`.

A signal usually interrupts only the main thread. A wait without a timeout on
another thread, for example `WaitAndProcess` in `Task.Run`, notices it only when
the next event arrives.

## Architecture

```text
┌────────────────────────────────────────┐
│           Waiter Process               │
│  ┌──────────────────────────────────┐  │
│  │         WaitSet                  │  │
│  │  ┌─────────────┐  ┌─────────────┐│  │
│  │  │  Listener A │  │  Listener B ││  │
│  │  └──────┬──────┘  └──────┬──────┘│  │
│  └─────────┼────────────────┼───────┘  │
└────────────┼────────────────┼──────────┘
             │                │
             │ Events         │ Events
             │                │
┌────────────┼────────┐  ┌────┼──────────┐
│  ┌─────────▼──────┐ │  │ ┌──▼────────┐ │
│  │  Notifier      │ │  │ │ Notifier  │ │
│  │  (Event ID 123)│ │  │ │(Event ID  │ │
│  └────────────────┘ │  │ │   456)    │ │
│   Notifier Process  │  │ └───────────┘ │
│   (service_a)       │  │  Notifier     │
└─────────────────────┘  │  Process      │
                         │  (service_b)  │
                         └───────────────┘
```

## API Usage

### Creating and Running a WaitSet

```csharp
var node = NodeBuilder.New().Create().Expect("Failed to create node");

var waitset = node.WaitSetBuilder()
    .SignalHandling(SignalHandlingMode.TerminationAndInterrupt)
    .Create()
    .Expect("Failed to create WaitSet");

// Attach the listeners here, see below. Then wait on the main thread until
// SIGINT or SIGTERM arrives.
Result<WaitSetRunResult, Iox2Error> result;
do
{
    result = waitset.WaitAndProcessOnce(OnEvent, TimeSpan.FromMilliseconds(100));
}
while (result.IsOk && result.Unwrap() is (WaitSetRunResult.AllEventsHandled or WaitSetRunResult.Interrupt));
```

### Attaching Listeners

```csharp
var guard = waitset.AttachNotification(listener)
    .Expect("Failed to attach listener");
```

**Important**: Keep the `WaitSetGuard` alive! When disposed, the attachment is
automatically removed.

### Event Processing Callback

```csharp
CallbackProgression OnEvent(WaitSetAttachmentId attachmentId)
{
    if (attachmentId.HasEventFrom(guard))
    {
        // Consume all events of this listener
        while (listener.TryWait().Unwrap() is { } eventId)
        {
            // ...
        }
    }
    return CallbackProgression.Continue; // or Stop
}
```

### Async Notifier with CancellationToken

```csharp
var cts = new CancellationTokenSource();

Console.CancelKeyPress += (sender, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

try
{
    while (!cts.Token.IsCancellationRequested)
    {
        notifier.Notify(eventId).Expect("Failed to notify");
        await Task.Delay(1000, cts.Token);
    }
}
catch (OperationCanceledException)
{
    // Expected when Ctrl+C is pressed
}
```

### Other Attachment Types

**Deadline**: Wake on events OR timeout

```csharp
var guard = waitset.AttachDeadline(listener, TimeSpan.FromSeconds(5))
    .Expect("Failed to attach with deadline");

if (attachmentId.HasMissedDeadline(guard))
{
    Console.WriteLine("Deadline missed!");
}
```

**Interval**: Periodic wake-ups

```csharp
var guard = waitset.AttachInterval(TimeSpan.FromSeconds(1))
    .Expect("Failed to attach interval");
```

## Cross-Platform Support

The WaitSet automatically uses the best mechanism for each OS:

* **Linux**: epoll
* **macOS**: kqueue
* **Windows**: Custom implementation

No code changes needed - it just works!

## Cleanup

All resources use RAII patterns with `IDisposable`:

```csharp
using var waitset = node.WaitSetBuilder().Create().Expect("...");
using var guard = waitset.AttachNotification(listener).Expect("...");
// Automatic cleanup on scope exit
```

Dispose the guard and the `WaitSet` before the attached listener, otherwise the
native library can abort the process. The `using` declarations above do this if
the listener is declared before them.

## Performance

* **Low CPU**: an idle waiter only wakes every 100 ms to check for signals
* **Low latency**: OS-level event notification wakes immediately
* **Scalable**: Can monitor many event sources efficiently
* **OS-optimized**: Uses native primitives for best performance
