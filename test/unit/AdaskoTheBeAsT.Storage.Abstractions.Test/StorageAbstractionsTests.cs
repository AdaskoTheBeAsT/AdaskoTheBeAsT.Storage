using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Abstractions.Test;

public sealed class StorageAbstractionsTests
{
    [Fact]
    public void ObjectKeyValidatorAcceptsRelativeKeysAndAppliesPrefixIdempotently()
    {
        var key = StorageObjectKeyValidator.ValidateAndNormalize("s1", "  uploads/2026/file.pdf  ");
        key.Should().Be("uploads/2026/file.pdf");

        StorageObjectKeyValidator.ApplyPrefix("quarantine/", key).Should().Be("quarantine/uploads/2026/file.pdf");
        StorageObjectKeyValidator.ApplyPrefix("quarantine", "quarantine/uploads/2026/file.pdf")
            .Should()
            .Be("quarantine/uploads/2026/file.pdf");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/leading/slash")]
    [InlineData("back\\slash")]
    [InlineData("../escape")]
    [InlineData("a/../b")]
    [InlineData("a/./b")]
    [InlineData("a//b")]
    [InlineData("bad\0key")]
    public void ObjectKeyValidatorRejectsUnsafeKeys(string invalidKey)
    {
        var act = () => StorageObjectKeyValidator.ValidateAndNormalize("store-a", invalidKey);
        var ex = act.Should().Throw<StorageException>().Which;
        ex.Error.Should().Be(StorageError.InvalidObjectKey);
        ex.StoreName.Should().Be("store-a");
    }

    [Fact]
    public void StoreResolverResolvesStoresCaseInsensitivelyAndCapabilities()
    {
        var storeA = new InMemoryStorageStore("Primary");
        var services = new ServiceCollection();
        services.AddStorageStore(storeA);
        using var sp = services.BuildServiceProvider();

        var resolver = sp.GetRequiredService<IStorageStoreResolver>();
        resolver.StoreNames.Should().Contain("Primary");
        resolver.Resolve("primary").Should().BeSameAs(storeA);
        resolver.ResolveRead("PRIMARY").Should().BeSameAs(storeA);
        resolver.ResolveWrite("Primary").Should().BeSameAs(storeA);
        resolver.TryResolveCapability<IObjectTagStorage>("Primary").Should().BeNull();

        var missingAct = () => resolver.Resolve("missing");
        missingAct.Should().Throw<StorageStoreNotFoundException>();
    }

    [Fact]
    public async Task CompositeWriteAndReadRoundTripWithFailoverAndRollbackAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var primaryStore = new InMemoryStorageStore("primary");
        var secondaryStore = new InMemoryStorageStore("secondary");

        var compositeWrite = new CompositeWriteStorage(
            [
                new WriteStorageTarget("primary", primaryStore, IsPrimary: true),
                new WriteStorageTarget("secondary", secondaryStore),
            ],
            new CompositeWriteStorageOptions
            {
                ExecutionMode = StorageExecutionMode.Parallel,
                WritePolicy = StorageWritePolicy.AllMustSucceed,
            });

        var payload = Encoding.UTF8.GetBytes("hello composite storage world");
        await using var source = new MemoryStream(payload);
        var receipt = await compositeWrite.WriteAsync(
            new StorageWriteRequest("docs/sample.txt", "text/plain", payload.Length),
            source,
            ct);

        receipt.Targets.Should().HaveCount(2);
        receipt.GetTargetReceipt("primary").Should().NotBeNull();
        receipt.GetTargetReceipt("secondary").Should().NotBeNull();

        await primaryStore.DeleteAsync(receipt.GetTargetReceipt("primary")!, ct);

        var failovers = new List<string>();
        var compositeRead = new CompositeReadStorage(
            [
                new ReadStorageTarget("primary", primaryStore),
                new ReadStorageTarget("secondary", secondaryStore),
            ],
            new CompositeReadStorageOptions
            {
                OnFailover = f => failovers.Add(f.TargetName),
            });

        await using var readResult = await compositeRead.OpenReadAsync(
            receipt,
            range: new StorageByteRange(6, 14),
            cancellationToken: ct);
        readResult.TargetName.Should().Be("secondary");
        readResult.IsPartial.Should().BeTrue();
        failovers.Should().ContainSingle().Which.Should().Be("primary");

        using var reader = new StreamReader(readResult.Content, Encoding.UTF8);
        var slice = await reader.ReadToEndAsync(ct);
        slice.Should().Be("composite");
    }

    [Fact]
    public async Task CompositeWriteRollsBackConfirmedTargetsWhenSecondFailsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var primaryStore = new InMemoryStorageStore("primary");
        var failingStore = new InMemoryStorageStore("secondary", failWrites: true);

        var compositeWrite = new CompositeWriteStorage(
            [
                new WriteStorageTarget("primary", primaryStore, IsPrimary: true),
                new WriteStorageTarget("secondary", failingStore),
            ],
            new CompositeWriteStorageOptions
            {
                ExecutionMode = StorageExecutionMode.Sequential,
                WritePolicy = StorageWritePolicy.AllMustSucceed,
            });

        var payload = "rollback-me"u8.ToArray();
        await using var source = new MemoryStream(payload);
        var act = async () => await compositeWrite.WriteAsync(
            new StorageWriteRequest("docs/rollback.txt", "text/plain", payload.Length),
            source,
            ct);

        await act.Should().ThrowAsync<StorageException>();
        primaryStore.Count.Should().Be(0);
    }

    [Fact]
    public async Task RangeHelperParsesPartialHttpResponseAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent("comp"u8.ToArray()),
        };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 3, 10);
        response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");

        await using var result = await StorageRangeHelper.FromHttpResponseAsync(
            response,
            new StorageByteRange(0, 3),
            supportsRange: true,
            "http-store",
            "obj",
            ct);

        result.IsPartial.Should().BeTrue();
        result.ContentRange.Should().Be(new StorageContentRange(0, 3, 10));
        result.Version.Should().Be("\"v1\"");
    }

    private sealed class InMemoryStorageStore(
        string storeName,
        bool failWrites = false) : IReadStorage,
        IWriteStorage
    {
        private readonly Dictionary<string, (byte[] Data, string ContentType, string Version)> _objects =
            [with(StringComparer.Ordinal)];

        public string StoreName { get; } = storeName;

        public string ProviderName => "InMemory";

        public int Count => _objects.Count;

        public Task<StorageObjectMetadata> GetMetadataAsync(
            string objectKey,
            CancellationToken cancellationToken = default)
        {
            var key = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, objectKey);
            if (!_objects.TryGetValue(key, out var entry))
            {
                throw new StorageException(StorageError.NotFound, "Not found.", StoreName, key);
            }

            return Task.FromResult(
                new StorageObjectMetadata(StoreName, key, entry.Data.Length, entry.ContentType, entry.Version));
        }

        public Task<StorageReadResult> OpenReadAsync(
            StorageReadRequest request,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            request.Validate();
            var key = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, request.ObjectKey);
            if (!_objects.TryGetValue(key, out var entry))
            {
                throw new StorageException(StorageError.NotFound, "Not found.", StoreName, key);
            }

            if (request.IfMatch is not null
                && !string.Equals(request.IfMatch, entry.Version, StringComparison.Ordinal))
            {
                throw new StorageException(StorageError.PreconditionFailed, "Mismatch.", StoreName, key);
            }

            if (request.Range is { } range)
            {
                var contentRange = StorageRangeHelper.ResolveRange(entry.Data.Length, range, StoreName, key);
#pragma warning disable IDISP001, IDISP004 // Ownership transfers to StorageReadResult.
                var slice = new MemoryStream(
                    entry.Data,
                    (int)contentRange.From,
                    (int)contentRange.Length,
                    writable: false);
                return Task.FromResult(
                    new StorageReadResult(
                        slice,
                        length: contentRange.Length,
                        contentType: entry.ContentType,
                        version: entry.Version,
                        contentRange: contentRange,
                        supportsRange: true));
            }

            return Task.FromResult(
                new StorageReadResult(
                    new MemoryStream(entry.Data, writable: false),
                    length: entry.Data.Length,
                    contentType: entry.ContentType,
                    version: entry.Version,
                    supportsRange: true));
#pragma warning restore IDISP001, IDISP004
        }

        public async Task<StorageWriteReceipt> WriteAsync(
            StorageWriteRequest request,
            Stream source,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            request.Validate();
            var key = StorageObjectKeyValidator.ValidateAndNormalize(StoreName, request.ObjectKey);
            if (failWrites)
            {
                throw new StorageException(StorageError.Unavailable, "Simulated write failure.", StoreName, key);
            }

            await using var ms = new MemoryStream();
            await source.CopyToAsync(ms, cancellationToken);
            var version = $"\"v-{ms.Length}\"";
            _objects[key] = (ms.ToArray(), request.ContentType, version);
            return new StorageWriteReceipt(key, version);
        }

        public Task DeleteAsync(
            StorageWriteReceipt receipt,
            CancellationToken cancellationToken = default)
        {
            _objects.Remove(receipt.Id);
            return Task.CompletedTask;
        }
    }
}
