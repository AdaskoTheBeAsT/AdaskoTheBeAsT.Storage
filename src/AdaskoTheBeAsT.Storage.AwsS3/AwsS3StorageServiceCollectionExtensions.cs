using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using AdaskoTheBeAsT.Storage.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AdaskoTheBeAsT.Storage.AwsS3;

/// <summary>Dependency-injection registration extensions for <see cref="AwsS3Storage"/>.</summary>
public static class AwsS3StorageServiceCollectionExtensions
{
    public const string DefaultSectionName = "Storage:Aws:S3Stores";

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "Singleton store ownership transfers to IServiceCollection.")]
    public static IServiceCollection AddStorageAwsS3(
        this IServiceCollection services,
        AwsS3StorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

#pragma warning disable IDISP001
        var store = new AwsS3Storage(options);
#pragma warning restore IDISP001
        return services.AddStorageStore(store);
    }

    public static IServiceCollection AddStorageAwsS3(
        this IServiceCollection services,
        Action<AwsS3StorageOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new AwsS3StorageOptions();
        configure(options);
        return services.AddStorageAwsS3(options);
    }

    public static IServiceCollection AddStorageAwsS3(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName = DefaultSectionName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        services.AddStorageCore();
        var stores = configuration.GetSection(sectionName).Get<List<AwsS3StorageOptions>>();
        if (stores is null or { Count: 0 })
        {
            return services;
        }

        foreach (var storeOptions in stores)
        {
            services.AddStorageAwsS3(storeOptions);
        }

        return services;
    }
}
