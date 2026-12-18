// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Diagnostics.DataContractReader.Contracts;
using Microsoft.Diagnostics.DataContractReader.Data;
using Microsoft.Diagnostics.DataContractReader.TestInfrastructure;
using Microsoft.Diagnostics.DataContractReader.TestInfrastructure.ContractDescriptor;
using Microsoft.Diagnostics.DataContractReader.Tests.ExecutionManager;
using Moq;
using Xunit;

namespace Microsoft.Diagnostics.DataContractReader.Tests;

[CollectionDefinition(nameof(CrossStopCacheTests), DisableParallelization = true)]
public sealed class CrossStopCacheTestsCollection
{
}

// CrossStopCache is process-wide, so these tests must not run in parallel with other tests.
[Collection(nameof(CrossStopCacheTests))]
public sealed class CrossStopCacheTests : IDisposable
{
    private const ulong KeptAddress = 0x1000;
    private const ulong PlainAddress = 0x2000;
    private const ulong RefreshAddress = 0x3000;
    private const ulong DisablingAddress = 0x4000;

    private readonly byte[] _kept = new byte[16];
    private readonly byte[] _plain = new byte[16];
    private readonly byte[] _refresh = new byte[16];
    private readonly byte[] _disabling = new byte[16];
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"cdac-xstop-test-{Guid.NewGuid():N}");

    public CrossStopCacheTests()
    {
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        // Restore the process default so other tests see the configuration they would without these tests.
        bool enabled = CrossStopCache.IsEnabledValue(Environment.GetEnvironmentVariable(CrossStopCache.EnabledVariable));
        CrossStopCache.ConfigureForTesting(enabled, verify: false, directory: null, forceAllTargets: enabled);
        Directory.Delete(_directory, recursive: true);
    }

    private ContractDescriptorTarget CreateTarget()
    {
        TargetTestHelpers helpers = new(new MockTarget.Architecture { IsLittleEndian = true, Is64Bit = true });
        ContractDescriptorBuilder builder = new(helpers);
        builder.AddHeapFragment(new MockMemorySpace.HeapFragment { Address = KeptAddress, Data = _kept, Name = "Kept" });
        builder.AddHeapFragment(new MockMemorySpace.HeapFragment { Address = PlainAddress, Data = _plain, Name = "Plain" });
        builder.AddHeapFragment(new MockMemorySpace.HeapFragment { Address = RefreshAddress, Data = _refresh, Name = "Refresh" });
        builder.AddHeapFragment(new MockMemorySpace.HeapFragment { Address = DisablingAddress, Data = _disabling, Name = "Disabling" });
        ContractDescriptorBuilder.DescriptorBuilder descriptor = new(builder);
        descriptor.SetTypes(new Dictionary<DataType, Target.TypeInfo>
            {
                [DataType.MethodTable] = new()
                {
                    Size = 16,
                    Fields = new Dictionary<string, Target.FieldInfo>
                    {
                        ["Value"] = new() { Offset = 0, TypeName = "uint32" },
                        ["Volatile"] = new() { Offset = 4, TypeName = "uint32" },
                    },
                },
            })
            .SetGlobals(System.Array.Empty<(string, ulong, string?)>())
            .SetContracts([]);
        return builder.CreateTarget(descriptor);
    }

    private static void SetValue(byte[] memory, uint value, int offset = 0) => BitConverter.TryWriteBytes(memory.AsSpan(offset), value);

    private static uint Kept(ContractDescriptorTarget target) => target.ProcessedData.GetOrAdd<KeptTestData>(KeptAddress).Value;

    private static uint Plain(ContractDescriptorTarget target) => target.ProcessedData.GetOrAdd<PlainTestData>(PlainAddress).Value;

    private List<JsonElement> ReadLog(string path)
    {
        CrossStopCache.FlushLogForTesting();
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using StreamReader reader = new(stream);
        List<JsonElement> records = [];
        while (reader.ReadLine() is string line)
            records.Add(JsonDocument.Parse(line).RootElement.Clone());

        return records;
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("true", false)]
    public void CacheIsOnOnlyWhenExplicitlyEnabled(string? value, bool expected)
    {
        Assert.Equal(expected, CrossStopCache.IsEnabledValue(value));
    }

    [Theory]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, true)]
    [InlineData(false, true, true, false)]
    public void CacheAppliesOnlyWhenTargetPolicyIsEnabled(bool enabled, bool forceAllTargets, bool isWasm, bool expected)
    {
        CrossStopCache.ConfigureForTesting(enabled, verify: false, directory: null, forceAllTargets);
        Assert.Equal(expected, CrossStopCache.AppliesTo(isWasm));
    }

    [Fact]
    public void NotificationsAreNoOpsWhenDisabled()
    {
        CrossStopCache.ConfigureForTesting(enabled: false, verify: false, directory: null);
        int version = CrossStopCache.PendingVersion;

        CrossStopCache.NotifyTargetWrite(KeptAddress, 4);
        CrossStopCache.InvalidateAll("disabled");

        Assert.Equal(version, CrossStopCache.PendingVersion);
    }

    [Fact]
    public void UnacknowledgedWritesCollapseIntoInvalidateAll()
    {
        CrossStopCache.ConfigureForTesting(enabled: true, verify: false, directory: null);
        int seen = CrossStopCache.PendingVersion;
        for (int i = 0; i <= CrossStopCache.MaxPendingWrites; i++)
            CrossStopCache.NotifyTargetWrite((ulong)i * 16, 16);

        List<(ulong Address, ulong Size)> writes = [];
        CrossStopCache.GetPending(seen, writes, out bool invalidateAll);
        Assert.True(invalidateAll);
        Assert.Empty(writes);
    }

    [Theory]
    [InlineData(FlushScope.ForwardExecution)]
    [InlineData(FlushScope.All)]
    public void OffModeDropsEverythingOnEveryFlush(FlushScope scope)
    {
        CrossStopCache.ConfigureForTesting(enabled: false, verify: false, directory: null);
        ContractDescriptorTarget target = CreateTarget();
        SetValue(_kept, 1);
        Assert.Equal(1u, Kept(target));

        SetValue(_kept, 2);
        target.Flush(scope);
        Assert.Equal(2u, Kept(target));
    }

    [Fact]
    public void ForwardExecutionKeepsOnlyCrossStopDataAndAllDropsIt()
    {
        string path = CrossStopCache.ConfigureForTesting(enabled: true, verify: false, directory: _directory)!;
        ContractDescriptorTarget target = CreateTarget();
        SetValue(_kept, 1);
        SetValue(_plain, 10);
        Assert.Equal(1u, Kept(target));
        Assert.Equal(10u, Plain(target));

        SetValue(_kept, 2);
        SetValue(_plain, 20);
        target.Flush(FlushScope.ForwardExecution);
        Assert.Equal(1u, Kept(target));
        Assert.Equal(20u, Plain(target));

        target.Flush(FlushScope.All);
        Assert.Equal(2u, Kept(target));

        List<JsonElement> records = ReadLog(path);
        List<JsonElement> flushes = records.Where(r => r.GetProperty("t").GetString() == "flush").ToList();
        Assert.Equal(2, flushes.Count);
        Assert.Equal("ForwardExecution", flushes[0].GetProperty("effective").GetString());
        Assert.Equal(1, flushes[0].GetProperty("kept").GetProperty("data.MethodTable").GetInt32());
        Assert.Equal("All", flushes[1].GetProperty("effective").GetString());
        Assert.Equal(1, flushes[1].GetProperty("keptHits").GetProperty("MethodTable").GetInt32());
    }

    [Fact]
    public void RefreshOnFirstUseRecreatesStaleEntriesOncePerStop()
    {
        CrossStopCache.ConfigureForTesting(enabled: true, verify: false, directory: null);
        ContractDescriptorTarget target = CreateTarget();
        SetValue(_refresh, 1);
        RefreshingTestData first = target.ProcessedData.GetOrAdd<RefreshingTestData>(RefreshAddress);
        Assert.Equal(1u, first.Value);

        target.Flush(FlushScope.ForwardExecution);
        Assert.Same(first, target.ProcessedData.GetOrAdd<RefreshingTestData>(RefreshAddress));
        Assert.Equal(1, first.RefreshCount);

        SetValue(_refresh, 2);
        target.Flush(FlushScope.ForwardExecution);
        RefreshingTestData second = target.ProcessedData.GetOrAdd<RefreshingTestData>(RefreshAddress);
        Assert.NotSame(first, second);
        Assert.Equal(2u, second.Value);
        Assert.Same(second, target.ProcessedData.GetOrAdd<RefreshingTestData>(RefreshAddress));
    }

    [Theory]
    [InlineData(false, KeptAddress, true)]
    [InlineData(false, KeptAddress + 12, true)]
    [InlineData(false, KeptAddress + 16, false)]
    [InlineData(true, KeptAddress + 4, true)]
    [InlineData(true, KeptAddress + 16, false)]
    public void WritesEvictOverlappingKeptEntries(bool viaDbiNotification, ulong writeAddress, bool evicted)
    {
        CrossStopCache.ConfigureForTesting(enabled: true, verify: false, directory: null);
        ContractDescriptorTarget target = CreateTarget();
        SetValue(_kept, 1);
        Assert.Equal(1u, Kept(target));
        target.Flush(FlushScope.ForwardExecution);
        SetValue(_kept, 2);

        if (viaDbiNotification)
        {
            CrossStopCache.NotifyTargetWrite(writeAddress, 4);
            _ = target.Contracts;
        }
        else if (writeAddress < KeptAddress + 16)
        {
            target.Write<uint>(writeAddress, 2);
        }
        else
        {
            target.Write<uint>(PlainAddress, 2);
        }

        Assert.Equal(evicted ? 2u : 1u, Kept(target));
    }

    [Fact]
    public void InvalidateAllMakesNextForwardFlushClearEverything()
    {
        string path = CrossStopCache.ConfigureForTesting(enabled: true, verify: false, directory: _directory)!;
        ContractDescriptorTarget target = CreateTarget();
        SetValue(_kept, 1);
        Assert.Equal(1u, Kept(target));

        CrossStopCache.InvalidateAll("test");
        SetValue(_kept, 2);
        target.Flush(FlushScope.ForwardExecution);
        Assert.Equal(2u, Kept(target));

        SetValue(_kept, 3);
        target.Flush(FlushScope.ForwardExecution);
        Assert.Equal(2u, Kept(target));

        List<JsonElement> flushes = ReadLog(path).Where(r => r.GetProperty("t").GetString() == "flush").ToList();
        Assert.Equal("All", flushes[0].GetProperty("effective").GetString());
        Assert.Equal("invalidate-all", flushes[0].GetProperty("reason").GetString());
        Assert.Equal("ForwardExecution", flushes[1].GetProperty("effective").GetString());
    }

    [Fact]
    public void DisablingEntryStopsCrossStopCachingForTheTarget()
    {
        CrossStopCache.ConfigureForTesting(enabled: true, verify: false, directory: null);
        ContractDescriptorTarget target = CreateTarget();
        SetValue(_kept, 1);
        Assert.Equal(1u, Kept(target));
        _ = target.ProcessedData.GetOrAdd<DisablingTestData>(DisablingAddress);

        SetValue(_kept, 2);
        target.Flush(FlushScope.ForwardExecution);
        Assert.Equal(2u, Kept(target));
        Assert.Equal("disabled-by-MethodTable", target.ProcessedData.CrossStopDisabledReason);

        SetValue(_kept, 3);
        target.Flush(FlushScope.ForwardExecution);
        Assert.Equal(3u, Kept(target));
    }

    [Fact]
    public void VerifyReportsChangedKeptFields()
    {
        string path = CrossStopCache.ConfigureForTesting(enabled: true, verify: true, directory: _directory)!;
        ContractDescriptorTarget target = CreateTarget();
        SetValue(_kept, 1);
        SetValue(_kept, 7, offset: 4);
        Assert.Equal(1u, Kept(target));

        target.Flush(FlushScope.ForwardExecution);
        SetValue(_kept, 2);
        SetValue(_kept, 8, offset: 4);
        Assert.Equal(1u, Kept(target));
        Assert.Equal(1u, Kept(target));

        target.Flush(FlushScope.ForwardExecution);
        Assert.Equal(1u, Kept(target));
        target.Flush(FlushScope.ForwardExecution);

        List<JsonElement> records = ReadLog(path);
        List<JsonElement> mismatches = records.Where(r => r.GetProperty("t").GetString() == "mismatch").ToList();
        Assert.Equal(2, mismatches.Count);
        JsonElement value = mismatches.Single(m => m.GetProperty("field").GetString() == "Value");
        Assert.Equal("data", value.GetProperty("kind").GetString());
        Assert.Equal("MethodTable", value.GetProperty("type").GetString());
        Assert.Equal($"0x{KeptAddress:x}", value.GetProperty("addr").GetString());
        Assert.Equal("01000000", value.GetProperty("kept").GetString());
        Assert.Equal("02000000", value.GetProperty("fresh").GetString());
        Assert.False(value.GetProperty("volatile").GetBoolean());
        Assert.True(mismatches.Single(m => m.GetProperty("field").GetString() == "Volatile").GetProperty("volatile").GetBoolean());

        // The second stop compares against the bytes seen in the first, so the change is reported once.
        List<JsonElement> summaries = records.Where(r => r.GetProperty("t").GetString() == "summary").ToList();
        Assert.Equal(3, summaries.Count);
        Assert.Equal(0, summaries[0].GetProperty("checked").GetInt64());
        Assert.Equal(1, summaries[1].GetProperty("mismatches").GetInt64());
        Assert.Equal(1, summaries[1].GetProperty("volatileMismatches").GetInt64());
        Assert.Equal(0, summaries[2].GetProperty("mismatches").GetInt64());
        Assert.Equal(4, summaries[2].GetProperty("totalChecked").GetInt64());
        Assert.Equal(1, summaries[2].GetProperty("totalMismatches").GetInt64());
    }

    private sealed record LoaderTarget(ContractDescriptorTarget Target, MockLoaderBuilder Loader, MockLoaderModule A, MockLoaderModule B);

    private static LoaderTarget CreateLoaderTarget(bool loaded = true, bool collectible = false, Action<ulong, int>? readObserver = null)
    {
        TargetTestHelpers helpers = new(new MockTarget.Architecture { IsLittleEndian = true, Is64Bit = true });
        ContractDescriptorBuilder builder = new(helpers) { ReadObserver = readObserver };
        MockLoaderBuilder loader = new(builder, (0x0001_0000, 0x0002_0000));
        MockLoaderModule a = loader.AddModule(simpleName: "A", path: @"C:.dll");
        MockLoaderModule b = loader.AddModule(simpleName: "B", path: @"C:.dll");
        ContractDescriptorBuilder.DescriptorBuilder descriptor = new(builder);
        descriptor.SetTypes(LoaderTests.CreateContractTypes(loader))
            .SetGlobals(System.Array.Empty<(string, ulong, string?)>())
            .SetContracts(new Dictionary<string, string> { ["Loader"] = "c1" });
        ContractDescriptorTarget target = builder.CreateTarget(descriptor);

        // Written before anything is cached, so no cross-stop eviction is involved.
        target.Write<byte>(a.Assembly + (ulong)loader.AssemblyLayout.GetField("IsLoaded").Offset, loaded ? (byte)1 : (byte)0);
        target.Write<byte>(a.Assembly + (ulong)loader.AssemblyLayout.GetField("IsCollectible").Offset, collectible ? (byte)1 : (byte)0);
        _ = target.ProcessedData.GetOrAdd<Data.Assembly>(a.Assembly);
        return new LoaderTarget(target, loader, a, b);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LoaderKeepsModuleDataAndNamesUntilFullFlush(bool verify)
    {
        string path = CrossStopCache.ConfigureForTesting(enabled: true, verify, directory: _directory)!;
        (ContractDescriptorTarget target, _, MockLoaderModule a, MockLoaderModule b) = CreateLoaderTarget();
        ILoader loader = target.Contracts.Loader;
        Contracts.ModuleHandle handle = loader.GetModuleHandleFromModulePtr(a.Address);
        Data.Module module = target.ProcessedData.GetOrAdd<Data.Module>(a.Address);
        Assert.Equal("A", loader.GetSimpleName(handle));
        Assert.Equal(@"C:.dll", loader.GetPath(handle));

        target.Flush(FlushScope.ForwardExecution);
        a.SimpleName = b.SimpleName;
        Assert.Same(module, target.ProcessedData.GetOrAdd<Data.Module>(a.Address));
        Assert.Equal("A", loader.GetSimpleName(handle));
        Assert.Equal(@"C:.dll", loader.GetPath(handle));

        target.Flush(FlushScope.All);
        Assert.NotSame(module, target.ProcessedData.GetOrAdd<Data.Module>(a.Address));
        Assert.Equal("B", loader.GetSimpleName(handle));

        List<JsonElement> records = ReadLog(path);
        JsonElement keptFlush = records.First(r => r.GetProperty("t").GetString() == "flush");
        Assert.Equal(1, keptFlush.GetProperty("kept").GetProperty("data.Module").GetInt32());
        Assert.Equal(1, keptFlush.GetProperty("kept").GetProperty("data.Assembly").GetInt32());
        Assert.Equal(2, keptFlush.GetProperty("kept").GetProperty("loader.moduleStrings").GetInt32());
        List<JsonElement> mismatches = records.Where(r => r.GetProperty("t").GetString() == "mismatch").ToList();
        if (verify)
        {
            Assert.Contains(mismatches, m => m.GetProperty("type").GetString() == "Module" && m.GetProperty("field").GetString() == "SimpleName");
            Assert.Contains(mismatches, m => m.GetProperty("type").GetString() == "loader.moduleString"
                && m.GetProperty("kept").GetString() == "A" && m.GetProperty("fresh").GetString() == "B");
        }
        else
        {
            Assert.Empty(mismatches);
        }
    }

    [Fact]
    public void ModuleRefreshesFlagsAndInvalidatesOnMetadataGenerationChange()
    {
        string path = CrossStopCache.ConfigureForTesting(enabled: true, verify: false, directory: _directory)!;
        (ContractDescriptorTarget target, _, MockLoaderModule a, _) = CreateLoaderTarget();
        Data.Module module = target.ProcessedData.GetOrAdd<Data.Module>(a.Address);

        target.Flush(FlushScope.ForwardExecution);
        a.Flags = 0x20;
        Assert.Same(module, target.ProcessedData.GetOrAdd<Data.Module>(a.Address));
        Assert.Equal(0x20u, module.Flags);

        target.Flush(FlushScope.ForwardExecution);
        int offset = a.Layout.GetField("MetadataGeneration").Offset;
        BitConverter.TryWriteBytes(a.Memory.Span.Slice(offset), 1u);
        Data.Module refreshed = target.ProcessedData.GetOrAdd<Data.Module>(a.Address);
        Assert.NotSame(module, refreshed);
        Assert.Equal(1u, refreshed.MetadataGeneration);

        target.Flush(FlushScope.ForwardExecution);
        Assert.NotSame(refreshed, target.ProcessedData.GetOrAdd<Data.Module>(a.Address));
        List<JsonElement> flushes = ReadLog(path).Where(r => r.GetProperty("t").GetString() == "flush").ToList();
        Assert.Equal("All", flushes[^1].GetProperty("effective").GetString());
        Assert.Equal("invalidate-all", flushes[^1].GetProperty("reason").GetString());
    }

    [Fact]
    public void ModuleOfAssemblyNotYetLoadedIsNotKept()
    {
        CrossStopCache.ConfigureForTesting(enabled: true, verify: false, directory: null);
        (ContractDescriptorTarget target, _, MockLoaderModule a, _) = CreateLoaderTarget(loaded: false);
        Data.Module module = target.ProcessedData.GetOrAdd<Data.Module>(a.Address);
        target.Flush(FlushScope.ForwardExecution);
        Assert.NotSame(module, target.ProcessedData.GetOrAdd<Data.Module>(a.Address));
    }

    // The runtime sets Assembly::m_isLoaded while the target runs. Keep decisions must use the value read when the
    // entry was created (the data's fields are otherwise read lazily, possibly at flush time).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AssemblyThatFinishesLoadingWhileRunningIsNotKeptUntilReadAgain(bool verify)
    {
        string path = CrossStopCache.ConfigureForTesting(enabled: true, verify, directory: _directory)!;
        (ContractDescriptorTarget target, MockLoaderBuilder loader, MockLoaderModule a, _) = CreateLoaderTarget(loaded: false);
        Data.Assembly loading = target.ProcessedData.GetOrAdd<Data.Assembly>(a.Assembly);
        Data.Module module = target.ProcessedData.GetOrAdd<Data.Module>(a.Address);

        // The assembly finishes loading after Continue; the cDAC is not told about the runtime's own writes.
        loader.Builder.BorrowAddressRange(a.Assembly + (ulong)loader.AssemblyLayout.GetField("IsLoaded").Offset, 1)[0] = 1;
        target.Flush(FlushScope.ForwardExecution);

        Data.Assembly loaded = target.ProcessedData.GetOrAdd<Data.Assembly>(a.Assembly);
        Assert.NotSame(loading, loaded);
        Assert.False(loading.IsLoaded);
        Assert.True(loaded.IsLoaded);
        Data.Module moduleAfterLoad = target.ProcessedData.GetOrAdd<Data.Module>(a.Address);
        Assert.NotSame(module, moduleAfterLoad);

        target.Flush(FlushScope.ForwardExecution);
        Assert.Same(loaded, target.ProcessedData.GetOrAdd<Data.Assembly>(a.Assembly));
        Assert.Same(moduleAfterLoad, target.ProcessedData.GetOrAdd<Data.Module>(a.Address));
        Assert.DoesNotContain(ReadLog(path), r => r.GetProperty("t").GetString() == "mismatch");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForwardExecutionFlushMakesNoTargetReads(bool verify)
    {
        string path = CrossStopCache.ConfigureForTesting(enabled: true, verify, directory: _directory)!;
        List<(ulong Address, int Size)> reads = [];
        bool recording = false;
        (ContractDescriptorTarget target, _, MockLoaderModule a, MockLoaderModule b) = CreateLoaderTarget(
            readObserver: (address, size) =>
            {
                if (recording)
                    reads.Add((address, size));
            });
        ILoader loader = target.Contracts.Loader;

        for (int stop = 0; stop < 3; stop++)
        {
            // Entries created but never otherwise used, plus entries used through the Loader contract.
            _ = target.ProcessedData.GetOrAdd<Data.Module>(b.Address);
            _ = target.ProcessedData.GetOrAdd<Data.Assembly>(b.Assembly);
            Contracts.ModuleHandle handle = loader.GetModuleHandleFromModulePtr(a.Address);
            _ = loader.GetSimpleName(handle);
            _ = loader.GetPath(handle);

            recording = true;
            target.Flush(FlushScope.ForwardExecution);
            recording = false;
            Assert.Empty(reads);
        }

        List<JsonElement> records = ReadLog(path);
        Assert.DoesNotContain(records, r => r.GetProperty("t").GetString() == "rd" && r.GetProperty("phase").GetString() == "flush");
        Assert.All(records.Where(r => r.GetProperty("t").GetString() == "flush"),
            r => Assert.False(r.GetProperty("reads").TryGetProperty("flush", out _)));
        Assert.Contains(records, r => r.GetProperty("t").GetString() == "flush" && r.GetProperty("reads").TryGetProperty("materialize", out _));
    }

    [Fact]
    public void CollectibleAssemblyDisablesCrossStopCaching()
    {
        CrossStopCache.ConfigureForTesting(enabled: true, verify: false, directory: null);
        (ContractDescriptorTarget target, _, MockLoaderModule a, _) = CreateLoaderTarget(collectible: true);
        Data.Module module = target.ProcessedData.GetOrAdd<Data.Module>(a.Address);
        target.Flush(FlushScope.ForwardExecution);
        Assert.Equal("disabled-by-Assembly", target.ProcessedData.CrossStopDisabledReason);
        Assert.NotSame(module, target.ProcessedData.GetOrAdd<Data.Module>(a.Address));
    }

    private const ulong CodeRangeStart = 0x0a0a_0000u;
    private const uint CodeRangeSize = 0xc000u;
    private const uint MethodSize = 0x450;
    private const ulong ExpectedMethodDesc = 0x0101_aaa0;

    // Returns data-target reads for: a kept IP after a flush, a new IP in the same method after the flush,
    // and a miss outside any range after a second flush.
    private static (int KeptIp, int NewIp, int Miss) MeasureExecutionManagerReads(bool enabled, bool evict = false)
    {
        CrossStopCache.ConfigureForTesting(enabled, verify: false, directory: null);
        MockTarget.Architecture arch = new() { IsLittleEndian = true, Is64Bit = true };
        MockExecutionManagerBuilder emBuilder = new("c1", arch, MockExecutionManagerBuilder.DefaultAllocationRange);
        MockExecutionManagerBuilder.JittedCodeRange jittedCode = emBuilder.AllocateJittedCodeRange(CodeRangeStart, CodeRangeSize);
        ulong methodStart = emBuilder.AddJittedMethod(jittedCode, MethodSize, ExpectedMethodDesc).CodeAddress;
        NibbleMapTestBuilderBase nibBuilder = emBuilder.CreateNibbleMap(CodeRangeStart, CodeRangeSize);
        nibBuilder.AllocateCodeChunk(new TargetCodePointer(methodStart), MethodSize);
        MockCodeHeapListNode codeHeapListNode = emBuilder.AddCodeHeapListNode(0, CodeRangeStart, CodeRangeStart + CodeRangeSize, CodeRangeStart, nibBuilder.NibbleMapFragment.Address);
        MockRangeSection rangeSection = emBuilder.AddRangeSection(jittedCode, 0x000b_ff00, codeHeapListNode.Address);
        _ = emBuilder.AddRangeSectionFragment(jittedCode, rangeSection.Address);

        int reads = 0;
        MockMemorySpace.MemoryContext memory = emBuilder.Builder.GetMemoryContext();
        Mock<IRuntimeInfo> runtimeInfo = new();
        runtimeInfo.Setup(r => r.GetTargetOperatingSystem()).Returns(RuntimeInfoOperatingSystem.Windows);
        runtimeInfo.Setup(r => r.GetTargetArchitecture()).Returns(RuntimeInfoArchitecture.X64);
        Target target = new TestPlaceholderTarget.Builder(arch)
            .UseReader((address, buffer) => { reads++; return memory.ReadFromTarget(address, buffer); })
            .AddTypes(ExecutionManagerTests.CreateContractTypes(emBuilder))
            .AddGlobals(emBuilder.Globals)
            .AddContract<IExecutionManager>(version: emBuilder.Version)
            .AddContract<IFeatureFlags>(version: "c1")
            .AddMockContract<IPlatformMetadata>(Mock.Of<IPlatformMetadata>())
            .AddMockContract(runtimeInfo)
            .Build();

        IExecutionManager em = target.Contracts.ExecutionManager;
        Assert.NotNull(em.GetCodeBlockHandle(new TargetCodePointer(methodStart)));
        Assert.Null(em.GetCodeBlockHandle(new TargetCodePointer(0x0b0b_0000)));

        // Only the contract is flushed: the placeholder target's own data cache is not under test here.
        reads = 0;
        em.Flush(FlushScope.ForwardExecution);
        Assert.Equal(0, reads);
        if (evict)
            ((ICrossStopContract)em).EvictRange(methodStart, 1);

        reads = 0;
        CodeBlockHandle? kept = em.GetCodeBlockHandle(new TargetCodePointer(methodStart));
        Assert.NotNull(kept);
        Assert.Equal(new TargetPointer(ExpectedMethodDesc), em.GetMethodDesc(kept.Value));
        int keptIp = reads;

        reads = 0;
        CodeBlockHandle? newIp = em.GetCodeBlockHandle(new TargetCodePointer(methodStart + MethodSize / 2));
        Assert.NotNull(newIp);
        Assert.Equal(new TargetPointer(ExpectedMethodDesc), em.GetMethodDesc(newIp.Value));
        int newIpReads = reads;

        reads = 0;
        em.Flush(FlushScope.ForwardExecution);
        Assert.Equal(0, reads);
        Assert.Null(em.GetCodeBlockHandle(new TargetCodePointer(0x0b0b_0000)));
        return (keptIp, newIpReads, reads);
    }

    [Fact]
    public void ExecutionManagerKeepsFoundCodeAndRangesButRewalksMisses()
    {
        (int offKept, int offNewIp, int offMiss) = MeasureExecutionManagerReads(enabled: false);
        (int onKept, int onNewIp, int onMiss) = MeasureExecutionManagerReads(enabled: true);
        (int evictedKept, _, _) = MeasureExecutionManagerReads(enabled: true, evict: true);

        Assert.True(offKept > 0);
        Assert.Equal(0, onKept);
        Assert.True(onNewIp < offNewIp, $"range cache: {onNewIp} reads with cache, {offNewIp} without");
        Assert.True(onMiss > 0);
        Assert.Equal(offMiss, onMiss);
        Assert.True(evictedKept > 0);
    }

    private sealed class KeptTestData : IData<KeptTestData>, ICrossStopData
    {
        public uint Value { get; }

        private KeptTestData(uint value) => Value = value;

        public static KeptTestData Create(Target target, TargetPointer address) => new(target.Read<uint>(address));

        string ICrossStopData.CrossStopTypeName => nameof(DataType.MethodTable);

        void ICrossStopData.MaterializeForCrossStop(Target target) { }

        bool ICrossStopData.IsVolatileField(string fieldName) => fieldName == "Volatile";
    }

    private sealed class PlainTestData : IData<PlainTestData>
    {
        public uint Value { get; }

        private PlainTestData(uint value) => Value = value;

        public static PlainTestData Create(Target target, TargetPointer address) => new(target.Read<uint>(address));
    }

    private sealed class RefreshingTestData : IData<RefreshingTestData>, ICrossStopData
    {
        private readonly TargetPointer _address;

        public uint Value { get; }

        public int RefreshCount { get; private set; }

        private RefreshingTestData(TargetPointer address, uint value)
        {
            _address = address;
            Value = value;
        }

        public static RefreshingTestData Create(Target target, TargetPointer address) => new(address, target.Read<uint>(address));

        string ICrossStopData.CrossStopTypeName => nameof(DataType.MethodTable);

        void ICrossStopData.MaterializeForCrossStop(Target target) { }

        bool ICrossStopData.RefreshOnFirstUse(Target target)
        {
            RefreshCount++;
            return target.Read<uint>(_address) == Value;
        }
    }

    private sealed class DisablingTestData : IData<DisablingTestData>, ICrossStopData
    {
        public static DisablingTestData Create(Target target, TargetPointer address) => new();

        string ICrossStopData.CrossStopTypeName => nameof(DataType.MethodTable);

        void ICrossStopData.MaterializeForCrossStop(Target target) { }

        bool ICrossStopData.DisablesCrossStopCache => true;
    }
}
