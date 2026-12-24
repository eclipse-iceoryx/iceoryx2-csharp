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

using Xunit;

namespace Iceoryx2.Tests;

public class WaitSetSignalHandlingModeTests
{
    [Theory]
    [InlineData(SignalHandlingMode.Disabled, SignalHandlingMode.Disabled)]
    [InlineData(SignalHandlingMode.Termination, SignalHandlingMode.TerminationAndInterrupt)]
    [InlineData(SignalHandlingMode.Interrupt, SignalHandlingMode.TerminationAndInterrupt)]
    [InlineData(SignalHandlingMode.TerminationAndInterrupt, SignalHandlingMode.TerminationAndInterrupt)]
    public void SignalHandling_RoundTrip(SignalHandlingMode mode, SignalHandlingMode expected)
    {
        using var node = NodeBuilder.New().Create().Expect("Failed to create node");

        using var waitset = node.WaitSetBuilder().SignalHandling(mode).Create().Expect("Failed to create WaitSet");

        Assert.Equal(expected, waitset.SignalHandlingMode);
    }

    [Theory]
    [InlineData(SignalHandlingMode.Disabled)]
    [InlineData(SignalHandlingMode.Termination)]
    [InlineData(SignalHandlingMode.Interrupt)]
    [InlineData(SignalHandlingMode.TerminationAndInterrupt)]
    public void SignalHandling_SendsOnlyValuesKnownToNative(SignalHandlingMode mode)
    {
        // iox2_signal_handling_mode_e: HANDLE_TERMINATION_REQUESTS = 1, DISABLED = 2.
        var expected = mode == SignalHandlingMode.Disabled ? 2 : 1;

        Assert.Equal(expected, (int)WaitSetBuilder.ToNative(mode));
    }
}