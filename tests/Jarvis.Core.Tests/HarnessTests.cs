using Jarvis.Core.Actions;

namespace Jarvis.Core.Tests;

public class HarnessTests
{
    private sealed class ScriptedGateway : IActionGateway
    {
        public List<string> ExecutedMethods { get; } = new();
        public List<string> VerifiedMethods { get; } = new();
        public Func<PlannedAction, ActionResult> Execute { get; set; } = _ => new ActionResult(true, "executed");
        public Func<PlannedAction, ActionResult, VerificationResult> Verify { get; set; } = (_, _) => new VerificationResult(true, "read-back passed");

        public Task<ActionResult> ExecuteAsync(PlannedAction action, CancellationToken ct = default)
        {
            lock (ExecutedMethods) ExecutedMethods.Add(action.Method);
            return Task.FromResult(Execute(action));
        }

        public Task<VerificationResult> VerifyAsync(PlannedAction action, ActionResult execution, CancellationToken ct = default)
        {
            lock (VerifiedMethods) VerifiedMethods.Add(action.Method);
            return Task.FromResult(Verify(action, execution));
        }
    }

    private sealed class CountingPolicy : IApprovalPolicy
    {
        private readonly bool _answer;
        public int Calls { get; private set; }
        public CountingPolicy(bool answer) { _answer = answer; }
        public Task<bool> ApproveAsync(PlannedAction action, string agent, CancellationToken ct = default) { Calls++; return Task.FromResult(_answer); }
    }

    private static PlannedAction Click(bool fallback = true)
    {
        var args = new Dictionary<string, object?> { ["tab_id"] = "tab-1", ["name"] = "Send" };
        if (fallback) args["fallback_point"] = new Dictionary<string, object?> { ["x"] = 120, ["y"] = 340 };
        return new PlannedAction { Method = "browser.click", Target = "Send button", Args = args, Risk = "write" };
    }

    [Fact]
    public async Task Success_is_returned_only_after_read_back_passes()
    {
        var gateway = new ScriptedGateway
        {
            Execute = _ => new ActionResult(true, "Clicked Send"),
            Verify = (_, _) => new VerificationResult(true, "Page shows the sent text."),
        };
        var harness = new TaskHarness(gateway, new AutoApprovePolicy());

        var outcome = await harness.ExecuteAsync(Click(), "Pilot");

        Assert.True(outcome.Verified);
        Assert.Equal("browser.click", outcome.Method);
        Assert.Equal("Page shows the sent text.", outcome.Detail);
        Assert.Equal(new[] { "browser.click" }, gateway.ExecutedMethods);
        Assert.Equal(new[] { "browser.click" }, gateway.VerifiedMethods);
        Assert.Single(outcome.Attempts);
        Assert.True(outcome.Attempts[0].Verified);
    }

    [Fact]
    public async Task Executed_but_unconfirmed_result_falls_back_to_a_different_method()
    {
        var gateway = new ScriptedGateway
        {
            Execute = _ => new ActionResult(true, "Executed"),
            Verify = (a, _) => a.Method == "browser.click"
                ? new VerificationResult(false, "Page read-back failed: text_contains.")
                : new VerificationResult(true, "DOM click confirmed."),
        };
        var harness = new TaskHarness(gateway, new AutoApprovePolicy());

        var outcome = await harness.ExecuteAsync(Click(), "Pilot");

        Assert.True(outcome.Verified);
        Assert.Equal("browser.dom_click", outcome.Method);
        Assert.Equal(new[] { "browser.click", "browser.dom_click" }, gateway.ExecutedMethods);
        Assert.Equal(new[] { "browser.click", "browser.dom_click" }, gateway.VerifiedMethods);
        Assert.Equal(2, outcome.Attempts.Count);
        Assert.False(outcome.Attempts[0].Verified);
        Assert.True(outcome.Attempts[1].Verified);
        Assert.Contains("Executed, but read-back did not confirm it", outcome.Attempts[0].Detail);
    }

    [Fact]
    public async Task Failed_methods_are_never_repeated_and_all_failures_are_reported()
    {
        var gateway = new ScriptedGateway
        {
            Execute = _ => new ActionResult(true, "Executed"),
            Verify = (_, _) => new VerificationResult(false, "Still not there."),
        };
        var policy = new CountingPolicy(true);
        var harness = new TaskHarness(gateway, policy);

        var outcome = await harness.ExecuteAsync(Click(), "Pilot");

        Assert.False(outcome.Verified);
        Assert.Equal("methods_exhausted", outcome.BlockCode);
        Assert.Equal(new[] { "browser.click", "browser.dom_click", "desktop.click" }, gateway.ExecutedMethods);
        Assert.Equal(3, outcome.Attempts.Count);
        Assert.Equal(3, outcome.Attempts.Select(a => a.Method).Distinct().Count());
        Assert.Equal(3, outcome.Attempts.Select(a => a.Fingerprint).Distinct().Count());
        Assert.Equal(3, policy.Calls);
        Assert.Contains("3 method(s) failed", outcome.Detail);
    }

    [Fact]
    public async Task Denied_approval_executes_nothing_and_tries_no_other_method()
    {
        var gateway = new ScriptedGateway();
        var harness = new TaskHarness(gateway, new CountingPolicy(false));
        var action = new PlannedAction { Method = "connector.whatsapp.send_message", Target = "Mom", Args = new() { ["to"] = "Mom", ["text"] = "Hi" }, Risk = "send" };

        var outcome = await harness.ExecuteAsync(action, "Relay");

        Assert.False(outcome.Verified);
        Assert.Equal("not_approved", outcome.BlockCode);
        Assert.Empty(gateway.ExecutedMethods);
        Assert.Empty(gateway.VerifiedMethods);
        var attempt = Assert.Single(outcome.Attempts);
        Assert.False(attempt.Executed);
    }

    [Fact]
    public async Task Gateway_exception_in_one_method_escalates_to_the_next()
    {
        var gateway = new ScriptedGateway
        {
            Execute = a => a.Method == "browser.dom_click" ? throw new InvalidOperationException("CDP control world missing") : new ActionResult(true, "ok"),
            Verify = (a, _) => a.Method == "desktop.click" ? new VerificationResult(true, "confirmed") : new VerificationResult(false, "not confirmed"),
        };
        var harness = new TaskHarness(gateway, new AutoApprovePolicy());

        var outcome = await harness.ExecuteAsync(Click(), "Pilot");

        Assert.True(outcome.Verified);
        Assert.Equal("desktop.click", outcome.Method);
        Assert.Contains("CDP control world missing", outcome.Attempts[1].Detail);
    }

    [Fact]
    public async Task WhatsApp_send_ladder_switches_to_enter_key_and_skips_it_for_drafts()
    {
        var send = new PlannedAction { Method = "connector.whatsapp.send_message", Target = "Mom", Args = new() { ["to"] = "Mom", ["text"] = "Hi", ["draft_only"] = false }, Risk = "send" };
        var sendLadder = MethodCatalog.Variants(send).Select(v => (v.Method, ViaEnter: v.AddArgs != null && v.AddArgs.TryGetValue("via_enter", out var v1) && v1 is true)).ToList();
        Assert.Equal(1, sendLadder.Count(x => x.ViaEnter));
        Assert.Equal("connector.whatsapp.send_message", sendLadder[1].Method);

        var draft = new PlannedAction { Method = "connector.whatsapp.send_message", Target = "Mom", Args = new() { ["to"] = "Mom", ["text"] = "Hi", ["draft_only"] = true }, Risk = "send" };
        Assert.Single(MethodCatalog.Variants(draft));
    }

    [Fact]
    public void Fingerprint_changes_with_method_and_target_and_ignores_whitespace_case()
    {
        string a = TaskHarness.Fingerprint("browser.click", " Send ", new() { ["tab_id"] = "t1" });
        string b = TaskHarness.Fingerprint("BROWSER.CLICK", "send", new() { ["tab_id"] = "t1" });
        string c = TaskHarness.Fingerprint("browser.dom_click", "send", new() { ["tab_id"] = "t1" });
        string d = TaskHarness.Fingerprint("browser.click", "send", new() { ["tab_id"] = "t1", ["extra"] = 1 });
        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
        Assert.NotEqual(a, d);
    }

    [Fact]
    public async Task Approval_broker_waits_for_ui_and_refuses_when_nobody_can_approve()
    {
        var action = new PlannedAction { Method = "connector.whatsapp.send_message", Target = "Mom", Risk = "send" };
        var unobserved = new ApprovalBroker();
        Assert.False(await unobserved.ApproveAsync(action, "Chef")); // must not hang or silently approve
        Assert.True(await unobserved.ApproveAsync(new PlannedAction { Method = "browser.read", Target = "page", Risk = "read" }, "Chef"));

        var broker = new ApprovalBroker();
        ApprovalRequest? seen = null;
        broker.Requested += request => { seen = request; _ = Task.Run(async () => { await Task.Delay(30); broker.Resolve(request.Id, true); }); };
        Assert.True(await broker.ApproveAsync(action, "Chef"));
        Assert.NotNull(seen);
        Assert.Equal("send", seen!.Risk);
        Assert.Equal(0, broker.PendingCount);

        var denying = new ApprovalBroker();
        denying.Requested += request => { _ = Task.Run(async () => { await Task.Delay(20); denying.Resolve(request.Id, false); }); };
        Assert.False(await denying.ApproveAsync(action, "Chef"));
        Assert.Equal(0, denying.PendingCount);
    }

    [Fact]
    public async Task Leases_serialize_agents_on_one_resource_without_blocking_other_resources()
    {
        var leases = new LeaseManager();
        var first = await leases.AcquireAsync("whatsapp:personal", "Relay");
        Assert.Equal("Relay", leases.Holders["whatsapp:personal"]);

        var secondAcquired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = Task.Run(async () =>
        {
            using var second = await leases.AcquireAsync("whatsapp:personal", "CommsHelper");
            secondAcquired.TrySetResult(true);
        });
        using var other = await leases.AcquireAsync("browser:tab-2", "Pilot"); // a different resource is free
        await Task.Delay(80);
        Assert.False(secondAcquired.Task.IsCompleted);
        Assert.Equal("Relay", leases.Holders["whatsapp:personal"]);

        first.Dispose();
        await secondAcquired.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await waiting;
        Assert.False(leases.Holders.ContainsKey("whatsapp:personal"));
    }
}
