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

namespace Iceoryx2;

/// <summary>
/// Defines how the WaitSet handles POSIX signals (SIGTERM, SIGINT).
/// </summary>
/// <remarks>
/// <para>
/// The native library only knows whether termination requests are handled or not. It does not
/// distinguish <see cref="Termination"/>, <see cref="Interrupt"/> and
/// <see cref="TerminationAndInterrupt"/>: each of them handles both signals, and
/// <see cref="WaitSet.SignalHandlingMode"/> reports <see cref="TerminationAndInterrupt"/>.
/// </para>
/// <para>
/// A WaitSet which handles signals consumes them, so <see cref="System.Console.CancelKeyPress"/>
/// does not fire.
/// </para>
/// <para>
/// A signal usually interrupts only the main thread. A wait without a timeout on another
/// thread, which includes <see cref="WaitSet.Events(System.Threading.CancellationToken)"/>,
/// notices the signal only when the next event arrives. Wait on the main thread, or call
/// <see cref="WaitSet.WaitAndProcessOnce(System.Func{WaitSetAttachmentId, CallbackProgression}, System.TimeSpan)"/>
/// in a loop.
/// </para>
/// </remarks>
public enum SignalHandlingMode
{
    /// <summary>
    /// Signal handling is disabled. The WaitSet will not wake up on signals.
    /// </summary>
    Disabled = 0,

    /// <summary>
    /// Wake up on SIGTERM and SIGINT. Same as <see cref="TerminationAndInterrupt"/>.
    /// </summary>
    Termination = 1,

    /// <summary>
    /// Wake up on SIGTERM and SIGINT. Same as <see cref="TerminationAndInterrupt"/>.
    /// </summary>
    Interrupt = 2,

    /// <summary>
    /// Wake up on both SIGTERM and SIGINT.
    /// </summary>
    TerminationAndInterrupt = 3
}