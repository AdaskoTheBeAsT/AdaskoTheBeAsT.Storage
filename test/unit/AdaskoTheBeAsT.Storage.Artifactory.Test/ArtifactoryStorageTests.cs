using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Artifactory.Test;

public sealed class ArtifactoryStorageTests
{
    private static readonly byte[] SamplePdf = "%PDF-1.7\nArtifactory unit payload\n"u8.ToArray();

    [Fact]
    public void OptionsValidationRejectsInsecureHttpInvalidPathsAndCredentials()
    {
        using var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014

        var httpAct = () => new ArtifactoryStorage(
            http,
            new ArtifactoryStorageOptions
            {
                BaseUri = new Uri("http://artifactory.example.com/artifactory/"),
                Repository = "generic-local",
            });
        httpAct.Should().Throw<ArgumentException>().WithMessage("*HTTPS*");

        var repoTraversal = () => new ArtifactoryStorage(
            http,
            new ArtifactoryStorageOptions
            {
                BaseUri = new Uri("https://artifactory.example.com/artifactory/"),
                Repository = "a/b",
            });
        repoTraversal.Should().Throw<ArgumentException>();

        var prefixTraversal = () => new ArtifactoryStorage(
            http,
            new ArtifactoryStorageOptions
            {
                BaseUri = new Uri("https://artifactory.example.com/artifactory/"),
                Repository = "generic-local",
                Prefix = "valid/../escape",
            });
        prefixTraversal.Should().Throw<ArgumentException>();

        var badProp = () => new ArtifactoryStorage(
            http,
            new ArtifactoryStorageOptions
            {
                BaseUri = new Uri("https://artifactory.example.com/artifactory/"),
                Repository = "generic-local",
                Properties = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["bad;key"] = "v",
                },
            });
        badProp.Should().Throw<ArgumentException>();

        var badBasic = () => ArtifactoryAuthentication.Basic("user:bad", "pass");
        badBasic.Should().Throw<ArgumentException>();

        var badToken = () => ArtifactoryAuthentication.AccessToken("bad\r\ntoken");
        badToken.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task WriteMetadataReadAndDeleteSendChecksumMatrixPropertiesAndMapReceiptAsync()
    {
        var token = TestContext.Current.CancellationToken;
        var expectedSha256 = Convert.ToHexStringLower(SHA256.HashData(SamplePdf));
        var seenMethods = new List<(HttpMethod Method, Uri Uri, string? Auth, string? Sha256)>();
        var exists = false;

        using var handler = new StubHandler(req =>
        {
            var shaHeader = req.Headers.TryGetValues("X-Checksum-Sha256", out var vals) ? vals.FirstOrDefault() : null;
            seenMethods.Add((req.Method, req.RequestUri!, req.Headers.Authorization?.ToString(), shaHeader));

            if (req.Method == HttpMethod.Head)
            {
                if (!exists)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                var head = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([]),
                };
                head.Headers.TryAddWithoutValidation("X-Checksum-Sha256", expectedSha256);
                head.Content.Headers.ContentLength = SamplePdf.Length;
                return head;
            }

            if (req.Method == HttpMethod.Put)
            {
                exists = true;
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(
                        $$$"""{"repo":"generic-local","checksums":{"sha256":"{{{expectedSha256}}}"}}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }

            if (req.Method == HttpMethod.Get)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(SamplePdf),
                };
                resp.Headers.TryAddWithoutValidation("X-Checksum-Sha256", expectedSha256);
                return resp;
            }

            if (req.Method == HttpMethod.Delete)
            {
                exists = false;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
        });

#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014
        var storage = new ArtifactoryStorage(
            http,
            new ArtifactoryStorageOptions
            {
                BaseUri = new Uri("https://company.jfrog.io/artifactory"),
                Repository = "generic-local",
                Prefix = "uploads/2026",
                AuthenticateAsync = ArtifactoryAuthentication.AccessToken("jfrog-secret"),
                Properties = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["env"] = "prod",
                },
            });

        storage.StoreName.Should().Be("artifactory");
        storage.ProviderName.Should().Be(nameof(Artifactory));

        const string key = "invoices/doc.pdf";
        var progressBytes = new List<long>();
        await using var src = new MemoryStream(SamplePdf, writable: false);
        var receipt = await storage.WriteAsync(
            new StorageWriteRequest(key, "application/pdf", SamplePdf.Length),
            src,
            new SyncProgress<long>(progressBytes.Add),
            token);

        receipt.Id.Should().Be(key);
        receipt.Version.Should().Be(expectedSha256);
        progressBytes.Should().NotBeEmpty();
        progressBytes[^1].Should().Be(SamplePdf.Length);

        seenMethods.Should().HaveCount(2);
        seenMethods[0].Method.Should().Be(HttpMethod.Head);
        seenMethods[1].Method.Should().Be(HttpMethod.Put);
        seenMethods[1]
            .Uri.AbsoluteUri.Should()
            .Contain(
                "/artifactory/generic-local/uploads/2026/invoices/doc.pdf;upload.mime-type=application%2Fpdf;env=prod");
        seenMethods[1].Auth.Should().Be("Bearer jfrog-secret");
        seenMethods[1].Sha256.Should().Be(expectedSha256);

        var metadata = await storage.GetMetadataAsync(key, token);
        metadata.Length.Should().Be(SamplePdf.Length);
        metadata.Sha256.Should().Be(expectedSha256);
        metadata.Version.Should().Be(expectedSha256);

        await using (var result = await storage.OpenReadAsync(new StorageReadRequest(receipt.Id), token))
        {
            result.Version.Should().Be(expectedSha256);
            await using var ms = new MemoryStream();
            await result.Content.CopyToAsync(ms, token);
            ms.ToArray().Should().Equal(SamplePdf);
        }

        await storage.DeleteAsync(receipt, token);
        seenMethods[^1].Method.Should().Be(HttpMethod.Delete);
    }

    [Fact]
    public async Task WritePreventOverwriteRejectsExistingArtifactWithAlreadyExistsAsync()
    {
        var token = TestContext.Current.CancellationToken;
        using var handler = new StubHandler(req =>
            req.Method == HttpMethod.Head
                ? new HttpResponseMessage(HttpStatusCode.OK)
                : throw new InvalidOperationException("PUT must not be invoked when HEAD succeeds."));

#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using var http = new HttpClient(handler);
#pragma warning restore IDISP014
        var storage = new ArtifactoryStorage(
            http,
            new ArtifactoryStorageOptions
            {
                BaseUri = new Uri("https://company.jfrog.io/artifactory/"),
                Repository = "generic-local",
                PreventOverwrite = true,
            });

        var key = Guid.NewGuid().ToString("N");
        await using var src = new MemoryStream(SamplePdf, writable: false);
        var act = async () => await storage.WriteAsync(
            new StorageWriteRequest(key, "application/pdf", SamplePdf.Length),
            src,
            token);

        (await act.Should().ThrowAsync<StorageException>())
            .Which.Error.Should()
            .Be(StorageError.AlreadyExists);
    }

    [Fact]
    public void AddStorageArtifactoryRegistersAndResolvesStore()
    {
        var services = new ServiceCollection();
        services.AddStorageArtifactory(
            new ArtifactoryStorageOptions
            {
                StoreName = "jfrog",
                BaseUri = new Uri("https://company.jfrog.io/artifactory/"),
                Repository = "generic-local",
                AuthenticateAsync = ArtifactoryAuthentication.ApiKey("ak-123"),
            });

        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions
            {
                ValidateScopes = true,
            });
        var resolver = provider.GetRequiredService<IStorageStoreResolver>();
        var read = resolver.ResolveRead("jfrog");
        var write = resolver.ResolveWrite("jfrog");

        read.Should().BeOfType<ArtifactoryStorage>();
        write.Should().BeSameAs(read);
        read.StoreName.Should().Be("jfrog");
        read.ProviderName.Should().Be(nameof(Artifactory));
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport?.Invoke(value);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Content is not null)
            {
                _ = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            }

            return handler.Invoke(request);
        }
    }
}
