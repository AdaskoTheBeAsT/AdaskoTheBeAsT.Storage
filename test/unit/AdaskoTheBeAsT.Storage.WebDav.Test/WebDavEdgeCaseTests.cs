using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.WebDav.Test;

public sealed class WebDavEdgeCaseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WebDavAuthenticationAndAllDiOverloadsWorkAsync()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://dav.example.test/files/");
        await WebDavAuthentication.Basic("bob", "pw")(req, Token);
        req.Headers.Authorization!.Scheme.Should().Be("Basic");

        await WebDavAuthentication.Bearer(_ => ValueTask.FromResult("dav-tok"))(req, Token);
        req.Headers.Authorization.Scheme.Should().Be("Bearer");
        req.Headers.Authorization.Parameter.Should().Be("dav-tok");

        var services = new ServiceCollection();
        services.AddStorageWebDav(CreateOptions("dav-1"));
        services.AddStorageWebDav(_ => CreateOptions("dav-2"));
        services.AddStorageWebDav(_ => CreateOptions("dav-3"), httpClientName: "custom-dav");

#pragma warning disable IDISP014 // Isolated test HttpClient for DI registration.
        using var customHttp = new HttpClient();
#pragma warning restore IDISP014
        services.AddSingleton(customHttp);
        services.AddStorageWebDav(
            static sp => sp.GetRequiredService<HttpClient>(),
            _ => CreateOptions("dav-4"));

        await using var sp = services.BuildServiceProvider();
        var resolver = sp.GetRequiredService<IStorageStoreResolver>();
        resolver.Resolve("dav-1").Should().BeOfType<WebDavStorage>();
        resolver.Resolve("dav-2").Should().BeOfType<WebDavStorage>();
        resolver.Resolve("dav-3").Should().BeOfType<WebDavStorage>();
        resolver.Resolve("dav-4").Should().BeOfType<WebDavStorage>();
    }

    private static WebDavStorageOptions CreateOptions(string name) =>
        new()
        {
            StoreName = name,
            BaseUri = new Uri("https://dav.example.test/files/"),
        };
}
