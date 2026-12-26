using System.Text.Json;
using Jarvis.Core.Bridge;
using Jarvis.Core.Memory;

namespace Jarvis.Core.Actions;

/// <summary>
/// Executes actions through the Python sidecar, plus local memory actions.
/// Execution and verification are separate calls on purpose.
/// </summary>
public sealed class BridgeActionGateway : IActionGateway
{
    private readonly BridgeClient _bridge;
    private readonly MemoryStore? _memory;

    public BridgeActionGateway(BridgeClient bridge, MemoryStore? memory = null)
    {
        _bridge = bridge;
        _memory = memory;
    }

    private static string Detail(JsonElement data, string fallback)
    {
        if (data.ValueKind == JsonValueKind.Object)
        {
            if (data.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String) return d.GetString() ?? fallback;
            if (data.TryGetProperty("note", out var n) && n.ValueKind == JsonValueKind.String) return n.GetString() ?? fallback;
        }
        return fallback;
    }

    private static bool IsOk(JsonElement data) => !(data.ValueKind == JsonValueKind.Object && data.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False);

    public async Task<ActionResult> ExecuteAsync(PlannedAction action, CancellationToken ct = default)
    {
        string method = action.Method.Trim().ToLowerInvariant();
        var args = action.Args ?? new Dictionary<string, object?>();
        if (method.StartsWith("memory.", StringComparison.Ordinal))
            return await ExecuteMemoryAsync(method, args, ct).ConfigureAwait(false);
        try
        {
            if (method.StartsWith("connector.", StringComparison.Ordinal))
            {
                string[] parts = method.Split('.', 3);
                if (parts.Length < 3 || parts[1].Length == 0 || parts[2].Length == 0)
                    return new ActionResult(false, "Connector actions look like connector.<id>.<action>.", default, "bad_action");
                var data = await _bridge.CallAsync("connectors.act", new Dictionary<string, object?> { ["connector_id"] = parts[1], ["action"] = parts[2], ["args"] = args }, TimeSpan.FromSeconds(240), ct).ConfigureAwait(false);
                bool ok = IsOk(data);
                return new ActionResult(ok, Detail(data, ok ? $"{parts[1]} {parts[2]} completed. Waiting for read-back." : $"{parts[1]} {parts[2]} did not complete."), data, ok ? null : "connector_failed");
            }
            if (method.StartsWith("browser.", StringComparison.Ordinal) || method.StartsWith("desktop.", StringComparison.Ordinal))
            {
                var data = await _bridge.CallAsync("automation.execute", new Dictionary<string, object?> { ["method"] = method, ["args"] = args }, TimeSpan.FromSeconds(240), ct).ConfigureAwait(false);
                bool ok = IsOk(data);
                return new ActionResult(ok, Detail(data, ok ? $"{method} completed. Waiting for read-back." : $"{method} did not complete."), data, ok ? null : "action_failed");
            }
        }
        catch (BridgeException e)
        {
            return new ActionResult(false, e.Message, default, e.Code);
        }
        return new ActionResult(false, $"Unknown action method '{action.Method}'. Use browser.*, desktop.*, connector.<id>.<action> or memory.*.", default, "unknown_method");
    }

    public async Task<VerificationResult> VerifyAsync(PlannedAction action, ActionResult execution, CancellationToken ct = default)
    {
        string method = action.Method.Trim().ToLowerInvariant();
        var args = action.Args ?? new Dictionary<string, object?>();
        if (method.StartsWith("memory.", StringComparison.Ordinal))
            return await VerifyMemoryAsync(method, args, execution, ct).ConfigureAwait(false);
        try
        {
            if (method.StartsWith("connector.", StringComparison.Ordinal))
            {
                string[] parts = method.Split('.', 3);
                if (parts.Length < 3) return new VerificationResult(false, "Bad connector action.");
                var data = await _bridge.CallAsync("connectors.verify", new Dictionary<string, object?> { ["connector_id"] = parts[1], ["action"] = parts[2], ["args"] = args, ["evidence"] = execution.Data }, TimeSpan.FromSeconds(120), ct).ConfigureAwait(false);
                bool verified = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("verified", out var v) && v.ValueKind == JsonValueKind.True;
                return new VerificationResult(verified, Detail(data, verified ? "Read-back confirmed the result." : "Read-back did not confirm the result."), data);
            }
            if (method.StartsWith("browser.", StringComparison.Ordinal))
            {
                if (method == "browser.parallel")
                    return new VerificationResult(false, "Parallel browser batches are not auto-verified. Use one verified action per tab or add explicit checks.");
                string? tabId = null;
                if (args.TryGetValue("tab_id", out var t) && t is not null) tabId = t.ToString();
                if (execution.Data.ValueKind == JsonValueKind.Object && execution.Data.TryGetProperty("tab_id", out var rt) && rt.ValueKind == JsonValueKind.String && rt.GetString() is { Length: > 0 } fromResult)
                    tabId = fromResult;
                var verifyArgs = new Dictionary<string, object?>();
                if (args.TryGetValue("profile", out var profile) && profile is not null) verifyArgs["profile"] = profile;
                if (!string.IsNullOrWhiteSpace(tabId)) verifyArgs["tab_id"] = tabId;
                verifyArgs["expect"] = action.Expect ?? new Dictionary<string, object?>();
                var data = await _bridge.CallAsync("automation.verify", new Dictionary<string, object?> { ["method"] = "browser", ["args"] = verifyArgs }, TimeSpan.FromSeconds(90), ct).ConfigureAwait(false);
                bool verified = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("verified", out var v) && v.ValueKind == JsonValueKind.True;
                string detail = "Page read-back confirmed the expected state.";
                if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("checks", out var checks) && checks.ValueKind == JsonValueKind.Array)
                {
                    var failed = checks.EnumerateArray().Where(c => !(c.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)).Select(c => c.TryGetProperty("name", out var n) ? n.GetString() : "check").ToList();
                    if (failed.Count > 0) detail = "Page read-back failed: " + string.Join(", ", failed) + ".";
                }
                return new VerificationResult(verified, detail, data);
            }
            if (method.StartsWith("desktop.", StringComparison.Ordinal))
            {
                var verifyArgs = new Dictionary<string, object?> { ["expect"] = action.Expect ?? new Dictionary<string, object?>() };
                var data = await _bridge.CallAsync("automation.verify", new Dictionary<string, object?> { ["method"] = "desktop", ["args"] = verifyArgs }, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
                bool verified = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("verified", out var v) && v.ValueKind == JsonValueKind.True;
                return new VerificationResult(verified, verified ? "Desktop read-back confirmed the expected window state." : "Desktop read-back did not confirm the expected window state. Add expect.title_contains for a real check.", data);
            }
        }
        catch (BridgeException e)
        {
            return new VerificationResult(false, e.Message);
        }
        return new VerificationResult(false, $"Nothing can verify '{action.Method}'.");
    }

    private static string ScopeOf(Dictionary<string, object?> args) => args.TryGetValue("namespace", out var ns) && ns is not null ? ns.ToString()! : "shared";

    private async Task<ActionResult> ExecuteMemoryAsync(string method, Dictionary<string, object?> args, CancellationToken ct)
    {
        if (_memory is null) return new ActionResult(false, "Memory is not attached to this action gateway.", default, "no_memory");
        try
        {
            if (method == "memory.remember")
            {
                string ns = ScopeOf(args);
                string key = args.TryGetValue("key", out var k) ? k?.ToString() ?? "" : "";
                string content = args.TryGetValue("content", out var c) ? c?.ToString() ?? "" : "";
                string tags = args.TryGetValue("tags", out var t) ? t?.ToString() ?? "" : "";
                double importance = 0.5;
                if (args.TryGetValue("importance", out var imp) && imp is not null) double.TryParse(imp.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out importance);
                var stored = await _memory.RememberAsync(ns, key, content, tags, importance, "agent", ct).ConfigureAwait(false);
                var evidence = JsonSerializer.SerializeToElement(new { ns, key, content = stored.Content });
                return new ActionResult(true, $"Remembered '{key}' in {ns}.", evidence);
            }
            if (method == "memory.forget")
            {
                string ns = ScopeOf(args);
                string key = args.TryGetValue("key", out var k) ? k?.ToString() ?? "" : "";
                bool removed = await _memory.ForgetAsync(ns, key, ct).ConfigureAwait(false);
                var evidence = JsonSerializer.SerializeToElement(new { ns, key, removed });
                return new ActionResult(true, removed ? $"Forgot '{key}' in {ns}." : $"No memory '{key}' existed in {ns}.", evidence);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new ActionResult(false, e.Message, default, "memory_failed");
        }
        return new ActionResult(false, $"Unknown memory action '{method}'.", default, "unknown_method");
    }

    private async Task<VerificationResult> VerifyMemoryAsync(string method, Dictionary<string, object?> args, ActionResult execution, CancellationToken ct)
    {
        if (_memory is null) return new VerificationResult(false, "Memory is not attached.");
        string ns = ScopeOf(args);
        string key = args.TryGetValue("key", out var k) ? k?.ToString() ?? "" : "";
        var stored = await _memory.GetAsync(ns, key, ct).ConfigureAwait(false);
        if (method == "memory.remember")
        {
            string content = args.TryGetValue("content", out var c) ? (c?.ToString() ?? "").Trim() : "";
            bool ok = stored is not null && stored.Content == (content.Length > 20000 ? content[..20000] : content);
            return new VerificationResult(ok, ok ? "Memory was read back from the database." : "Memory was not found on read-back.");
        }
        if (method == "memory.forget")
        {
            bool ok = stored is null;
            return new VerificationResult(ok, ok ? "Memory is gone on read-back." : "Memory still exists on read-back.");
        }
        return new VerificationResult(false, "No read-back for this memory action.");
    }
}
