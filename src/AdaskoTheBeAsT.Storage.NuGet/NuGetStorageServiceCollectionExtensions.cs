using System;
using System.Net.Http;
using AdaskoTheBeAsT.Storage.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace AdaskoTheBeAsT.Storage.NuGet;

/// <summary>Dependency-injection registration extensions for <see cref="NuGetStorage"/>.</summary>
public static class NuGetStorageServiceCollectionExtensions
{
    private const string HttpClientPrefix = "AdaskoTheBeAsT.Storage.NuGet:";

    public static IServiceCollection AddStorageNuGet(
        this IServiceCollection services,
        NuGetStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StoreName);

        var httpClientName = HttpClientPrefix + options.StoreName.Trim();
        RegisterSafeHttpClient(services, httpClientName);
        return services.AddHttpStorageStore(
            provider => provider.GetRequiredService<IHttpClientFactory>().CreateClient(httpClientName),
            client => new NuGetStorage(client, options),
            nameof(NuGet));
    }

    public static IServiceCollection AddStorageNuGet(
        this IServiceCollection services,
        Func<IServiceProvider, NuGetStorageOptions> optionsFactory,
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
                options) => new NuGetStorage(client, options),
            nameof(NuGet));
    }

    public static IServiceCollection AddStorageNuGet(
        this IServiceCollection services,
        Func<IServiceProvider, HttpClient> httpClientFactory,
        Func<IServiceProvider, NuGetStorageOptions> optionsFactory) =>
        services.AddHttpStorageStore(
            httpClientFactory,
            optionsFactory,
            static (
                client,
                options) => new NuGetStorage(client, options),
            nameof(NuGet));

    private static void RegisterSafeHttpClient(
        IServiceCollection services,
        string name) =>
        services.AddHttpClient(name)
            .ConfigurePrimaryHttpMessageHandler(static () => HttpStorageHelper.CreateSafeHttpHandler());
}
