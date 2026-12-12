using System;
using AdaskoTheBeAsT.Storage.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace AdaskoTheBeAsT.Storage.Smb;

/// <summary>Dependency-injection registration extensions for <see cref="SmbStorage"/>.</summary>
public static class SmbStorageServiceCollectionExtensions
{
    public static IServiceCollection AddStorageSmb(
        this IServiceCollection services,
        SmbStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        return services.AddStorageStore(new SmbStorage(options));
    }

    public static IServiceCollection AddStorageSmb(
        this IServiceCollection services,
        Func<IServiceProvider, SmbStorageOptions> optionsFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(optionsFactory);

        return services.AddStorageStore(provider =>
        {
            var options = optionsFactory(provider)
                          ?? throw new InvalidOperationException("The SMB storage options factory returned null.");
            return new SmbStorage(options);
        });
    }
}
