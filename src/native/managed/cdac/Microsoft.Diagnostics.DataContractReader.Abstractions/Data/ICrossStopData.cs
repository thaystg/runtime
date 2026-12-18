// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;

namespace Microsoft.Diagnostics.DataContractReader.Data;

/// <summary>
/// Implemented by data types whose cached instances may survive a forward-execution flush when
/// <see cref="CrossStopCache.Enabled"/> is set.
/// </summary>
public interface ICrossStopData
{
    /// <summary>The data descriptor type name, used for the entry's size and field offsets.</summary>
    string CrossStopTypeName { get; }

    /// <summary>
    /// Reads every field when the entry is created, while the target is stopped. Data fields are otherwise read lazily
    /// on first access, which for a kept entry could happen at flush time or in a later stop.
    /// </summary>
    void MaterializeForCrossStop(Target target);

    /// <summary>
    /// Decides at flush time whether this entry may be kept. Must not read target memory: the target may already be
    /// running. Only use fields read by <see cref="MaterializeForCrossStop"/>.
    /// </summary>
    bool CanKeepAcrossStops(Target target) => true;

    /// <summary>
    /// When true, the entry is kept only if a kept entry lists it in <see cref="AddOwnedCrossStopEntries"/> (for
    /// example a module is kept only through its fully loaded assembly).
    /// </summary>
    bool RequiresKeptOwner => false;

    /// <summary>Adds the entries whose keeping depends on this entry being kept. Must not read target memory.</summary>
    void AddOwnedCrossStopEntries(List<(ulong Address, Type Type)> owned) { }

    /// <summary>
    /// Called on the first use of a kept entry in a new stop, while the target is stopped. May read target memory to
    /// refresh mutable fields. Returns false if the entry is stale and must be re-created.
    /// </summary>
    bool RefreshOnFirstUse(Target target) => true;

    /// <summary>When true, creating this entry disables cross-stop caching for the target (for example a collectible assembly).</summary>
    bool DisablesCrossStopCache => false;

    /// <summary>Fields that may legitimately change while the entry is kept; verify reports them separately.</summary>
    bool IsVolatileField(string fieldName) => false;
}
