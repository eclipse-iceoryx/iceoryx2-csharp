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

using Iceoryx2.Native;
using Iceoryx2.SafeHandles;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Iceoryx2;

/// <summary>
/// Represents the result of a node wait operation.
/// </summary>
public enum NodeWaitResult
{
    /// <summary>
    /// The wait completed successfully after the specified cycle time.
    /// </summary>
    Ok,

    /// <summary>
    /// The wait was interrupted by a signal.
    /// </summary>
    Interrupt,

    /// <summary>
    /// A termination request was received.
    /// </summary>
    TerminationRequest,

    /// <summary>
    /// The wait failed because of an internal error.
    /// </summary>
    InternalError
}

/// <summary>
/// Represents a node in the Iceoryx2 system.
/// The node serves as a central entry point and is linked to a specific process within the Iceoryx2 ecosystem.
/// It provides capabilities for creating or opening services and managing node-specific resources.
/// </summary>
public sealed class Node : IDisposable
{
    internal SafeNodeHandle _handle;
    internal Iox2NativeMethods.iox2_service_type_e _serviceType;
    private bool _disposed;

    internal Node(SafeNodeHandle handle, Iox2NativeMethods.iox2_service_type_e serviceType = Iox2NativeMethods.iox2_service_type_e.IPC)
    {
        _handle = handle ?? throw new ArgumentNullException(nameof(handle));
        _serviceType = serviceType;
    }

    private static Iox2NativeMethods.iox2_callback_progression_e ServiceListCallback(IntPtr configPtr, IntPtr context)
    {
        try
        {
            var list = CallbackContext.Peek<List<ServiceStaticConfig>>(context);
            if (list is null || configPtr == IntPtr.Zero)
            {
                return Iox2NativeMethods.iox2_callback_progression_e.STOP;
            }

            // Read the basic fields directly from memory without creating the full struct
            // to avoid issues with the union in iox2_static_config_t.
            const int idLength = Iox2NativeMethods.IOX2_SERVICE_HASH_LENGTH_NULL_TERMINATED;
            const int nameLength = Iox2NativeMethods.IOX2_SERVICE_NAME_LENGTH;
            // The messaging pattern is a C enum following the two char arrays,
            // so it starts at the next int-aligned offset.
            const int patternOffset = (idLength + nameLength + sizeof(int) - 1) / sizeof(int) * sizeof(int);

            byte[] id = new byte[idLength];
            byte[] name = new byte[nameLength];

            Marshal.Copy(configPtr, id, 0, idLength);
            Marshal.Copy(IntPtr.Add(configPtr, idLength), name, 0, nameLength);
            var messagingPattern = (Iox2NativeMethods.iox2_messaging_pattern_e)Marshal.ReadInt32(configPtr, patternOffset);

            // Create a simplified service config without the problematic union.
            list.Add(new ServiceStaticConfig(id, name, messagingPattern));
            return Iox2NativeMethods.iox2_callback_progression_e.CONTINUE;
        }
        catch (Exception ex)
        {
            // Internal marshalling code — surface diagnostics on stderr so
            // failures here are debuggable. Distinct from the WaitSet
            // trampolines, which intentionally swallow user-callback
            // exceptions at the FFI boundary.
            Console.Error.WriteLine($"Error in service list callback: {ex.Message}");
            Console.Error.WriteLine($"Stack trace: {ex.StackTrace}");
            return Iox2NativeMethods.iox2_callback_progression_e.STOP;
        }
    }

    /// <summary>
    /// Gets the name of the node.
    /// </summary>
    public string Name
    {
        get
        {
            ThrowIfDisposed();
            // TODO: Implement proper node name retrieval
            return "node"; // Placeholder
        }
    }

    /// <summary>
    /// Gets the unique ID of the node.
    /// </summary>
    public Guid Id
    {
        get
        {
            ThrowIfDisposed();
            // TODO: Implement proper node ID retrieval
            return Guid.NewGuid(); // Placeholder
        }
    }

    /// <summary>
    /// Creates a builder for creating or opening a service.
    /// </summary>
    public ServiceBuilder ServiceBuilder()
    {
        ThrowIfDisposed();
        return new ServiceBuilder(this);
    }

    /// <summary>
    /// Creates a builder for a WaitSet with the service type of this node.
    /// </summary>
    public WaitSetBuilder WaitSetBuilder()
    {
        ThrowIfDisposed();
        return new WaitSetBuilder(this);
    }

    /// <summary>
    /// Waits for the specified duration while handling system signals properly.
    /// This is the recommended way to wait in a loop instead of Thread.Sleep.
    /// </summary>
    /// <param name="cycleTime">The duration to wait.</param>
    /// <returns>A result indicating whether the wait completed successfully, was interrupted, or failed.</returns>
    public NodeWaitResult Wait(TimeSpan cycleTime)
    {
        ThrowIfDisposed();

        var seconds = (ulong)cycleTime.TotalSeconds;
        var nanoseconds = (uint)((cycleTime.TotalSeconds - seconds) * 1_000_000_000);

        var nodeHandle = _handle.DangerousGetHandle();
        var result = Iox2NativeMethods.iox2_node_wait(ref nodeHandle, seconds, nanoseconds);

        if (result == Iox2NativeMethods.IOX2_OK)
        {
            return NodeWaitResult.Ok;
        }

        return MapWaitFailure(result);
    }

    internal static NodeWaitResult MapWaitFailure(int errorCode)
    {
        return (Iox2NativeMethods.iox2_node_wait_failure_e)errorCode switch
        {
            Iox2NativeMethods.iox2_node_wait_failure_e.INTERRUPT => NodeWaitResult.Interrupt,
            Iox2NativeMethods.iox2_node_wait_failure_e.TERMINATION_REQUEST => NodeWaitResult.TerminationRequest,
            _ => NodeWaitResult.InternalError
        };
    }

    /// <summary>
    /// Lists all available services in the system.
    /// </summary>
    /// <returns>A result containing a list of service static configurations or an error.</returns>
    public Result<List<ServiceStaticConfig>, ServiceListError> List()
    {
        ThrowIfDisposed();

        var services = new List<ServiceStaticConfig>();
        var contextPtr = CallbackContext.Pin(services);

        try
        {
            var configPtr = Iox2NativeMethods.iox2_config_global_config();

            var result = Iox2NativeMethods.iox2_service_list(
                _serviceType,
                configPtr,
                ServiceListCallback,
                contextPtr);

            if (result != Iox2NativeMethods.IOX2_OK)
            {
                var errorCode = (Iox2NativeMethods.iox2_service_list_error_e)result;
                var error = errorCode switch
                {
                    Iox2NativeMethods.iox2_service_list_error_e.INSUFFICIENT_PERMISSIONS => ServiceListError.InsufficientPermissions,
                    Iox2NativeMethods.iox2_service_list_error_e.INTERNAL_ERROR => ServiceListError.InternalError,
                    Iox2NativeMethods.iox2_service_list_error_e.INTERRUPT => ServiceListError.Interrupt,
                    _ => ServiceListError.InternalError
                };
                return Result<List<ServiceStaticConfig>, ServiceListError>.Err(error);
            }

            return Result<List<ServiceStaticConfig>, ServiceListError>.Ok(services);
        }
        finally
        {
            CallbackContext.Unpin<List<ServiceStaticConfig>>(contextPtr);
        }
    }

    /// <summary>
    /// Releases the unmanaged resources used by the Node and optionally releases the managed resources.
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
            throw new ObjectDisposedException(nameof(Node));
    }
}