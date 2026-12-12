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

        return services.AddStorageStore(provider =>
        {
            var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(httpClientName);
            return new ArtifactoryStorage(client, options);
        });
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

        return services.AddStorageStore(provider =>
        {
            var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(resolvedClientName);
            var options = optionsFactory(provider)
                          ?? throw new InvalidOperationException(
                              "The Artifactory storage options factory returned null.");
            return new ArtifactoryStorage(client, options);
        });
    }

    public static IServiceCollection AddStorageArtifactory(
        this IServiceCollection services,
        Func<IServiceProvider, HttpClient> httpClientFactory,
        Func<IServiceProvider, ArtifactoryStorageOptions> optionsFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(optionsFactory);

        return services.AddStorageStore(provider =>
        {
            var client = httpClientFactory(provider)
                         ?? throw new InvalidOperationException("The Artifactory HttpClient factory returned null.");
            var options = optionsFactory(provider)
                          ?? throw new InvalidOperationException(
                              "The Artifactory storage options factory returned null.");
            return new ArtifactoryStorage(client, options);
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
