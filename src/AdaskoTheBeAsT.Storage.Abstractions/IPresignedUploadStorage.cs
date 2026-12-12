using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Opt-in capability for cloud stores that can issue short-lived presigned upload URLs.</summary>
public interface IPresignedUploadStorage : IStorageStore
{
    Task<PresignedUploadTarget> CreatePresignedUploadAsync(
        PresignedUploadRequest request,
        CancellationToken cancellationToken = default);
}
