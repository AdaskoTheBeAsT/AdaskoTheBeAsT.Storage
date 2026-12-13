using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Artifactory.Test;

public sealed class ArtifactoryEdgeCaseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ArtifactoryAuthenticationCoversAllFactoryMethodsAsync()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://company.jfrog.io/artifactory/");

        await ArtifactoryAuthentication.AccessToken("tok-1")(req, Token);
        req.Headers.Authorization!.Scheme.Should().Be("Bearer");
        req.Headers.Authorization.Parameter.Should().Be("tok-1");

        await ArtifactoryAuthentication.AccessToken(_ => ValueTask.FromResult("tok-2"))(req, Token);
        req.Headers.Authorization.Parameter.Should().Be("tok-2");

        await ArtifactoryAuthentication.ApiKey("key-1")(req, Token);
        req.Headers.GetValues("X-JFrog-Art-Api").Should().ContainSingle().Which.Should().Be("key-1");

        await ArtifactoryAuthentication.ApiKey(_ => ValueTask.FromResult("key-2"))(req, Token);
        req.Headers.GetValues("X-JFrog-Art-Api").Should().ContainSingle().Which.Should().Be("key-2");

        await ArtifactoryAuthentication.Basic("alice", "secret")(req, Token);
        req.Headers.Authorization.Scheme.Should().Be("Basic");
    }

    [Fact]
    public async Task ServiceCollectionExtensionsRegisterAllThreeOverloadsAsync()
    {
        var services = new ServiceCollection();
        services.AddStorageArtifactory(CreateOptions("art-1"));
        services.AddStorageArtifactory(_ => CreateOptions("art-2"));
        services.AddStorageArtifactory(_ => CreateOptions("art-3"), httpClientName: "custom-art");

#pragma warning disable IDISP014 // Isolated test HttpClient for DI registration.
        using var customHttp = new HttpClient();
#pragma warning restore IDISP014
        services.AddSingleton(customHttp);
        services.AddStorageArtifactory(
            static sp => sp.GetRequiredService<HttpClient>(),
            _ => CreateOptions("art-4"));

        await using var sp = services.BuildServiceProvider();
        var resolver = sp.GetRequiredService<IStorageStoreResolver>();
        resolver.Resolve("art-1").Should().BeOfType<ArtifactoryStorage>();
        resolver.Resolve("art-2").Should().BeOfType<ArtifactoryStorage>();
        resolver.Resolve("art-3").Should().BeOfType<ArtifactoryStorage>();
        resolver.Resolve("art-4").Should().BeOfType<ArtifactoryStorage>();
    }

    [Fact]
    public async Task NetworkFailureMapsToStorageErrorUnavailableAsync()
    {
        using var handler = new FailingHttpHandler();
#pragma warning disable IDISP014
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014
        var store = new ArtifactoryStorage(http, CreateOptions("art-net"));
        var act = async () => await store.GetMetadataAsync("doc.txt", Token);
        (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.Unavailable);
    }

    private static ArtifactoryStorageOptions CreateOptions(string name) =>
        new()
        {
            StoreName = name,
            BaseUri = new Uri("https://company.jfrog.io/artifactory/"),
            Repository = "generic-local",
        };

    private sealed class FailingHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new HttpRequestException("offline");
    }
}
