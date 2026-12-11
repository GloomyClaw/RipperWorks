using RipperWorks.Core;
using RipperWorks.Infrastructure;

namespace RipperWorks.App.Services;

// Transport ACK means accepted for dispatch, not that the OAuth state matched or a download was admitted.
internal sealed class StartupActivationInbox
{
    private const int Capacity = 16;
    private readonly object _gate = new();
    private readonly Queue<InstanceMessage> _early = new();
    private bool _open;
    private bool _closed;

    internal void Deliver(InstanceMessage message, Action<InstanceMessage> dispatch)
    {
        lock (_gate)
        {
            if (_closed || (!_open && _early.Count == Capacity))
                throw new InstanceActivationRejectedException();
            if (_open)
                dispatch(message);
            else
                _early.Enqueue(message);
        }
    }

    internal void Release(Action<InstanceMessage> dispatch)
    {
        lock (_gate)
        {
            _open = true;
            while (_early.TryDequeue(out var message))
                dispatch(message);
        }
    }

    internal void Close()
    {
        lock (_gate)
        {
            _closed = true;
            _early.Clear();
        }
    }
}
