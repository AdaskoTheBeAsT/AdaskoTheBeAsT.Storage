using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using Azure.Core;
using Microsoft.Extensions.DependencyInjection;

namespace AdaskoTheBeAsT.Storage.OneDrive;

/// <summary>Dependency-injection registration extensions for <see cref="OneDriveStorage"/>.</summary>
public static class OneDriveStorageServiceCollectionExtensions
{
    private const string HttpClientPrefix = "AdaskoTheBeAsT.Storage.OneDrive:";

    public static IServiceCollection AddStorageOneDrive(
        this IServiceCollection services,
        Func<CancellationToken, ValueTask<string>> accessToken,
        Action<OneDriveStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(accessToken);
        return services.AddStorageOneDrive(_ => accessToken, configure);
    }

    public static IServiceCollection AddStorageOneDrive(
        this IServiceCollection services,
        Func<IServiceProvider, Func<CancellationToken, ValueTask<string>>> accessTokenFactory,
        Action<OneDriveStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(accessTokenFactory);

        var options = new OneDriveStorageOptions();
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
                                    "The OneDrive access token factory returned null.");
            return new OneDriveStorage(client, tokenProvider, options);
        });
    }

    public static IServiceCollection AddStorageOneDrive(
        this IServiceCollection services,
        Func<IServiceProvider, TokenCredential> credentialFactory,
        Action<OneDriveStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(credentialFactory);
        return services.AddStorageOneDrive(
            provider => OneDriveStorage.ToAccessTokenCallback(
                credentialFactory(provider)
                ?? throw new InvalidOperationException("The OneDrive TokenCredential factory returned null.")),
            configure);
    }

    public static IServiceCollection AddStorageOneDrive(
        this IServiceCollection services,
        Func<IServiceProvider, HttpClient> httpClientFactory,
        Func<IServiceProvider, Func<CancellationToken, ValueTask<string>>> accessTokenFactory,
        Action<OneDriveStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(accessTokenFactory);

        var options = new OneDriveStorageOptions();
        configure?.Invoke(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StoreName);

        return services.AddStorageStore(provider =>
        {
            var client = httpClientFactory(provider)
                         ?? throw new InvalidOperationException("The OneDrive HttpClient factory returned null.");
            var tokenProvider = accessTokenFactory(provider)
                                ?? throw new InvalidOperationException(
                                    "The OneDrive access token factory returned null.");
            return new OneDriveStorage(client, tokenProvider, options);
        });
    }
}
