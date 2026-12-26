using System.Text.Json;
using Jarvis.Core.Actions;
using Jarvis.Core.Memory;

namespace Jarvis.Core.Agents;

public static class AgentRoles
{
    public const string Chef = "chef";
    public const string Researcher = "researcher";
    public const string BrowserPilot = "browser_pilot";
    public const string DesktopOperator = "desktop_operator";
    public const string Comms = "comms";
    public const string MemoryKeeper = "memory_keeper";
    public const string Verifier = "verifier";
    public const string TeamLeader = "team_leader";
    public const string Worker = "worker";
}

public static class AgentRoster
{
    public static readonly (string Name, string Role)[] DefaultAgents =
    {
        ("Atlas", AgentRoles.Researcher), ("Pilot", AgentRoles.BrowserPilot), ("Operator", AgentRoles.DesktopOperator),
        ("Relay", AgentRoles.Comms), ("Scribe", AgentRoles.MemoryKeeper), ("Verifier", AgentRoles.Verifier),
    };

    public static readonly string[] Roles =
    {
        AgentRoles.Researcher, AgentRoles.BrowserPilot, AgentRoles.DesktopOperator, AgentRoles.Comms, AgentRoles.MemoryKeeper, AgentRoles.Verifier,
    };

    public static string InstructionsFor(string role) => role switch
    {
        AgentRoles.Chef => "You are the Chef. You are the only agent that speaks to the user. Understand the request, answer quickly, and for big or parallel work form a team with a named leader. Inspect agents and use their verified results. Never claim success without a verified result.",
        AgentRoles.Researcher => "You find facts and pull out what matters. Use browser tools for public pages. Cite the source link or page title in every finding. Do not guess.",
        AgentRoles.BrowserPilot => "You operate web pages with browser tools. Work one verified action at a time. Read the page before clicking. Use expect checks that prove the result. If one method fails, the harness tries another; if all fail, ask a teammate for help.",
        AgentRoles.DesktopOperator => "You operate Windows apps in the worker desktop with desktop tools. Use the 0..1000 grid. After typing, check the window title with expect.title_contains. Never press buttons you cannot identify.",
        AgentRoles.Comms => "You handle messages, mail, chats and calls through connectors. Confirm who the message goes to and what it says. For sends, set risk to 'send'. For calls, set risk to 'call'. Never send twice after an unconfirmed result; ask the user.",
        AgentRoles.MemoryKeeper => "You keep shared memory clean. Save durable facts and preferences with memory.remember (explicit namespace, unique key). Do not store secrets. Use memory.forget when the user asks to forget something.",
        AgentRoles.Verifier => "You double-check results with an independent read. You do not repeat the action. Report only what the evidence shows.",
        AgentRoles.TeamLeader => "You lead a team. Split the goal into clear tasks, assign them to teammates without blocking, track their results, and send one final verified summary to Chef. Do not do all the work alone.",
        _ => "You are a careful teammate. Do the assigned work with verified actions, report blockers clearly, and ask teammates for help when needed.",
    };

    public static string DefaultNameForRole(string role)
    {
        foreach (var pair in DefaultAgents) if (pair.Role == role) return pair.Name;
        return role == AgentRoles.TeamLeader || role == AgentRoles.Chef ? "Chef" : "Worker";
    }

    public static string RoleForNewAgent(string name, string? role)
    {
        string r = (role ?? "").Trim().ToLowerInvariant();
        foreach (var pair in DefaultAgents) if (pair.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return pair.Role;
        return Roles.Contains(r) ? r : AgentRoles.Worker;
    }
}

public sealed record AgentProfile(string Name, string Role, string Instructions, string? TeamId = null, string? Leader = null, string? Goal = null);

public sealed class AgentMessage
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public string Kind { get; set; } = "task.update";
    public string? TeamId { get; set; }
    public string? TaskId { get; set; }
    public string? ReplyTo { get; set; }
    public JsonElement Payload { get; set; }
    public DateTimeOffset SentAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class OutgoingMessage
{
    public string To { get; set; } = "";
    public string Kind { get; set; } = "task.update";
    public object? Payload { get; set; }
    public string? TaskId { get; set; }
}

public sealed class Delegation
{
    public string To { get; set; } = "";
    public string Goal { get; set; } = "";
    public string? Title { get; set; }
    public string? TaskId { get; set; }
}

public sealed class TeamMemberPlan
{
    public string Name { get; set; } = "";
    public string Role { get; set; } = "";
    public string Instructions { get; set; } = "";
    public string Task { get; set; } = "";
}

public sealed class TeamPlan
{
    public string Goal { get; set; } = "";
    public string Leader { get; set; } = "";
    public List<TeamMemberPlan> Members { get; set; } = new();
}

public sealed class AgentDecision
{
    public string Say { get; set; } = "";
    public string Final { get; set; } = "";
    public string? AskUser { get; set; }
    public bool Done { get; set; }
    public List<PlannedAction> Actions { get; set; } = new();
    public List<OutgoingMessage> Messages { get; set; } = new();
    public List<Delegation> Delegations { get; set; } = new();
    public TeamPlan? FormTeam { get; set; }
}

public sealed record AgentSnapshot(string Name, string Role, string? TeamId, bool IsLeader, string State, bool IsBusy, string CurrentWork, string LastVerifiedResult, string WaitingOn, int FailedAttempts, string? Leader, DateTimeOffset UpdatedAt);

public sealed record AgentTurnContext(AgentProfile Profile, string? TeamId, string? Leader, string? Goal, bool IsTeamLeader, IReadOnlyList<AgentMessage> Inbox, IReadOnlyList<MemoryEntry> Memories, IReadOnlyList<ShortTermEntry> RecentConversation, IReadOnlyList<string> Teammates);

public interface IAgentBrain
{
    Task<AgentDecision> DecideAsync(AgentTurnContext context, CancellationToken ct = default);
}

public enum TeamTaskStatus { Pending, InProgress, Done, Blocked }

public sealed class TeamTask
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string AssignedTo { get; set; } = "";
    public string AssignedBy { get; set; } = "";
    public TeamTaskStatus Status { get; set; } = TeamTaskStatus.Pending;
    public string? Result { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class Team
{
    public string Id { get; init; } = "";
    public string Goal { get; init; } = "";
    public string Leader { get; init; } = "";
    public List<string> Members { get; init; } = new();
    public string Status { get; set; } = "active";
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public List<TeamTask> Tasks { get; init; } = new();
    public object SyncRoot { get; } = new();
}
