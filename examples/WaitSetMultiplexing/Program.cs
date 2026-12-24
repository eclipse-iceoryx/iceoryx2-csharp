// Copyright (c) 2024 Contributors to the Eclipse Foundation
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

using Iceoryx2;

class Program
{
    static async Task<int> Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.WriteLine("Usage:");
            Console.WriteLine("  dotnet run wait SERVICE_NAME_1 SERVICE_NAME_2");
            Console.WriteLine("  dotnet run notify EVENT_ID SERVICE_NAME");
            return -1;
        }

        var command = args[0];

        if (command == "wait")
        {
            return RunWaiter(args.Skip(1).ToArray());
        }
        else if (command == "notify")
        {
            return await RunNotifierAsync(args.Skip(1).ToArray());
        }
        else
        {
            Console.WriteLine($"Unknown command: {command}");
            Console.WriteLine("Valid commands: wait, notify");
            return -1;
        }
    }

    static int RunWaiter(string[] args)
    {
        if (args.Length != 2)
        {
            Console.WriteLine("Usage: dotnet run wait SERVICE_NAME_1 SERVICE_NAME_2");
            return -1;
        }

        var serviceName1 = args[0];
        var serviceName2 = args[1];

        // The using declarations dispose in reverse order: guards, WaitSet, listeners, services,
        // node. The guards and the WaitSet must go before the listeners, otherwise the native
        // library can abort the process.
        using var node = NodeBuilder.New().Create().Expect("Failed to create node");

        // Create first event service
        using var service1 = node.ServiceBuilder()
            .Event()
            .Open(serviceName1)
            .Expect($"Failed to create service '{serviceName1}'");

        // Create second event service
        using var service2 = node.ServiceBuilder()
            .Event()
            .Open(serviceName2)
            .Expect($"Failed to create service '{serviceName2}'");

        // Create listeners
        using var listener1 = service1.CreateListener()
            .Expect($"Failed to create listener for '{serviceName1}'");

        using var listener2 = service2.CreateListener()
            .Expect($"Failed to create listener for '{serviceName2}'");

        // Create WaitSet with signal handling for graceful shutdown
        using var waitset = node.WaitSetBuilder()
            .SignalHandling(SignalHandlingMode.TerminationAndInterrupt)
            .Create()
            .Expect("Failed to create WaitSet");

        // Attach listeners to WaitSet
        Console.WriteLine("Attaching listeners to WaitSet...");
        using var guard1 = waitset.AttachNotification(listener1).Expect($"Failed to attach listener for '{serviceName1}'");
        Console.WriteLine($"✓ Attached listener for service '{serviceName1}'");

        using var guard2 = waitset.AttachNotification(listener2).Expect($"Failed to attach listener for '{serviceName2}'");
        Console.WriteLine($"✓ Attached listener for service '{serviceName2}'");

        var guards = new[] { guard1, guard2 };
        var listeners = new[] { listener1, listener2 };
        var serviceNames = new[] { serviceName1, serviceName2 };

        Console.WriteLine($"Waiting on services: '{serviceName1}' and '{serviceName2}'");

        // Event processing callback
        CallbackProgression OnEvent(WaitSetAttachmentId attachmentId)
        {
            for (int i = 0; i < guards.Length; i++)
            {
                if (attachmentId.HasEventFrom(guards[i]))
                {
                    // CRITICAL: Consume ALL pending events. The first TryWait() moves them into
                    // the listener, and the WaitSet does not wake again for events buffered there.
                    while (true)
                    {
                        var eventResult = listeners[i].TryWait();
                        if (eventResult.IsOk)
                        {
                            var eventIdOpt = eventResult.Unwrap();
                            if (eventIdOpt.HasValue)
                            {
                                var eventId = eventIdOpt.Value;
                                Console.WriteLine($"[service: '{serviceNames[i]}'] event received with id: {eventId.Value}");
                            }
                            else
                            {
                                break; // No more events available
                            }
                        }
                        else
                        {
                            // Error occurred
                            break;
                        }
                    }

                    break;
                }
            }

            return CallbackProgression.Continue;
        }

        // Run the event loop on the main thread. The timeout bounds how long a signal can go
        // unnoticed if it does not interrupt the wait. An interrupted wait is just repeated: after
        // SIGINT or SIGTERM the next call returns TerminationRequest.
        Result<WaitSetRunResult, Iox2Error> result;
        do
        {
            result = waitset.WaitAndProcessOnce(OnEvent, TimeSpan.FromMilliseconds(100));
        }
        while (result.IsOk && result.Unwrap() is (WaitSetRunResult.AllEventsHandled or WaitSetRunResult.Interrupt));

        Console.WriteLine($"WaitSet completed with result: {result}");

        return result.IsOk ? 0 : 1;
    }

    static async Task<int> RunNotifierAsync(string[] args)
    {
        if (args.Length != 2)
        {
            Console.WriteLine("Usage: dotnet run notify EVENT_ID SERVICE_NAME");
            return -1;
        }

        if (!ulong.TryParse(args[0], out var eventIdValue))
        {
            Console.WriteLine($"Invalid EVENT_ID: {args[0]}");
            return -1;
        }

        var serviceName = args[1];

        // Create node
        var node = NodeBuilder.New().Create().Expect("Failed to create node");

        // Create event service
        var service = node.ServiceBuilder()
            .Event()
            .Open(serviceName)
            .Expect($"Failed to create service '{serviceName}'");

        // Create notifier
        var notifier = service.CreateNotifier()
            .Expect($"Failed to create notifier for '{serviceName}'");

        Console.WriteLine($"Sending events with ID {eventIdValue} to service '{serviceName}'");
        Console.WriteLine("Note: If event ID is too large, you may need to configure MaxEventId on the service");

        // Send events periodically until interrupted
        var eventId = new EventId(eventIdValue);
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
                notifier.Notify(eventId)
                    .Expect("Failed to notify listener");

                Console.WriteLine($"[service: '{serviceName}'] Triggered event with id {eventIdValue}");

                await Task.Delay(1000, cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when Ctrl+C is pressed
        }

        Console.WriteLine("\nShutting down...");

        // Cleanup
        notifier.Dispose();
        service.Dispose();
        node.Dispose();

        return 0;
    }
}