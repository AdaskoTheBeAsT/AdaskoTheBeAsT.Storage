using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Azure.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.OneDrive.Test;

public sealed class OneDriveEdgeCaseTests
{
    [Fact]
    public async Task ServiceCollectionExtensionsAndDriveTargetValidationWorkAsync()
    {
        // OneDriveDriveTarget guards
        Action emptyUser = () => OneDriveDriveTarget.User("   ");
        emptyUser.Should().Throw<ArgumentException>();
        Action relDrive = () => OneDriveDriveTarget.Drive("..");
        relDrive.Should().Throw<ArgumentException>();
        Action slashDrive = () => OneDriveDriveTarget.Drive("a/b");
        slashDrive.Should().Throw<ArgumentException>();
        OneDriveDriveTarget.Me().Should().NotBeNull();
        OneDriveDriveTarget.User("alice@contoso.com").Should().NotBeNull();
        OneDriveDriveTarget.Drive("drv-1").Should().NotBeNull();

        // All 4 AddStorageOneDrive overloads
        var services = new ServiceCollection();
        services.AddStorageOneDrive(
            _ => ValueTask.FromResult("tok-1"),
            o => o.StoreName = "od-1");
        services.AddStorageOneDrive(
            _ => _ => ValueTask.FromResult("tok-2"),
            o => o.StoreName = "od-2");
        services.AddStorageOneDrive(
            _ => new StubTokenCredential(),
            o => o.StoreName = "od-3");

#pragma warning disable IDISP014 // Isolated test HttpClient for DI registration.
        using var customHttp = new HttpClient();
#pragma warning restore IDISP014
        services.AddSingleton(customHttp);
        services.AddStorageOneDrive(
            static sp => sp.GetRequiredService<HttpClient>(),
            _ => _ => ValueTask.FromResult("tok-4"),
            o => o.StoreName = "od-4");

        await using (var sp = services.BuildServiceProvider())
        {
            var resolver = sp.GetRequiredService<IStorageStoreResolver>();
            resolver.Resolve("od-1").Should().BeOfType<OneDriveStorage>();
            resolver.Resolve("od-2").Should().BeOfType<OneDriveStorage>();
            resolver.Resolve("od-3").Should().BeOfType<OneDriveStorage>();
            resolver.Resolve("od-4").Should().BeOfType<OneDriveStorage>();
        }

        // Null TokenCredential factory throws
        var nullCredServices = new ServiceCollection();
        nullCredServices.AddStorageOneDrive(
            (Func<IServiceProvider, TokenCredential>)(_ => null!),
            o => o.StoreName = "od-null");
        await using var spNull = nullCredServices.BuildServiceProvider();
        var nullAct = () => spNull.GetRequiredService<IStorageStoreResolver>();
        nullAct.Should().Throw<InvalidOperationException>();
    }

    private sealed class StubTokenCredential : TokenCredential
    {
        public override AccessToken GetToken(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken) =>
            new("tok", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken) =>
            ValueTask.FromResult(new AccessToken("tok", DateTimeOffset.UtcNow.AddHours(1)));
    }
}
