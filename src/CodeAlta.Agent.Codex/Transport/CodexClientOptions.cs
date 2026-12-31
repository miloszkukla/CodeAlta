namespace CodeAlta.Codex;

/// <summary>Limits for an app-server connection.</summary>
public sealed record CodexClientOptions
{
    /// <summary>Deadline for client calls and individual writes; defaults to thirty seconds.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>Maximum incoming or outgoing frame size in UTF-8 bytes, excluding its newline.</summary>
    public int MaximumFrameBytes { get; init; } = 8 * 1024 * 1024;
    /// <summary>Maximum queued incoming messages. Overflow closes the connection without dropping events.</summary>
    public int IncomingMessageCapacity { get; init; } = 256;
    /// <summary>Whether a stream-based client leaves its supplied streams open when disposed.</summary>
    public bool LeaveOpen { get; init; }

    internal void Validate()
    {
        if (RequestTimeout <= TimeSpan.Zero || RequestTimeout.TotalMilliseconds > uint.MaxValue - 1) throw new ArgumentOutOfRangeException(nameof(RequestTimeout));
        if (MaximumFrameBytes <= 0) throw new ArgumentOutOfRangeException(nameof(MaximumFrameBytes));
        if (IncomingMessageCapacity <= 0) throw new ArgumentOutOfRangeException(nameof(IncomingMessageCapacity));
    }
}
