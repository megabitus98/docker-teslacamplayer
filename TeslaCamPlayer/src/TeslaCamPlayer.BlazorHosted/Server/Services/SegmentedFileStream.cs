namespace TeslaCamPlayer.BlazorHosted.Server.Services;

/// <summary>Read-only, seekable view over a sequence of memory blocks and file ranges.</summary>
public sealed class SegmentedFileStream : Stream
{
    public readonly record struct Part(long Start, long Length, byte[] Memory, string FilePath, long FileOffset);

    private readonly IReadOnlyList<Part> _parts;
    private int _openPart = -1;
    private FileStream _file;
    private long _position;

    public SegmentedFileStream(IReadOnlyList<Part> parts)
    {
        _parts = parts;
        Length = parts.Count == 0 ? 0 : parts[^1].Start + parts[^1].Length;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length { get; }

    public override long Position
    {
        get => _position;
        set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0 || _position >= Length)
            return 0;

        var index = FindPart(_position);
        var part = _parts[index];
        var offset = _position - part.Start;
        buffer = buffer[..(int)Math.Min(buffer.Length, part.Length - offset)];

        int read;
        if (part.Memory != null)
        {
            part.Memory.AsMemory((int)offset, buffer.Length).CopyTo(buffer);
            read = buffer.Length;
        }
        else
        {
            if (_openPart != index)
            {
                if (_file != null)
                    await _file.DisposeAsync();

                _file = new FileStream(
                    part.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
                _openPart = index;
            }

            _file.Position = part.FileOffset + offset;
            read = await _file.ReadAsync(buffer, cancellationToken);
            if (read == 0)
                throw new EndOfStreamException($"{part.FilePath} is shorter than when it was indexed.");
        }

        _position += read;
        return read;
    }

    private int FindPart(long position)
    {
        int low = 0, high = _parts.Count - 1;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (_parts[middle].Start <= position)
                low = middle;
            else
                high = middle - 1;
        }

        return low;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override long Seek(long offset, SeekOrigin origin)
        => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => Length + offset
        };

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _file?.Dispose();

        base.Dispose(disposing);
    }
}
