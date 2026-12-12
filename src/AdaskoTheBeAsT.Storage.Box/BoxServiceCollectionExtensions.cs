using System;
using System.Net.Http;
using AdaskoTheBeAsT.Storage.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace AdaskoTheBeAsT.Storage.Box;

/// <summary>Dependency-injection registration extensions for <see cref="BoxStorage"/>.</summary>
public static class BoxServiceCollectionExtensions
{
    private const string HttpClientPrefix = "AdaskoTheBeAsT.Storage.Box:";

    public static IServiceCollection AddStorageBox(
        this IServiceCollection services,
        Action<BoxStorageOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new BoxStorageOptions
        {
            AccessTokenProvider = static _ =>
                throw new InvalidOperationException("Box AccessTokenProvider was not configured."),
        };
        configure(options);
        return services.AddStorageBox(options);
    }

    public static IServiceCollection AddStorageBox(
        this IServiceCollection services,
        BoxStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StoreName);
        ArgumentNullException.ThrowIfNull(options.AccessTokenProvider);

        var httpClientName = HttpClientPrefix + options.StoreName;
        services.AddHttpClient(httpClientName)
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            });

        return services.AddStorageStore(provider =>
        {
            var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(httpClientName);
            return new BoxStorage(client, options);
        });
    }

    public static IServiceCollection AddStorageBox(
        this IServiceCollection services,
        BoxStorageOptions options,
        Func<IServiceProvider, HttpClient> httpClientFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StoreName);
        ArgumentNullException.ThrowIfNull(options.AccessTokenProvider);

        return services.AddStorageStore(provider =>
        {
            var client = httpClientFactory(provider)
                         ?? throw new InvalidOperationException("The Box HttpClient factory returned null.");
            return new BoxStorage(client, options);
        });
    }
}
