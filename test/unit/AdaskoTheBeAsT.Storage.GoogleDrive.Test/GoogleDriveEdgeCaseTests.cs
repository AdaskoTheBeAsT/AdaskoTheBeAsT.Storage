using System;
using System.Net.Http;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.GoogleDrive.Test;

public sealed class GoogleDriveEdgeCaseTests
{
    [Fact]
    public async Task ServiceCollectionExtensionsRegisterAllThreeOverloadsAsync()
    {
        var services = new ServiceCollection();
        services.AddStorageGoogleDrive(
            _ => ValueTask.FromResult("tok-1"),
            o => o.StoreName = "gd-1");
        services.AddStorageGoogleDrive(
            _ => _ => ValueTask.FromResult("tok-2"),
            o => o.StoreName = "gd-2");

#pragma warning disable IDISP014 // Isolated test HttpClient for DI registration.
        using var customHttp = new HttpClient();
#pragma warning restore IDISP014
        services.AddSingleton(customHttp);
        services.AddStorageGoogleDrive(
            static sp => sp.GetRequiredService<HttpClient>(),
            _ => _ => ValueTask.FromResult("tok-3"),
            o => o.StoreName = "gd-3");

        await using var sp = services.BuildServiceProvider();
        var resolver = sp.GetRequiredService<IStorageStoreResolver>();
        resolver.Resolve("gd-1").Should().BeOfType<GoogleDriveStorage>();
        resolver.Resolve("gd-2").Should().BeOfType<GoogleDriveStorage>();
        resolver.Resolve("gd-3").Should().BeOfType<GoogleDriveStorage>();
    }
}
