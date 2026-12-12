using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AdaskoTheBeAsT.Storage.Abstractions;
using AwesomeAssertions;
using Azure;
using Azure.Core;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace AdaskoTheBeAsT.Storage.AzureBlob.Test;

public sealed class AzureBlobEdgeCaseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OptionsValidationCredentialFactoryDiAndErrorMappingWorkAsync()
    {
        // Validation guards
        Action noStore = () => _ = new AzureBlobStorage(
            new AzureBlobStorageOptions
            {
                StoreName = string.Empty,
                ContainerName = "c",
            });
        noStore.Should().Throw<ArgumentException>();
        Action noContainer = () => _ = new AzureBlobStorage(
            new AzureBlobStorageOptions
            {
                StoreName = "az",
                ContainerName = string.Empty,
            });
        noContainer.Should().Throw<ArgumentException>();
        Action noEndpoint = () => _ = new AzureBlobStorage(
            new AzureBlobStorageOptions
            {
                StoreName = "az",
                ContainerName = "c",
            });
        noEndpoint.Should().Throw<ArgumentException>();

        // AzureCredentialFactory branches via ServiceUri options
        var defaultCredStore = new AzureBlobStorage(
            new AzureBlobStorageOptions
            {
                StoreName = "az-def",
                ContainerName = "blobs",
                ServiceUri = "https://acct.blob.core.windows.net",
            });
        defaultCredStore.StoreName.Should().Be("az-def");

        var miStore = new AzureBlobStorage(
            new AzureBlobStorageOptions
            {
                StoreName = "az-mi",
                ContainerName = "blobs",
                ServiceUri = "https://acct.blob.core.windows.net",
                ManagedIdentityClientId = "00000000-0000-0000-0000-000000000001",
            });
        miStore.StoreName.Should().Be("az-mi");

        var explicitStore = new AzureBlobStorage(
            new AzureBlobStorageOptions
            {
                StoreName = "az-exp",
                ContainerName = "blobs",
                ServiceUri = "https://acct.blob.core.windows.net",
                Credential = new StubTokenCredential(),
            });
        explicitStore.StoreName.Should().Be("az-exp");

        // DI Action overload & empty config
        var services = new ServiceCollection();
        services.AddStorageAzureBlob(o =>
        {
            o.StoreName = "az-act";
            o.ContainerName = "blobs";
            o.ServiceUri = "https://acct.blob.core.windows.net";
            o.Credential = new StubTokenCredential();
        });
        services.AddStorageAzureBlob(new ConfigurationBuilder().Build());
        await using (var sp = services.BuildServiceProvider())
        {
            sp.GetRequiredService<IStorageStoreResolver>().Resolve("az-act").Should().BeOfType<AzureBlobStorage>();
        }

        // Wildcard IfMatch, ETag fallback (useBlobVersioning: false), and 400 -> IoFailure
        var mockClient = new Mock<IBlobStorageClient>(MockBehavior.Strict);
        mockClient
            .Setup(c => c.OpenDownloadAsync(
                "doc.txt",
                It.IsAny<HttpRange>(),
                It.Is<ETag?>(e => e == null),
                It.Is<string?>(v => v == null),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
#pragma warning disable IDISP001, IDISP004
                var content = new MemoryStream("ok"u8.ToArray());
#pragma warning restore IDISP001, IDISP004
                var details = BlobsModelFactory.BlobDownloadDetails(
                    contentLength: 2,
                    contentType: "text/plain",
                    eTag: new ETag("\"0x8D\""),
                    lastModified: DateTimeOffset.UtcNow);
                return BlobsModelFactory.BlobDownloadStreamingResult(content, details);
            });

        var store = new AzureBlobStorage("az", mockClient.Object, useBlobVersioning: false);
        await using (var res = await store.OpenReadAsync(new StorageReadRequest("doc.txt", IfMatch: "*"), Token))
        {
            res.Version.Should().Be("\"0x8D\"");
        }

        var errClient = new Mock<IBlobStorageClient>(MockBehavior.Strict);
        errClient
            .Setup(c => c.GetPropertiesAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RequestFailedException(400, "BadRequest", "BadRequest", innerException: null));
        var errStore = new AzureBlobStorage("az", errClient.Object);
        var badReqAct = async () => await errStore.GetMetadataAsync("doc.txt", Token);
        (await badReqAct.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);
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
