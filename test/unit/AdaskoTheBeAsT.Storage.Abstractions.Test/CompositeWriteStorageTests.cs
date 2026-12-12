using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Abstractions.Test;

public sealed class CompositeWriteStorageTests
{
    [Fact]
    public void ConstructorRejectsInvalidTargetsAndOptions()
    {
        var store = new StubWriteStore("s1");

        var nullTargets = () => new CompositeWriteStorage(null!);
        nullTargets.Should().Throw<ArgumentNullException>();

        var emptyTargets = () => new CompositeWriteStorage([]);
        emptyTargets.Should().Throw<ArgumentException>();

        var nullEntry = () => new CompositeWriteStorage([null!]);
        nullEntry.Should().Throw<ArgumentException>();

        var dupNames = () => new CompositeWriteStorage(
        [
            new WriteStorageTarget("dup", store),
            new WriteStorageTarget("dup", store),
        ]);
        dupNames.Should().Throw<ArgumentException>();

        var multiplePrimary = () => new CompositeWriteStorage(
        [
            new WriteStorageTarget("a", store, IsPrimary: true),
            new WriteStorageTarget("b", store, IsPrimary: true),
        ]);
        multiplePrimary.Should().Throw<ArgumentException>();

        var badMode = () => new CompositeWriteStorage(
            [new WriteStorageTarget("a", store)],
            new CompositeWriteStorageOptions
            {
                ExecutionMode = (StorageExecutionMode)999,
            });
        badMode.Should().Throw<ArgumentOutOfRangeException>();

        var badPolicy = () => new CompositeWriteStorage(
            [new WriteStorageTarget("a", store)],
            new CompositeWriteStorageOptions
            {
                WritePolicy = (StorageWritePolicy)999,
            });
        badPolicy.Should().Throw<ArgumentOutOfRangeException>();

        var badTimeout = () => new CompositeWriteStorage(
            [new WriteStorageTarget("a", store)],
            new CompositeWriteStorageOptions
            {
                RollbackTimeout = TimeSpan.Zero,
            });
        badTimeout.Should().Throw<ArgumentOutOfRangeException>();

        var badQuorumLow = () => new CompositeWriteStorage(
            [new WriteStorageTarget("a", store), new WriteStorageTarget("b", store)],
            new CompositeWriteStorageOptions
            {
                WritePolicy = StorageWritePolicy.Quorum,
                MinimumSucceededTargets = 0,
            });
        badQuorumLow.Should().Throw<ArgumentOutOfRangeException>();

        var badQuorumHigh = () => new CompositeWriteStorage(
            [new WriteStorageTarget("a", store), new WriteStorageTarget("b", store)],
            new CompositeWriteStorageOptions
            {
                WritePolicy = StorageWritePolicy.Quorum,
                MinimumSucceededTargets = 3,
            });
        badQuorumHigh.Should().Throw<ArgumentOutOfRangeException>();

        var badMinNonQuorum = () => new CompositeWriteStorage(
            [new WriteStorageTarget("a", store)],
            new CompositeWriteStorageOptions
            {
                WritePolicy = StorageWritePolicy.AllMustSucceed,
                MinimumSucceededTargets = 2,
            });
        badMinNonQuorum.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task SingleTargetWriteReportsProgressAndHandlesFailureAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new StubWriteStore("only");
        var composite = new CompositeWriteStorage([new WriteStorageTarget("only", store)]);
        composite.ProviderName.Should().Be("Composite");
        composite.Targets.Should().ContainSingle();
        composite.PrimaryTargetName.Should().Be("only");
        composite.ExecutionMode.Should().Be(StorageExecutionMode.Sequential);
        composite.WritePolicy.Should().Be(StorageWritePolicy.AllMustSucceed);
        composite.RequiredSuccessCount.Should().Be(1);

        var payload = "single-target-payload"u8.ToArray();
        var aggValues = new ConcurrentQueue<long>();
        var targetUpdates = new ConcurrentQueue<StorageTargetProgressUpdate>();

        await using (var source = new MemoryStream(payload))
        {
            var receipt = await composite.WriteAsync(
                new StorageWriteRequest("k1.txt", "text/plain", payload.Length),
                source,
                new SyncProgress<long>(v => aggValues.Enqueue(v)),
                new SyncProgress<StorageTargetProgressUpdate>(u => targetUpdates.Enqueue(u)),
                ct);

            receipt.Id.Should().Be("k1.txt");
            receipt.Targets.Should().ContainSingle(t => t.TargetName == "only" && t.Succeeded);
        }

        aggValues.Should().Contain(payload.Length);
        targetUpdates.Should().Contain(u => u.TargetName == "only" && u.Status == StorageTargetStatus.InProgress);
        targetUpdates.Should().Contain(u => u.TargetName == "only" && u.Status == StorageTargetStatus.Completed);

        // Dual progress overload with null/null and aggregated-only
        await using (var source2 = new MemoryStream(payload))
        {
            var r2 = await composite.WriteAsync(
                new StorageWriteRequest("k2.txt", "text/plain", payload.Length),
                source2,
                aggregatedProgress: null,
                targetProgress: null,
                ct);
            r2.Id.Should().Be("k2.txt");
        }

        await using (var source3 = new MemoryStream(payload))
        {
            var directAgg = new List<long>();
            var r3 = await composite.WriteAsync(
                new StorageWriteRequest("k3.txt", "text/plain", payload.Length),
                source3,
                new SyncProgress<long>(v => directAgg.Add(v)),
                ct);
            r3.Id.Should().Be("k3.txt");
            directAgg.Should().Contain(payload.Length);
        }

        // Single target failure reports Failed target update
        var failing = new StubWriteStore("bad", failWrite: true);
        var failComposite = new CompositeWriteStorage([new WriteStorageTarget("bad", failing)]);
        var failUpdates = new List<StorageTargetProgressUpdate>();
        await using var source4 = new MemoryStream(payload);
        var failAct = async () => await failComposite.WriteAsync(
            new StorageWriteRequest("k4.txt", "text/plain", payload.Length),
            source4,
            aggregatedProgress: null,
            new SyncProgress<StorageTargetProgressUpdate>(u => failUpdates.Add(u)),
            ct);
        await failAct.Should().ThrowAsync<StorageException>();
        failUpdates.Should().Contain(u => u.TargetName == "bad" && u.Status == StorageTargetStatus.Failed);
    }

    [Fact]
    public async Task WriteRejectsNullProgressAndNonSeekableMultiTargetStreamAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var storeOne = new StubWriteStore("s1");
        var storeTwo = new StubWriteStore("s2");
        var composite = new CompositeWriteStorage(
        [
            new WriteStorageTarget("s1", storeOne),
            new WriteStorageTarget("s2", storeTwo),
        ]);

        await using var seekable = new MemoryStream("abc"u8.ToArray());
        var nullProgAct = async () => await composite.WriteAsync(
            new StorageWriteRequest("k", "text/plain", 3),
            seekable,
            progress: null!,
            ct);
        await nullProgAct.Should().ThrowAsync<ArgumentNullException>();

        await using var nonSeekable = new NonSeekableMemoryStream("abc"u8.ToArray());
        var nonSeekAct = async () => await composite.WriteAsync(
            new StorageWriteRequest("k", "text/plain", 3),
            nonSeekable,
            ct);
        await nonSeekAct.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task SequentialPrimaryRequiredOrdersPrimaryFirstAndToleratesSecondaryFailureAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var order = new List<string>();
        var secondary = new StubWriteStore("sec", failWrite: true, onWrite: () => order.Add("sec"));
        var primary = new StubWriteStore("pri", onWrite: () => order.Add("pri"));
        var failures = new List<StorageTargetWriteFailure>();

        var composite = new CompositeWriteStorage(
            [
                new WriteStorageTarget("sec", secondary),
                new WriteStorageTarget("pri", primary, IsPrimary: true),
            ],
            new CompositeWriteStorageOptions
            {
                ExecutionMode = StorageExecutionMode.Sequential,
                WritePolicy = StorageWritePolicy.PrimaryRequired,
                OnTargetFailure = f =>
                {
                    failures.Add(f);
                    throw new InvalidOperationException("telemetry boom should be swallowed");
                },
            });

        var payload = "hello-primary"u8.ToArray();
        await using var source = new MemoryStream(payload);
        var updates = new List<StorageTargetProgressUpdate>();
        var receipt = await composite.WriteAsync(
            new StorageWriteRequest("doc.txt", "text/plain", payload.Length),
            source,
            new SyncProgress<long>(_ => { }),
            new SyncProgress<StorageTargetProgressUpdate>(u => updates.Add(u)),
            ct);

        order.Should().Equal("pri", "sec");
        receipt.Id.Should().Be("doc.txt");
        receipt.GetTargetReceipt("pri").Should().NotBeNull();
        receipt.GetTargetReceipt("sec").Should().BeNull();
        failures.Should().ContainSingle(f => f.TargetName == "sec");
        updates.Should().Contain(u => u.TargetName == "sec" && u.Status == StorageTargetStatus.Failed);
    }

    [Fact]
    public async Task SequentialQuorumSucceedsAtThresholdAndStopsEarlyWhenImpossibleAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var storeOne = new StubWriteStore("s1");
        var storeTwo = new StubWriteStore("s2", failWrite: true);
        var storeThree = new StubWriteStore("s3");

        var quorumSuccess = new CompositeWriteStorage(
            [
                new WriteStorageTarget("s1", storeOne),
                new WriteStorageTarget("s2", storeTwo),
                new WriteStorageTarget("s3", storeThree),
            ],
            new CompositeWriteStorageOptions
            {
                ExecutionMode = StorageExecutionMode.Sequential,
                WritePolicy = StorageWritePolicy.Quorum,
            });
        quorumSuccess.RequiredSuccessCount.Should().Be(2);

        var payload = "quorum-bytes"u8.ToArray();
        await using (var source = new MemoryStream(payload))
        {
            var receipt = await quorumSuccess.WriteAsync(
                new StorageWriteRequest("q1.bin", "application/octet-stream", payload.Length),
                source,
                ct);
            receipt.GetTargetReceipt("s1").Should().NotBeNull();
            receipt.GetTargetReceipt("s2").Should().BeNull();
            receipt.GetTargetReceipt("s3").Should().NotBeNull();
        }

        // Now quorum impossible: f1 fails, f2 fails -> f3 never called and AggregateException thrown
        var failOne = new StubWriteStore("f1", failWrite: true);
        var failTwo = new StubWriteStore("f2", failWrite: true);
        var failThree = new StubWriteStore("f3");
        var quorumFail = new CompositeWriteStorage(
            [
                new WriteStorageTarget("f1", failOne),
                new WriteStorageTarget("f2", failTwo),
                new WriteStorageTarget("f3", failThree),
            ],
            new CompositeWriteStorageOptions
            {
                ExecutionMode = StorageExecutionMode.Sequential,
                WritePolicy = StorageWritePolicy.Quorum,
            });

        await using var source2 = new MemoryStream(payload);
        var failAct = async () => await quorumFail.WriteAsync(
            new StorageWriteRequest("q2.bin", "application/octet-stream", payload.Length),
            source2,
            ct);
        await failAct.Should().ThrowAsync<AggregateException>();
        failThree.StoredCount.Should().Be(0);
    }

    [Fact]
    public async Task ParallelPoliciesHandleSuccessCancellationAndRollbackErrorsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var payload = "parallel-data-123456"u8.ToArray();

        // Parallel PrimaryRequired: primary succeeds, secondary fails -> overall succeeds
        var priOk = new StubWriteStore("pri");
        var secFail = new StubWriteStore("sec", failWrite: true);
        var parPrimary = new CompositeWriteStorage(
            [
                new WriteStorageTarget("pri", priOk, IsPrimary: true),
                new WriteStorageTarget("sec", secFail),
            ],
            new CompositeWriteStorageOptions
            {
                ExecutionMode = StorageExecutionMode.Parallel,
                WritePolicy = StorageWritePolicy.PrimaryRequired,
            });

        await using (var source = new MemoryStream(payload))
        {
            var updates = new ConcurrentQueue<StorageTargetProgressUpdate>();
            var receipt = await parPrimary.WriteAsync(
                new StorageWriteRequest("p1.txt", "text/plain", payload.Length),
                source,
                new SyncProgress<long>(_ => { }),
                new SyncProgress<StorageTargetProgressUpdate>(u => updates.Enqueue(u)),
                ct);
            receipt.GetTargetReceipt("pri").Should().NotBeNull();
            receipt.GetTargetReceipt("sec").Should().BeNull();
        }

        // Parallel PrimaryRequired: primary fails -> secondary rolled back, primary exception rethrown
        var priFail = new StubWriteStore("pri", failWrite: true);
        var secOk = new StubWriteStore("sec");
        var parPriFail = new CompositeWriteStorage(
            [
                new WriteStorageTarget("pri", priFail, IsPrimary: true),
                new WriteStorageTarget("sec", secOk),
            ],
            new CompositeWriteStorageOptions
            {
                ExecutionMode = StorageExecutionMode.Parallel,
                WritePolicy = StorageWritePolicy.PrimaryRequired,
            });

        await using (var source2 = new MemoryStream(payload))
        {
            var act = async () => await parPriFail.WriteAsync(
                new StorageWriteRequest("p2.txt", "text/plain", payload.Length),
                source2,
                ct);
            await act.Should().ThrowAsync<StorageException>();
            secOk.StoredCount.Should().Be(0);
        }

        // Parallel Quorum failure with rollback failure -> AggregateException
        var q1Written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var quorumOne = new StubWriteStore("q1", failDelete: true, onWriteSucceeded: () => q1Written.TrySetResult());
        var quorumTwo = new StubWriteStore("q2", failWrite: true, waitBeforeWrite: q1Written.Task);
        var quorumThree = new StubWriteStore("q3", failWrite: true, waitBeforeWrite: q1Written.Task);
        var parQuorumRollbackFail = new CompositeWriteStorage(
            [
                new WriteStorageTarget("q1", quorumOne),
                new WriteStorageTarget("q2", quorumTwo),
                new WriteStorageTarget("q3", quorumThree),
            ],
            new CompositeWriteStorageOptions
            {
                ExecutionMode = StorageExecutionMode.Parallel,
                WritePolicy = StorageWritePolicy.Quorum,
                MinimumSucceededTargets = 2,
            });

        await using var source3 = new MemoryStream(payload);
        var rollbackAct = async () => await parQuorumRollbackFail.WriteAsync(
            new StorageWriteRequest("p3.txt", "text/plain", payload.Length),
            source3,
            ct);
        var ex = await rollbackAct.Should().ThrowAsync<AggregateException>();
        ex.Which.Message.Should().Contain("rollback");
    }

    [Fact]
    public async Task DeleteCoversSequentialParallelPlainReceiptEmptyWorkAndErrorsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var storeOne = new StubWriteStore("s1");
        var storeTwo = new StubWriteStore("s2");

        var seqComposite = new CompositeWriteStorage(
            [new WriteStorageTarget("s1", storeOne), new WriteStorageTarget("s2", storeTwo)],
            new CompositeWriteStorageOptions
            {
                ExecutionMode = StorageExecutionMode.Sequential,
            });

        // Delete with plain receipt (no Targets)
        await seqComposite.DeleteAsync(new StorageWriteReceipt("plain"), ct);
        storeOne.DeleteCount.Should().Be(1);
        storeTwo.DeleteCount.Should().Be(1);

        // Delete when Targets has only failed/unknown entries -> no-op
        var emptyWorkReceipt = new StorageWriteReceipt("none")
        {
            Targets =
            [
                new StorageTargetWriteReceipt("s1", Succeeded: false, Receipt: null, Error: "failed"),
                new StorageTargetWriteReceipt("unknown", Succeeded: true, Receipt: new StorageWriteReceipt("x")),
            ],
        };
        await seqComposite.DeleteAsync(emptyWorkReceipt, ct);
        storeOne.DeleteCount.Should().Be(1);

        // Sequential delete failure throws AggregateException
        var failDel1 = new StubWriteStore("d1", failDelete: true);
        var okDel2 = new StubWriteStore("d2");
        var seqFail = new CompositeWriteStorage(
            [new WriteStorageTarget("d1", failDel1), new WriteStorageTarget("d2", okDel2)],
            new CompositeWriteStorageOptions
            {
                ExecutionMode = StorageExecutionMode.Sequential,
            });
        var seqFailAct = async () => await seqFail.DeleteAsync(new StorageWriteReceipt("obj"), ct);
        await seqFailAct.Should().ThrowAsync<AggregateException>();
        okDel2.DeleteCount.Should().Be(1);

        // Parallel delete success and failure
        var parOk1 = new StubWriteStore("p1");
        var parOk2 = new StubWriteStore("p2");
        var parComposite = new CompositeWriteStorage(
            [new WriteStorageTarget("p1", parOk1), new WriteStorageTarget("p2", parOk2)],
            new CompositeWriteStorageOptions
            {
                ExecutionMode = StorageExecutionMode.Parallel,
            });
        var parReceipt = new StorageWriteReceipt("obj")
        {
            Targets =
            [
                new StorageTargetWriteReceipt("p1", Succeeded: true, Receipt: new StorageWriteReceipt("obj-1")),
                new StorageTargetWriteReceipt("p2", Succeeded: true, Receipt: new StorageWriteReceipt("obj-2")),
            ],
        };
        await parComposite.DeleteAsync(parReceipt, ct);
        parOk1.DeleteCount.Should().Be(1);
        parOk2.DeleteCount.Should().Be(1);

        var parFail1 = new StubWriteStore("pf1", failDelete: true);
        var parFail2 = new StubWriteStore("pf2");
        var parFailComposite = new CompositeWriteStorage(
            [new WriteStorageTarget("pf1", parFail1), new WriteStorageTarget("pf2", parFail2)],
            new CompositeWriteStorageOptions
            {
                ExecutionMode = StorageExecutionMode.Parallel,
            });
        var parFailAct = async () => await parFailComposite.DeleteAsync(new StorageWriteReceipt("obj"), ct);
        await parFailAct.Should().ThrowAsync<AggregateException>();
        parFail2.DeleteCount.Should().Be(1);
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport?.Invoke(value);
    }

    private sealed class NonSeekableMemoryStream(byte[] data) : NonSeekableReadStream
    {
        private int _offset;

        public override int Read(
            byte[] buffer,
            int offset,
            int count)
        {
            var remaining = data.Length - _offset;
            if (remaining <= 0)
            {
                return 0;
            }

            var toCopy = Math.Min(remaining, count);
            Buffer.BlockCopy(data, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return toCopy;
        }
    }

    private sealed class StubWriteStore(
        string storeName,
        bool failWrite = false,
        bool failDelete = false,
        Action? onWrite = null,
        Action? onWriteSucceeded = null,
        Task? waitBeforeWrite = null) : IWriteStorage
    {
        private readonly ConcurrentDictionary<string, byte[]> _objects = [with(StringComparer.Ordinal)];
        private int _deleteCount;

        public string StoreName { get; } = storeName;

        public string ProviderName => "Stub";

        public int StoredCount => _objects.Count;

        public int DeleteCount => Volatile.Read(ref _deleteCount);

        public Task<StorageWriteReceipt> WriteAsync(
            StorageWriteRequest request,
            Stream source,
            CancellationToken cancellationToken = default) =>
            WriteInternalAsync(request, source, progress: null, cancellationToken);

        public Task<StorageWriteReceipt> WriteAsync(
            StorageWriteRequest request,
            Stream source,
            IProgress<long> progress,
            CancellationToken cancellationToken = default) =>
            WriteInternalAsync(request, source, progress, cancellationToken);

        public Task DeleteAsync(
            StorageWriteReceipt receipt,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _deleteCount);
            if (failDelete)
            {
                throw new StorageException(StorageError.IoFailure, "Delete failed.", StoreName, receipt.Id);
            }

            _objects.TryRemove(receipt.Id, out _);
            return Task.CompletedTask;
        }

        private async Task<StorageWriteReceipt> WriteInternalAsync(
            StorageWriteRequest request,
            Stream source,
            IProgress<long>? progress,
            CancellationToken cancellationToken)
        {
            if (waitBeforeWrite is not null)
            {
                await waitBeforeWrite.WaitAsync(cancellationToken);
            }

            onWrite?.Invoke();
            if (failWrite)
            {
                throw new StorageException(StorageError.Unavailable, "Write failed.", StoreName, request.ObjectKey);
            }

            await using var ms = new MemoryStream();
            await source.CopyToAsync(ms, cancellationToken);
            progress?.Report(ms.Length / 2);
            progress?.Report(ms.Length / 2); // Duplicate progress tests non-increasing guard
            progress?.Report(ms.Length);
            _objects[request.ObjectKey] = ms.ToArray();
            onWriteSucceeded?.Invoke();
            return new StorageWriteReceipt(request.ObjectKey, $"v-{StoreName}");
        }
    }
}
