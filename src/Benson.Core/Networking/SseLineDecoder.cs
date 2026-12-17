using System.Text;

namespace Benson.Core.Networking;

/// <summary>
/// Incremental raw UTF-8 byte scanner that extracts SSE <c>data:</c> line payloads across arbitrary chunk boundaries
/// (handles <c>\r\n</c> and <c>\n</c>, trims leading/trailing ASCII space and tab, and skips empty lines and <c>[DONE]</c>).
/// </summary>
public sealed class SseLineDecoder
{
    /// <summary>
    /// Maximum number of buffered bytes allowed for a single incomplete SSE line (2 MB).
    /// </summary>
    public const int MaxBufferBytes = 2 * 1024 * 1024;

    private byte[] _buffer = [];
    private int _count;

    /// <summary>
    /// Appends a raw UTF-8 byte chunk and returns all complete <c>data:</c> payloads extracted so far.
    /// Throws <see cref="InvalidOperationException"/> if a single unterminated line exceeds <see cref="MaxBufferBytes"/>.
    /// </summary>
    public List<string> Feed(ReadOnlySpan<byte> chunk)
    {
        if (chunk.IsEmpty)
            return [];

        List<string>? combined = null;
        int offset = 0;
        while (offset < chunk.Length)
        {
            int available = MaxBufferBytes - _count;
            if (available <= 0)
            {
                _count = 0;
                throw new InvalidOperationException($"SSE line exceeded maximum buffer size of {MaxBufferBytes} bytes.");
            }

            int take = Math.Min(available, chunk.Length - offset);
            EnsureCapacity(_count + take);
            chunk.Slice(offset, take).CopyTo(_buffer.AsSpan(_count));
            _count += take;
            offset += take;

            var batch = DrainCompleteLines(flushRemainder: false);
            if (batch.Count > 0)
            {
                if (combined is null)
                    combined = batch;
                else
                    combined.AddRange(batch);
            }
        }

        return combined ?? [];
    }

    /// <summary>
    /// Flushes any trailing buffered line without a terminating newline and returns extracted <c>data:</c> payloads.
    /// </summary>
    public List<string> Flush() => DrainCompleteLines(flushRemainder: true);

    /// <summary>
    /// Clears any buffered incomplete line state while retaining capacity.
    /// </summary>
    public void Reset() => _count = 0;

    private void EnsureCapacity(int required)
    {
        if (_buffer.Length >= required)
            return;
        int next = _buffer.Length == 0 ? 512 : Math.Min(MaxBufferBytes, _buffer.Length * 2);
        if (next < required)
            next = required;
        Array.Resize(ref _buffer, Math.Min(MaxBufferBytes, next));
    }

    private List<string> DrainCompleteLines(bool flushRemainder)
    {
        if (_count == 0)
            return [];

        var payloads = new List<string>();
        ReadOnlySpan<byte> span = _buffer.AsSpan(0, _count);
        int consumed = 0;

        while (consumed < span.Length)
        {
            int relNewline = span[consumed..].IndexOf((byte)'\n');
            if (relNewline < 0)
                break;

            int lineEnd = consumed + relNewline;
            int contentEnd = lineEnd;
            if (contentEnd > consumed && span[contentEnd - 1] == (byte)'\r')
                contentEnd--;

            if (TryExtractDataPayload(span[consumed..contentEnd], out string? payload))
                payloads.Add(payload!);

            consumed = lineEnd + 1;
        }

        if (flushRemainder && consumed < span.Length)
        {
            int contentEnd = span.Length;
            if (contentEnd > consumed && span[contentEnd - 1] == (byte)'\r')
                contentEnd--;

            if (TryExtractDataPayload(span[consumed..contentEnd], out string? payload))
                payloads.Add(payload!);

            consumed = span.Length;
        }

        if (consumed >= _count)
        {
            _count = 0;
        }
        else if (consumed > 0)
        {
            int remaining = _count - consumed;
            Buffer.BlockCopy(_buffer, consumed, _buffer, 0, remaining);
            _count = remaining;
        }

        return payloads;
    }

    private static bool TryExtractDataPayload(ReadOnlySpan<byte> line, out string? payload)
    {
        payload = null;
        if (line.Length < 5 || !line.StartsWith("data:"u8))
            return false;

        int s = 5;
        int e = line.Length;
        while (s < e && (line[s] == (byte)' ' || line[s] == (byte)'\t'))
            s++;
        while (e > s && (line[e - 1] == (byte)' ' || line[e - 1] == (byte)'\t'))
            e--;

        ReadOnlySpan<byte> trimmed = line[s..e];
        if (trimmed.IsEmpty || trimmed.SequenceEqual("[DONE]"u8))
            return false;

        payload = Encoding.UTF8.GetString(trimmed);
        return true;
    }
}
