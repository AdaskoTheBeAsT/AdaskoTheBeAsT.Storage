using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using AdaskoTheBeAsT.Storage.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AdaskoTheBeAsT.Storage.GoogleCloud;

/// <summary>Dependency-injection registration extensions for <see cref="GoogleCloudStorage"/>.</summary>
public static class GoogleCloudStorageServiceCollectionExtensions
{
    public const string DefaultSectionName = "Storage:GoogleCloud:GcsStores";

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Singleton store ownership transfers to IServiceCollection.")]
    public static IServiceCollection AddStorageGoogleCloud(
        this IServiceCollection services,
        GoogleCloudStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

#pragma warning disable IDISP001
        var store = new GoogleCloudStorage(options);
#pragma warning restore IDISP001
        return services.AddStorageStore(store);
    }

    public static IServiceCollection AddStorageGoogleCloud(
        this IServiceCollection services,
        Action<GoogleCloudStorageOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new GoogleCloudStorageOptions();
        configure(options);
        return services.AddStorageGoogleCloud(options);
    }

    public static IServiceCollection AddStorageGoogleCloud(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName = DefaultSectionName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        services.AddStorageCore();
        var stores = configuration.GetSection(sectionName).Get<List<GoogleCloudStorageOptions>>();
        if (stores is null or { Count: 0 })
        {
            return services;
        }

        foreach (var storeOptions in stores)
        {
            services.AddStorageGoogleCloud(storeOptions);
        }

        return services;
    }
}
