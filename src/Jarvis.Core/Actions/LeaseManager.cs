using System.Collections.Concurrent;

namespace Jarvis.Core.Actions;

/// <summary>
/// One resource at a time: a WhatsApp account, a browser tab, a shared file.
/// A waiting agent yields asynchronously, so other agents keep working.
/// </summary>
public sealed class LeaseManager
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _holders = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, string> Holders => _holders;

    public async Task<IDisposable> AcquireAsync(string resource, string owner, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        resource = (resource ?? "").Trim();
        if (resource.Length == 0) throw new ArgumentException("A resource name is required.", nameof(resource));
        var gate = _gates.GetOrAdd(resource, _ => new SemaphoreSlim(1, 1));
        bool entered = await gate.WaitAsync(timeout ?? TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        if (!entered) throw new TimeoutException($"The resource '{resource}' is busy with {(_holders.TryGetValue(resource, out var h) ? h : "another agent")}.");
        _holders[resource] = owner;
        return new Lease(gate, _holders, resource);
    }

    private sealed class Lease : IDisposable
    {
        private SemaphoreSlim? _gate;
        private readonly ConcurrentDictionary<string, string> _holders;
        private readonly string _resource;
        public Lease(SemaphoreSlim gate, ConcurrentDictionary<string, string> holders, string resource) { _gate = gate; _holders = holders; _resource = resource; }

        public void Dispose()
        {
            var gate = Interlocked.Exchange(ref _gate, null);
            if (gate is null) return;
            _holders.TryRemove(_resource, out _);
            gate.Release();
        }
    }
}
