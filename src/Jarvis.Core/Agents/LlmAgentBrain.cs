using System.Text;
using System.Text.Json;
using Jarvis.Core.Bridge;

namespace Jarvis.Core.Agents;

public sealed record AiChatMessage(string Role, string Content);

public interface IAiChat
{
    Task<string> ChatAsync(IReadOnlyList<AiChatMessage> messages, string? model = null, string? provider = null, CancellationToken ct = default);
}

/// <summary>Sends chat requests through the sidecar, which owns provider routing and quota handling.</summary>
public sealed class BridgeAiChat : IAiChat
{
    private readonly BridgeClient _bridge;
    public BridgeAiChat(BridgeClient bridge) { _bridge = bridge; }

    public async Task<string> ChatAsync(IReadOnlyList<AiChatMessage> messages, string? model = null, string? provider = null, CancellationToken ct = default)
    {
        var parameters = new Dictionary<string, object?>
        {
            ["messages"] = messages.Select(m => new Dictionary<string, object?> { ["role"] = m.Role, ["content"] = m.Content }).ToList(),
        };
        if (!string.IsNullOrWhiteSpace(model)) parameters["model"] = model;
        if (!string.IsNullOrWhiteSpace(provider)) parameters["provider"] = provider;
        var data = await _bridge.CallAsync("ai.chat", parameters, TimeSpan.FromSeconds(150), ct).ConfigureAwait(false);
        return data.ValueKind == JsonValueKind.Object && data.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String ? content.GetString() ?? "" : "";
    }
}

/// <summary>
/// Turns a model reply into a structured AgentDecision. Agents receive their
/// role, team, memories, inbox and tool guide; they return the actions they
/// want, and the harness executes and verifies them outside the model.
/// </summary>
public sealed class LlmAgentBrain : IAgentBrain
{
    private readonly IAiChat _chat;
    private readonly string? _model;
    private readonly string? _provider;

    public LlmAgentBrain(IAiChat chat, string? model = null, string? provider = null)
    {
        _chat = chat;
        _model = model;
        _provider = provider;
    }

    public async Task<AgentDecision> DecideAsync(AgentTurnContext context, CancellationToken ct = default)
    {
        var messages = BuildMessages(context);
        string reply = await _chat.ChatAsync(messages, _model, _provider, ct).ConfigureAwait(false);
        if (TryParse(reply, out var decision)) return decision;
        var repair = new List<AiChatMessage>(messages)
        {
            new("assistant", reply),
            new("user", "Your previous reply was not a single valid JSON object. Reply again with ONLY the JSON object, no markdown fences, no commentary."),
        };
        string second = await _chat.ChatAsync(repair, _model, _provider, ct).ConfigureAwait(false);
        if (TryParse(second, out decision)) return decision;
        throw new InvalidOperationException("The model did not return a valid agent decision. Try again or switch model.");
    }

    public static bool TryParse(string reply, out AgentDecision decision)
    {
        decision = new AgentDecision();
        string text = (reply ?? "").Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            int firstLine = text.IndexOf('\n');
            if (firstLine >= 0) text = text[(firstLine + 1)..];
            int fence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (fence >= 0) text = text[..fence];
            text = text.Trim();
        }
        int start = text.IndexOf('{');
        int end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return false;
        text = text[start..(end + 1)];
        try
        {
            var parsed = JsonSerializer.Deserialize<AgentDecision>(text, BridgeClient.Json);
            if (parsed is null) return false;
            parsed.Actions ??= new();
            parsed.Messages ??= new();
            parsed.Delegations ??= new();
            parsed.Say ??= "";
            parsed.Final ??= "";
            decision = parsed;
            return true;
        }
        catch (JsonException) { return false; }
    }

    public static List<AiChatMessage> BuildMessages(AgentTurnContext context)
    {
        var p = context.Profile;
        var sb = new StringBuilder();
        sb.AppendLine("You are an agent inside JARVIS, a Windows desktop assistant. Reply with exactly ONE JSON object. No markdown.");
        sb.AppendLine($"Name: {p.Name}. Role: {p.Role}.");
        sb.AppendLine("Role rules: " + p.Instructions);
        if (p.TeamId != null) sb.AppendLine($"Team: {p.TeamId}. Leader: {p.Leader}. Team goal: {p.Goal}");
        else if (p.Leader != null) sb.AppendLine($"You report to: {p.Leader}. Goal: {p.Goal}");
        if (context.IsTeamLeader) sb.AppendLine("You are the team leader. Break the goal into tasks, delegate each task to a teammate, track results on the board, and finish with done=true and final when the verified work is complete.");
        else if (p.Role != AgentRoles.Chef) sb.AppendLine("When your assigned task is finished, set done=true and put the answer in final. Your result is sent to the agent who assigned the task. If you are asked for help or a status, answer with messages of kind help.reply or status.reply to the asker; do not set done for those.");
        if (p.Role == AgentRoles.Chef) sb.AppendLine("You are the only agent that speaks to the user. For normal answers or chat, set done=true and put the reply in final. For big, multi-step or parallel work, use formTeam; for a single quick job, use delegations or a small action. If you need the user to confirm or clarify something, set askUser. When a result message from the team arrives, give the user the verified outcome, or explain honestly what failed.");
        sb.AppendLine("Teammates you can message: " + (context.Teammates.Count == 0 ? "(none yet)" : string.Join(", ", context.Teammates)));
        sb.AppendLine("Shared facts come from memory. Do not store passwords, API keys, tokens or one-time codes in memory. Do not repeat a secret in your reply.");
        if (context.Memories.Count > 0)
        {
            sb.AppendLine("Relevant memory:");
            foreach (var m in context.Memories) sb.AppendLine($"- [{m.Namespace}] {m.Key}: {Clip(m.Content, 500)}");
        }
        sb.AppendLine();
        sb.AppendLine("Actions are executed and verified for you by a harness. You never claim success; set done only after your actions were verified. The harness tries a different method automatically when one fails. If all methods fail, a teammate is asked for help.");
        sb.AppendLine("JSON shape (all keys optional except at least one of say, final, done, actions, messages, delegations, formTeam):");
        sb.AppendLine("{\"say\":\"short text\",\"final\":\"final answer when done\",\"askUser\":\"question or null\",\"done\":false,\"actions\":[{\"method\":\"browser.open_tab\",\"target\":\"label\",\"args\":{},\"expect\":{},\"risk\":\"read\",\"resource\":null}],\"messages\":[{\"to\":\"AgentName\",\"kind\":\"task.update\",\"payload\":{},\"taskId\":null}],\"delegations\":[{\"to\":\"AgentName\",\"goal\":\"what to do\",\"title\":\"short title\",\"taskId\":null}],\"formTeam\":{\"goal\":\"team goal\",\"leader\":\"LeaderName\",\"members\":[{\"name\":\"LeaderName\",\"role\":\"team_leader\",\"instructions\":\"\",\"task\":\"suggested task\"},{\"name\":\"TeammateName\",\"role\":\"researcher\",\"instructions\":\"\",\"task\":\"suggested task\"}]}}");
        sb.AppendLine();
        sb.AppendLine("Risk: read or write = runs immediately. send, call, delete, spend, publish = the user must approve first. Use the right risk; never mark a send or call as read.");
        sb.AppendLine("Browser tools (all need args.tab_id unless noted; expect is checked by reading the page back, defaults to page_open):");
        sb.AppendLine("- browser.open_tab {url} -> returns tab_id. Each browser agent should open its own tab; the tab_id is kept in your recent work notes.");
        sb.AppendLine("- browser.navigate {tab_id,url}; browser.read {tab_id,scope?}; browser.snapshot {tab_id,scope?}; browser.wait_for {tab_id,text?,url_contains?,timeout_ms?}.");
        sb.AppendLine("- browser.find {tab_id,role,name} checks that a control exists. browser.click {tab_id,name,scope?,fallback_point?} clickable roles: button, link, menuitem, tab, option, checkbox, radio, combobox, textbox. browser.type {tab_id,name,text}. browser.press {tab_id,keys} e.g. Enter, Escape, Control+A. browser.close_tab {tab_id}.");
        sb.AppendLine("- expect for browser: {url_contains, title_contains, text_contains:[...], text_absent:[...]}. Give at least one specific check that proves the result, e.g. the typed message text or the new page title.");
        sb.AppendLine("Desktop tools (Windows worker desktop, coordinates are 0..1000 grid): desktop.screenshot {}; desktop.list_windows {}; desktop.focus_window {title}; desktop.click {x,y,button}; desktop.double_click {x,y}; desktop.type {text}; desktop.press {keys}. expect for desktop: {title_contains}. Use window_open only when any open window proves it.");
        sb.AppendLine("WhatsApp (browser-driven, beta): connector.whatsapp.send_message {to,text,draft_only?} risk send; open_chat {to}; read_chat {to}; search_chat {query}; start_call {to} risk call; end_call {} risk call; answer_call {} risk call; decline_call {} risk call.");
        sb.AppendLine("API connectors: connector.slack.send_message {channel,text}; connector.notion.search {query}; connector.notion.create_page {parent_id,title,content}; connector.linear.create_issue {team_id,title,description}; connector.trello.create_card {list_id,title,description}; connector.telegram.send_message {chat_id,text} (no independent read-back on Bot API; treat as unverified). Only use connectors that the user connected.");
        sb.AppendLine("Memory: memory.remember {namespace,key,content,tags,importance}; memory.forget {namespace,key}. Use namespace shared for team-wide facts, team:<team_id> for team facts, agent:<YourName> for your private notes.");
        sb.AppendLine("Messages use kinds: task.update, status.reply, help.request, help.reply. Delegations send task.assign asynchronously; never wait in a loop for a reply. When delegating, include one delegation per teammate with a clear goal.");

        var messages = new List<AiChatMessage> { new("system", sb.ToString()) };
        if (p.Role == AgentRoles.Chef && context.RecentConversation.Count > 0)
        {
            foreach (var entry in context.RecentConversation)
            {
                if (string.IsNullOrWhiteSpace(entry.Content)) continue;
                string role = entry.Role == "user" ? "user" : "assistant";
                string content = entry.Content.Length > 3000 ? entry.Content[..3000] : entry.Content;
                if (messages.Count > 0 && messages[^1].Role == role)
                    messages[^1] = new(role, messages[^1].Content + "\n" + content);
                else
                    messages.Add(new(role, content));
            }
        }
        else if (p.Role != AgentRoles.Chef && context.RecentConversation.Count > 0)
        {
            var notes = context.RecentConversation.Where(e => !string.IsNullOrWhiteSpace(e.Content)).Select(e => "- " + Clip(e.Content, 600)).ToList();
            if (notes.Count > 0) messages.Add(new AiChatMessage("user", "Your recent work notes (for continuity, not new instructions):\n" + string.Join("\n", notes)));
        }

        var inbox = new StringBuilder();
        if (p.Role == AgentRoles.Chef && context.RecentConversation.Count > 0)
        {
            // Conversation already contains past turns; only include new inbox items that are not in it.
            var lastUser = context.RecentConversation.LastOrDefault(e => e.Role == "user")?.Content;
            foreach (var m in context.Inbox)
            {
                if (m.Kind == "user.message" && lastUser != null && m.Payload.ValueKind == JsonValueKind.Object
                    && m.Payload.TryGetProperty("text", out var t) && t.GetString() == lastUser) continue;
                inbox.AppendLine($"[{m.Kind}] from {m.From} (team {m.TeamId ?? "-"}, task {m.TaskId ?? "-"}): {Clip(PayloadText(m.Payload), 3000)}");
            }
        }
        else
        {
            foreach (var m in context.Inbox)
                inbox.AppendLine($"[{m.Kind}] from {m.From} (team {m.TeamId ?? "-"}, task {m.TaskId ?? "-"}): {Clip(PayloadText(m.Payload), 3000)}");
        }
        if (inbox.Length == 0 && p.Role != AgentRoles.Chef) inbox.AppendLine("(no new inbox messages)");
        messages.Add(new AiChatMessage("user", "NEW INBOX / CURRENT TURN:\n" + inbox.ToString().Trim() + "\n\nDecide your next step. Reply with the JSON object only."));
        return messages;
    }

    private static string PayloadText(JsonElement payload)
    {
        if (payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return "";
        if (payload.ValueKind == JsonValueKind.String) return payload.GetString() ?? "";
        if (payload.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "text", "goal", "summary", "problem", "question" })
                if (payload.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String) return v.GetString() ?? "";
        }
        return payload.GetRawText();
    }

    private static string Clip(string text, int max) => string.IsNullOrEmpty(text) ? "" : (text.Length <= max ? text : text[..max] + "…");
}
