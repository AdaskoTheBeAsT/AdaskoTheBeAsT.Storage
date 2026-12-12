using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Opt-in capability for backends supporting native server-side or local atomic copy operations.</summary>
public interface IServerSideCopyStorage : IStorageStore
{
    Task<StorageWriteReceipt> CopyAsync(
        string sourceObjectKey,
        string destinationObjectKey,
        bool overwrite = false,
        string? expectedSourceVersion = null,
        CancellationToken cancellationToken = default);
}
