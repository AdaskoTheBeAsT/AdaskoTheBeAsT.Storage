using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;

namespace AdaskoTheBeAsT.Storage.SharePoint;

/// <summary>Owns a download stream and the resources backing it.</summary>
public sealed class SharePointDownload
    : IDisposable,
        IAsyncDisposable
{
    private readonly HttpResponseMessage? _response;
    private readonly string? _contentType;
    private readonly long? _contentLength;

    public SharePointDownload(
        Stream content,
        string? contentType = null,
        long? contentLength = null)
    {
        Content = content ?? throw new ArgumentNullException(nameof(content));
        _contentType = contentType;
        _contentLength = contentLength;
    }

    internal SharePointDownload(
        HttpResponseMessage response,
        Stream content)
    {
        _response = response;
        Content = content;
    }

    public Stream Content { get; }

    public long? ContentLength => _response is null ? _contentLength : _response.Content.Headers.ContentLength;

    public string? ContentType => _response is null ? _contentType : _response.Content.Headers.ContentType?.MediaType;

    public void Dispose()
    {
        if (_response is null)
        {
#pragma warning disable IDISP007 // Owned when created without an HttpResponseMessage.
            Content.Dispose();
#pragma warning restore IDISP007
        }
        else
        {
#pragma warning disable IDISP007 // Owned by SharePointDownload.
            _response.Dispose();
#pragma warning restore IDISP007
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_response is null)
        {
#pragma warning disable IDISP007 // Owned when created without an HttpResponseMessage.
            await Content.DisposeAsync().ConfigureAwait(false);
#pragma warning restore IDISP007
        }
        else
        {
#pragma warning disable IDISP007 // Owned by SharePointDownload.
            _response.Dispose();
#pragma warning restore IDISP007
        }
    }
}
