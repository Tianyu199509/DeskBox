namespace DeskBox.Services.Backup;

// ZipArchive patches local headers by seeking backwards. Keep those edits in
// memory for small entries. Large entries may span many blocks, so arbitrary
// backpatches must still reach the correct offsets, in order. One writer,
// one block in flight and one being filled. The caller owns the file.
internal sealed class CheckpointWriteStream : Stream
{
    internal const int BlockSize = 4 * 1024 * 1024;
    private readonly Stream _output;
    private readonly int _capacity;
    private byte[] _active;
    private byte[] _spare;
    private Task _pending = Task.CompletedTask;
    private long _start;
    private long _length;
    private int _cursor;
    private int _used;
    private bool _closed;

    internal CheckpointWriteStream(Stream output, int capacity = BlockSize)
    {
        if (!output.CanSeek || !output.CanWrite || output.Length != 0 || output.Position != 0)
            throw new ArgumentException("Expected an empty seekable checkpoint.", nameof(output));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _output = output;
        _capacity = capacity;
        // One-off upgrade buffers must not stay rooted in a shared pool
        // after the first activation.
        _active = new byte[capacity];
        _spare = new byte[capacity];
    }

    public override bool CanRead => false;
    public override bool CanSeek => !_closed;
    public override bool CanWrite => !_closed;
    public override long Length => _length;
    public override long Position
    {
        get => _start + _cursor;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(Position + offset),
            SeekOrigin.End => checked(Length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        if (target < 0 || target > Length) throw new IOException("Invalid ZIP output position.");
        if (target < _start || target > _start + _used)
        {
            Enqueue();
            _start = target;
        }
        _cursor = (int)(target - _start);
        return target;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        while (!data.IsEmpty)
        {
            if (_cursor == _capacity) Enqueue();
            int count = Math.Min(data.Length, _capacity - _cursor);
            data[..count].CopyTo(_active.AsSpan(_cursor));
            data = data[count..];
            _cursor += count;
            _used = Math.Max(_used, _cursor);
            _length = Math.Max(_length, Position);
        }
    }

    internal void EndEntry()
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (_used >= _capacity - _capacity / 8) Enqueue();
    }

    private void Enqueue()
    {
        if (_used == 0) return;
        _pending.GetAwaiter().GetResult();
        byte[] block = _active;
        int size = _used;
        long offset = _start;
        (_active, _spare) = (_spare, _active);
        _start += _cursor;
        _used = _cursor = 0;
        _pending = Task.Run(() =>
        {
            _output.Position = offset;
            _output.Write(block, 0, size);
        });
    }

    public override void Flush()
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        Enqueue();
        _pending.GetAwaiter().GetResult();
        _output.Flush();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_closed)
        {
            try { Flush(); }
            finally
            {
                _closed = true;
                Array.Clear(_active);
                Array.Clear(_spare);
                _active = _spare = [];
            }
        }
        base.Dispose(disposing);
    }

    public override void SetLength(long value) => throw new NotSupportedException();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
