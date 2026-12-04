using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Security.Cryptography;

namespace TradingFlow.Data.Csv;

/// <summary>Holds the read lease for each verified file through preparation and replay.</summary>
internal sealed class PreparedMarketDataFileSet(
    Action? fileOpened = null, Action<string, long, long>? fileHashed = null) : IDisposable
{
    private readonly Dictionary<string, (FileStream Stream, PreparedMarketDataEvidenceFile Evidence)> files =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public IReadOnlyList<string> Paths => files.Keys.ToArray();

    /// <summary>Hashes a file on its first successful open and verifies every reference to that same path.</summary>
    public async Task<PreparedMarketDataEvidenceFile> AcquireAsync(string path, string? expectedSha256,
        long? expectedLength, string mismatch, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var fullPath = Path.GetFullPath(path);
        if (!files.TryGetValue(fullPath, out var file))
        {
            var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 4096, FileOptions.RandomAccess);
            try
            {
                fileOpened?.Invoke();
                var length = stream.Length;
                var started = Stopwatch.GetTimestamp();
                var sha256 = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
                var bytesHashed = stream.Position;
                fileHashed?.Invoke(fullPath, bytesHashed, Stopwatch.GetTimestamp() - started);
                if (length != bytesHashed || stream.Length != bytesHashed) throw new InvalidDataException(mismatch);
                file = (stream, new(fullPath, bytesHashed, sha256));
                files.Add(fullPath, file);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        if ((expectedLength is { } lengthRequired && file.Evidence.Length != lengthRequired) ||
            (expectedSha256 is not null && !file.Evidence.Sha256.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException(mismatch);
        return file.Evidence;
    }

    /// <summary>Creates an independent read cursor without reopening the verified path or moving another reader's position.</summary>
    public Stream OpenRead(string path)
    {
        var file = files[Path.GetFullPath(path)];
        return new LeaseReader(file.Stream.SafeFileHandle, file.Evidence.Length);
    }

    /// <summary>Releases only the handles owned by this set.</summary>
    public void Dispose()
    {
        foreach (var file in files.Values)
            file.Stream.Dispose();
    }

    private sealed class LeaseReader(SafeFileHandle handle, long length) : Stream
    {
        private long position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => position;
            set => throw new NotSupportedException();
        }

        // Positional reads keep concurrent consumers of the same candle file independent.
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        // Use the leased handle directly so replacement paths are never followed when reading CSV.
        public override int Read(Span<byte> buffer)
        {
            var read = RandomAccess.Read(handle, buffer, position);
            position += read;
            return read;
        }

        // Metadata and calendar deserializers use the same lease through asynchronous reads.
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await RandomAccess.ReadAsync(handle, buffer, position, cancellationToken);
            position += read;
            return read;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
