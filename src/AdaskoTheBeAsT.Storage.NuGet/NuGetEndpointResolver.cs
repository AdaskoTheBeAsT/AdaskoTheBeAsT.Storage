using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;

namespace AdaskoTheBeAsT.Storage.NuGet;

internal sealed class NuGetEndpointResolver : IDisposable
{
    private readonly HttpClient _client;
    private readonly string _storeName;
    private readonly Uri? _serviceIndexUri;
    private readonly Func<HttpRequestMessage, CancellationToken, ValueTask>? _authenticateAsync;
    private readonly bool _allowInsecureHttp;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private Uri? _publishUri;
    private Uri? _packageBaseUri;
    private bool _discovered;

    public NuGetEndpointResolver(
        HttpClient client,
        NuGetStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(options);

        _client = client;
        _storeName = options.StoreName.Trim();
        _allowInsecureHttp = options.AllowInsecureHttp;
        _authenticateAsync = options.AuthenticateAsync;
        _serviceIndexUri = options.ServiceIndexUri is null
            ? null
            : ValidateEndpointUri(
                options.ServiceIndexUri,
                options.AllowInsecureHttp,
                nameof(options.ServiceIndexUri),
                ensureTrailingSlash: false);
        _publishUri = options.PublishEndpointUri is null
            ? null
            : ValidateEndpointUri(
                options.PublishEndpointUri,
                options.AllowInsecureHttp,
                nameof(options.PublishEndpointUri),
                ensureTrailingSlash: false);
        _packageBaseUri = options.PackageBaseAddressUri is null
            ? null
            : ValidateEndpointUri(
                options.PackageBaseAddressUri,
                options.AllowInsecureHttp,
                nameof(options.PackageBaseAddressUri),
                ensureTrailingSlash: true);

        if (_serviceIndexUri is null
            && _publishUri is null
            && _packageBaseUri is null)
        {
            throw new ArgumentException(
                "Configure ServiceIndexUri, PublishEndpointUri, or PackageBaseAddressUri for NuGet storage.",
                nameof(options));
        }
    }

    public async Task<Uri> GetPublishEndpointAsync(CancellationToken cancellationToken)
    {
        if (_publishUri is { } cached)
        {
            return cached;
        }

        await EnsureDiscoveredAsync(cancellationToken).ConfigureAwait(false);
        return _publishUri
               ?? throw new StorageException(
                   StorageError.InvalidRequest,
                   "The NuGet v3 service index did not advertise a 'PackagePublish/2.0.0' resource.",
                   storeName: _storeName);
    }

    public async Task<Uri> GetPackageBaseAddressAsync(CancellationToken cancellationToken)
    {
        if (_packageBaseUri is { } cached)
        {
            return cached;
        }

        await EnsureDiscoveredAsync(cancellationToken).ConfigureAwait(false);
        return _packageBaseUri
               ?? throw new StorageException(
                   StorageError.InvalidRequest,
                   "The NuGet v3 service index did not advertise a 'PackageBaseAddress/3.0.0' resource.",
                   storeName: _storeName);
    }

    public void Dispose() => _gate.Dispose();

    internal static Uri ValidateEndpointUri(
        Uri uri,
        bool allowInsecureHttp,
        string paramName,
        bool ensureTrailingSlash)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri
            || uri.UserInfo.Length != 0
            || uri.Query.Length != 0
            || uri.Fragment.Length != 0)
        {
            throw new ArgumentException(
                "Expected an absolute NuGet endpoint URI without embedded credentials, query, or fragment.",
                paramName);
        }

        var isHttps = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var isHttp = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
        if (!isHttps
            && !(allowInsecureHttp && isHttp))
        {
            throw new ArgumentException(
                "NuGet endpoint URI must use HTTPS unless AllowInsecureHttp is explicitly enabled.",
                paramName);
        }

        if (!ensureTrailingSlash)
        {
            return uri;
        }

        var absolute = uri.AbsoluteUri;
#pragma warning disable MA0001 // EndsWith(char) is ordinal and net10.0 has no (char, StringComparison) overload.
        return absolute.EndsWith('/') ? uri : new Uri($"{absolute}/", UriKind.Absolute);
#pragma warning restore MA0001
    }

    private async Task EnsureDiscoveredAsync(CancellationToken cancellationToken)
    {
        if (_discovered || _serviceIndexUri is null)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_discovered)
            {
                return;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, _serviceIndexUri);
            if (_authenticateAsync is not null)
            {
                await _authenticateAsync(request, cancellationToken).ConfigureAwait(false);
            }

            using var response = await _client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                ParseResources(document.RootElement);
            }

            _discovered = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void ParseResources(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("resources", out var resources)
            || resources.ValueKind != JsonValueKind.Array)
        {
            throw new StorageException(
                StorageError.IoFailure,
                "Invalid NuGet v3 service index response: missing 'resources' array.",
                storeName: _storeName);
        }

        using var enumerator = resources.EnumerateArray();
        while (enumerator.MoveNext())
        {
            var resource = enumerator.Current;
            if (resource.ValueKind != JsonValueKind.Object
                || !resource.TryGetProperty("@id", out var idEl)
                || idEl.ValueKind != JsonValueKind.String
                || !resource.TryGetProperty("@type", out var typeEl)
                || typeEl.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var rawUrl = idEl.GetString();
            var type = typeEl.GetString();
            if (string.IsNullOrWhiteSpace(rawUrl)
                || string.IsNullOrWhiteSpace(type))
            {
                continue;
            }

            if (_publishUri is null
                && type.StartsWith("PackagePublish/2.0.0", StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(rawUrl, UriKind.Absolute, out var pubUri))
            {
                _publishUri = ValidateEndpointUri(
                    pubUri,
                    _allowInsecureHttp,
                    nameof(NuGetStorageOptions.ServiceIndexUri),
                    ensureTrailingSlash: false);
            }

            if (_packageBaseUri is null
                && type.StartsWith("PackageBaseAddress/3.0.0", StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(rawUrl, UriKind.Absolute, out var baseUri))
            {
                _packageBaseUri = ValidateEndpointUri(
                    baseUri,
                    _allowInsecureHttp,
                    nameof(NuGetStorageOptions.ServiceIndexUri),
                    ensureTrailingSlash: true);
            }
        }
    }
}
