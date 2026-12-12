using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using Azure.Core;

namespace AdaskoTheBeAsT.Storage.SharePoint;

/// <summary>Streams files in a Microsoft Graph drive, such as a SharePoint document library.</summary>
public sealed class SharePointStorageClient : ISharePointStorageClient
{
    private const int FragmentUnit = 320 * 1024;
    private const int FragmentSize = 16 * FragmentUnit;
    private const int BufferSize = 64 * 1024;
    private const int SimpleUploadLimit = 4 * 1024 * 1024;

    private readonly GraphTransport _graph;
    private readonly string _drivePath;

    public SharePointStorageClient(
        TokenCredential credential,
        string driveId,
        HttpClient? httpClient = null)
    {
        _graph = new GraphTransport(credential, httpClient);
        _drivePath = $"drives/{GraphTransport.EscapeSegment(driveId, nameof(driveId))}";
    }

    public async Task<SharePointItem> GetItemAsync(
        string itemId,
        CancellationToken cancellationToken = default)
    {
        using var response = await _graph.SendGraphAsync(
                HttpMethod.Get,
                ItemPath(itemId),
                content: null,
                ifMatch: null,
                cancellationToken)
            .ConfigureAwait(false);
        return await ReadItemAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<SharePointItem> ListAsync(
        string folderId = "root",
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var next = (Uri?)new Uri(GraphTransport.Endpoint, $"{ItemPath(folderId)}/children");
        while (next is not null)
        {
            ItemPage page;
            using (var response = await _graph.SendGraphAsync(
                           HttpMethod.Get,
                           next.AbsoluteUri,
                           content: null,
                           ifMatch: null,
                           cancellationToken)
                       .ConfigureAwait(false))
            {
                page = await GraphTransport.ReadJsonAsync<ItemPage>(response, cancellationToken).ConfigureAwait(false);
            }

            if (page.Items is null)
            {
                throw new InvalidDataException("Microsoft Graph returned a page without items.");
            }

            foreach (var item in page.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return item;
            }

            next = page.NextLink is null ? null : new Uri(page.NextLink, UriKind.Absolute);
        }
    }

    public async Task<SharePointDownload> OpenDownloadAsync(
        string itemId,
        CancellationToken cancellationToken = default)
    {
#pragma warning disable IDISP001 // Ownership transfers to SharePointDownload on success or is disposed on error.
        var response = await _graph.SendGraphAsync(
                HttpMethod.Get,
                $"{ItemPath(itemId)}/content",
                content: null,
                ifMatch: null,
                cancellationToken)
            .ConfigureAwait(false);
#pragma warning restore IDISP001

        try
        {
            if (response.StatusCode == HttpStatusCode.Found)
            {
                var url = RequireHttps(response.Headers.Location);
                response.Dispose();
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                response = await _graph.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }

            RequireStatus(response, HttpStatusCode.OK);
            var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new SharePointDownload(response, content);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public async Task DownloadToAsync(
        string itemId,
        Stream destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var download = await OpenDownloadAsync(itemId, cancellationToken).ConfigureAwait(false);
        await using (download.ConfigureAwait(false))
        {
            await download.Content.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<SharePointItem> UploadAsync(
        string path,
        Stream source,
        long length,
        SharePointConflictBehavior conflictBehavior = SharePointConflictBehavior.Fail,
        CancellationToken cancellationToken = default) =>
        UploadCoreAsync(path, source, length, conflictBehavior, progress: null, cancellationToken);

    public Task<SharePointItem> UploadAsync(
        string path,
        Stream source,
        long length,
        SharePointConflictBehavior conflictBehavior,
        IProgress<long> progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);
        return UploadCoreAsync(path, source, length, conflictBehavior, progress, cancellationToken);
    }

    public async Task DeleteAsync(
        string itemId,
        string? ifMatch = null,
        CancellationToken cancellationToken = default)
    {
        using var response = await _graph.SendGraphAsync(
                HttpMethod.Delete,
                ItemPath(itemId),
                content: null,
                ifMatch,
                cancellationToken)
            .ConfigureAwait(false);
        RequireStatus(response, HttpStatusCode.NoContent);
    }

    internal async Task<StorageReadResult> OpenStreamingDownloadAsync(
        string storeName,
        StorageReadRequest readRequest,
        CancellationToken cancellationToken)
    {
#pragma warning disable IDISP001 // Ownership transfers to StorageRangeHelper.FromHttpResponseAsync or is disposed on redirect.
        var response = await _graph.SendGraphAsync(
                HttpMethod.Get,
                $"{ItemPath(readRequest.ObjectKey)}/content",
                content: null,
                ifMatch: readRequest.IfMatch,
                cancellationToken: cancellationToken,
                range: readRequest.Range,
                rawIfMatch: true)
            .ConfigureAwait(false);
#pragma warning restore IDISP001

        string? redirectEtag = null;
        if (response.StatusCode == HttpStatusCode.Found)
        {
            (response, redirectEtag) = await FollowRedirectAsync(response, readRequest.Range, cancellationToken)
                .ConfigureAwait(false);
        }

        return await StorageRangeHelper.FromHttpResponseAsync(
                response,
                readRequest.Range,
                supportsRange: true,
                storeName,
                readRequest.ObjectKey,
                cancellationToken,
                versionOverride: response.Headers.ETag?.ToString() ?? redirectEtag)
            .ConfigureAwait(false);
    }

    private static StreamContent CreateUploadContent(
        FragmentStream fragment,
        int count)
    {
        var content = new StreamContent(fragment, Math.Min(BufferSize, count));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.ContentLength = count;
        return content;
    }

    private static async Task<SharePointItem> CompleteUploadAsync(
        HttpResponseMessage response,
        FragmentStream fragment,
        long length,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        RequireStatus(response, HttpStatusCode.OK, HttpStatusCode.Created);
        RequireUploadBodySent(fragment);
        var item = await ReadItemAsync(response, cancellationToken).ConfigureAwait(false);
        progress?.Report(length);
        return item;
    }

    private static void RequireUploadBodySent(FragmentStream fragment)
    {
        if (fragment.Remaining != 0)
        {
            throw new InvalidDataException("The server responded before the upload body was sent.");
        }
    }

    private static bool IsExpectedOffset(
        string? range,
        long offset)
    {
        var separator = range?.IndexOf('-', StringComparison.Ordinal) ?? -1;
        return separator > 0
               && long.TryParse(
                   range.AsSpan(0, separator),
                   NumberStyles.Integer,
                   CultureInfo.InvariantCulture,
                   out var start)
               && start == offset;
    }

    private static string EscapePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return string.Join(
            '/',
            path.Split('/').Select(static segment => GraphTransport.EscapeSegment(segment, nameof(path))));
    }

    private static Uri RequireHttps(Uri? uri) =>
        uri is { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0 }
            ? uri
            : throw new InvalidDataException("Microsoft Graph did not return an absolute HTTPS URL.");

    private static void RequireStatus(
        HttpResponseMessage response,
        HttpStatusCode expected,
        HttpStatusCode? alternate = null)
    {
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != expected
            && response.StatusCode != alternate)
        {
            throw new InvalidDataException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Microsoft Graph returned an unexpected HTTP status ({(int)response.StatusCode})."));
        }
    }

    private static async Task<SharePointItem> ReadItemAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var item = await GraphTransport.ReadJsonAsync<SharePointItem>(response, cancellationToken)
            .ConfigureAwait(false);
        return !string.IsNullOrEmpty(item.Id)
            ? item
            : throw new InvalidDataException("The response did not contain a drive item ID.");
    }

    private static async Task VerifyIntermediateFragmentAsync(
        HttpResponseMessage response,
        FragmentStream fragment,
        long offset,
        CancellationToken cancellationToken)
    {
        RequireStatus(response, HttpStatusCode.Accepted);
        RequireUploadBodySent(fragment);
        var status = await GraphTransport.ReadJsonAsync<UploadProgress>(response, cancellationToken)
            .ConfigureAwait(false);
        if (status.Ranges is not [var range]
            || !IsExpectedOffset(range, offset))
        {
            throw new InvalidDataException("Microsoft Graph acknowledged an unexpected upload offset.");
        }
    }

    private static void ValidateUploadInput(
        Stream source,
        long length)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead)
        {
            throw new ArgumentException("The source must be readable.", nameof(source));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        if (source.CanSeek
            && source.Length - source.Position < length)
        {
            throw new ArgumentException("The source contains fewer bytes than requested.", nameof(length));
        }
    }

    private async Task<(HttpResponseMessage Response, string? RedirectEtag)> FollowRedirectAsync(
        HttpResponseMessage redirectResponse,
        StorageByteRange? range,
        CancellationToken cancellationToken)
    {
        Uri url;
        string? redirectEtag;
        try
        {
            redirectEtag = redirectResponse.Headers.ETag?.ToString();
            url = RequireHttps(redirectResponse.Headers.Location);
        }
        finally
        {
#pragma warning disable IDISP007 // Redirect response is always consumed and replaced by the redirected response.
            redirectResponse.Dispose();
#pragma warning restore IDISP007
        }

        using var redirected = new HttpRequestMessage(HttpMethod.Get, url);
        StorageRangeHelper.ApplyRange(redirected, range);
        var next = await _graph.SendAsync(redirected, cancellationToken).ConfigureAwait(false);
        return (next, redirectEtag);
    }

    private async Task<SharePointItem> UploadCoreAsync(
        string path,
        Stream source,
        long length,
        SharePointConflictBehavior conflictBehavior,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ValidateUploadInput(source, length);
        cancellationToken.ThrowIfCancellationRequested();

        var behavior = conflictBehavior switch
        {
            SharePointConflictBehavior.Fail => "fail",
            SharePointConflictBehavior.Rename => "rename",
            SharePointConflictBehavior.Replace => "replace",
            _ => throw new ArgumentOutOfRangeException(nameof(conflictBehavior)),
        };

        var target = $"{_drivePath}/root:/{EscapePath(path)}:";
        if (conflictBehavior == SharePointConflictBehavior.Replace
            && length <= SimpleUploadLimit)
        {
            var fragment = new FragmentStream(source, (int)length);
            await using (fragment.ConfigureAwait(false))
            {
                using var content = CreateUploadContent(fragment, (int)length);
                using var response = await _graph.SendGraphAsync(
                        HttpMethod.Put,
                        $"{target}/content",
                        content,
                        ifMatch: null,
                        cancellationToken)
                    .ConfigureAwait(false);
                return await CompleteUploadAsync(response, fragment, length, progress, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        return await UploadSessionAsync(target, source, length, behavior, progress, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<SharePointItem> UploadSessionAsync(
        string target,
        Stream source,
        long length,
        string behavior,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        var uploadUrl = await CreateUploadSessionAsync(target, behavior, cancellationToken).ConfigureAwait(false);

        long offset = 0;
        while (offset < length)
        {
            var count = (int)Math.Min(FragmentSize, length - offset);
            var fragment = new FragmentStream(source, count);
            await using (fragment.ConfigureAwait(false))
            {
                using var content = CreateUploadContent(fragment, count);
                content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + count - 1, length);
                using var request = new HttpRequestMessage(HttpMethod.Put, uploadUrl)
                {
                    Content = content,
                };
                using var response = await _graph.SendAsync(request, cancellationToken).ConfigureAwait(false);

                offset += count;
                if (offset == length)
                {
                    return await CompleteUploadAsync(response, fragment, length, progress, cancellationToken)
                        .ConfigureAwait(false);
                }

                await VerifyIntermediateFragmentAsync(response, fragment, offset, cancellationToken)
                    .ConfigureAwait(false);
                progress?.Report(offset);
            }
        }

        throw new InvalidDataException("Microsoft Graph did not commit the uploaded file.");
    }

    private async Task<Uri> CreateUploadSessionAsync(
        string target,
        string behavior,
        CancellationToken cancellationToken)
    {
        using var body = new StringContent(
            "{\"item\":{\"@microsoft.graph.conflictBehavior\":\"" + behavior + "\"}}",
            Encoding.UTF8,
            "application/json");
        using var response = await _graph.SendGraphAsync(
                HttpMethod.Post,
                $"{target}/createUploadSession",
                body,
                ifMatch: null,
                cancellationToken)
            .ConfigureAwait(false);
        var session = await GraphTransport.ReadJsonAsync<UploadSession>(response, cancellationToken)
            .ConfigureAwait(false);
        return RequireHttps(session.UploadUrl);
    }

    private string ItemPath(string itemId) =>
        $"{_drivePath}/items/{GraphTransport.EscapeSegment(itemId, nameof(itemId))}";

    private sealed record ItemPage(
        [property: JsonPropertyName("value")] SharePointItem[]? Items,
        [property: JsonPropertyName("@odata.nextLink")]
        string? NextLink);

    private sealed record UploadSession(
        [property: JsonPropertyName("uploadUrl")]
        Uri? UploadUrl);

    private sealed record UploadProgress(
        [property: JsonPropertyName("nextExpectedRanges")]
        string[]? Ranges);

    private sealed class FragmentStream(
        Stream source,
        int count) : Stream
    {
        public int Remaining { get; private set; } = count;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(
            byte[] buffer,
            int offset,
            int count)
        {
            var size = Math.Min(count, Remaining);
            return size == 0 ? 0 : Consume(source.Read(buffer, offset, size));
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var size = Math.Min(buffer.Length, Remaining);
            return size == 0
                ? 0
                : Consume(await source.ReadAsync(buffer[..size], cancellationToken).ConfigureAwait(false));
        }

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(
            long offset,
            SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(
            byte[] buffer,
            int offset,
            int count) =>
            throw new NotSupportedException();

        private int Consume(int read)
        {
            if (read == 0)
            {
                throw new EndOfStreamException("The source ended before the declared upload length.");
            }

            Remaining -= read;
            return read;
        }
    }
}
