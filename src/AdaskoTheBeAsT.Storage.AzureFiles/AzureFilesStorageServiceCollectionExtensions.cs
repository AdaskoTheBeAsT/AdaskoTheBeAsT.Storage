using System;
using AdaskoTheBeAsT.Storage.Abstractions;
using Azure.Storage.Files.Shares;
using Microsoft.Extensions.DependencyInjection;

namespace AdaskoTheBeAsT.Storage.AzureFiles;

/// <summary>Dependency-injection registration extensions for <see cref="AzureFilesStorage"/>.</summary>
public static class AzureFilesStorageServiceCollectionExtensions
{
    public static IServiceCollection AddStorageAzureFiles(
        this IServiceCollection services,
        ShareDirectoryClient directory,
        Action<AzureFilesStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(directory);

        var options = new AzureFilesStorageOptions();
        configure?.Invoke(options);
        return services.AddStorageStore(new AzureFilesStorage(directory, options));
    }

    public static IServiceCollection AddStorageAzureFiles(
        this IServiceCollection services,
        Func<IServiceProvider, ShareDirectoryClient> directoryFactory,
        Action<AzureFilesStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(directoryFactory);

        var options = new AzureFilesStorageOptions();
        configure?.Invoke(options);
        return services.AddStorageStore(provider =>
        {
            var directory = directoryFactory(provider)
                            ?? throw new InvalidOperationException("The Azure Files directory factory returned null.");
            return new AzureFilesStorage(directory, options);
        });
    }
}
