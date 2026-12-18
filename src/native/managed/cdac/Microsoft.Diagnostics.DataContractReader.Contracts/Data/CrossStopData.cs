// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;

namespace Microsoft.Diagnostics.DataContractReader.Data;

// Data types that may survive a forward-execution flush when CrossStopCache.Enabled is set (default on).
// Generated [Field] properties are read lazily on first access; MaterializeForCrossStop reads every field when the
// entry is created (while the target is stopped) so kept values are fixed and keep rules never read target memory.
// Each of these describes runtime structures whose fields are fixed once the structure is published and that are
// never freed while the target runs, unless the owning assembly is collectible (which disables cross-stop caching
// for the target, see Assembly) or metadata is updated (see Module.RefreshOnFirstUse).

internal sealed partial class MethodTable : ICrossStopData
{
    string ICrossStopData.CrossStopTypeName => nameof(DataType.MethodTable);

    void ICrossStopData.MaterializeForCrossStop(Target target)
    {
        _ = MTFlags;
        _ = BaseSize;
        _ = MTFlags2;
        _ = EEClassOrCanonMT;
        _ = Module;
        _ = ParentMethodTable;
        _ = PerInstInfo;
        _ = NumInterfaces;
        _ = NumVirtuals;
        _ = AuxiliaryData;
    }
}

internal sealed partial class EEClass : ICrossStopData
{
    string ICrossStopData.CrossStopTypeName => nameof(DataType.EEClass);

    void ICrossStopData.MaterializeForCrossStop(Target target)
    {
        _ = MethodTable;
        _ = MethodDescChunk;
        _ = NumMethods;
        _ = CorTypeAttr;
        _ = InternalCorElementType;
        _ = NumInstanceFields;
        _ = NumStaticFields;
        _ = NumThreadStaticFields;
        _ = FieldDescList;
        _ = NumNonVirtualSlots;
        _ = BaseSizePadding;
        _ = OptionalFields;
        _ = VMFlags;
    }
}

internal sealed partial class MethodDescChunk : ICrossStopData
{
    string ICrossStopData.CrossStopTypeName => nameof(DataType.MethodDescChunk);

    void ICrossStopData.MaterializeForCrossStop(Target target)
    {
        _ = MethodTable;
        _ = Next;
        _ = Size;
        _ = Count;
        _ = FlagsAndTokenRange;
    }

    // Edit and Continue can append chunks; that path invalidates through Module.MetadataGeneration.
    bool ICrossStopData.IsVolatileField(string fieldName) => fieldName == nameof(Next);
}

internal sealed partial class TypeDesc : ICrossStopData
{
    string ICrossStopData.CrossStopTypeName => nameof(DataType.TypeDesc);

    void ICrossStopData.MaterializeForCrossStop(Target target)
    {
        _ = TypeAndFlags;
    }
}

internal sealed partial class ParamTypeDesc : ICrossStopData
{
    string ICrossStopData.CrossStopTypeName => nameof(DataType.ParamTypeDesc);

    void ICrossStopData.MaterializeForCrossStop(Target target)
    {
        _ = TypeAndFlags;
        _ = TypeArg;
    }
}

internal sealed partial class TypeVarTypeDesc : ICrossStopData
{
    string ICrossStopData.CrossStopTypeName => nameof(DataType.TypeVarTypeDesc);

    void ICrossStopData.MaterializeForCrossStop(Target target)
    {
        _ = TypeAndFlags;
        _ = Module;
        _ = Token;
        _ = Index;
    }
}

internal sealed partial class FnPtrTypeDesc : ICrossStopData
{
    string ICrossStopData.CrossStopTypeName => nameof(DataType.FnPtrTypeDesc);

    void ICrossStopData.MaterializeForCrossStop(Target target)
    {
        _ = TypeAndFlags;
        _ = NumArgs;
        _ = CallConv;
        _ = LoaderModule;
    }
}

internal sealed partial class Module : ICrossStopData
{
    string ICrossStopData.CrossStopTypeName => nameof(DataType.Module);

    void ICrossStopData.MaterializeForCrossStop(Target target)
    {
        _ = Assembly;
        _ = PEAssembly;
        _ = Flags;
        _ = Base;
        _ = LoaderAllocator;
        _ = DynamicMetadata;
        _ = MetadataGeneration;
        _ = SimpleName;
        _ = Path;
        _ = FileName;
        _ = ReadyToRunInfo;
        _ = GrowableSymbolStream;
        _ = AvailableTypeParams;
        _ = InstMethodHashTable;
        _ = DynamicILBlobTable;

        // The module is kept only through its assembly (see RequiresKeptOwner), so record the assembly's state now.
        if (Assembly != TargetPointer.Null)
            _ = target.ProcessedData.GetOrAdd<Assembly>(Assembly);
    }

    // Kept only while its assembly is kept (fully loaded, not dynamic, not collectible). Dynamic (Reflection.Emit)
    // modules grow their metadata in place.
    bool ICrossStopData.RequiresKeptOwner => true;

    bool ICrossStopData.CanKeepAcrossStops(Target target) => DynamicMetadata == TargetPointer.Null;

    void ICrossStopData.AddOwnedCrossStopEntries(List<(ulong Address, Type Type)> owned)
    {
        if (PEAssembly != TargetPointer.Null)
            owned.Add((PEAssembly.Value, typeof(PEAssembly)));
    }

    // Flags is updated by the debugger (debugger info bits) and the runtime, so it is re-read. A metadata update
    // (EnC / hot reload) changes MetadataGeneration: drop this module and make the next flush drop everything.
    bool ICrossStopData.RefreshOnFirstUse(Target target)
    {
        Target.TypeInfo type = target.GetTypeInfo(nameof(DataType.Module));
        uint generation = target.Read<uint>(Address + (ulong)type.Fields[nameof(MetadataGeneration)].Offset);
        if (generation != MetadataGeneration)
        {
            CrossStopCache.InvalidateAll("metadata-generation");
            return false;
        }

        Flags = target.Read<uint>(Address + (ulong)type.Fields[nameof(Flags)].Offset);
        return true;
    }

    bool ICrossStopData.IsVolatileField(string fieldName) => fieldName is nameof(Flags);
}

internal sealed partial class Assembly : ICrossStopData
{
    string ICrossStopData.CrossStopTypeName => nameof(DataType.Assembly);

    void ICrossStopData.MaterializeForCrossStop(Target target)
    {
        _ = Module;
        _ = IsCollectible;
        _ = IsDynamic;
        _ = Error;
        _ = NotifyFlags;
        _ = IsLoaded;
    }

    // Values are those read when the entry was created (MaterializeForCrossStop), never re-read at flush time.
    bool ICrossStopData.CanKeepAcrossStops(Target target) => IsLoaded && !IsDynamic && IsCollectible == 0 && !IsError;

    void ICrossStopData.AddOwnedCrossStopEntries(List<(ulong Address, Type Type)> owned)
    {
        if (Module != TargetPointer.Null)
            owned.Add((Module.Value, typeof(Module)));
    }

    // Collectible assemblies can unload and their memory can be reused; never keep anything for such a target.
    bool ICrossStopData.DisablesCrossStopCache => IsCollectible != 0;

    // Set when profilers are notified; only affects iteration with IncludeAvailableToProfilers.
    bool ICrossStopData.IsVolatileField(string fieldName) => fieldName == nameof(NotifyFlags);
}

internal sealed partial class PEAssembly : ICrossStopData
{
    string ICrossStopData.CrossStopTypeName => nameof(DataType.PEAssembly);

    void ICrossStopData.MaterializeForCrossStop(Target target)
    {
        _ = PEImage;
        _ = AssemblyBinder;
        _ = MDImportIsRW;
        _ = MDImport;
    }

    // Kept only through a kept module, so never while its assembly is still loading.
    bool ICrossStopData.RequiresKeptOwner => true;

    bool ICrossStopData.CanKeepAcrossStops(Target target) => PEImage != TargetPointer.Null;

    void ICrossStopData.AddOwnedCrossStopEntries(List<(ulong Address, Type Type)> owned)
        => owned.Add((PEImage.Value, typeof(PEImage)));
}

internal sealed partial class PEImage : ICrossStopData
{
    string ICrossStopData.CrossStopTypeName => nameof(DataType.PEImage);

    void ICrossStopData.MaterializeForCrossStop(Target target)
    {
        _ = FlatImageLayout;
        _ = LoadedImageLayout;
        _ = ProbeExtensionResult;
    }

    // Layouts are filled lazily; keep only once the loaded layout exists (it is then used in preference to the flat
    // layout and never replaced).
    bool ICrossStopData.RequiresKeptOwner => true;

    bool ICrossStopData.CanKeepAcrossStops(Target target) => LoadedImageLayout != TargetPointer.Null;

    void ICrossStopData.AddOwnedCrossStopEntries(List<(ulong Address, Type Type)> owned)
        => owned.Add((LoadedImageLayout.Value, typeof(PEImageLayout)));
}

internal sealed partial class PEImageLayout : ICrossStopData
{
    string ICrossStopData.CrossStopTypeName => nameof(DataType.PEImageLayout);

    bool ICrossStopData.RequiresKeptOwner => true;

    void ICrossStopData.MaterializeForCrossStop(Target target)
    {
        _ = Base;
        _ = Size;
        _ = Flags;
        _ = Format;
    }
}

internal sealed partial class RealCodeHeader : ICrossStopData
{
    string ICrossStopData.CrossStopTypeName => nameof(DataType.RealCodeHeader);

    void ICrossStopData.MaterializeForCrossStop(Target target)
    {
        _ = MethodDesc;
        _ = DebugInfo;
        _ = EHInfo;
        _ = GCInfo;
        _ = NumUnwindInfos;
    }
}

internal sealed partial class InterpreterRealCodeHeader : ICrossStopData
{
    string ICrossStopData.CrossStopTypeName => nameof(DataType.InterpreterRealCodeHeader);

    void ICrossStopData.MaterializeForCrossStop(Target target)
    {
        _ = MethodDesc;
        _ = DebugInfo;
        _ = GCInfo;
        _ = JitEHInfo;
    }
}

internal sealed partial class RangeSection : ICrossStopData
{
    string ICrossStopData.CrossStopTypeName => nameof(DataType.RangeSection);

    void ICrossStopData.MaterializeForCrossStop(Target target)
    {
        _ = RangeBegin;
        _ = RangeEndOpen;
        _ = NextForDelete;
        _ = JitManager;
        _ = HeapList;
        _ = Flags;
        _ = R2RModule;
        _ = RangeList;
    }

    // Set when a range section is deleted, which only happens for collectible code (cross-stop caching disabled).
    bool ICrossStopData.IsVolatileField(string fieldName) => fieldName == nameof(NextForDelete);
}

internal sealed partial class RuntimeFunction : ICrossStopData
{
    string ICrossStopData.CrossStopTypeName => nameof(DataType.RuntimeFunction);

    void ICrossStopData.MaterializeForCrossStop(Target target)
    {
        _ = BeginAddress;
        _ = EndAddress;
        _ = UnwindData;
    }
}
