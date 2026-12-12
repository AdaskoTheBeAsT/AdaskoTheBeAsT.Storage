using System;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>
/// Optional extension of <see cref="IProgress{T}"/> for receiving per-target progress updates alongside
/// the aggregated average byte count reported via <see cref="IProgress{Int64}"/>.
/// </summary>
public interface IStorageTargetProgress : IProgress<long>
{
    void ReportTarget(StorageTargetProgressUpdate update);
}
