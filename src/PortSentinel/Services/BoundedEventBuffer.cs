using PortSentinel.Models;

namespace PortSentinel.Services;

/// <summary>Хранит не больше заданного числа событий и считает все принятые callbacks.</summary>
internal sealed class BoundedEventBuffer(int capacity)
{
    private readonly List<EtwNetworkEvent> _events = new(Math.Clamp(capacity, 1, 100_000));
    private readonly int _capacity = Math.Clamp(capacity, 1, 100_000);
    private readonly object _gate = new();
    private long _received;

    public void Add(Func<long, EtwNetworkEvent> create)
    {
        lock (_gate)
        {
            long sequence = ++_received;
            if (_events.Count < _capacity)
                _events.Add(create(sequence));
        }
    }

    public (EtwNetworkEvent[] Events, long Received, long Dropped) Snapshot()
    {
        lock (_gate)
            return (_events.ToArray(), _received, _received - _events.Count);
    }
}
