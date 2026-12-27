# Changelog

All notable changes to the iceoryx2-csharp bindings will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Features

* Add .NET 10 support across all projects, tests, examples, and CI
  [#14](https://github.com/eclipse-iceoryx/iceoryx2-csharp/issues/14)
* Add Eclipse Dash license check script and DEPENDENCIES file for NuGet dependency compliance
  [#17](https://github.com/eclipse-iceoryx/iceoryx2-csharp/issues/17)
* Update bundled iceoryx2 native library from v0.8.1 to v0.11.0, picking up
  upstream bugfixes for concurrent node creation, docker-container alive
  detection, write-only shared memory cleanup, and `cleanup_dead_nodes_on_open`
  with `send_dead_node_signal`; plus the new `AdaptiveWaitBehavior` and
  guaranteed event delivery
  [#22](https://github.com/eclipse-iceoryx/iceoryx2-csharp/issues/22)
* Expand `NativeStructSizesTests` from 2 to 27 storage-struct tripwires so
  the next FFI bump fails loud on size drift across the full P/Invoke
  surface
  [#22](https://github.com/eclipse-iceoryx/iceoryx2-csharp/issues/22)
* Add tripwire tests for missing native entry points and for the `Listener`
  wait behavior
  [#22](https://github.com/eclipse-iceoryx/iceoryx2-csharp/issues/22)

### Bugfixes

* Fix race condition in `Node.List()` where concurrent calls shared a static
  callback buffer; the callback now uses a per-call `GCHandle`-pinned context
  [#12](https://github.com/eclipse-iceoryx/iceoryx2-csharp/issues/12)
* Fix cross-call overwrite in `WaitSet.WaitAndProcessOnce*` by removing the
  `_nativeCallback` instance field; each call now pins its own context via
  static trampolines
  [#12](https://github.com/eclipse-iceoryx/iceoryx2-csharp/issues/12)
* Fix `IOX2_SERVICE_ID_LENGTH` (32 → 64) to match the cbindgen-generated C
  header, correcting `Node.List()`'s manual marshal offsets
  [#12](https://github.com/eclipse-iceoryx/iceoryx2-csharp/issues/12)
* Fix `Listener.BlockingWait()` returning an error when the native wait woke up
  without an event
  [#22](https://github.com/eclipse-iceoryx/iceoryx2-csharp/issues/22)
* Fix `Listener.Dispose()` freeing the native listener while a wait was still
  using it
  [#22](https://github.com/eclipse-iceoryx/iceoryx2-csharp/issues/22)
* Fix `WaitSetBuilder.SignalHandling()` sending values to the native library
  which it does not define
  [#22](https://github.com/eclipse-iceoryx/iceoryx2-csharp/issues/22)
* Fix the `AsObservable` worker outliving its subscription, which could crash
  the process once the listener was disposed
  [#22](https://github.com/eclipse-iceoryx/iceoryx2-csharp/issues/22)
* Fix `AsObservable` consuming and dropping events after unsubscribing, and
  report exceptions thrown by `OnNext` through `OnError` instead of losing them.
  Only a direct subscriber gets them, because Rx operators unsubscribe first
  [#22](https://github.com/eclipse-iceoryx/iceoryx2-csharp/issues/22)
* Fix cancellation not ending an `AsAsyncEnumerable` enumeration while no events
  arrive
  [#22](https://github.com/eclipse-iceoryx/iceoryx2-csharp/issues/22)
* Fix the `Listener` streams of `Iceoryx2.Reactive` taking over `SIGINT` and
  `SIGTERM`, so that the application did not see them
  [#22](https://github.com/eclipse-iceoryx/iceoryx2-csharp/issues/22)

### Refactoring

* Rename `IOX2_SERVICE_ID_LENGTH` to `IOX2_SERVICE_HASH_LENGTH` to track
  upstream's v0.9.0 rename of `ServiceId` → `ServiceHash` (value unchanged
  at 64). Internal-only constant, no public C# API impact
  [#22](https://github.com/eclipse-iceoryx/iceoryx2-csharp/issues/22)
* Rename internal `iox2_request_storage_t` / `iox2_request_t` to
  `iox2_active_request_storage_t` / `iox2_active_request_t` to match
  upstream's v0.9.0 type naming. Internal-only, no public C# API impact
  [#22](https://github.com/eclipse-iceoryx/iceoryx2-csharp/issues/22)

### API Breaking Changes

1. A `WaitSetBuilder` is obtained from a `Node`; the WaitSet has the service
   type of that node.

    ```csharp
    // old
    using var waitset = WaitSetBuilder.New().Create().Unwrap();

    // new
    var node = NodeBuilder.New().Create().Unwrap();
    using var waitset = node.WaitSetBuilder().Create().Unwrap();
    ```

1. `WaitSetBuilder.CreateLocal()` has been removed. A builder can no longer
   choose the service type. `NodeBuilder` creates IPC nodes only, so there is
   no replacement for a local WaitSet.

    ```csharp
    // old
    using var waitset = WaitSetBuilder.New().CreateLocal().Unwrap();

    // new (IPC)
    using var waitset = node.WaitSetBuilder().Create().Unwrap();
    ```

1. `NodeWaitResult` has the new member `InternalError`. Unknown wait failures
   were reported as `Interrupt` before. Handle the new member in exhaustive
   `switch` statements.

1. A `Listener` returns every notification: an `EventId` notified N times is
   returned N times. A wait drains all pending notifications of the native
   listener and buffers them. Call `TryWait()` until it returns null, in
   particular in a `WaitSet` callback, because the WaitSet does not wake again
   for buffered events.

    ```csharp
    // old
    var eventId = listener.TryWait().Unwrap();

    // new
    while (listener.TryWait().Unwrap() is { } eventId)
    {
        Console.WriteLine(eventId);
    }
    ```

1. `SignalHandlingMode.Interrupt` and `TerminationAndInterrupt` now enable
   signal handling. Before, `Interrupt` disabled it, and
   `TerminationAndInterrupt` and `Disabled` were sent as values which the native
   library does not define; `TerminationAndInterrupt` was in effect off. The
   native library can only switch signal handling on or off, so `Termination`,
   `Interrupt` and `TerminationAndInterrupt` behave the same, and
   `WaitSet.SignalHandlingMode` returns `TerminationAndInterrupt` or `Disabled`.
   Use `Disabled` if the WaitSet must not handle signals.

1. `AsAsyncEnumerable` throws `InvalidOperationException` when waiting for or
   receiving an event fails, instead of ending the enumeration quietly.

1. Negative timeouts of `Listener.TimedWait()` and `Listener.WaitAsync()`,
   including `Timeout.InfiniteTimeSpan`, mean no wait. Use `BlockingWait()` or
   `WaitAsync()` without a timeout to wait indefinitely.

1. All processes which communicate with each other must use the same iceoryx2
   version. Do not mix processes on v0.11.0 with processes on older versions on
   one host. Service files left behind by an older version, by default in
   `/tmp/iceoryx2` on Linux and macOS and in `C:\Temp\iceoryx2` on Windows, make
   service creation fail; remove them after all processes using them have
   stopped.

---

<!--

## [0.1.0] - Initial Release

Based on iceoryx2 v0.8.0

### Features

- **Core Bindings**
  - P/Invoke bindings to iceoryx2 native library (C FFI)
  - Support for .NET 8.0 and .NET 9.0
  - Cross-platform support (Windows, Linux, macOS)

- **Publish-Subscribe Pattern**
  - `Publisher<T>` and `Subscriber<T>` for typed messaging
  - Zero-copy message transfer via shared memory
  - Support for dynamic payloads

- **Request-Response Pattern**
  - `Client<TRequest, TResponse>` and `Server<TRequest, TResponse>` support
  - Typed request/response communication

- **Event System**
  - `Notifier` and `Listener` for event-based signaling
  - `WaitSet` for multiplexed event handling
  - `IAsyncEnumerable<T>` support for async event consumption

- **Service Discovery**
  - Service discovery APIs for runtime service enumeration

- **Reactive Extensions** (`iceoryx2.Reactive`)
  - `IObservable<T>` integration for reactive programming
  - `ObservableWaitSet` for reactive event handling

- **Logging Integration**
  - `Microsoft.Extensions.Logging` integration
  - Configurable log levels

- **Quality of Service**
  - Configurable buffer sizes
  - History and subscriber settings

### Examples

- PublishSubscribe - Basic pub/sub pattern
- AsyncPubSub - Async/await pub/sub usage
- Event - Event notification example
- WaitSetMultiplexing - Multiplexed event handling
- WaitSetAsyncEnumerable - Async enumerable events
- ReactiveExample - Reactive extensions usage
- ObservableWaitSet - Observable pattern with WaitSet
- RequestResponse - Request/response pattern
- ServiceDiscovery - Service enumeration
- ComplexDataTypes - Structured data transfer
- Logging - Logging configuration
- QualityOfService - QoS settings

---

[Unreleased]: https://github.com/eclipse-iceoryx2/iceoryx2-csharp/compare/v0.1.0...HEAD
[0.1.0]: https://github.com/eclipse-iceoryx2/iceoryx2-csharp/releases/tag/v0.1.0

-->
