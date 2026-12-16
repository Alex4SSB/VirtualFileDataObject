using System.Buffers;
using Vanara.PInvoke;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;
using IStream = System.Runtime.InteropServices.ComTypes.IStream;

namespace VirtualFiles;

/// <summary>
/// The content of a virtual file (a zip member, a file on a phone over MTP, a FileContents stream) as a
/// read-only, forward-only stream. Every read fills its buffer unless the content ends, as code copying in
/// fixed-size blocks expects.
/// </summary>
public sealed unsafe class ShellContentStream : Stream
{
    private object? _comStream;

    private ShellContentStream(object comStream) => _comStream = comStream;

    /// <summary>A stream over <paramref name="stream"/>, which it releases when disposed.</summary>
    public static ShellContentStream FromComStream(IStream stream) => new(stream);

    /// <summary>The FileContents stream of the <paramref name="index"/>th file described by <paramref name="dataObject"/>.</summary>
    public static ShellContentStream FromDataObject(ComDataObject dataObject, int index)
        => new(VirtualFileDataObject.GetFileContentsObject(dataObject, index));

    /// <inheritdoc/>
    public override bool CanRead => true;
    /// <inheritdoc/>
    public override bool CanSeek => false;
    /// <inheritdoc/>
    public override bool CanWrite => false;
    /// <inheritdoc/>
    public override long Length => throw new NotSupportedException();
    /// <inheritdoc/>
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <summary>The size the COM stream states for itself, before anything is read, or null when it doesn't say.</summary>
    public long? StatedLength
    {
        get
        {
            ObjectDisposedException.ThrowIf(_comStream is null, this);

            if (_comStream is not IStream stream)
                return null;

            try
            {
                stream.Stat(out var stat, 1); // STATFLAG_NONAME

                return stat.cbSize >= 0 ? stat.cbSize : null;
            }
            catch (Exception e) when (e is COMException or NotImplementedException)
            {
                return null;
            }
        }
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <inheritdoc/>
    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_comStream is null, this);

        var total = 0;
        fixed (byte* start = buffer)
        {
            while (total < buffer.Length)
            {
                var read = ReadChunk(start + total, buffer.Length - total);
                if (read == 0)
                    break;

                total += read;
            }
        }

        return total;
    }

    private int ReadChunk(byte* destination, int count)
    {
        int read = 0;

        // A stream served in this process is the managed object itself, not a COM proxy
        if (_comStream is IPointerStream pointerStream)
        {
            var hr = pointerStream.Read((IntPtr)destination, count, (IntPtr)(&read));
            if (hr != HRESULT.S_OK && hr != HRESULT.S_FALSE)
                throw new IOException($"Reading the shell's stream failed (0x{(int)hr:X8})", (int)hr);

            return read;
        }

        var managed = ArrayPool<byte>.Shared.Rent(count);
        try
        {
            ((IStream)_comStream!).Read(managed, count, (IntPtr)(&read));
            managed.AsSpan(0, read).CopyTo(new Span<byte>(destination, count));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(managed);
        }

        return read;
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (_comStream is not null && Marshal.IsComObject(_comStream))
            Marshal.ReleaseComObject(_comStream);

        _comStream = null;
        base.Dispose(disposing);
    }

    /// <inheritdoc/>
    public override void Flush() { }
    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException();
    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
