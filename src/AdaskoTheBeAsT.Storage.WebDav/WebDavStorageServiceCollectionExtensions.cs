using System;
using System.Net.Http;
using AdaskoTheBeAsT.Storage.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace AdaskoTheBeAsT.Storage.WebDav;

/// <summary>Dependency-injection registration extensions for <see cref="WebDavStorage"/>.</summary>
public static class WebDavStorageServiceCollectionExtensions
{
    private const string HttpClientPrefix = "AdaskoTheBeAsT.Storage.WebDav:";

    public static IServiceCollection AddStorageWebDav(
        this IServiceCollection services,
        WebDavStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StoreName);

        var httpClientName = HttpClientPrefix + options.StoreName.Trim();
        RegisterSafeHttpClient(services, httpClientName);

        return services.AddStorageStore(provider =>
        {
            var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(httpClientName);
            return new WebDavStorage(client, options);
        });
    }

    public static IServiceCollection AddStorageWebDav(
        this IServiceCollection services,
        Func<IServiceProvider, WebDavStorageOptions> optionsFactory,
        string? httpClientName = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(optionsFactory);

        var resolvedClientName = string.IsNullOrWhiteSpace(httpClientName)
            ? HttpClientPrefix + Guid.NewGuid().ToString("N")
            : HttpClientPrefix + httpClientName.Trim();
        RegisterSafeHttpClient(services, resolvedClientName);

        return services.AddStorageStore(provider =>
        {
            var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(resolvedClientName);
            var options = optionsFactory(provider)
                          ?? throw new InvalidOperationException("The WebDAV storage options factory returned null.");
            return new WebDavStorage(client, options);
        });
    }

    public static IServiceCollection AddStorageWebDav(
        this IServiceCollection services,
        Func<IServiceProvider, HttpClient> httpClientFactory,
        Func<IServiceProvider, WebDavStorageOptions> optionsFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(optionsFactory);

        return services.AddStorageStore(provider =>
        {
            var client = httpClientFactory(provider)
                         ?? throw new InvalidOperationException("The WebDAV HttpClient factory returned null.");
            var options = optionsFactory(provider)
                          ?? throw new InvalidOperationException("The WebDAV storage options factory returned null.");
            return new WebDavStorage(client, options);
        });
    }

    private static void RegisterSafeHttpClient(
        IServiceCollection services,
        string name) =>
        services.AddHttpClient(name)
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
            });
}
