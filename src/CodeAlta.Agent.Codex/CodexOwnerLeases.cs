namespace CodeAlta.Agent.Codex;

// Lifecycle transitions and all acquisitions share one gate. Retirement cannot resurrect an owner.
internal sealed class CodexOwnerLeases
{
    private readonly Lock _gate = new();
    private readonly int[] _counts = new int[4];
    private bool _retiring;
    private bool _shutdown;

    internal enum Kind { Attachment, Descendant, Background, Operation }

    internal bool HasRetainedWork
    {
        get { lock (_gate) return _counts[(int)Kind.Descendant] != 0 || _counts[(int)Kind.Background] != 0; }
    }

    internal Lease Acquire(Kind kind)
    {
        lock (_gate)
        {
            if (_retiring || _shutdown) throw new ObjectDisposedException(nameof(CodexOwnerLeases));
            _counts[(int)kind]++;
            return new(this, kind);
        }
    }

    internal bool TryRetire()
    {
        lock (_gate)
        {
            if (_retiring || _shutdown || _counts.Any(static count => count != 0)) return false;
            _retiring = true;
            return true;
        }
    }

    internal void Shutdown() { lock (_gate) { _shutdown = true; _retiring = true; } }

    internal sealed class Lease(CodexOwnerLeases owner, Kind kind) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            lock (owner._gate) owner._counts[(int)kind]--;
        }
    }
}
