using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Abstractions.Test;

public sealed class CompositeReadStorageTests
{
    [Fact]
    public void ConstructorRejectsInvalidTargetsAndOptions()
    {
        var store = new StubReadStore("r1");

        var nullTargets = () => new CompositeReadStorage(null!);
        nullTargets.Should().Throw<ArgumentNullException>();

        var emptyTargets = () => new CompositeReadStorage([]);
        emptyTargets.Should().Throw<ArgumentException>();

        var nullEntry = () => new CompositeReadStorage([null!]);
        nullEntry.Should().Throw<ArgumentException>();

        var dupNames = () => new CompositeReadStorage(
        [
            new ReadStorageTarget("dup", store),
            new ReadStorageTarget("dup", store),
        ]);
        dupNames.Should().Throw<ArgumentException>();

        var badFailover = () => new CompositeReadStorage(
            [new ReadStorageTarget("r1", store)],
            new CompositeReadStorageOptions
            {
                FailoverErrors = new HashSet<StorageError>
                {
                    (StorageError)999,
                },
            });
        badFailover.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task GetMetadataFailsOverSwallowsCallbackErrorAndAggregatesFailuresAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var primaryStore = new StubReadStore("primary", metaError: StorageError.NotFound);
        var secondaryStore = new StubReadStore("secondary", payload: "ok"u8.ToArray());
        var events = new List<StorageTargetReadFailover>();

        var composite = new CompositeReadStorage(
            [
                new ReadStorageTarget("primary", primaryStore),
                new ReadStorageTarget("secondary", secondaryStore),
            ],
            new CompositeReadStorageOptions
            {
                OnFailover = f =>
                {
                    events.Add(f);
                    throw new InvalidOperationException("telemetry error ignored");
                },
            });

        composite.ProviderName.Should().Be("Composite");
        composite.Targets.Should().HaveCount(2);

        var meta = await composite.GetMetadataAsync("file.bin", ct);
        meta.StoreName.Should().Be("secondary");
        meta.Length.Should().Be(2);
        events.Should().ContainSingle(e => e.TargetName == "primary");

        // All NotFound -> aggregated NotFound
        var allNotFound = new CompositeReadStorage(
        [
            new ReadStorageTarget("a", new StubReadStore("a", metaError: StorageError.NotFound)),
            new ReadStorageTarget("b", new StubReadStore("b", metaError: StorageError.NotFound)),
        ]);
        var notFoundAct = async () => await allNotFound.GetMetadataAsync("missing", ct);
        var nfEx = await notFoundAct.Should().ThrowAsync<StorageException>();
        nfEx.Which.Error.Should().Be(StorageError.NotFound);
        nfEx.Which.InnerException.Should().BeOfType<AggregateException>();

        // Mixed failures -> aggregated Unavailable
        var mixed = new CompositeReadStorage(
        [
            new ReadStorageTarget("a", new StubReadStore("a", metaError: StorageError.NotFound)),
            new ReadStorageTarget("b", new StubReadStore("b", metaError: StorageError.Unavailable)),
        ]);
        var mixedAct = async () => await mixed.GetMetadataAsync("missing", ct);
        var mixEx = await mixedAct.Should().ThrowAsync<StorageException>();
        mixEx.Which.Error.Should().Be(StorageError.Unavailable);

        // Single target failure rethrown directly
        var single = new CompositeReadStorage(
        [
            new ReadStorageTarget("a", new StubReadStore("a", metaError: StorageError.NotFound)),
        ]);
        var singleAct = async () => await single.GetMetadataAsync("missing", ct);
        var sEx = await singleAct.Should().ThrowAsync<StorageException>();
        sEx.Which.InnerException.Should().BeNull();
    }

    [Fact]
    public async Task OpenReadRespectsTargetReceiptsVersionMatchingAndUnexpectedExceptionPolicyAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var primaryStore = new StubReadStore("primary", unexpectedException: new IOException("disk hiccup"));
        var secondaryStore = new StubReadStore("secondary", payload: "from-secondary"u8.ToArray(), version: "\"v2\"");

        // FailoverOnUnexpectedException = true fails over on IOException
        var failoverOnIo = new CompositeReadStorage(
            [
                new ReadStorageTarget("primary", primaryStore),
                new ReadStorageTarget("secondary", secondaryStore),
            ],
            new CompositeReadStorageOptions
            {
                FailoverOnUnexpectedException = true,
            });

        await using (var result = await failoverOnIo.OpenReadAsync(new StorageReadRequest("k1"), ct))
        {
            result.TargetName.Should().Be("secondary");
        }

        // FailoverOnUnexpectedException = false rethrows IOException directly
        var noFailoverOnIo = new CompositeReadStorage(
            [
                new ReadStorageTarget("primary", primaryStore),
                new ReadStorageTarget("secondary", secondaryStore),
            ],
            new CompositeReadStorageOptions
            {
                FailoverOnUnexpectedException = false,
            });
        var ioAct = async () => await noFailoverOnIo.OpenReadAsync(new StorageReadRequest("k1"), ct);
        await ioAct.Should().ThrowAsync<IOException>();

        // Targets list where primary failed (skipped), secondary has matching version
        var matchRequest = new StorageReadRequest("fallback-key")
        {
            MatchTargetVersion = true,
            Targets =
            [
                new StorageTargetWriteReceipt("primary", Succeeded: false, Receipt: null, Error: "failed"),
                new StorageTargetWriteReceipt(
                    "secondary",
                    Succeeded: true,
                    Receipt: new StorageWriteReceipt("sec-key", "\"v2\"")),
            ],
        };
        await using (var result = await failoverOnIo.OpenReadAsync(matchRequest, ct))
        {
            result.TargetName.Should().Be("secondary");
            secondaryStore.LastObjectKey.Should().Be("sec-key");
            secondaryStore.LastIfMatch.Should().Be("\"v2\"");
        }

        // All targets skipped because none succeeded -> NotFound
        var allSkippedRequest = new StorageReadRequest("none")
        {
            Targets =
            [
                new StorageTargetWriteReceipt("primary", Succeeded: false, Receipt: null, Error: "err"),
                new StorageTargetWriteReceipt("secondary", Succeeded: false, Receipt: null, Error: "err"),
            ],
        };
        var noneAct = async () => await failoverOnIo.OpenReadAsync(allSkippedRequest, ct);
        var noneEx = await noneAct.Should().ThrowAsync<StorageException>();
        noneEx.Which.Error.Should().Be(StorageError.NotFound);

        // Cancellation is propagated immediately
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var cancelAct = async () => await failoverOnIo.GetMetadataAsync("k", cts.Token);
        await cancelAct.Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class StubReadStore(
        string storeName,
        byte[]? payload = null,
        string? version = null,
        StorageError? metaError = null,
        Exception? unexpectedException = null) : IReadStorage
    {
        public string StoreName { get; } = storeName;

        public string ProviderName => "Stub";

        public string? LastObjectKey { get; private set; }

        public string? LastIfMatch { get; private set; }

        public Task<StorageObjectMetadata> GetMetadataAsync(
            string objectKey,
            CancellationToken cancellationToken = default)
        {
            if (unexpectedException is not null)
            {
                throw unexpectedException;
            }

            if (metaError.HasValue)
            {
                throw new StorageException(metaError.Value, "Simulated error.", StoreName, objectKey);
            }

            return Task.FromResult(
                new StorageObjectMetadata(StoreName, objectKey, payload?.Length ?? 0, Version: version));
        }

        public Task<StorageReadResult> OpenReadAsync(
            StorageReadRequest request,
            CancellationToken cancellationToken = default)
        {
            LastObjectKey = request.ObjectKey;
            LastIfMatch = request.IfMatch;
            if (unexpectedException is not null)
            {
                throw unexpectedException;
            }

            if (metaError.HasValue)
            {
                throw new StorageException(metaError.Value, "Simulated error.", StoreName, request.ObjectKey);
            }

            var bytes = payload ?? [];
#pragma warning disable IDISP001, IDISP004 // Ownership transfers to StorageReadResult.
            return Task.FromResult(
                new StorageReadResult(new MemoryStream(bytes, writable: false), bytes.Length, version: version));
#pragma warning restore IDISP001, IDISP004
        }
    }
}
