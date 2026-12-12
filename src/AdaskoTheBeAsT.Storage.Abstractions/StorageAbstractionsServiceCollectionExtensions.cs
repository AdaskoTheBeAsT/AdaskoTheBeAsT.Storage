using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Dependency-injection registration helpers for Layer 0 storage abstractions.</summary>
public static class StorageAbstractionsServiceCollectionExtensions
{
    public static IServiceCollection AddStorageCore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IStorageStoreResolver, StorageStoreResolver>();
        services.TryAddEnumerable(
        [
            ServiceDescriptor.Singleton<IStorageEventParser>(AzureBlobCreatedStorageEventParser.Instance),
            ServiceDescriptor.Singleton<IStorageEventParser>(AwsS3StorageEventParser.Instance),
            ServiceDescriptor.Singleton<IStorageEventParser>(GcsObjectFinalizeStorageEventParser.Instance),
        ]);
        services.TryAddSingleton<ICompositeStorageEventParser, CompositeStorageEventParser>();
        return services;
    }

    public static IServiceCollection AddStorageStore(
        this IServiceCollection services,
        IStorageStore store)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(store);
        services.AddStorageCore();
        services.AddSingleton(store);
        if (store is IReadStorage readStorage)
        {
            services.AddSingleton(readStorage);
        }

        if (store is IWriteStorage writeStorage)
        {
            services.AddSingleton(writeStorage);
        }

        if (store is ILocalFileStorage localFileStorage)
        {
            services.AddSingleton(localFileStorage);
        }

        if (store is IObjectTagStorage tagStorage)
        {
            services.AddSingleton(tagStorage);
        }

        if (store is IServerSideCopyStorage copyStorage)
        {
            services.AddSingleton(copyStorage);
        }

        if (store is IPresignedUploadStorage presignedStorage)
        {
            services.AddSingleton(presignedStorage);
        }

        return services;
    }

    public static IServiceCollection AddStorageStore<TStore>(
        this IServiceCollection services,
        Func<IServiceProvider, TStore> factory)
        where TStore : class, IStorageStore
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(factory);
        services.AddStorageCore();
        services.AddSingleton<IStorageStore>(factory);
        return services;
    }
}
