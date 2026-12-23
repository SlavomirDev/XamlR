namespace XamlR.Server.Internal;

/// <summary>
/// Ids of queued offline events that were already replayed (ARCHITECTURE §23), so a retry after a lost response is not applied twice.
/// Kept in memory and bounded (the oldest ids are evicted). A retry after a server restart can still be applied again, so offline
/// action handlers must be idempotent themselves.
/// </summary>
internal sealed class OfflineReceipts
{
    private const int Capacity = 20_000;
    private readonly object _gate = new();
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    public bool Seen(string eventId)
    {
        lock (_gate)
        {
            return _seen.Contains(eventId);
        }
    }

    public void Add(string eventId)
    {
        lock (_gate)
        {
            if (!_seen.Add(eventId))
            {
                return;
            }

            _order.Enqueue(eventId);
            while (_order.Count > Capacity)
            {
                _seen.Remove(_order.Dequeue());
            }
        }
    }
}
