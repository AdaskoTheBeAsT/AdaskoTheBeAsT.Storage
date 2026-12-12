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
            .ConfigurePrimaryHttpMessageHandler(static () => HttpStorageHelper.CreateSafeHttpHandler());

        return services.AddOAuthHttpStorageStore(
            provider => provider.GetRequiredService<IHttpClientFactory>().CreateClient(httpClientName),
            accessTokenFactory,
            (
                client,
                tokenProvider) => new GoogleDriveStorage(client, tokenProvider, options),
            "Google Drive");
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

        return services.AddOAuthHttpStorageStore(
            httpClientFactory,
            accessTokenFactory,
            (
                client,
                tokenProvider) => new GoogleDriveStorage(client, tokenProvider, options),
            "Google Drive");
    }
}
