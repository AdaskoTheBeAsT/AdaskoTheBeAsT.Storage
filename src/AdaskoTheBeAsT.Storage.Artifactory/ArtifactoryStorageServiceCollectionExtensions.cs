using System;
using System.Net.Http;
using AdaskoTheBeAsT.Storage.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace AdaskoTheBeAsT.Storage.Artifactory;

/// <summary>Dependency-injection registration extensions for <see cref="ArtifactoryStorage"/>.</summary>
public static class ArtifactoryStorageServiceCollectionExtensions
{
    private const string HttpClientPrefix = "AdaskoTheBeAsT.Storage.Artifactory:";

    public static IServiceCollection AddStorageArtifactory(
        this IServiceCollection services,
        ArtifactoryStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StoreName);

        var httpClientName = HttpClientPrefix + options.StoreName.Trim();
        RegisterSafeHttpClient(services, httpClientName);
        return services.AddHttpStorageStore(
            provider => provider.GetRequiredService<IHttpClientFactory>().CreateClient(httpClientName),
            client => new ArtifactoryStorage(client, options),
            nameof(Artifactory));
    }

    public static IServiceCollection AddStorageArtifactory(
        this IServiceCollection services,
        Func<IServiceProvider, ArtifactoryStorageOptions> optionsFactory,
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
                options) => new ArtifactoryStorage(client, options),
            nameof(Artifactory));
    }

    public static IServiceCollection AddStorageArtifactory(
        this IServiceCollection services,
        Func<IServiceProvider, HttpClient> httpClientFactory,
        Func<IServiceProvider, ArtifactoryStorageOptions> optionsFactory) =>
        services.AddHttpStorageStore(
            httpClientFactory,
            optionsFactory,
            static (
                client,
                options) => new ArtifactoryStorage(client, options),
            nameof(Artifactory));

    private static void RegisterSafeHttpClient(
        IServiceCollection services,
        string name) =>
        services.AddHttpClient(name)
            .ConfigurePrimaryHttpMessageHandler(static () => HttpStorageHelper.CreateSafeHttpHandler());
}
