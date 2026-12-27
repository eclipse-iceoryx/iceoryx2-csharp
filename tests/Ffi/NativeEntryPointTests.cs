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

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Xunit;

namespace Iceoryx2.Tests.Ffi;

public class NativeEntryPointTests
{
    // Imports which are known not to exist in the native library.
    private static readonly HashSet<string> KnownMissing = new()
    {
        // Never existed upstream, so WaitSet.Stop() has always thrown.
        // Pre-existing bug, to be fixed separately.
        "iox2_waitset_stop",
    };

    [Fact]
    public void AllDllImports_ResolveInNativeLibrary()
    {
        var bindings = typeof(Node).Assembly.GetType("Iceoryx2.Native.Iox2NativeMethods", throwOnError: true)!;
        var library = LoadLikeTheBindingsDo(bindings);

        var entryPoints = bindings
            .GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Select(method => (method.Name, Import: method.GetCustomAttribute<DllImportAttribute>()))
            .Where(x => x.Import is not null)
            .Select(x => string.IsNullOrEmpty(x.Import!.EntryPoint) ? x.Name : x.Import.EntryPoint)
            .ToList();
        Assert.NotEmpty(entryPoints);

        var missing = entryPoints
            .Where(name => !NativeLibrary.TryGetExport(library, name, out _))
            .ToHashSet();

        var unexpected = missing.Except(KnownMissing).OrderBy(name => name).ToList();
        Assert.True(unexpected.Count == 0,
            $"Entry points missing in the native library: {string.Join(", ", unexpected)}");

        var stale = KnownMissing.Except(missing).OrderBy(name => name).ToList();
        Assert.True(stale.Count == 0,
            $"Remove from KnownMissing, no longer missing or imported: {string.Join(", ", stale)}");
    }

    private static IntPtr LoadLikeTheBindingsDo(Type bindings)
    {
        var resolver = bindings.GetMethod("DllImportResolver", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(resolver);

        var handle = (IntPtr)resolver.Invoke(null, new object?[] { "iceoryx2_ffi_c", bindings.Assembly, null })!;
        Assert.NotEqual(IntPtr.Zero, handle);
        return handle;
    }
}