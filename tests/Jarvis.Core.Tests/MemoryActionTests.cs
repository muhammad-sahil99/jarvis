using Jarvis.Core.Actions;
using Jarvis.Core.Bridge;
using Jarvis.Core.Memory;

namespace Jarvis.Core.Tests;

public class MemoryActionTests
{
    [Fact]
    public async Task Memory_remember_recall_forget_go_through_the_verified_action_harness()
    {
        var memory = new MemoryStore(TestWorkspace.NewDbPath("actions"));
        var gateway = new BridgeActionGateway(new BridgeClient(), memory);
        var harness = new TaskHarness(gateway, new AutoApprovePolicy());

        var remember = new PlannedAction
        {
            Method = "memory.remember", Target = "theme preference", Risk = "write",
            Args = new() { ["namespace"] = "shared", ["key"] = "pref.theme", ["content"] = "The user prefers a dark cockpit theme.", ["tags"] = "preference", ["importance"] = 0.8 },
        };
        var saved = await harness.ExecuteAsync(remember, "Scribe");
        Assert.True(saved.Verified);
        Assert.Equal("memory.remember", saved.Method);
        var stored = await memory.GetAsync("shared", "pref.theme");
        Assert.NotNull(stored);
        Assert.Equal("The user prefers a dark cockpit theme.", stored!.Content);

        var recalled = await memory.RecallAsync("dark cockpit theme", new[] { "shared" }, 5);
        Assert.Contains(recalled, e => e.Key == "pref.theme" && e.Namespace == "shared");
        Assert.DoesNotContain(await memory.RecallAsync("dark cockpit theme", new[] { "agent:Other" }, 5), e => e.Key == "pref.theme");

        var forget = new PlannedAction { Method = "memory.forget", Target = "theme preference", Risk = "write", Args = new() { ["namespace"] = "shared", ["key"] = "pref.theme" } };
        var forgotten = await harness.ExecuteAsync(forget, "Scribe");
        Assert.True(forgotten.Verified);
        Assert.Null(await memory.GetAsync("shared", "pref.theme"));
    }

    [Fact]
    public async Task Secrets_are_refused_by_memory_and_never_stored()
    {
        var memory = new MemoryStore(TestWorkspace.NewDbPath("secrets"));
        var gateway = new BridgeActionGateway(new BridgeClient(), memory);
        var harness = new TaskHarness(gateway, new AutoApprovePolicy());
        const string secret = "sk-abcdefghijklmnopqrstuvwx1234";
        var action = new PlannedAction
        {
            Method = "memory.remember", Target = "api note", Risk = "write",
            Args = new() { ["namespace"] = "shared", ["key"] = "note.api", ["content"] = "My OpenAI key is " + secret },
        };

        var outcome = await harness.ExecuteAsync(action, "Scribe");

        Assert.False(outcome.Verified);
        Assert.Equal("methods_exhausted", outcome.BlockCode);
        var attempt = Assert.Single(outcome.Attempts);
        Assert.Contains("Do not store keys", attempt.Detail);
        Assert.DoesNotContain(secret, outcome.Detail);
        Assert.Null(await memory.GetAsync("shared", "note.api"));
    }

    [Fact]
    public async Task Unknown_action_methods_are_rejected_without_execution()
    {
        var memory = new MemoryStore(TestWorkspace.NewDbPath("unknown"));
        var gateway = new BridgeActionGateway(new BridgeClient(), memory);
        var harness = new TaskHarness(gateway, new AutoApprovePolicy());
        var outcome = await harness.ExecuteAsync(new PlannedAction { Method = "shell.exec", Target = "rm", Args = new() { ["cmd"] = "rm -rf /" }, Risk = "delete" }, "Chef");
        Assert.False(outcome.Verified);
        Assert.Equal("methods_exhausted", outcome.BlockCode);
        Assert.Contains("Unknown action method", outcome.Attempts[0].Detail);
    }
}
