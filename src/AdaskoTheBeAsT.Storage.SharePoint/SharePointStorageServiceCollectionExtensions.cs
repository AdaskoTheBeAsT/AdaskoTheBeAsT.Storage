using System;
using AdaskoTheBeAsT.Storage.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace AdaskoTheBeAsT.Storage.SharePoint;

/// <summary>Dependency-injection registration extensions for <see cref="SharePointStorage"/>.</summary>
public static class SharePointStorageServiceCollectionExtensions
{
    public static IServiceCollection AddStorageSharePoint(
        this IServiceCollection services,
        ISharePointStorageClient client,
        Action<SharePointStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(client);

        var options = new SharePointStorageOptions();
        configure?.Invoke(options);
        return services.AddStorageStore(new SharePointStorage(client, options));
    }

    public static IServiceCollection AddStorageSharePoint(
        this IServiceCollection services,
        Func<IServiceProvider, ISharePointStorageClient> clientFactory,
        Action<SharePointStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(clientFactory);

        var options = new SharePointStorageOptions();
        configure?.Invoke(options);
        return services.AddStorageStore(provider =>
        {
            var client = clientFactory(provider)
                         ?? throw new InvalidOperationException("The SharePoint client factory returned null.");
            return new SharePointStorage(client, options);
        });
    }
}
