using System;
using System.Collections.Generic;
using AdaskoTheBeAsT.Storage.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AdaskoTheBeAsT.Storage.FileSystem;

/// <summary>Dependency-injection registration extensions for <see cref="FileSystemStorage"/>.</summary>
public static class FileSystemStorageServiceCollectionExtensions
{
    public const string DefaultSectionName = "Storage:FileSystem:Stores";

    public static IServiceCollection AddStorageFileSystem(
        this IServiceCollection services,
        FileSystemStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        var store = new FileSystemStorage(options);
        return services.AddStorageStore(store);
    }

    public static IServiceCollection AddStorageFileSystem(
        this IServiceCollection services,
        Action<FileSystemStorageOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new FileSystemStorageOptions();
        configure(options);
        return services.AddStorageFileSystem(options);
    }

    public static IServiceCollection AddStorageFileSystem(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName = DefaultSectionName)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionName);

        services.AddStorageCore();
        var stores = configuration.GetSection(sectionName).Get<List<FileSystemStorageOptions>>();
        if (stores is null or { Count: 0 })
        {
            return services;
        }

        foreach (var storeOptions in stores)
        {
            services.AddStorageFileSystem(storeOptions);
        }

        return services;
    }
}
