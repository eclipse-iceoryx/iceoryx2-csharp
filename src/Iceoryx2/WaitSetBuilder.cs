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

namespace Iceoryx2;

/// <summary>
/// Builder for creating a WaitSet. Obtained from <see cref="Node.WaitSetBuilder"/>.
/// </summary>
public sealed class WaitSetBuilder : IDisposable
{
    private SafeWaitSetBuilderHandle _handle;
    private bool _disposed;

    internal WaitSetBuilder(Node node)
    {
        var nodeHandle = node._handle.DangerousGetHandle();
        var handle = Native.Iox2NativeMethods.iox2_node_waitset_builder(ref nodeHandle, IntPtr.Zero);
        if (handle == IntPtr.Zero)
            throw new InvalidOperationException("Failed to create WaitSetBuilder");

        _handle = new SafeWaitSetBuilderHandle(handle);
    }

    /// <summary>
    /// Sets the signal handling mode for the WaitSet.
    /// Determines which POSIX signals will wake up the WaitSet.
    /// </summary>
    /// <param name="mode">The signal handling mode.</param>
    /// <returns>This builder for method chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The mode is not a defined value.</exception>
    public WaitSetBuilder SignalHandling(SignalHandlingMode mode)
    {
        ThrowIfDisposed();

        var handlePtr = _handle.DangerousGetHandle();
        Native.Iox2NativeMethods.iox2_waitset_builder_set_signal_handling_mode(
            ref handlePtr,
            ToNative(mode));

        return this;
    }

    internal static Native.Iox2NativeMethods.iox2_signal_handling_mode_e ToNative(SignalHandlingMode mode)
    {
        return mode switch
        {
            SignalHandlingMode.Disabled => Native.Iox2NativeMethods.iox2_signal_handling_mode_e.DISABLED,
            SignalHandlingMode.Termination or
            SignalHandlingMode.Interrupt or
            SignalHandlingMode.TerminationAndInterrupt =>
                Native.Iox2NativeMethods.iox2_signal_handling_mode_e.HANDLE_TERMINATION_REQUESTS,
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown signal handling mode")
        };
    }

    /// <summary>
    /// Creates the WaitSet. Its service type is the one of the node which created this builder.
    /// The builder is consumed by this call.
    /// </summary>
    /// <returns>Result containing the WaitSet on success, or an error.</returns>
    public Result<WaitSet, Iox2Error> Create()
    {
        ThrowIfDisposed();

        var handlePtr = _handle.DangerousGetHandle();
        var result = Native.Iox2NativeMethods.iox2_waitset_builder_create(
            handlePtr,
            IntPtr.Zero,
            out var waitsetHandle);

        // Builder is consumed on create (success or failure)
        _disposed = true;
        _handle.SetHandleAsInvalid();

        if (result != Native.Iox2NativeMethods.IOX2_OK)
        {
            return Result<WaitSet, Iox2Error>.Err(Iox2Error.WaitSetCreationFailed);
        }

        return Result<WaitSet, Iox2Error>.Ok(new WaitSet(new SafeWaitSetHandle(waitsetHandle)));
    }

    /// <summary>
    /// Disposes of the WaitSetBuilder.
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
            throw new ObjectDisposedException(nameof(WaitSetBuilder));
    }
}