namespace RipperWorks.Core;

/// <summary>Admission at the operation owner, before the first side effect or queue wait.</summary>
public sealed class UpdateWorkGate
{
    private readonly object _sync = new();
    private int _work;
    private bool _frozen;

    public IDisposable Acquire() => TryAcquire() ?? throw new OperationCanceledException("ApplicationUpdateQuiescing");

    public IDisposable? TryAcquire()
    {
        lock (_sync)
        {
            if (_frozen)
                return null;
            _work++;
            return new Lease(this, frozen: false);
        }
    }

    // Busy is a rejected update, not permission to cancel an admitted operation.
    public IDisposable? TryFreeze()
    {
        lock (_sync)
        {
            if (_frozen || _work != 0)
                return null;
            _frozen = true;
            return new Lease(this, frozen: true);
        }
    }

    private void Release(bool frozen)
    {
        lock (_sync)
        {
            if (frozen)
                _frozen = false;
            else
                _work--;
        }
    }

    private sealed class Lease(UpdateWorkGate gate, bool frozen) : IDisposable
    {
        private UpdateWorkGate? _owner = gate;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(frozen);
    }
}
