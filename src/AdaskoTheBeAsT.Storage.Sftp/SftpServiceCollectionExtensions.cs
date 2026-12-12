using System;
using AdaskoTheBeAsT.Storage.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace AdaskoTheBeAsT.Storage.Sftp;

/// <summary>Dependency-injection registration extensions for <see cref="SftpStorage"/>.</summary>
public static class SftpServiceCollectionExtensions
{
    public static IServiceCollection AddStorageSftp(
        this IServiceCollection services,
        SftpStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        return services.AddStorageStore(_ => new SftpStorage(options));
    }

    public static IServiceCollection AddStorageSftp(
        this IServiceCollection services,
        Func<IServiceProvider, SftpStorageOptions> optionsFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(optionsFactory);
        return services.AddStorageStore(provider =>
        {
            var options = optionsFactory(provider)
                          ?? throw new InvalidOperationException("The SFTP storage options factory returned null.");
            return new SftpStorage(options);
        });
    }
}
