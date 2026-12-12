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
        return services.AddHttpStorageStore(
            provider => provider.GetRequiredService<IHttpClientFactory>().CreateClient(httpClientName),
            client => new WebDavStorage(client, options),
            "WebDAV");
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
        return services.AddHttpStorageStore(
            provider => provider.GetRequiredService<IHttpClientFactory>().CreateClient(resolvedClientName),
            optionsFactory,
            static (
                client,
                options) => new WebDavStorage(client, options),
            "WebDAV");
    }

    public static IServiceCollection AddStorageWebDav(
        this IServiceCollection services,
        Func<IServiceProvider, HttpClient> httpClientFactory,
        Func<IServiceProvider, WebDavStorageOptions> optionsFactory) =>
        services.AddHttpStorageStore(
            httpClientFactory,
            optionsFactory,
            static (
                client,
                options) => new WebDavStorage(client, options),
            "WebDAV");

    private static void RegisterSafeHttpClient(
        IServiceCollection services,
        string name) =>
        services.AddHttpClient(name)
            .ConfigurePrimaryHttpMessageHandler(static () => HttpStorageHelper.CreateSafeHttpHandler());
}
