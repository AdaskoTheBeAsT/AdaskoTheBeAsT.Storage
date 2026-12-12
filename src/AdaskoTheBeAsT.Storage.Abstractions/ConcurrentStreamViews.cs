using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>
/// Creates independent read-only <see cref="Stream"/> views over a single seekable stream so multiple storage targets
/// can read the same staged file concurrently without copying large payloads into memory.
/// </summary>
public sealed class ConcurrentStreamViews : IDisposable
{
#pragma warning disable CA2213 // Caller retains ownership of the underlying source stream.
    private readonly Stream _source;
#pragma warning restore CA2213
    private readonly long _origin;
    private readonly SemaphoreSlim? _sharedGate;
    private readonly Stream[] _views;
    private int _disposed;

    private ConcurrentStreamViews(
        Stream source,
        long origin,
        Stream[] views,
        SemaphoreSlim? sharedGate)
    {
        _source = source;
        _origin = origin;
        _views = views;
        _sharedGate = sharedGate;
    }

    public IReadOnlyList<Stream> Views => _views;

    public static ConcurrentStreamViews Create(
        Stream source,
        int count)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        if (!source.CanSeek)
        {
            throw new ArgumentException("Concurrent stream views require a seekable stream.", nameof(source));
        }

        var origin = source.Position;
        var remaining = source.Length - origin;
        if (remaining < 0)
        {
            throw new ArgumentException("The stream position is past the end of the stream.", nameof(source));
        }

        if (source is FileStream fileStream
            && fileStream.SafeFileHandle is { IsInvalid: false, IsClosed: false } handle)
        {
            var views = new Stream[count];
            for (var i = 0; i < count; i++)
            {
                views[i] = new RandomAccessReadOnlyStream(handle, origin, remaining);
            }

            return new ConcurrentStreamViews(source, origin, views, sharedGate: null);
        }

        if (source is MemoryStream memoryStream
            && memoryStream.TryGetBuffer(out var segment)
            && segment.Array is not null
            && origin <= int.MaxValue
            && remaining <= int.MaxValue)
        {
            var start = checked(segment.Offset + (int)origin);
            var length = (int)remaining;
            var views = new Stream[count];
            for (var i = 0; i < count; i++)
            {
                views[i] = new MemoryStream(segment.Array, start, length, writable: false);
            }

            return new ConcurrentStreamViews(source, origin, views, sharedGate: null);
        }

        var gate = new SemaphoreSlim(1, 1);
        var syncViews = new Stream[count];
        for (var i = 0; i < count; i++)
        {
            syncViews[i] = new SynchronizedSeekableReadOnlyStream(source, gate, origin, remaining);
        }

        return new ConcurrentStreamViews(source, origin, syncViews, gate);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var view in _views)
        {
            view.Dispose();
        }

        _sharedGate?.Dispose();
        if (_source.CanSeek)
        {
            try
            {
                _source.Position = _origin;
            }
            catch (ObjectDisposedException)
            {
                // Underlying stream was already disposed by caller.
                _ = 0;
            }
        }
    }

    private sealed class RandomAccessReadOnlyStream(
        SafeFileHandle handle,
        long startOffset,
        long length) : Stream
    {
        private long _position;
        private bool _disposed;

        public override bool CanRead => !_disposed;

        public override bool CanSeek => !_disposed;

        public override bool CanWrite => false;

        public override long Length
        {
            get
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return length;
            }
        }

        public override long Position
        {
            get
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _position;
            }

            set
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                _position = value;
            }
        }

        public override int Read(
            byte[] buffer,
            int offset,
            int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (buffer.IsEmpty
                || _position >= length)
            {
                return 0;
            }

            var toRead = (int)Math.Min(buffer.Length, length - _position);
            var read = RandomAccess.Read(handle, buffer[..toRead], checked(startOffset + _position));
            _position += read;
            return read;
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty
                || _position >= length)
            {
                return 0;
            }

            var toRead = (int)Math.Min(buffer.Length, length - _position);
            var read = await RandomAccess.ReadAsync(
                    handle,
                    buffer[..toRead],
                    checked(startOffset + _position),
                    cancellationToken)
                .ConfigureAwait(false);
            _position += read;
            return read;
        }

        public override long Seek(
            long offset,
            SeekOrigin origin)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(_position + offset),
                SeekOrigin.End => checked(length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };

            if (target < 0)
            {
                throw new IOException("Attempted to seek before the beginning of the stream.");
            }

            _position = target;
            return _position;
        }

        public override void Flush() => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(
            byte[] buffer,
            int offset,
            int count) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class SynchronizedSeekableReadOnlyStream(
        Stream inner,
        SemaphoreSlim gate,
        long startOffset,
        long length) : Stream
    {
        private long _position;
        private bool _disposed;

        public override bool CanRead => !_disposed;

        public override bool CanSeek => !_disposed;

        public override bool CanWrite => false;

        public override long Length
        {
            get
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return length;
            }
        }

        public override long Position
        {
            get
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _position;
            }

            set
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                _position = value;
            }
        }

        public override int Read(
            byte[] buffer,
            int offset,
            int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (buffer.IsEmpty
                || _position >= length)
            {
                return 0;
            }

            var toRead = (int)Math.Min(buffer.Length, length - _position);
            gate.Wait();
            try
            {
                inner.Position = checked(startOffset + _position);
                var read = inner.Read(buffer[..toRead]);
                _position += read;
                return read;
            }
            finally
            {
                gate.Release();
            }
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty
                || _position >= length)
            {
                return 0;
            }

            var toRead = (int)Math.Min(buffer.Length, length - _position);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                inner.Position = checked(startOffset + _position);
                var read = await inner.ReadAsync(buffer[..toRead], cancellationToken).ConfigureAwait(false);
                _position += read;
                return read;
            }
            finally
            {
                gate.Release();
            }
        }

        public override long Seek(
            long offset,
            SeekOrigin origin)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => checked(_position + offset),
                SeekOrigin.End => checked(length + offset),
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };

            if (target < 0)
            {
                throw new IOException("Attempted to seek before the beginning of the stream.");
            }

            _position = target;
            return _position;
        }

        public override void Flush() => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(
            byte[] buffer,
            int offset,
            int count) =>
            throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            _disposed = true;
            base.Dispose(disposing);
        }
    }
}
