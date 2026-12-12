using System;
using System.Net.Http;
using AdaskoTheBeAsT.Storage.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace AdaskoTheBeAsT.Storage.Dropbox;

/// <summary>Dependency-injection registration extensions for <see cref="DropboxStorage"/>.</summary>
public static class DropboxServiceCollectionExtensions
{
    private const string HttpClientPrefix = "AdaskoTheBeAsT.Storage.Dropbox:";

    public static IServiceCollection AddStorageDropbox(
        this IServiceCollection services,
        Action<DropboxStorageOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new DropboxStorageOptions
        {
            AccessTokenProvider = static _ =>
                throw new InvalidOperationException("Dropbox AccessTokenProvider was not configured."),
        };
        configure(options);
        return services.AddStorageDropbox(options);
    }

    public static IServiceCollection AddStorageDropbox(
        this IServiceCollection services,
        DropboxStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StoreName);
        ArgumentNullException.ThrowIfNull(options.AccessTokenProvider);

        var httpClientName = HttpClientPrefix + options.StoreName;
        services.AddHttpClient(httpClientName)
            .ConfigurePrimaryHttpMessageHandler(static () =>
                HttpStorageHelper.CreateSafeHttpHandler(TimeSpan.FromMinutes(2)));

        return services.AddHttpStorageStore(
            provider => provider.GetRequiredService<IHttpClientFactory>().CreateClient(httpClientName),
            client => new DropboxStorage(client, options),
            nameof(Dropbox));
    }

    public static IServiceCollection AddStorageDropbox(
        this IServiceCollection services,
        DropboxStorageOptions options,
        Func<IServiceProvider, HttpClient> httpClientFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StoreName);
        ArgumentNullException.ThrowIfNull(options.AccessTokenProvider);

        return services.AddHttpStorageStore(
            httpClientFactory,
            client => new DropboxStorage(client, options),
            nameof(Dropbox));
    }
}
