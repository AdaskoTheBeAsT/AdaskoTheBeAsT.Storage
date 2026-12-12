using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Opt-in capability for backends supporting native object tags or custom object metadata tags.</summary>
public interface IObjectTagStorage : IStorageStore
{
    Task SetTagsAsync(
        string objectKey,
        IReadOnlyDictionary<string, string> tags,
        string? expectedVersion = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<string, string>> GetTagsAsync(
        string objectKey,
        CancellationToken cancellationToken = default);
}
