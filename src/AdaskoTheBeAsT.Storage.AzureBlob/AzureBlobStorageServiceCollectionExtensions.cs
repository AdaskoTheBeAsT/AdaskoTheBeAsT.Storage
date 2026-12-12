using System;
using System.Collections.Generic;
using AdaskoTheBeAsT.Storage.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AdaskoTheBeAsT.Storage.AzureBlob;

/// <summary>Dependency-injection registration extensions for <see cref="AzureBlobStorage"/>.</summary>
public static class AzureBlobStorageServiceCollectionExtensions
{
    public const string DefaultSectionName = "Storage:Azure:BlobStores";

    public static IServiceCollection AddStorageAzureBlob(
        this IServiceCollection services,
        AzureBlobStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        var store = new AzureBlobStorage(options);
        return services.AddStorageStore(store);
    }

    public static IServiceCollection AddStorageAzureBlob(
        this IServiceCollection services,
        Action<AzureBlobStorageOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new AzureBlobStorageOptions();
        configure(options);
        return services.AddStorageAzureBlob(options);
    }

    public static IServiceCollection AddStorageAzureBlob(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName = DefaultSectionName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        services.AddStorageCore();
        var stores = configuration.GetSection(sectionName).Get<List<AzureBlobStorageOptions>>();
        if (stores is null or { Count: 0 })
        {
            return services;
        }

        foreach (var storeOptions in stores)
        {
            services.AddStorageAzureBlob(storeOptions);
        }

        return services;
    }
}
