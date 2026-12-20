namespace Benson.Core.Vision;

/// <summary>
/// Holds the newest captured frame buffer and tells the capture loop when the buffer it replaces can be
/// filled again instead of allocating a new one.
/// </summary>
/// <remarks>
/// A buffer is handed back for reuse only if no reader ever received it: once <see cref="Share"/> returns a
/// buffer, or a publisher marks it shared, that buffer is never returned by <see cref="Publish"/>, so the pixels a
/// reader holds can't change under it. A buffer leaves the slot only through <see cref="Share"/> or the return value
/// of <see cref="Publish"/>, so this flag is all that is needed. Not thread-safe: callers serialize every call with
/// one lock.
/// </remarks>
public sealed class FrameBufferSlot
{
    private byte[]? _current;
    private bool _currentShared;

    /// <summary>
    /// The newest frame, for a reader that keeps using it after the lock is released. The buffer is never reused.
    /// </summary>
    public byte[]? Share()
    {
        if (_current is not null)
            _currentShared = true;
        return _current;
    }

    /// <summary>
    /// Makes <paramref name="buffer"/> the newest frame. Pass <paramref name="shared"/> as <see langword="true"/> when
    /// the publisher keeps using the buffer afterwards.
    /// </summary>
    /// <returns>
    /// The buffer this one replaces when nobody ever received it; the caller then owns it alone and may overwrite it.
    /// Otherwise <see langword="null"/>.
    /// </returns>
    public byte[]? Publish(byte[] buffer, bool shared)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (ReferenceEquals(_current, buffer))
        {
            _currentShared |= shared;
            return null;
        }

        byte[]? previous = _current;
        bool previousShared = _currentShared;
        _current = buffer;
        _currentShared = shared;
        return previous is not null && !previousShared ? previous : null;
    }

    /// <summary>Drops the newest frame without handing it back for reuse.</summary>
    public void Clear()
    {
        _current = null;
        _currentShared = false;
    }
}
