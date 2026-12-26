using System.Collections.Concurrent;
using System.Text.Json;
using Jarvis.Core.Actions;
using Jarvis.Core.Agents;
using Jarvis.Core.Memory;

namespace Jarvis.Core.Tests;

public class AgentTeamTests
{
    private sealed class RouterBrain : IAgentBrain
    {
        private readonly Dictionary<string, Func<AgentTurnContext, AgentDecision>> _handlers = new(StringComparer.OrdinalIgnoreCase);
        public RouterBrain On(string name, Func<AgentTurnContext, AgentDecision> handler) { _handlers[name] = handler; return this; }
        public Task<AgentDecision> DecideAsync(AgentTurnContext context, CancellationToken ct = default)
        {
            if (!_handlers.TryGetValue(context.Profile.Name, out var handler))
                throw new InvalidOperationException("No scripted decision for " + context.Profile.Name);
            return Task.FromResult(handler(context));
        }
    }

    private sealed class RecordingGateway : IActionGateway
    {
        public ConcurrentQueue<string> Executed { get; } = new();
        public Func<PlannedAction, ActionResult> Execute { get; set; } = _ => new ActionResult(true, "executed");
        public Func<PlannedAction, ActionResult, VerificationResult> Verify { get; set; } = (_, _) => new VerificationResult(true, "read-back confirmed");
        public Task<ActionResult> ExecuteAsync(PlannedAction action, CancellationToken ct = default) { Executed.Enqueue(action.Method); return Task.FromResult(Execute(action)); }
        public Task<VerificationResult> VerifyAsync(PlannedAction action, ActionResult execution, CancellationToken ct = default) => Task.FromResult(Verify(action, execution));
    }

    private static string Summary(AgentMessage message)
    {
        if (message.Payload.ValueKind == JsonValueKind.Object && message.Payload.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String) return s.GetString() ?? "";
        return message.Payload.ToString();
    }

    private static string Goal(AgentMessage message)
    {
        if (message.Payload.ValueKind == JsonValueKind.Object && message.Payload.TryGetProperty("goal", out var g) && g.ValueKind == JsonValueKind.String) return g.GetString() ?? "";
        return message.Payload.ToString();
    }

    [Fact]
    public async Task Chef_answers_quick_requests_and_keeps_the_shared_conversation()
    {
        var memory = new MemoryStore(TestWorkspace.NewDbPath("chef"));
        var gateway = new RecordingGateway();
        var harness = new TaskHarness(gateway, new AutoApprovePolicy());
        var brain = new RouterBrain().On("Chef", ctx => new AgentDecision { Done = true, Final = "At your service." });
        var spoken = new ConcurrentQueue<string>();
        await using var system = new AgentTeamSystem(brain, harness, memory);
        system.UserFacing += text => spoken.Enqueue(text);

        string reply = await system.AskChefAsync("Hello Jarvis").WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("At your service.", reply);
        Assert.Empty(spoken.ToArray()); // a direct reply is returned to the caller, not also broadcast as a duplicate
        Assert.Equal(7, system.GetAgents().Count);
        var chef = system.InspectAgent("Chef");
        Assert.Equal("Idle", chef.State);
        Assert.False(chef.IsBusy);
        Assert.Equal("", chef.LastVerifiedResult); // a chat answer is not an action result
        var recent = await memory.RecentShortTermAsync("main", 10);
        Assert.Contains(recent, e => e.Role == "user" && e.Content == "Hello Jarvis");
        Assert.Contains(recent, e => e.Role == "assistant" && e.Content == "At your service.");
        var shared = await memory.RecallAsync("At your service", new[] { "shared" }, 5);
        Assert.Contains(shared, e => e.Tags.Contains("agent-result") && e.Content.Contains("At your service."));
    }

    [Fact]
    public async Task Chef_forms_a_team_with_a_leader_and_aggregates_verified_results()
    {
        var memory = new MemoryStore(TestWorkspace.NewDbPath("team"));
        var gateway = new RecordingGateway
        {
            Verify = (a, _) => a.Method == "browser.open_tab"
                ? new VerificationResult(true, "Read-back confirmed: Example Domain is open.", JsonSerializer.SerializeToElement(new { tab_id = "tab-example-1", title = "Example Domain" }))
                : new VerificationResult(true, "Slack accepted the message and history contains it."),
        };
        var harness = new TaskHarness(gateway, new AutoApprovePolicy());
        int workerResults = 0;
        var receivedSummaries = new List<string>();
        var teamGoal = "Check two sources for the launch note";

        var brain = new RouterBrain()
            .On("Chef", ctx =>
            {
                if (ctx.Inbox.Any(m => m.Kind == "result"))
                    return new AgentDecision { Done = true, Final = "Team result: " + string.Join(" | ", ctx.Inbox.Where(m => m.Kind == "result").Select(Summary)) };
                if (ctx.Inbox.Any(m => m.Kind == "user.message"))
                    return new AgentDecision
                    {
                        Say = "Team is on it.",
                        FormTeam = new TeamPlan
                        {
                            Goal = teamGoal, Leader = "Maya",
                            Members =
                            {
                                new TeamMemberPlan { Name = "Maya", Role = AgentRoles.TeamLeader, Task = "Lead the effort" },
                                new TeamMemberPlan { Name = "Leo", Role = AgentRoles.Researcher, Task = "Find one fact on Example Domain" },
                                new TeamMemberPlan { Name = "Ivy", Role = AgentRoles.BrowserPilot, Task = "Post the update to #ops" },
                            },
                        },
                    };
                return new AgentDecision { Say = "Standing by." };
            })
            .On("Maya", ctx =>
            {
                if (ctx.Inbox.Any(m => m.Kind == "task.assign"))
                    return new AgentDecision
                    {
                        Say = "Assigning both tasks.",
                        Delegations =
                        {
                            new Delegation { To = "Leo", Title = "Research Example Domain", Goal = "Open Example Domain and report its heading." },
                            new Delegation { To = "Ivy", Title = "Notify ops channel", Goal = "Send the launch-ready update to #ops." },
                        },
                    };
                lock (receivedSummaries)
                {
                    foreach (var result in ctx.Inbox.Where(m => m.Kind == "result"))
                    {
                        workerResults++;
                        receivedSummaries.Add(result.From + ": " + Summary(result));
                    }
                    if (workerResults >= 2) return new AgentDecision { Done = true, Final = "Combined findings -> " + string.Join(" | ", receivedSummaries) + " [all results received]" };
                }
                return new AgentDecision { Say = "One result in, waiting for the other." };
            })
            .On("Leo", ctx =>
            {
                if (ctx.Inbox.Any(m => m.Kind == "task.assign"))
                    return new AgentDecision
                    {
                        Actions = { new PlannedAction { Method = "browser.open_tab", Target = "Example Domain", Args = new() { ["url"] = "https://example.com/" }, Expect = new() { ["title_contains"] = "Example Domain" }, Risk = "read" } },
                        Done = true, Final = "Example Domain says it is for use in illustrative examples.",
                    };
                return new AgentDecision { Say = "Nothing to do." };
            })
            .On("Ivy", ctx =>
            {
                if (ctx.Inbox.Any(m => m.Kind == "task.assign"))
                    return new AgentDecision
                    {
                        Actions = { new PlannedAction { Method = "connector.slack.send_message", Target = "#ops", Args = new() { ["channel"] = "#ops", ["text"] = "Launch note is ready." }, Risk = "send" } },
                        Done = true, Final = "Posted the update in #ops.",
                    };
                return new AgentDecision { Say = "Nothing to do." };
            });

        var spoken = new ConcurrentQueue<string>();
        var finalSpoken = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var history = new ConcurrentQueue<AgentSnapshot>();
        await using var system = new AgentTeamSystem(brain, harness, memory);
        system.UserFacing += text => { spoken.Enqueue(text); if (text.StartsWith("Team result:")) finalSpoken.TrySetResult(text); };
        system.AgentUpdated += snapshot => history.Enqueue(snapshot);

        string firstReply = await system.AskChefAsync("Please check two sources for the launch note").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Team is on it.", firstReply);
        string final = await finalSpoken.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains("Combined findings", final);
        Assert.Contains("Leo: Example Domain says it is for use in illustrative examples.", final);
        Assert.Contains("Ivy: Posted the update in #ops.", final);

        var team = Assert.Single(system.GetTeams());
        Assert.Equal(teamGoal, team.Goal);
        Assert.Equal("Maya", team.Leader);
        Assert.Equal(new[] { "Maya", "Leo", "Ivy" }, team.Members);
        await TestWorkspace.WaitUntilAsync(() => team.Status == "done", "team status done");
        List<TeamTask> tasks;
        lock (team.SyncRoot) tasks = team.Tasks.Select(t => new TeamTask { Id = t.Id, Title = t.Title, AssignedTo = t.AssignedTo, AssignedBy = t.AssignedBy, Status = t.Status, Result = t.Result }).ToList();
        Assert.Equal(3, tasks.Count);
        Assert.All(tasks, t => Assert.Equal(TeamTaskStatus.Done, t.Status));
        var leadTask = tasks.Single(t => t.AssignedTo == "Maya");
        Assert.Equal("Chef", leadTask.AssignedBy);
        Assert.Contains("Example Domain", tasks.Single(t => t.AssignedTo == "Leo").Result);
        Assert.Contains("Posted the update", tasks.Single(t => t.AssignedTo == "Ivy").Result);
        Assert.Contains("Combined findings", leadTask.Result ?? "");

        // The leader is ready for inspection at any time, and the board shows the leader's own final result.
        var leo = system.InspectAgent("Leo");
        Assert.Equal("Idle", leo.State);
        Assert.False(leo.IsBusy);
        Assert.Equal("Maya", leo.Leader);
        Assert.Equal(team.Id, leo.TeamId);
        Assert.False(leo.IsLeader);
        Assert.Contains("Read-back confirmed: Example Domain is open.", leo.LastVerifiedResult);
        Assert.Contains(history, s => s.Name == "Leo" && s.CurrentWork.StartsWith("browser.open_tab"));
        Assert.Contains(history, s => s.Name == "Maya" && s.IsLeader);
        var maya = system.InspectAgent("Maya");
        Assert.True(maya.IsLeader);
        Assert.Equal("Idle", maya.State);

        var asked = system.AskStatus("Chef", "Leo", "What did you find?");
        Assert.Equal("Leo", asked.Name);
        Assert.Equal("Idle", asked.State);
        Assert.Equal(AgentRoles.Chef, system.InspectAgent("Chef").Role);

        // Verified actions happened exactly once, in the workers' own turns.
        Assert.Equal(new[] { "browser.open_tab", "connector.slack.send_message" }, gateway.Executed.OrderBy(x => x == "browser.open_tab" ? 0 : 1).ToArray());

        // Shared, team and private memory stayed in their namespaces.
        var teamMemories = await memory.RecallAsync("Example Domain illustrative examples", new[] { "shared", "team:" + team.Id }, 8);
        Assert.Contains(teamMemories, e => e.Namespace == "team:" + team.Id && e.Content.Contains("Result from Leo"));
        Assert.Contains(teamMemories, e => e.Key.StartsWith("result:Ivy"));
        var privateLeo = await memory.RecentShortTermAsync("agent:Leo", 5);
        Assert.Contains(privateLeo, e => e.Role == "assistant" && e.Content.Contains("tab_id="));
        Assert.DoesNotContain(privateLeo, e => e.Content.Contains("Ivy"));
        var privateIvy = await memory.RecentShortTermAsync("agent:Ivy", 5);
        Assert.Contains(privateIvy, e => e.Content.Contains("Posted the update"));
        var chefRecent = await memory.RecentShortTermAsync("main", 10);
        Assert.Contains(chefRecent, e => e.Role == "assistant" && e.Content.StartsWith("Team result:"));
    }

    [Fact]
    public async Task Failed_methods_escalate_once_to_a_leader_and_the_retry_uses_a_new_method()
    {
        var memory = new MemoryStore(TestWorkspace.NewDbPath("help"));
        var gateway = new RecordingGateway
        {
            Execute = a => a.Method == "browser.dom_click"
                ? new ActionResult(false, "The control vanished before the committed click.", default, "target_not_found")
                : new ActionResult(true, a.Method + " executed"),
            Verify = (a, _) => a.Method switch
            {
                "browser.press" => new VerificationResult(true, "Enter sent the message; the text is in the chat."),
                "browser.click" => new VerificationResult(false, "Page read-back failed: text_contains."),
                "desktop.click" => new VerificationResult(false, "Window title did not change."),
                _ => new VerificationResult(false, "unexpected method"),
            },
        };
        var harness = new TaskHarness(gateway, new AutoApprovePolicy());
        int helpRequests = 0;
        int mayaResults = 0;

        var brain = new RouterBrain()
            .On("Chef", ctx =>
            {
                if (ctx.Inbox.Any(m => m.Kind == "result")) return new AgentDecision { Done = true, Final = "Recovered: " + string.Join(" ", ctx.Inbox.Where(m => m.Kind == "result").Select(Summary)) };
                return new AgentDecision
                {
                    Say = "On it with a small team.",
                    FormTeam = new TeamPlan
                    {
                        Goal = "Send the confirmation in WhatsApp", Leader = "Maya",
                        Members =
                        {
                            new TeamMemberPlan { Name = "Maya", Role = AgentRoles.TeamLeader, Task = "Lead" },
                            new TeamMemberPlan { Name = "Leo", Role = AgentRoles.BrowserPilot, Task = "Press Send" },
                        },
                    },
                };
            })
            .On("Maya", ctx =>
            {
                if (ctx.Inbox.Any(m => m.Kind == "help.request"))
                {
                    Interlocked.Increment(ref helpRequests);
                    return new AgentDecision
                    {
                        Say = "Leo is stuck after three failed methods. Telling him to press Enter instead.",
                        Messages = { new OutgoingMessage { To = "Leo", Kind = "help.reply", Payload = new Dictionary<string, object?> { ["advice"] = "Use browser.press Enter on tab t9; do not retry the click methods." } } },
                    };
                }
                if (ctx.Inbox.Any(m => m.Kind == "result"))
                {
                    Interlocked.Increment(ref mayaResults);
                    return new AgentDecision { Done = true, Final = "Sent with Enter after coaching. " + string.Join(" ", ctx.Inbox.Where(m => m.Kind == "result").Select(Summary)) };
                }
                return new AgentDecision { Say = "Assigning the click to Leo.", Delegations = { new Delegation { To = "Leo", Title = "Press Send in chat", Goal = "Click Send in the open WhatsApp chat." } } };
            })
            .On("Leo", ctx =>
            {
                if (ctx.Inbox.Any(m => m.Kind == "help.reply"))
                    return new AgentDecision
                    {
                        Actions = { new PlannedAction { Method = "browser.press", Target = "Enter key", Args = new() { ["tab_id"] = "t9", ["keys"] = "Enter" }, Expect = new() { ["text_contains"] = new[] { "Confirmed" } }, Risk = "write" } },
                        Done = true, Final = "Sent after help by pressing Enter.",
                    };
                if (ctx.Inbox.Any(m => m.Kind == "task.assign"))
                    return new AgentDecision
                    {
                        Actions = { new PlannedAction { Method = "browser.click", Target = "Send button", Args = new() { ["tab_id"] = "t9", ["name"] = "Send", ["fallback_point"] = new Dictionary<string, object?> { ["x"] = 110, ["y"] = 420 } }, Expect = new() { ["text_contains"] = new[] { "Confirmed" } }, Risk = "write" } },
                        Done = true, Final = "Clicked Send.",
                    };
                return new AgentDecision { Say = "Waiting for instructions." };
            });

        var snapshots = new ConcurrentQueue<AgentSnapshot>();
        var finalSpoken = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var system = new AgentTeamSystem(brain, harness, memory);
        system.AgentUpdated += snapshot => snapshots.Enqueue(snapshot);
        system.UserFacing += text => { if (text.StartsWith("Recovered:")) finalSpoken.TrySetResult(text); };

        Assert.Equal("On it with a small team.", await system.AskChefAsync("Send the confirmation").WaitAsync(TimeSpan.FromSeconds(5)));
        string final = await finalSpoken.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("Recovered: Sent with Enter after coaching. Sent after help by pressing Enter.", final);
        Assert.Equal(1, helpRequests);
        Assert.Equal(1, mayaResults);

        // Exactly one attempt per distinct method; the failed click methods were never called again.
        Assert.Equal(new[] { "browser.click", "browser.dom_click", "desktop.click", "browser.press" }, gateway.Executed.ToArray());
        Assert.Contains(snapshots, s => s.Name == "Leo" && s.State == "WaitingOnAgent" && s.WaitingOn == "Maya" && s.FailedAttempts == 3 && s.CurrentWork.Contains("Waiting for help from Maya"));
        var leo = system.InspectAgent("Leo");
        Assert.Equal("Idle", leo.State);
        Assert.Equal("", leo.WaitingOn);
        Assert.Equal(3, leo.FailedAttempts);
        Assert.Contains("Enter sent the message", leo.LastVerifiedResult);

        var team = Assert.Single(system.GetTeams());
        await TestWorkspace.WaitUntilAsync(() => team.Status == "done", "team status done");
        List<TeamTask> tasks;
        lock (team.SyncRoot) tasks = team.Tasks.Select(t => new TeamTask { Id = t.Id, Title = t.Title, AssignedTo = t.AssignedTo, AssignedBy = t.AssignedBy, Status = t.Status, Result = t.Result }).ToList();
        Assert.All(tasks, t => Assert.Equal(TeamTaskStatus.Done, t.Status));
        var leoTask = tasks.Single(t => t.AssignedTo == "Leo");
        Assert.Equal("Maya", leoTask.AssignedBy);
        Assert.Contains("Sent after help", leoTask.Result);
    }
}
