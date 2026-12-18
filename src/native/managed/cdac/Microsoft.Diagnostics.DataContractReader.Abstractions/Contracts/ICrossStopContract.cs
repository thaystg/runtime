// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

namespace Microsoft.Diagnostics.DataContractReader.Contracts;

/// <summary>
/// Implemented by contracts that keep cached results across forward-execution flushes when
/// <see cref="CrossStopCache.Enabled"/> is set, so that target writes can evict affected entries.
/// </summary>
public interface ICrossStopContract
{
    /// <summary>Drops kept entries that may depend on target memory in [address, address + size).</summary>
    void EvictRange(ulong address, ulong size);
}
