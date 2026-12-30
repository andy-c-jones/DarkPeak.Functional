using System.Buffers;

namespace DarkPeak.Functional.Storage.S3;

// A buffer for one part of an upload, rented from the shared pool and returned on dispose. It grows on demand up to
// the part size, so a small object never rents the whole part.
internal sealed class PartBuffer : IDisposable
{
    private byte[]? _array;

    internal PartBuffer(int initialCapacity)
    {
        _array = ArrayPool<byte>.Shared.Rent(initialCapacity);
    }

    internal int Count { get; private set; }

    internal byte[] Array => _array ?? throw new ObjectDisposedException(nameof(PartBuffer));

    internal Stream AsStream() => new MemoryStream(Array, 0, Count, writable: false);

    // The room left for reading, up to limit bytes in total.
    internal Memory<byte> Free(int limit)
    {
        if (Count >= Array.Length && Count < limit)
        {
            Grow(limit);
        }

        return Array.AsMemory(Count, Math.Min(Array.Length, limit) - Count);
    }

    internal void Advance(int count) => Count += count;

    internal void Append(byte value)
    {
        if (Count >= Array.Length)
        {
            Grow(int.MaxValue);
        }

        Array[Count++] = value;
    }

    public void Dispose()
    {
        if (_array is { } array)
        {
            _array = null;
            ArrayPool<byte>.Shared.Return(array);
        }
    }

    private void Grow(int limit)
    {
        var bigger = ArrayPool<byte>.Shared.Rent((int)Math.Min(limit, Math.Max(1024L, Array.Length * 2L)));
        Array.AsSpan(0, Count).CopyTo(bigger);
        ArrayPool<byte>.Shared.Return(Array);
        _array = bigger;
    }
}

// Reads an upload source in parts of up to a fixed size, one part at a time, with a one-byte look-ahead to tell whether
// the source continues.
internal sealed class PartReader(Stream source)
{
    private const int InitialCapacity = 64 * 1024;

    // A byte read only to find out whether the source continues; it starts the next part.
    private int _carry = -1;

    // Reads up to maxLength bytes. The part is shorter only when the source ended. A progressive read starts small and
    // grows, which suits input that may be tiny.
    internal async ValueTask<PartBuffer> ReadPartAsync(int maxLength, bool progressive, CancellationToken cancellationToken)
    {
        var part = new PartBuffer(progressive ? Math.Min(maxLength, InitialCapacity) : maxLength);
        try
        {
            if (_carry >= 0)
            {
                part.Append((byte)_carry);
                _carry = -1;
            }

            while (part.Count < maxLength)
            {
                var read = await source.ReadAsync(part.Free(maxLength), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                part.Advance(read);
            }

            return part;
        }
        catch
        {
            part.Dispose();
            throw;
        }
    }

    // True when the source has more bytes, and keeps the first of them for the next part.
    internal async ValueTask<bool> HasMoreAsync(CancellationToken cancellationToken)
    {
        if (_carry >= 0)
        {
            return true;
        }

        var probe = new byte[1];
        var read = await source.ReadAsync(probe, cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            return false;
        }

        _carry = probe[0];
        return true;
    }
}
