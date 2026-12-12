using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>
/// Streams reads across multiple named <see cref="IReadStorage"/> targets with ordered failover.
/// Resolves per-target receipts when supplied on <see cref="StorageReadRequest.Targets"/>.
/// </summary>
public sealed class CompositeReadStorage : IReadStorage
{
    private readonly ReadStorageTarget[] _targets;
    private readonly HashSet<StorageError> _failoverErrors;
    private readonly bool _failoverOnUnexpectedException;
    private readonly Action<StorageTargetReadFailover>? _onFailover;

    public CompositeReadStorage(
        IEnumerable<ReadStorageTarget> targets,
        CompositeReadStorageOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var list = targets as ReadStorageTarget[] ?? [.. targets];
        if (list.Length == 0)
        {
            throw new ArgumentException("Configure at least one read storage target.", nameof(targets));
        }

        var seenNames = new HashSet<string>(list.Length, StringComparer.Ordinal);
        foreach (var entry in list)
        {
            if (entry is null)
            {
                throw new ArgumentException("Configured read targets cannot contain null entries.", nameof(targets));
            }

            ArgumentException.ThrowIfNullOrWhiteSpace(entry.Name);
            ArgumentNullException.ThrowIfNull(entry.Storage);
            if (!seenNames.Add(entry.Name))
            {
                throw new ArgumentException(
                    string.Create(CultureInfo.InvariantCulture, $"Duplicate read target name '{entry.Name}'."),
                    nameof(targets));
            }
        }

        var effectiveOptions = options ?? new CompositeReadStorageOptions();
        ArgumentException.ThrowIfNullOrWhiteSpace(effectiveOptions.StoreName);
        ArgumentNullException.ThrowIfNull(effectiveOptions.FailoverErrors);
        if (effectiveOptions.FailoverErrors.Any(static error => !Enum.IsDefined(error)))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Unsupported storage error in FailoverErrors.");
        }

        StoreName = effectiveOptions.StoreName;
        _targets = list;
        _failoverErrors = [.. effectiveOptions.FailoverErrors];
        _failoverOnUnexpectedException = effectiveOptions.FailoverOnUnexpectedException;
        _onFailover = effectiveOptions.OnFailover;
    }

    public string StoreName { get; }

    public string ProviderName => "Composite";

    public IReadOnlyList<ReadStorageTarget> Targets => _targets;

    public async Task<StorageObjectMetadata> GetMetadataAsync(
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(objectKey);
        cancellationToken.ThrowIfCancellationRequested();

        List<Exception>? failures = null;
        for (var i = 0; i < _targets.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = _targets[i];
            try
            {
                return await target.Storage.GetMetadataAsync(objectKey, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ShouldFailover(ex))
            {
                (failures ??= []).Add(ex);
                if (i < _targets.Length - 1)
                {
                    NotifyFailover(target.Name, new StorageReadRequest(objectKey), ex);
                }
            }
        }

        throw CreateAggregateReadFailure(failures, objectKey);
    }

    public async Task<StorageReadResult> OpenReadAsync(
        StorageReadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        List<Exception>? failures = null;

        for (var i = 0; i < _targets.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = _targets[i];
            if (!TryBuildTargetRequest(request, target.Name, out var effectiveRequest))
            {
                continue;
            }

            try
            {
                var result = await target.Storage.OpenReadAsync(effectiveRequest, cancellationToken)
                    .ConfigureAwait(false);
                result.TargetName = target.Name;
                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ShouldFailover(ex))
            {
                (failures ??= []).Add(ex);
                if (i < _targets.Length - 1)
                {
                    NotifyFailover(target.Name, effectiveRequest, ex);
                }
            }
        }

        throw CreateAggregateReadFailure(failures, request.ObjectKey);
    }

    private static bool TryBuildTargetRequest(
        StorageReadRequest request,
        string targetName,
        out StorageReadRequest effectiveRequest)
    {
        if (request.Targets is { Count: > 0 } targetReceipts)
        {
            var entry = targetReceipts.FirstOrDefault(e => string.Equals(
                e.TargetName,
                targetName,
                StringComparison.Ordinal));
            if (entry is not null)
            {
                if (!entry.Succeeded
                    || entry.Receipt is null)
                {
                    effectiveRequest = request;
                    return false;
                }

                effectiveRequest = new StorageReadRequest(
                    entry.Receipt.Id,
                    request.Range,
                    request.MatchTargetVersion ? entry.Receipt.Version : request.IfMatch);
                return true;
            }
        }

        effectiveRequest = new StorageReadRequest(request.ObjectKey, request.Range, request.IfMatch);
        return true;
    }

    private Exception CreateAggregateReadFailure(
        List<Exception>? failures,
        string objectKey)
    {
        if (failures is null
            || failures.Count == 0)
        {
            return new StorageException(
                StorageError.NotFound,
                "No configured read target contains a confirmed copy of the requested object.",
                storeName: StoreName,
                objectKey: objectKey);
        }

        if (failures.Count == 1)
        {
            return failures[0];
        }

        var allNotFound = failures.TrueForAll(static f => f is StorageException { Error: StorageError.NotFound });
        var message = allNotFound
            ? "The requested object was not found in any configured read target."
            : "All configured read targets failed to serve the requested object.";

        return new StorageException(
            allNotFound ? StorageError.NotFound : StorageError.Unavailable,
            message,
            storeName: StoreName,
            objectKey: objectKey,
            innerException: new AggregateException("All configured read targets failed.", failures));
    }

    private bool ShouldFailover(Exception exception) =>
        exception is StorageException storageFailed
            ? _failoverErrors.Contains(storageFailed.Error)
            : _failoverOnUnexpectedException;

    private void NotifyFailover(
        string targetName,
        StorageReadRequest request,
        Exception exception)
    {
        if (_onFailover is null)
        {
            return;
        }

        try
        {
            _onFailover(new StorageTargetReadFailover(targetName, request, exception));
        }
#pragma warning disable CC0004, RCS1075 // Telemetry callbacks must never disrupt download failover.
        catch (Exception)
        {
            _ = 0;
        }
#pragma warning restore CC0004, RCS1075
    }
}
