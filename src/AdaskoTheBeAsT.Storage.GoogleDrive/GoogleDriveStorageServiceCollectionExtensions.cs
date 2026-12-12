using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace AdaskoTheBeAsT.Storage.GoogleDrive;

/// <summary>Dependency-injection registration extensions for <see cref="GoogleDriveStorage"/>.</summary>
public static class GoogleDriveStorageServiceCollectionExtensions
{
    private const string HttpClientPrefix = "AdaskoTheBeAsT.Storage.GoogleDrive:";

    public static IServiceCollection AddStorageGoogleDrive(
        this IServiceCollection services,
        Func<CancellationToken, ValueTask<string>> accessToken,
        Action<GoogleDriveStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(accessToken);
        return services.AddStorageGoogleDrive(_ => accessToken, configure);
    }

    public static IServiceCollection AddStorageGoogleDrive(
        this IServiceCollection services,
        Func<IServiceProvider, Func<CancellationToken, ValueTask<string>>> accessTokenFactory,
        Action<GoogleDriveStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(accessTokenFactory);

        var options = new GoogleDriveStorageOptions();
        configure?.Invoke(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StoreName);

        var httpClientName = HttpClientPrefix + options.StoreName;
        services.AddHttpClient(httpClientName)
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
            });

        return services.AddStorageStore(provider =>
        {
            var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(httpClientName);
            var tokenProvider = accessTokenFactory(provider)
                                ?? throw new InvalidOperationException(
                                    "The Google Drive access token factory returned null.");
            return new GoogleDriveStorage(client, tokenProvider, options);
        });
    }

    public static IServiceCollection AddStorageGoogleDrive(
        this IServiceCollection services,
        Func<IServiceProvider, HttpClient> httpClientFactory,
        Func<IServiceProvider, Func<CancellationToken, ValueTask<string>>> accessTokenFactory,
        Action<GoogleDriveStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(accessTokenFactory);

        var options = new GoogleDriveStorageOptions();
        configure?.Invoke(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StoreName);

        return services.AddStorageStore(provider =>
        {
            var client = httpClientFactory(provider)
                         ?? throw new InvalidOperationException("The Google Drive HttpClient factory returned null.");
            var tokenProvider = accessTokenFactory(provider)
                                ?? throw new InvalidOperationException(
                                    "The Google Drive access token factory returned null.");
            return new GoogleDriveStorage(client, tokenProvider, options);
        });
    }
}
