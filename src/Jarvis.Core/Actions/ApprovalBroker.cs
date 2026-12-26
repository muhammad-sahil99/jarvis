using System.Collections.Concurrent;

namespace Jarvis.Core.Actions;

/// <summary>Test and headless helper. Use ApprovalBroker in the desktop app.</summary>
public sealed class AutoApprovePolicy : IApprovalPolicy
{
    private readonly bool _allowSensitive;
    public AutoApprovePolicy(bool allowSensitive = true) { _allowSensitive = allowSensitive; }

    public Task<bool> ApproveAsync(PlannedAction action, string agent, CancellationToken ct = default)
        => Task.FromResult(_allowSensitive || !ApprovalBroker.NeedsApproval(action.Risk));
}

/// <summary>
/// Sends an approval card to the UI and waits for a yes or no. If no UI is
/// listening, risky work is refused, never silently approved.
/// </summary>
public sealed class ApprovalBroker : IApprovalPolicy
{
    private static readonly HashSet<string> Safe = new(StringComparer.OrdinalIgnoreCase) { "read", "write" };
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _waiting = new();

    public event Action<ApprovalRequest>? Requested;
    public event Action<string, bool>? Resolved;

    public static bool NeedsApproval(string? risk) => string.IsNullOrWhiteSpace(risk) || !Safe.Contains(risk.Trim());

    public async Task<bool> ApproveAsync(PlannedAction action, string agent, CancellationToken ct = default)
    {
        if (!NeedsApproval(action.Risk)) return true;
        string id = Guid.NewGuid().ToString("N")[..12];
        var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[id] = waiter;
        var handler = Requested;
        if (handler is null)
        {
            _waiting.TryRemove(id, out _);
            return false;
        }
        var request = new ApprovalRequest(id, agent, action.Method, action.Target, action.Risk, $"{agent} wants to {action.Method} on {action.Target} ({action.Risk}).");
        try
        {
            handler(request);
            return await waiter.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _waiting.TryRemove(id, out _);
            throw;
        }
    }

    public bool Resolve(string id, bool approved)
    {
        if (!_waiting.TryRemove(id, out var waiter)) return false;
        waiter.TrySetResult(approved);
        try { Resolved?.Invoke(id, approved); } catch { }
        return true;
    }

    public int PendingCount => _waiting.Count;
}
