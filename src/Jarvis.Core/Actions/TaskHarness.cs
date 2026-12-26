using System.Text.Json;
using System.Text.RegularExpressions;
using Jarvis.Core.Bridge;

namespace Jarvis.Core.Actions;

public sealed record ActionVariant(string Method, Dictionary<string, object?>? AddArgs, string Label);

/// <summary>
/// Different ways to do the same job. The harness never repeats a failed
/// method+target+arguments fingerprint; it moves down this ladder instead.
/// </summary>
public static class MethodCatalog
{
    public static IReadOnlyList<ActionVariant> Variants(PlannedAction action)
    {
        var list = new List<ActionVariant> { new(action.Method, null, "primary method") };
        switch (action.Method)
        {
            case "browser.click":
                list.Add(new("browser.dom_click", null, "DOM click in the page's isolated control world"));
                if (TryFallbackPoint(action, out double x, out double y))
                    list.Add(new("desktop.click", new Dictionary<string, object?> { ["x"] = x, ["y"] = y, ["button"] = "left", ["clicks"] = 1 }, "native desktop click at the fallback point"));
                break;
            case "browser.double_click":
                list.Add(new("browser.dom_click", null, "DOM click in the page's isolated control world"));
                if (TryFallbackPoint(action, out x, out y))
                    list.Add(new("desktop.double_click", new Dictionary<string, object?> { ["x"] = x, ["y"] = y }, "native double click at the fallback point"));
                break;
            case "browser.right_click":
                list.Add(new("browser.dom_click", null, "DOM click in the page's isolated control world"));
                break;
            case "desktop.type":
                list.Add(new("desktop.type", new Dictionary<string, object?> { ["rhythm"] = false }, "direct Unicode typing without rhythm pauses"));
                break;
            case "connector.whatsapp.send_message":
                bool draft = action.Args != null && action.Args.TryGetValue("draft_only", out var d) && d is true;
                bool viaEnter = action.Args != null && action.Args.TryGetValue("via_enter", out var e) && e is true;
                if (!draft && !viaEnter) list.Add(new(action.Method, new Dictionary<string, object?> { ["via_enter"] = true }, "press Enter instead of the Send button"));
                break;
        }
        return list;
    }

    private static bool TryFallbackPoint(PlannedAction action, out double x, out double y)
    {
        x = y = 0;
        if (action.Args == null) return false;
        if (!action.Args.TryGetValue("fallback_point", out var raw) || raw is null) return false;
        try
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(raw, BridgeClient.Json));
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("x", out var xe) && root.TryGetProperty("y", out var ye)
                && xe.TryGetDouble(out x) && ye.TryGetDouble(out y) && x is >= 0 and <= 1000 && y is >= 0 and <= 1000)
                return true;
        }
        catch (JsonException) { }
        return false;
    }
}

/// <summary>
/// Runs one action: policy check, execute, then an independent read-back. A
/// success is returned only when that read-back passes. Failed variants are
/// recorded and never tried again in the same action.
/// </summary>
public sealed class TaskHarness
{
    private readonly IActionGateway _gateway;
    private readonly IApprovalPolicy _policy;
    private readonly LeaseManager? _leases;

    public TaskHarness(IActionGateway gateway, IApprovalPolicy policy, LeaseManager? leases = null)
    {
        _gateway = gateway;
        _policy = policy;
        _leases = leases;
    }

    public static string Fingerprint(string method, string target, Dictionary<string, object?>? args)
    {
        string canonical = JsonSerializer.Serialize(args ?? new Dictionary<string, object?>(), BridgeClient.Json);
        return $"{method.Trim().ToLowerInvariant()}|{(target ?? "").Trim().ToLowerInvariant()}|{canonical}";
    }

    private static Dictionary<string, object?> Merge(Dictionary<string, object?>? original, Dictionary<string, object?>? extra)
    {
        var merged = original is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(original);
        if (extra != null) foreach (var pair in extra) merged[pair.Key] = pair.Value;
        return merged;
    }

    public async Task<ActionOutcome> ExecuteAsync(PlannedAction action, string agent, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(action.Method)) return new ActionOutcome { Verified = false, BlockCode = "bad_action", Detail = "The action has no method." };
        var attempts = new List<ActionAttempt>();
        var failed = new HashSet<string>(StringComparer.Ordinal);
        var variants = MethodCatalog.Variants(action);
        foreach (var variant in variants)
        {
            ct.ThrowIfCancellationRequested();
            var args = Merge(action.Args, variant.AddArgs);
            string fingerprint = Fingerprint(variant.Method, action.Target, args);
            if (!failed.Add(fingerprint)) continue; // never repeat a failed method + target + arguments
            var candidate = action.CloneWith(variant.Method, args);
            bool approved;
            try { approved = await _policy.ApproveAsync(candidate, agent, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            if (!approved)
            {
                attempts.Add(new ActionAttempt(variant.Method, fingerprint, false, false, "Not approved by the user or no approval UI is open.", "not_approved"));
                return new ActionOutcome { Verified = false, Method = variant.Method, Detail = $"Not approved: {variant.Method} on {action.Target}. No further method was tried.", Attempts = attempts, BlockCode = "not_approved" };
            }

            IDisposable? lease = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(action.Resource) && _leases is not null)
                    lease = await _leases.AcquireAsync(action.Resource!, agent, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);

                ActionResult executed;
                try { executed = await _gateway.ExecuteAsync(candidate, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (BridgeException e) { executed = new ActionResult(false, e.Message, default, e.Code); }
                catch (Exception e) { executed = new ActionResult(false, $"{variant.Label} failed: {e.Message}", default, "exception"); }

                if (!executed.Ok)
                {
                    attempts.Add(new ActionAttempt(variant.Method, fingerprint, true, false, executed.Detail, executed.Code));
                    continue; // try a genuinely different method, not this one again
                }

                VerificationResult verified;
                try { verified = await _gateway.VerifyAsync(candidate, executed, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (BridgeException e) { verified = new VerificationResult(false, e.Message); }
                catch (Exception e) { verified = new VerificationResult(false, $"Read-back failed: {e.Message}"); }

                attempts.Add(new ActionAttempt(variant.Method, fingerprint, true, verified.Verified, verified.Verified ? verified.Detail : $"Executed, but read-back did not confirm it. {verified.Detail}", verified.Verified ? null : "unverified"));
                if (verified.Verified)
                {
                    return new ActionOutcome { Verified = true, Method = variant.Method, Detail = string.IsNullOrWhiteSpace(verified.Detail) ? executed.Detail : verified.Detail, Evidence = verified.Data, Attempts = attempts };
                }
                // Execution happened. If the read-back failed, do not repeat the same method; try the next variant.
            }
            finally { lease?.Dispose(); }
        }

        string summary = attempts.Count == 0
            ? $"No method is available for {action.Method} on {action.Target}."
            : $"{action.Target}: {attempts.Count} method(s) failed or could not be confirmed. Last: {attempts[^1].Detail}";
        return new ActionOutcome { Verified = false, Detail = summary, Attempts = attempts, BlockCode = "methods_exhausted" };
    }
}
