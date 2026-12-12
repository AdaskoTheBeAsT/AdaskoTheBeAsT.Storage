using System;
using AdaskoTheBeAsT.Storage.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace AdaskoTheBeAsT.Storage.Ftp;

/// <summary>Dependency-injection registration extensions for <see cref="FtpStorage"/>.</summary>
public static class FtpServiceCollectionExtensions
{
    public static IServiceCollection AddStorageFtp(
        this IServiceCollection services,
        FtpStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);
        return services.AddStorageStore(_ => new FtpStorage(options));
    }

    public static IServiceCollection AddStorageFtp(
        this IServiceCollection services,
        Func<IServiceProvider, FtpStorageOptions> optionsFactory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(optionsFactory);
        return services.AddStorageStore(provider =>
        {
            var options = optionsFactory(provider)
                          ?? throw new InvalidOperationException("The FTP storage options factory returned null.");
            return new FtpStorage(options);
        });
    }
}
