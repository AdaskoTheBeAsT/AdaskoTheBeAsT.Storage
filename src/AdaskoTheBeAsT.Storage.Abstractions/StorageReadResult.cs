using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>
/// Owns a live download <see cref="Stream"/> and its underlying transport or SDK resources.
/// Always dispose with <c>await using</c> when finished reading.
/// </summary>
public sealed class StorageReadResult
    : IAsyncDisposable,
        IDisposable
{
    private readonly Func<ValueTask>? _disposeAsync;
    private readonly Action? _dispose;
    private int _disposed;

#pragma warning disable S107 // Public constructor preserves optional named-parameter API for callers.
    public StorageReadResult(
        Stream content,
        long? length = null,
        string? contentType = null,
        string? version = null,
        DateTimeOffset? lastModified = null,
        StorageContentRange? contentRange = null,
        bool supportsRange = false,
        StorageObjectMetadata? metadata = null,
        Func<ValueTask>? disposeAsync = null,
        Action? dispose = null)
#pragma warning restore S107
    {
        Content = content ?? throw new ArgumentNullException(nameof(content));
        if (!content.CanRead)
        {
            throw new ArgumentException("Read content stream must be readable.", nameof(content));
        }

        if (length is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        Length = length;
        ContentType = string.IsNullOrWhiteSpace(contentType) ? null : contentType;
        Version = string.IsNullOrWhiteSpace(version) ? null : version;
        LastModified = lastModified;
        ContentRange = contentRange;
        SupportsRange = supportsRange;
        Metadata = metadata;
        _disposeAsync = disposeAsync;
        _dispose = dispose;
    }

    public Stream Content { get; }

    public long? Length { get; }

    public string? ContentType { get; }

    public string? Version { get; }

    public DateTimeOffset? LastModified { get; }

    public StorageContentRange? ContentRange { get; }

    public bool SupportsRange { get; }

    public bool IsPartial => ContentRange.HasValue;

    public StorageObjectMetadata? Metadata { get; }

    public string? TargetName { get; internal set; }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
#pragma warning disable IDISP007
            await Content.DisposeAsync().ConfigureAwait(false);
#pragma warning restore IDISP007
        }
        finally
        {
            if (_disposeAsync is not null)
            {
                await _disposeAsync().ConfigureAwait(false);
            }
            else
            {
                _dispose?.Invoke();
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
#pragma warning disable IDISP007
            Content.Dispose();
#pragma warning restore IDISP007
        }
        finally
        {
            if (_dispose is not null)
            {
                _dispose();
            }
            else if (_disposeAsync is not null)
            {
#pragma warning disable VSTHRD002
                _disposeAsync().AsTask().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
            }
        }
    }
}
