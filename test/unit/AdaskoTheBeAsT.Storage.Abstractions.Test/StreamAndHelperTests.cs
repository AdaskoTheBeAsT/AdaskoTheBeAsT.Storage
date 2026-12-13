using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AdaskoTheBeAsT.Storage.Abstractions.Test;

public sealed class StreamAndHelperTests
{
    [Fact]
    [SuppressMessage(
        "Security",
        "SCS0018:Potential Path Traversal vulnerability",
        Justification = "Test uses an isolated generated temp file path.")]
    [SuppressMessage(
        "Puma.Security.Rules",
        "SEC0112:Unvalidated file paths are passed to a FileStream API",
        Justification = "Test uses an isolated generated temp file path.")]
    [SuppressMessage(
        "Puma.Security.Rules",
        "SEC0116:Unvalidated file paths are passed to a file delete API",
        Justification = "Test uses an isolated generated temp file path.")]
    public async Task ConcurrentStreamViewsCoversFileStreamMemoryStreamAndCustomSeekableStreamAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var payload = Enumerable.Range(0, 256).Select(static i => (byte)i).ToArray();

        // Validation guards
        var nullAct = () => ConcurrentStreamViews.Create(null!, 2);
        nullAct.Should().Throw<ArgumentNullException>();

        await using (var msGuard = new MemoryStream(payload))
        {
            var zeroCount = () => ConcurrentStreamViews.Create(msGuard, 0);
            zeroCount.Should().Throw<ArgumentOutOfRangeException>();

            msGuard.Position = payload.Length + 1;
            var pastEnd = () => ConcurrentStreamViews.Create(msGuard, 2);
            pastEnd.Should().Throw<ArgumentException>();
        }

        await using (var nonSeekInner = new MemoryStream(payload))
        await using (var nonSeek = new NonSeekableWrapper(nonSeekInner))
        {
            var nonSeekAct = () => ConcurrentStreamViews.Create(nonSeek, 2);
            nonSeekAct.Should().Throw<ArgumentException>();
        }

        // 1) FileStream -> RandomAccessReadOnlyStream
        var tempPath = Path.Combine(Path.GetTempPath(), $"storage-views-{Guid.NewGuid():N}.bin");
        try
        {
            await File.WriteAllBytesAsync(tempPath, payload, ct);
            await using (var fs = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                fs.Position = 16;
                using var views = ConcurrentStreamViews.Create(fs, 2);
                ExerciseViewStreamSync(views.Views[0], payload[16..]);
                await ExerciseViewStreamAsync(views.Views[1], payload[16..], ct);
                DisposeTwice(views);
            }

            // Dispose when underlying stream is already disposed hits ObjectDisposedException catch
            await using (var disposedFs = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                using var viewsOnDisposed = ConcurrentStreamViews.Create(disposedFs, 1);
                await disposedFs.DisposeAsync();
                viewsOnDisposed.Views.Should().ContainSingle();
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }

        // 2) MemoryStream fast path
        await using (var memStream = new MemoryStream(payload))
        {
            memStream.Position = 10;
            using var memViews = ConcurrentStreamViews.Create(memStream, 2);
            var buf = new byte[payload.Length - 10];
            await memViews.Views[0].ReadExactlyAsync(buf, ct);
            buf.Should().Equal(payload[10..]);
        }

        // 3) Custom seekable stream -> SynchronizedSeekableReadOnlyStream
        await using (var customInner = new MemoryStream(payload))
        await using (var custom = new SeekableWrapperStream(customInner))
        {
            custom.Position = 8;
            using var syncViews = ConcurrentStreamViews.Create(custom, 2);
            ExerciseViewStreamSync(syncViews.Views[0], payload[8..]);
            var t0 = ExerciseViewStreamAsync(syncViews.Views[0], payload[8..], ct);
            var t1 = ExerciseViewStreamAsync(syncViews.Views[1], payload[8..], ct);
            await Task.WhenAll(t0, t1);
        }
    }

    [Fact]
    public void BoundedReadStreamSyncCoversGuardsSyncReadsAndSyncDispose()
    {
        var data = "0123456789ABCDEF"u8.ToArray();

        var nullInner = () => new BoundedReadStream(null!, 5);
        nullInner.Should().Throw<ArgumentNullException>();

        using (var guardMs = new MemoryStream(data))
        {
            var negLen = () => new BoundedReadStream(guardMs, -1);
            negLen.Should().Throw<ArgumentOutOfRangeException>();
        }

        using (var inner = new MemoryStream(data))
        {
            using var bounded = new BoundedReadStream(inner, 10, leaveOpen: true);
            bounded.CanRead.Should().BeTrue();
            bounded.CanSeek.Should().BeFalse();
            bounded.CanWrite.Should().BeFalse();

            var getLen = () => bounded.Length;
            getLen.Should().Throw<NotSupportedException>();
            var getPos = () => bounded.Position;
            getPos.Should().Throw<NotSupportedException>();
            var setPos = () => bounded.Position = 0;
            setPos.Should().Throw<NotSupportedException>();
            var flush = () => bounded.Flush();
            flush.Should().Throw<NotSupportedException>();
            var seek = () => bounded.Seek(0, SeekOrigin.Begin);
            seek.Should().Throw<NotSupportedException>();
            var setLen = () => bounded.SetLength(0);
            setLen.Should().Throw<NotSupportedException>();
            var write = () => bounded.Write(data, 0, 1);
            write.Should().Throw<NotSupportedException>();

            var buf = new byte[16];
            bounded.Read(buf, 0, 0).Should().Be(0);
            bounded.Read(Span<byte>.Empty).Should().Be(0);

            bounded.Read(buf, 0, 4).Should().Be(4);
            bounded.Read(buf.AsSpan(4, 6)).Should().Be(6);

            // Exhausted
            bounded.Read(buf, 0, 4).Should().Be(0);
            bounded.Read(buf.AsSpan(0, 4)).Should().Be(0);
            Encoding.ASCII.GetString(buf, 0, 10).Should().Be("0123456789");

            inner.CanRead.Should().BeTrue();
        }

        // leaveOpen: false disposes inner on sync Dispose
        using var innerSync = new MemoryStream(data);
        using (var boundedSync = new BoundedReadStream(innerSync, 4, leaveOpen: false))
        {
            boundedSync.Read(new byte[2], 0, 2).Should().Be(2);
        }

        innerSync.CanRead.Should().BeFalse();
    }

    [Fact]
    public async Task BoundedReadStreamAsyncCoversReadsAndDisposeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = "0123456789ABCDEF"u8.ToArray();

        await using (var inner = new MemoryStream(data))
        await using (var bounded = new BoundedReadStream(inner, 6, leaveOpen: true))
        {
            var buf = new byte[10];
            (await bounded.ReadAsync(Memory<byte>.Empty, ct)).Should().Be(0);
#pragma warning disable CA1835 // Intentionally exercising the byte[] ReadAsync overload.
            (await bounded.ReadAsync(buf, 0, 2, ct)).Should().Be(2);
#pragma warning restore CA1835
            (await bounded.ReadAsync(buf.AsMemory(2, 8), ct)).Should().Be(4);
            (await bounded.ReadAsync(buf.AsMemory(0, 4), ct)).Should().Be(0);
            Encoding.ASCII.GetString(buf, 0, 6).Should().Be("012345");
            inner.CanRead.Should().BeTrue();
        }

        await using var innerAsync = new MemoryStream(data);
        await using (var boundedAsync = new BoundedReadStream(innerAsync, 4, leaveOpen: false))
        {
            (await boundedAsync.ReadAsync(new byte[2].AsMemory(), ct)).Should().Be(2);
        }

        innerAsync.CanRead.Should().BeFalse();
    }

    [Fact]
    public async Task NonSeekableReadStreamDefaultReadAsyncCoversReadCancellationAndFailureAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var data = "0123456789"u8.ToArray();

        await using (var inner = new MemoryStream(data))
        await using (var stream = new NonSeekableWrapper(inner))
        {
            var buf = new byte[10];
#pragma warning disable CA1835 // Intentionally exercising the byte[] ReadAsync overload.
            (await stream.ReadAsync(buf, 0, 4, ct)).Should().Be(4);
#pragma warning restore CA1835
            (await stream.ReadAsync(buf.AsMemory(4, 6), ct)).Should().Be(6);
            Encoding.ASCII.GetString(buf).Should().Be("0123456789");

            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();
            var cancelAct = async () => await stream.ReadAsync(buf.AsMemory(), cts.Token);
            await cancelAct.Should().ThrowAsync<OperationCanceledException>();
        }

        using var oceCts = new CancellationTokenSource();
        await oceCts.CancelAsync();
        await using (var canceledStream =
                     new ThrowingNonSeekableReadStream(() => throw new OperationCanceledException(oceCts.Token)))
        {
            var cancelFromReadAct = async () => await canceledStream.ReadAsync(new byte[4].AsMemory(), ct);
            await cancelFromReadAct.Should().ThrowAsync<OperationCanceledException>();
        }

        await using (var failingStream = new ThrowingNonSeekableReadStream(() => throw new IOException("boom")))
        {
            var failAct = async () => await failingStream.ReadAsync(new byte[4].AsMemory(), ct);
            await failAct.Should().ThrowAsync<IOException>();
        }
    }

    [Fact]
    public async Task ProgressStreamContentStreamsDirectAndScaledProgressAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var payload = Enumerable.Range(0, 1000).Select(static i => (byte)(i % 251)).ToArray();

        await using var source = new MemoryStream(payload);
        var reports = new List<long>();
        using var direct = new ProgressStreamContent(
            source,
            payload.Length,
            "application/octet-stream",
            new InlineProgress<long>(v => reports.Add(v)));
        direct.Headers.ContentLength.Should().Be(payload.Length);

        await using var dest = new MemoryStream();
        await direct.CopyToAsync(dest, ct);
        dest.ToArray().Should().Equal(payload);
        reports.Should().Contain(payload.Length);

        // Scaled progress (e.g. NuGet wrapped package)
        source.Position = 0;
        var scaledReports = new List<long>();
        using var scaled = new ProgressStreamContent(
            source,
            streamLength: payload.Length,
            reportedTotalBytes: 250,
            "application/octet-stream",
            new InlineProgress<long>(v => scaledReports.Add(v)));

        await using var dest2 = new MemoryStream();
        await scaled.CopyToAsync(dest2, ct);
        dest2.ToArray().Should().Equal(payload);
        scaledReports.Should().Contain(250);
    }

    [Fact]
    public void StorageReadResultSyncDisposalAndValidationWork()
    {
        var nullStreamAct = () => new StorageReadResult(null!);
        nullStreamAct.Should().Throw<ArgumentNullException>();

        using (var writeOnly = new WriteOnlyMemoryStream())
        {
            var nonReadable = () => new StorageReadResult(writeOnly);
            nonReadable.Should().Throw<ArgumentException>();
        }

        using (var ms = new MemoryStream("abc"u8.ToArray()))
        {
            var negLen = () => new StorageReadResult(ms, length: -5);
            negLen.Should().Throw<ArgumentOutOfRangeException>();
        }

        var asyncDisposed = 0;
        var syncDisposed = 0;
        using (var msSync = new MemoryStream("hi"u8.ToArray()))
        using (var resSync = new StorageReadResult(
                   msSync,
                   length: 2,
                   contentType: "   ",
                   version: " ",
                   dispose: () => syncDisposed++))
        {
            resSync.ContentType.Should().BeNull();
            resSync.Version.Should().BeNull();
            DisposeTwice(resSync);
        }

        syncDisposed.Should().Be(1);

        // Sync Dispose falls back to disposeAsync when dispose is null
        using (var msFallback = new MemoryStream("hi"u8.ToArray()))
        using (var resFallback = new StorageReadResult(
                   msFallback,
                   disposeAsync: () =>
                   {
                       asyncDisposed++;
                       return ValueTask.CompletedTask;
                   }))
        {
            resFallback.Length.Should().BeNull();
        }

        asyncDisposed.Should().Be(1);
    }

    [Fact]
    public async Task StorageReadResultAsyncDisposeDownloadToAndExtensionsWorkAsync()
    {
        var ct = TestContext.Current.CancellationToken;

        // DisposeAsync falls back to sync dispose when disposeAsync is null
        var syncDisposed = 0;
        await using (var msAsync = new MemoryStream("hi"u8.ToArray()))
        await using (var resAsyncFallback = new StorageReadResult(
                         msAsync,
                         dispose: () => syncDisposed++))
        {
            await resAsyncFallback.DisposeAsync();
        }

        syncDisposed.Should().Be(1);

        // IReadStorage.DownloadToAsync, IWriteStorage default WriteAsync(progress), StorageExtensions
        var store = new SimpleReadWriteStore("demo-store");
        var content = "hello extensions world"u8.ToArray();
        await using (var uploadStream = new MemoryStream(content))
        {
            var receipt = await store.WriteAsync(
                new StorageWriteRequest("dir/a.txt", "text/plain", content.Length),
                uploadStream,
                new InlineProgress<long>(_ => { }),
                ct);
            receipt.Id.Should().Be("dir/a.txt");
            receipt.GetTargetReceipt("missing").Should().BeNull();
        }

        // Default IWriteStorage.WriteAsync(progress) delegates to WriteAsync
        IWriteStorage minimalWriter = new MinimalWriteOnlyStore("min");
        await using (var up2 = new MemoryStream(content))
        {
            var minReceipt = await minimalWriter.WriteAsync(
                new StorageWriteRequest("m.txt", "text/plain", content.Length),
                up2,
                new InlineProgress<long>(_ => { }),
                ct);
            minReceipt.Id.Should().Be("m.txt");
        }

        // OpenReadAsync extension overloads
        await using (var r1 = await store.OpenReadAsync("dir/a.txt", cancellationToken: ct))
        {
            r1.Length.Should().Be(content.Length);
        }

        await using (var r2 = await store.OpenReadAsync(
                         new StorageWriteReceipt("dir/a.txt", "v1"),
                         matchVersion: true,
                         cancellationToken: ct))
        {
            r2.Version.Should().Be("v1");
        }

        // DownloadToAsync extension + non-writable guard
        await using (var downloadDest = new MemoryStream())
        {
            var prog = new List<long>();
            var dlMeta = await store.DownloadToAsync(
                "dir/a.txt",
                downloadDest,
                progress: new InlineProgress<long>(v => prog.Add(v)),
                cancellationToken: ct);
            dlMeta.BytesCopied.Should().Be(content.Length);
            dlMeta.Length.Should().Be(content.Length);
            dlMeta.ContentType.Should().Be("text/plain");
            dlMeta.Version.Should().Be("v1");
            dlMeta.SupportsRange.Should().BeTrue();
            downloadDest.ToArray().Should().Equal(content);
            prog.Should().Contain(content.Length);
        }

        await using (var readOnlyDest = new MemoryStream(content, writable: false))
        {
            var nonWriteAct = async () => await store.DownloadToAsync("dir/a.txt", readOnlyDest, cancellationToken: ct);
            await nonWriteAct.Should().ThrowAsync<ArgumentException>();
        }

        // DeleteAsync extension
        await store.DeleteAsync("dir/a.txt", "v1", ct);
        store.Count.Should().Be(0);
    }

    [Fact]
    public async Task ExceptionsValidatorsModelsAndResolverCoverAllBranchesAsync()
    {
        var ct = TestContext.Current.CancellationToken;

        // StorageException & StorageStoreNotFoundException constructors
        var innerEx = new InvalidOperationException("boom");
        new StorageException().Error.Should().Be(default(StorageError));
        new StorageException("msg").Message.Should().Be("msg");
        new StorageException("msg", innerEx).InnerException.Should().BeSameAs(innerEx);
        var fullEx = new StorageException(StorageError.RangeNotSatisfiable, "bad", "st", "k", innerEx, 42);
        fullEx.TotalLength.Should().Be(42);
        fullEx.ObjectKey.Should().Be("k");

        new StorageStoreNotFoundException().Error.Should().Be(default(StorageError));
        var nf1 = new StorageStoreNotFoundException("missing-store");
        nf1.StoreName.Should().Be("missing-store");
        nf1.Error.Should().Be(StorageError.NotFound);
        var nf2 = new StorageStoreNotFoundException("custom", innerEx);
        nf2.InnerException.Should().BeSameAs(innerEx);

        // PresignedUploadRequest validation
        var validPre = new PresignedUploadRequest("obj", TimeSpan.FromMinutes(5), "text/plain", 1024);
        validPre.Validate();
        var badExp = () => new PresignedUploadRequest("obj", TimeSpan.Zero).Validate();
        badExp.Should().Throw<ArgumentOutOfRangeException>();
        var badMax = () => new PresignedUploadRequest("obj", TimeSpan.FromSeconds(1), MaxBytes: 0).Validate();
        badMax.Should().Throw<ArgumentOutOfRangeException>();

        // StorageReadRequest validation
        var badIfMatch = () => new StorageReadRequest("obj", IfMatch: "bad\r\n").Validate();
        badIfMatch.Should().Throw<ArgumentException>();
        var emptyIfMatch = () => new StorageReadRequest("obj", IfMatch: "   ").Validate();
        emptyIfMatch.Should().Throw<ArgumentException>();

        // StorageObjectKeyValidator extras
        var tooLong = () => StorageObjectKeyValidator.ValidateAndNormalize("s", new string('a', 1025));
        tooLong.Should().Throw<StorageException>().Which.Error.Should().Be(StorageError.InvalidObjectKey);

        var validHex = Guid.NewGuid().ToString("N");
        StorageObjectKeyValidator.ValidateHexGuidKey("s", validHex).Should().Be(validHex);
        var badHex = () => StorageObjectKeyValidator.ValidateHexGuidKey("s", "NOT-A-GUID");
        badHex.Should().Throw<StorageException>().Which.Error.Should().Be(StorageError.InvalidObjectKey);

        StorageObjectKeyValidator.ApplyPrefix("///", "a/b").Should().Be("a/b");
        StorageObjectKeyValidator.ApplyPrefix(prefix: null, "a/b").Should().Be("a/b");
        StorageObjectKeyValidator.NormalizeAbsoluteDirectory("/base/dir/", "FTP").Should().Be("/base/dir");
        var badDir1 = () => StorageObjectKeyValidator.NormalizeAbsoluteDirectory("relative", "FTP");
        badDir1.Should().Throw<ArgumentException>();
        var badDir2 = () => StorageObjectKeyValidator.NormalizeAbsoluteDirectory("/a/../b", "FTP");
        badDir2.Should().Throw<ArgumentException>();
        var badDir3 = () => StorageObjectKeyValidator.NormalizeAbsoluteDirectory("   ", "FTP");
        badDir3.Should().Throw<ArgumentException>();
        var badDir4 = () => StorageObjectKeyValidator.NormalizeAbsoluteDirectory(null!, "FTP");
        badDir4.Should().Throw<ArgumentNullException>();

        // StorageStoreResolver edge cases
        var blankStore = new MinimalWriteOnlyStore("   ");
        var blankAct = () => new StorageStoreResolver([blankStore]);
        blankAct.Should().Throw<ArgumentException>();

        var dupAct = () => new StorageStoreResolver(
            [new MinimalWriteOnlyStore("dup"), new MinimalWriteOnlyStore("DUP")]);
        dupAct.Should().Throw<InvalidOperationException>();

        var readOnlyStore = new SimpleReadOnlyStore("ro");
        var writeOnlyStore = new MinimalWriteOnlyStore("wo");
        var resolver = new StorageStoreResolver([readOnlyStore, writeOnlyStore]);
        resolver.TryResolve(" ", out _).Should().BeFalse();
        resolver.TryResolveCapability<IReadStorage>("missing").Should().BeNull();
        var woReadAct = () => resolver.ResolveRead("wo");
        woReadAct.Should().Throw<StorageException>().Which.Error.Should().Be(StorageError.InvalidRequest);
        var roWriteAct = () => resolver.ResolveWrite("ro");
        roWriteAct.Should().Throw<StorageException>().Which.Error.Should().Be(StorageError.InvalidRequest);

        // StorageStreamHelper.WriteChunksAsync zero length + CleanupAsync error aggregation
        var zeroCalled = false;
        await using (var emptyMs = new MemoryStream())
        {
            await StorageStreamHelper.WriteChunksAsync(
                emptyMs,
                0,
                16,
                (
                    _,
                    seg,
                    last,
                    _) =>
                {
                    zeroCalled = seg.Count == 0 && last;
                    return Task.CompletedTask;
                },
                new InlineProgress<long>(_ => { }),
                ct);
        }

        zeroCalled.Should().BeTrue();

        var cleanupFailAct = async () => await StorageStreamHelper.CleanupAsync(
            _ => throw new IOException("cleanup failed"),
            new InvalidOperationException("original"));
        var agg = await cleanupFailAct.Should().ThrowAsync<AggregateException>();
        agg.Which.InnerExceptions.Should().HaveCount(2);
    }

    [Fact]
    public async Task HttpHelpersAuthenticationOAuthAndDiExtensionsCoverAllBranchesAsync()
    {
        var ct = TestContext.Current.CancellationToken;

        // HttpStorageAuthentication
        using (var req = new HttpRequestMessage(HttpMethod.Get, "https://example.test"))
        {
            await HttpStorageAuthentication.Bearer("tok123")(req, ct);
            req.Headers.Authorization!.Scheme.Should().Be("Bearer");
            req.Headers.Authorization.Parameter.Should().Be("tok123");

            await HttpStorageAuthentication.Bearer(_ => ValueTask.FromResult("tok456"), "empty")(req, ct);
            req.Headers.Authorization.Parameter.Should().Be("tok456");

            await HttpStorageAuthentication.Header("X-Key", "val1")(req, ct);
            req.Headers.GetValues("X-Key").Should().ContainSingle().Which.Should().Be("val1");

            await HttpStorageAuthentication.Header("X-Key", _ => ValueTask.FromResult("val2"), "empty")(req, ct);
            req.Headers.GetValues("X-Key").Should().ContainSingle().Which.Should().Be("val2");

            await HttpStorageAuthentication.Basic("user", "pass", "Demo")(req, ct);
            req.Headers.Authorization.Scheme.Should().Be("Basic");

            var combined = HttpStorageAuthentication.Combine(
                HttpStorageAuthentication.Bearer("comb"),
                HttpStorageAuthentication.Header("X-Extra", "ok"));
            await combined(req, ct);
            req.Headers.Authorization.Parameter.Should().Be("comb");
            req.Headers.GetValues("X-Extra").Should().ContainSingle().Which.Should().Be("ok");
        }

        // HttpStorageAuthentication error guards
        var badBearer = () => HttpStorageAuthentication.Bearer("bad\r\n");
        badBearer.Should().Throw<ArgumentException>();
        var nullBearer = () => HttpStorageAuthentication.Bearer((string)null!);
        nullBearer.Should().Throw<ArgumentNullException>();
        var wsBearer = () => HttpStorageAuthentication.Bearer("   ");
        wsBearer.Should().Throw<ArgumentException>();
        var nullBearerProvider = () =>
            HttpStorageAuthentication.Bearer((Func<CancellationToken, ValueTask<string>>)null!, "e");
        nullBearerProvider.Should().Throw<ArgumentNullException>();
        var nullHeaderProvider = () =>
            HttpStorageAuthentication.Header("X-K", (Func<CancellationToken, ValueTask<string>>)null!, "e");
        nullHeaderProvider.Should().Throw<ArgumentNullException>();
        var badBasic = () => HttpStorageAuthentication.Basic("u:ser", "pass", "Demo");
        badBasic.Should().Throw<ArgumentException>();
        var badCombine = () => HttpStorageAuthentication.Combine();
        badCombine.Should().Throw<ArgumentException>();
        var nullVal = () => HttpStorageAuthentication.ValidateHeaderValue(null!, "p");
        nullVal.Should().Throw<ArgumentNullException>();

        using (var req = new HttpRequestMessage(HttpMethod.Get, "https://example.test"))
        {
            var emptyTok = async () =>
                await HttpStorageAuthentication.Bearer(_ => ValueTask.FromResult(" "), "empty tok")(req, ct);
            await emptyTok.Should().ThrowAsync<InvalidOperationException>();

            var emptyHdr = async () => await HttpStorageAuthentication.Header(
                "X-K",
                _ => ValueTask.FromResult(string.Empty),
                "empty hdr")(req, ct);
            await emptyHdr.Should().ThrowAsync<InvalidOperationException>();
        }

        // HttpStorageHelper
        using (var handler = HttpStorageHelper.CreateSafeHttpHandler(TimeSpan.FromMinutes(1)))
        {
            handler.AllowAutoRedirect.Should().BeFalse();
            handler.UseCookies.Should().BeFalse();
            handler.PooledConnectionLifetime.Should().Be(TimeSpan.FromMinutes(1));
        }

        HttpStorageHelper.NormalizeBaseUri(
                new Uri("https://example.test/api"),
                allowInsecureHttp: false,
                "Demo")
            .AbsoluteUri.Should()
            .Be("https://example.test/api/");
        HttpStorageHelper.NormalizeBaseUri(
                new Uri("http://example.test/api"),
                allowInsecureHttp: true,
                "Demo",
                ensureTrailingSlash: false)
            .AbsoluteUri.Should()
            .Be("http://example.test/api");
        var insecureAct = () => HttpStorageHelper.NormalizeBaseUri(
            new Uri("http://example.test/api"),
            allowInsecureHttp: false,
            "Demo");
        insecureAct.Should().Throw<ArgumentException>();
        var queryAct = () => HttpStorageHelper.NormalizeBaseUri(
            new Uri("https://example.test/api?a=1"),
            allowInsecureHttp: false,
            "Demo");
        queryAct.Should().Throw<ArgumentException>();
        var nullUriAct = () => HttpStorageHelper.NormalizeBaseUri(
            null!,
            allowInsecureHttp: false,
            "Demo");
        nullUriAct.Should().Throw<ArgumentNullException>();

        HttpStorageHelper.BuildRelativeObjectUri(new Uri("https://example.test/root/"), "a/b c.txt")
            .AbsoluteUri.Should()
            .Be("https://example.test/root/a/b%20c.txt");

        // Status mapping helpers
        AssertHttpError(HttpStatusCode.NotFound, StorageError.NotFound);
        AssertHttpError(HttpStatusCode.Unauthorized, StorageError.Unauthorized);
        AssertHttpError(HttpStatusCode.PreconditionFailed, StorageError.PreconditionFailed);
        AssertHttpError(HttpStatusCode.PreconditionFailed, StorageError.AlreadyExists, isMoveConflict: true);
        AssertHttpError(HttpStatusCode.Conflict, StorageError.AlreadyExists);
        AssertHttpError(HttpStatusCode.RequestedRangeNotSatisfiable, StorageError.RangeNotSatisfiable);
        AssertHttpError(HttpStatusCode.ServiceUnavailable, StorageError.Unavailable);
        AssertHttpError(HttpStatusCode.BadRequest, StorageError.IoFailure);

        AssertCloudDriveError(HttpStatusCode.NotFound, StorageError.NotFound);
        AssertCloudDriveError(HttpStatusCode.Conflict, StorageError.AlreadyExists);
        AssertCloudDriveError(HttpStatusCode.PreconditionFailed, StorageError.PreconditionFailed);
        AssertCloudDriveError(HttpStatusCode.RequestedRangeNotSatisfiable, StorageError.RangeNotSatisfiable);
        AssertCloudDriveError(HttpStatusCode.Forbidden, StorageError.Unauthorized);
        AssertCloudDriveError(HttpStatusCode.InternalServerError, StorageError.Unavailable);
        AssertCloudDriveError(HttpStatusCode.BadRequest, StorageError.IoFailure);

        var mappedHttpEx = HttpStorageHelper.MapHttpRequestException(new HttpRequestException("net"), "st", "k");
        mappedHttpEx.Error.Should().Be(StorageError.Unavailable);

        // StorageRangeHelper extra branches
        StorageRangeHelper.ParseContentRange("bytes 0-3/10").Should().Be(new StorageContentRange(0, 3, 10));
        StorageRangeHelper.ParseContentRange("invalid").Should().BeNull();
        StorageRangeHelper.ParseContentRange((ContentRangeHeaderValue?)null).Should().BeNull();
        StorageRangeHelper.RejectUnsupportedIfMatch(new StorageReadRequest("k", IfMatch: "*"), "s", "k", "FTP");
        var badRangeIfMatch = () => StorageRangeHelper.RejectUnsupportedIfMatch(
            new StorageReadRequest("k", IfMatch: "\"v1\""),
            "s",
            "k",
            "FTP");
        badRangeIfMatch.Should().Throw<StorageException>().Which.Error.Should().Be(StorageError.PreconditionFailed);

        using (var notFoundResp = new HttpResponseMessage(HttpStatusCode.NotFound))
        {
            var act = async () => await StorageRangeHelper.FromHttpResponseAsync(
                notFoundResp,
                requestedRange: null,
                supportsRange: true,
                "s",
                "k",
                ct);
            (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.NotFound);
        }

        using (var precondResp = new HttpResponseMessage(HttpStatusCode.PreconditionFailed))
        {
            var act = async () => await StorageRangeHelper.FromHttpResponseAsync(
                precondResp,
                requestedRange: null,
                supportsRange: true,
                "s",
                "k",
                ct);
            (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should()
                .Be(StorageError.PreconditionFailed);
        }

        using (var rnsResp = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable))
        {
            var act = async () => await StorageRangeHelper.FromHttpResponseAsync(
                rnsResp,
                new StorageByteRange(50, 60),
                supportsRange: true,
                "s",
                "k",
                ct);
            (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should()
                .Be(StorageError.RangeNotSatisfiable);
        }

        using (var unauthResp = new HttpResponseMessage(HttpStatusCode.Forbidden))
        {
            var act = async () => await StorageRangeHelper.FromHttpResponseAsync(
                unauthResp,
                requestedRange: null,
                supportsRange: true,
                "s",
                "k",
                ct);
            (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.Unauthorized);
        }

        using (var okForRange = new HttpResponseMessage(HttpStatusCode.OK)
               {
                   Content = new ByteArrayContent("abc"u8.ToArray()),
               })
        {
            var act = async () => await StorageRangeHelper.FromHttpResponseAsync(
                okForRange,
                new StorageByteRange(0, 1),
                supportsRange: true,
                "s",
                "k",
                ct);
            (await act.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.UnsupportedRange);
        }

        // OAuthStorageTransport mapped helpers
        using (var failingHandler = new StubHttpHandler(_ => throw new HttpRequestException("down")))
#pragma warning disable IDISP014 // Isolated test HttpClient with per-test stub handler.
        using (var httpClient = new HttpClient(failingHandler))
#pragma warning restore IDISP014
        {
            var transport = new OAuthStorageTransport(httpClient, _ => ValueTask.FromResult("tok"));
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://example.test/x");
            var sendAct = async () => await transport.SendMappedAsync(req, "Prov", "st", "k", ct);
            (await sendAct.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.Unavailable);
        }

        using (var badJsonResp = new HttpResponseMessage(HttpStatusCode.OK)
               {
                   Content = new StringContent("not-json"),
               })
        {
            var parseAct = async () =>
                await OAuthStorageTransport.ReadJsonMappedAsync(badJsonResp, "Prov", "st", "k", ct);
            (await parseAct.Should().ThrowAsync<StorageException>()).Which.Error.Should().Be(StorageError.IoFailure);
        }

        using (var doc = JsonDocument.Parse("{\"id\":\"123\"}"))
        {
            OAuthStorageTransport.RequireStringMapped(doc.RootElement, "id", "st", "k").Should().Be("123");
            var missingAct = () => OAuthStorageTransport.RequireStringMapped(doc.RootElement, "missing", "st", "k");
            missingAct.Should().Throw<StorageException>().Which.Error.Should().Be(StorageError.IoFailure);
        }

        using (var conflictResp = new HttpResponseMessage(HttpStatusCode.Conflict))
        {
            var act = () => OAuthStorageTransport.EnsureSuccessMapped(conflictResp, "Prov", "st", "k", isWrite: true);
            act.Should().Throw<StorageException>().Which.Error.Should().Be(StorageError.AlreadyExists);
        }

        using (var throttleResp = new HttpResponseMessage(HttpStatusCode.TooManyRequests))
        {
            var act = () => OAuthStorageTransport.EnsureSuccessMapped(throttleResp, "Prov", "st", "k", isWrite: false);
            act.Should().Throw<StorageException>().Which.Error.Should().Be(StorageError.Unavailable);
        }

        // DI extensions: AddStorageStore (all capability interfaces) & AddHttpStorageStore / AddOAuthHttpStorageStore null guards
        var services = new ServiceCollection();
        var fullCapStore = new FullCapabilityStore("full");
        services.AddStorageStore(fullCapStore);
#pragma warning disable IDISP014 // Isolated test HttpClient for DI registration.
        using (var httpClient = new HttpClient())
#pragma warning restore IDISP014
        {
            services.AddSingleton(httpClient);
            services.AddHttpStorageStore(
                static sp => sp.GetRequiredService<HttpClient>(),
                _ => new SimpleReadWriteStore("http1"),
                "Demo");
            services.AddHttpStorageStore(
                static sp => sp.GetRequiredService<HttpClient>(),
                _ => new object(),
                (
                    _,
                    _) => new SimpleReadWriteStore("http2"),
                "Demo");
            services.AddOAuthHttpStorageStore(
                static sp => sp.GetRequiredService<HttpClient>(),
                _ => _ => ValueTask.FromResult("tok"),
                (
                    _,
                    _) => new SimpleReadWriteStore("oauth1"),
                "Demo");

            await using var sp = services.BuildServiceProvider();
            sp.GetRequiredService<ILocalFileStorage>().Should().BeSameAs(fullCapStore);
            sp.GetRequiredService<IObjectTagStorage>().Should().BeSameAs(fullCapStore);
            sp.GetRequiredService<IServerSideCopyStorage>().Should().BeSameAs(fullCapStore);
            sp.GetRequiredService<IPresignedUploadStorage>().Should().BeSameAs(fullCapStore);
            var res = sp.GetRequiredService<IStorageStoreResolver>();
            res.Resolve("http1").StoreName.Should().Be("http1");
            res.Resolve("http2").StoreName.Should().Be("http2");
            res.Resolve("oauth1").StoreName.Should().Be("oauth1");
        }

        // Null factory return error branches in DI extensions
        var nullServices = new ServiceCollection();
        nullServices.AddHttpStorageStore<SimpleReadWriteStore>(_ => null!, _ => new SimpleReadWriteStore("x"), "P");
        await using (var spNull = nullServices.BuildServiceProvider())
        {
            var act = () => spNull.GetServices<IStorageStore>().ToList();
            act.Should().Throw<InvalidOperationException>();
        }

        var nullOptServices = new ServiceCollection();
#pragma warning disable IDISP014 // Isolated test HttpClient for DI registration.
        using (var hc = new HttpClient())
#pragma warning restore IDISP014
        {
            nullOptServices.AddSingleton(hc);
            nullOptServices.AddHttpStorageStore<object, SimpleReadWriteStore>(
                static sp => sp.GetRequiredService<HttpClient>(),
                _ => null!,
                (
                    _,
                    _) => new SimpleReadWriteStore("x"),
                "P");
            await using var spNullOpt = nullOptServices.BuildServiceProvider();
            var act = () => spNullOpt.GetServices<IStorageStore>().ToList();
            act.Should().Throw<InvalidOperationException>();
        }

        var nullTokServices = new ServiceCollection();
#pragma warning disable IDISP014 // Isolated test HttpClient for DI registration.
        using (var hc = new HttpClient())
#pragma warning restore IDISP014
        {
            nullTokServices.AddSingleton(hc);
            nullTokServices.AddOAuthHttpStorageStore<SimpleReadWriteStore>(
                static sp => sp.GetRequiredService<HttpClient>(),
                _ => null!,
                (
                    _,
                    _) => new SimpleReadWriteStore("x"),
                "P");
            await using var spNullTok = nullTokServices.BuildServiceProvider();
            var act = () => spNullTok.GetServices<IStorageStore>().ToList();
            act.Should().Throw<InvalidOperationException>();
        }
    }

    [SuppressMessage(
        "IDisposableAnalyzers.Correctness",
        "IDISP007:Don't dispose injected",
        Justification = "Test helper intentionally exercises idempotent Dispose().")]
    private static void DisposeTwice(IDisposable disposable)
    {
        disposable.Dispose();
        disposable.Dispose();
    }

    private static void AssertHttpError(
        HttpStatusCode status,
        StorageError expected,
        bool isMoveConflict = false)
    {
        using var resp = new HttpResponseMessage(status);
        var act = () => HttpStorageHelper.EnsureHttpSuccess(resp, "Prov", "st", "k", isMoveConflict);
        act.Should().Throw<StorageException>().Which.Error.Should().Be(expected);
    }

    private static void AssertCloudDriveError(
        HttpStatusCode status,
        StorageError expected)
    {
        using var resp = new HttpResponseMessage(status);
        var act = () => HttpStorageHelper.EnsureCloudDriveSuccess(resp, "Prov", "st", "k");
        act.Should().Throw<StorageException>().Which.Error.Should().Be(expected);
    }

    private static void ExerciseViewStreamSync(
        Stream view,
        byte[] expected)
    {
        view.Seek(0, SeekOrigin.Begin).Should().Be(0);
        var buf = new byte[expected.Length];

        // Sync byte[] read + Span read
        view.Read(buf, 0, 10).Should().Be(10);
        view.Read(buf.AsSpan(10)).Should().Be(expected.Length - 10);
        buf.Should().Equal(expected);

        // At EOF returns 0
        view.Read(buf.AsSpan(0, 4)).Should().Be(0);
        view.Seek(0, SeekOrigin.Begin).Should().Be(0);
    }

    private static async Task ExerciseViewStreamAsync(
        Stream view,
        byte[] expected,
        CancellationToken ct)
    {
        view.CanRead.Should().BeTrue();
        view.CanSeek.Should().BeTrue();
        view.CanWrite.Should().BeFalse();
        view.Length.Should().Be(expected.Length);
        view.Position.Should().Be(0);

        var negPos = () => view.Position = -1;
        negPos.Should().Throw<ArgumentOutOfRangeException>();
        var badOrigin = () => view.Seek(0, (SeekOrigin)99);
        badOrigin.Should().Throw<ArgumentOutOfRangeException>();
        var beforeZero = () => view.Seek(-1, SeekOrigin.Begin);
        beforeZero.Should().Throw<IOException>();
        var flush = () => view.Flush();
        flush.Should().Throw<NotSupportedException>();
        var setLen = () => view.SetLength(0);
        setLen.Should().Throw<NotSupportedException>();
        var write = () => view.Write(expected, 0, 1);
        write.Should().Throw<NotSupportedException>();

        var buf = new byte[expected.Length];

        // Async byte[] read + async Memory read
#pragma warning disable CA1835 // Intentionally exercising the byte[] ReadAsync overload.
        (await view.ReadAsync(buf, 0, 10, ct)).Should().Be(10);
#pragma warning restore CA1835
        (await view.ReadAsync(buf.AsMemory(10), ct)).Should().Be(expected.Length - 10);
        buf.Should().Equal(expected);

        // At EOF returns 0
        (await view.ReadAsync(buf.AsMemory(0, 4), ct)).Should().Be(0);

        // Seek Begin / Current / End
        view.Seek(0, SeekOrigin.Begin).Should().Be(0);
        view.Seek(5, SeekOrigin.Current).Should().Be(5);
        view.Seek(-4, SeekOrigin.End).Should().Be(expected.Length - 4);
        var tail = new byte[4];
        (await view.ReadAsync(tail.AsMemory(), ct)).Should().Be(4);
        tail.Should().Equal(expected[^4..]);
    }

    private sealed class InlineProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport?.Invoke(value);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(handler?.Invoke(request) ?? throw new InvalidOperationException("No handler configured."));
    }

    private sealed class NonSeekableWrapper(Stream inner) : NonSeekableReadStream
    {
        public override int Read(
            byte[] buffer,
            int offset,
            int count) =>
            inner.Read(buffer, offset, count);
    }

    private sealed class ThrowingNonSeekableReadStream(Func<int> onRead) : NonSeekableReadStream
    {
        public override int Read(
            byte[] buffer,
            int offset,
            int count) =>
            onRead?.Invoke() ?? 0;
    }

    private sealed class WriteOnlyMemoryStream : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => 0;

        public override long Position
        {
            get => 0;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(
            byte[] buffer,
            int offset,
            int count) =>
            throw new NotSupportedException();

        public override long Seek(
            long offset,
            SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(
            byte[] buffer,
            int offset,
            int count)
        {
        }
    }

    private sealed class SeekableWrapperStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();

        public override int Read(
            byte[] buffer,
            int offset,
            int count) =>
            inner.Read(buffer, offset, count);

        public override int Read(Span<byte> buffer) => inner.Read(buffer);

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);

        public override long Seek(
            long offset,
            SeekOrigin origin) =>
            inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(
            byte[] buffer,
            int offset,
            int count) =>
            throw new NotSupportedException();
    }

    private sealed class SimpleReadWriteStore(string storeName) : ReadWriteStorageBase
    {
        private readonly Dictionary<string, (byte[] Data, string ContentType)> _items =
            [with(StringComparer.Ordinal)];

        public override string StoreName { get; } = storeName;

        public override string ProviderName => "Simple";

        public int Count => _items.Count;

        public override Task<StorageObjectMetadata> GetMetadataAsync(
            string objectKey,
            CancellationToken cancellationToken = default)
        {
            var entry = _items[objectKey];
            return Task.FromResult(
                new StorageObjectMetadata(StoreName, objectKey, entry.Data.Length, entry.ContentType, "v1"));
        }

        public override Task<StorageReadResult> OpenReadAsync(
            StorageReadRequest request,
            CancellationToken cancellationToken = default)
        {
            var entry = _items[request.ObjectKey];
#pragma warning disable IDISP001, IDISP004
            return Task.FromResult(
                new StorageReadResult(
                    new MemoryStream(entry.Data, writable: false),
                    entry.Data.Length,
                    entry.ContentType,
                    "v1",
                    supportsRange: true));
#pragma warning restore IDISP001, IDISP004
        }

        public override Task DeleteAsync(
            StorageWriteReceipt receipt,
            CancellationToken cancellationToken = default)
        {
            _items.Remove(receipt.Id);
            return Task.CompletedTask;
        }

        protected override async Task<StorageWriteReceipt> WriteCoreAsync(
            StorageWriteRequest request,
            Stream source,
            IProgress<long>? progress,
            CancellationToken cancellationToken)
        {
            await using var ms = new MemoryStream();
            await source.CopyToAsync(ms, cancellationToken);
            progress?.Report(ms.Length);
            _items[request.ObjectKey] = (ms.ToArray(), request.ContentType);
            return new StorageWriteReceipt(request.ObjectKey, "v1");
        }
    }

    private sealed class MinimalWriteOnlyStore(string storeName) : IWriteStorage
    {
        public string StoreName { get; } = storeName;

        public string ProviderName => "MinWrite";

        public Task<StorageWriteReceipt> WriteAsync(
            StorageWriteRequest request,
            Stream source,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new StorageWriteReceipt(request.ObjectKey));

        public Task DeleteAsync(
            StorageWriteReceipt receipt,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class SimpleReadOnlyStore(string storeName) : IReadStorage
    {
        public string StoreName { get; } = storeName;

        public string ProviderName => "ReadOnly";

        public Task<StorageObjectMetadata> GetMetadataAsync(
            string objectKey,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new StorageObjectMetadata(StoreName, objectKey));

        public Task<StorageReadResult> OpenReadAsync(
            StorageReadRequest request,
            CancellationToken cancellationToken = default)
        {
#pragma warning disable IDISP001, IDISP004
            return Task.FromResult(new StorageReadResult(new MemoryStream([], writable: false), 0));
#pragma warning restore IDISP001, IDISP004
        }
    }

    private sealed class FullCapabilityStore(string storeName)
        : IWriteStorage,
            ILocalFileStorage,
            IObjectTagStorage,
            IServerSideCopyStorage,
            IPresignedUploadStorage
    {
        public string StoreName { get; } = storeName;

        public string ProviderName => "Full";

        public bool SupportsDirectLocalPath => true;

        public bool TryResolveTrustedLocalPath(
            string objectKey,
            out string fullPath)
        {
            fullPath = objectKey;
            return true;
        }

        public Task<StorageObjectMetadata> GetMetadataAsync(
            string objectKey,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new StorageObjectMetadata(StoreName, objectKey));

        public Task<StorageReadResult> OpenReadAsync(
            StorageReadRequest request,
            CancellationToken cancellationToken = default)
        {
#pragma warning disable IDISP001, IDISP004
            return Task.FromResult(new StorageReadResult(new MemoryStream([], writable: false), 0));
#pragma warning restore IDISP001, IDISP004
        }

        public Task<StorageWriteReceipt> WriteAsync(
            StorageWriteRequest request,
            Stream source,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new StorageWriteReceipt(request.ObjectKey));

        public Task DeleteAsync(
            StorageWriteReceipt receipt,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SetTagsAsync(
            string objectKey,
            IReadOnlyDictionary<string, string> tags,
            string? expectedVersion = null,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<IReadOnlyDictionary<string, string>> GetTagsAsync(
            string objectKey,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(
                new Dictionary<string, string>(StringComparer.Ordinal));

        public Task<StorageWriteReceipt> CopyAsync(
            string sourceObjectKey,
            string destinationObjectKey,
            bool overwrite = false,
            string? expectedSourceVersion = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new StorageWriteReceipt(destinationObjectKey));

        public Task<PresignedUploadTarget> CreatePresignedUploadAsync(
            PresignedUploadRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(
                new PresignedUploadTarget(
                    new Uri("https://example.test/upload"),
                    "PUT",
                    DateTimeOffset.UtcNow.AddMinutes(5),
                    new Dictionary<string, string>(StringComparer.Ordinal)));
    }
}
