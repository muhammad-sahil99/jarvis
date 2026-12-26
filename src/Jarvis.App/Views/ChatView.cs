using Jarvis.App.Ui;
using Jarvis.Core.Agents;
using Jarvis.Core.Bridge;

namespace Jarvis.App.Views;

internal sealed class ChatView : UserControl
{
    private readonly AppRuntime _runtime;
    private readonly Action<string, string> _log;
    private readonly Action<string> _status;
    private readonly CockpitCore _core = new() { Dock = DockStyle.Fill };
    private readonly RichTextBox _transcript = new();
    private readonly TextBox _input = new();
    private readonly GlowButton _send;
    private readonly Label _hint = Theme.MakeLabel("Ctrl+Enter sends  ·  risky actions (send, call, delete) always ask you first", Theme.Small, Theme.Dim);
    private bool _busy;

    public ChatView(AppRuntime runtime, Action<string, string> log, Action<string> status)
    {
        _runtime = runtime; _log = log; _status = status;
        Dock = DockStyle.Fill;
        BackColor = Theme.Bg;
        Margin = new Padding(0);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg, ColumnCount = 1, RowCount = 3, Margin = new Padding(0), Padding = new Padding(0) };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 226));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 70));

        // Hero strip: reactor cockpit + role briefing.
        var hero = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Margin = new Padding(0, 0, 0, 8) };
        var intro = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Padding = new Padding(18, 10, 8, 4) };
        var title = Theme.MakeLabel("CHEF", Theme.Hero, Theme.Text, 0, 0, 400, 42);
        var sub = Theme.MakeLabel("One voice for you. Chef answers directly, forms a team with a named leader for bigger work, and inspects any agent at any time.", Theme.Base, Theme.Muted, 0, 42, 400, 44);
        var tips = Theme.MakeLabel(
            "Try:  “What is on my screen?”  ·  “Send the launch note to #ops”  ·  “Check two sources and compare the facts”\r\n" +
            "Every action is checked on the real screen or service. If a method fails, JARVIS tries a different one and never repeats the failed method. Unconfirmed results are never reported as success.\r\n" +
            "Ask for a team when the job is wide: research + posting + checking can run as parallel agents in the worker desktop, while this chat stays yours.",
            Theme.Small, Theme.Muted, 0, 92, 400, 84);
        intro.Controls.AddRange(new Control[] { title, sub, tips });
        intro.Resize += (_, _) =>
        {
            int w = Math.Max(200, intro.ClientSize.Width - 24);
            title.Width = w; sub.Width = w; tips.Width = w;
        };
        hero.Controls.Add(intro);
        hero.Controls.Add(_core);
        // Dock order: Fill first, then Left so both are laid out predictably.
        hero.Controls.SetChildIndex(intro, 0);
        hero.Controls.SetChildIndex(_core, 1);
        _core.Width = 270;

        // Transcript.
        var card = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(10), Margin = new Padding(0, 0, 0, 8), BackColor = Theme.Panel };
        _transcript.Dock = DockStyle.Fill;
        _transcript.BorderStyle = BorderStyle.None;
        _transcript.BackColor = Theme.Panel;
        _transcript.ForeColor = Theme.Text;
        _transcript.Font = Theme.Base;
        _transcript.ReadOnly = true;
        _transcript.DetectUrls = true;
        _transcript.ScrollBars = RichTextBoxScrollBars.Vertical;
        _transcript.TabStop = false;
        card.Controls.Add(_transcript);

        // Composer.
        var composer = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(8), Margin = new Padding(0), BackColor = Theme.Panel };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, BackColor = Theme.Panel, Margin = new Padding(0) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 108));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 18));
        _input.Dock = DockStyle.Fill;
        _input.Multiline = true;
        _input.BorderStyle = BorderStyle.None;
        _input.BackColor = Theme.PanelAlt;
        _input.ForeColor = Theme.Text;
        _input.Font = Theme.Base;
        _input.PlaceholderText = "Message the Chef…";
        _input.Margin = new Padding(4, 2, 8, 2);
        _input.KeyDown += async (_, e) => { if (e.Control && e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; await SendAsync(); } };
        _send = new GlowButton("SEND  ↵", ButtonKind.Primary, 96) { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 0) };
        _send.Click += async (_, _) => await SendAsync();
        _hint.Dock = DockStyle.Fill;
        _hint.Font = Theme.Small;
        _hint.ForeColor = Theme.Dim;
        _hint.Margin = new Padding(4, 2, 0, 0);
        layout.Controls.Add(_input, 0, 0);
        layout.Controls.Add(_send, 1, 0);
        layout.Controls.Add(_hint, 0, 1);
        layout.SetColumnSpan(_hint, 2);
        composer.Controls.Add(layout);

        root.Controls.Add(hero, 0, 0);
        root.Controls.Add(card, 0, 1);
        root.Controls.Add(composer, 0, 2);
        Controls.Add(root);

        Append("SYSTEM", "JARVIS is online. Chef is ready. Add a model key in Models if you have not yet; nothing is sent anywhere until you ask.");
    }

    private void Append(string role, string text)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(new Action(() => Append(role, text))); return; }
        Color prefix = role switch { "CHEF" => Theme.Cyan, "YOU" => Theme.Violet, "SYSTEM" => Theme.Amber, _ => Theme.Muted };
        _transcript.SelectionStart = _transcript.TextLength;
        _transcript.SelectionLength = 0;
        _transcript.SelectionColor = prefix;
        _transcript.SelectionFont = Theme.SmallBold;
        _transcript.AppendText(role + "   " + DateTime.Now.ToString("HH:mm") + "\n");
        _transcript.SelectionColor = role == "SYSTEM" ? Theme.Muted : Theme.Text;
        _transcript.SelectionFont = Theme.Base;
        _transcript.AppendText((text ?? "").Trim() + "\n\n");
        _transcript.SelectionStart = _transcript.TextLength;
        _transcript.ScrollToCaret();
    }

    public void AddAssistantBroadcast(string text) => Append("CHEF", text);

    /// <summary>Chef was blocked or a send failed; shown without pretending it worked.</summary>
    public void AddSystemNote(string text) => Append("SYSTEM", text);

    private async Task SendAsync()
    {
        if (_busy) return;
        string text = _input.Text.Trim();
        if (text.Length == 0) return;
        _input.Clear();
        Append("YOU", text);
        _log("chat", "You: " + Theme.Clip(text, 200));
        SetBusy(true, "Chef is thinking…");
        try
        {
            string reply = await _runtime.Agents.AskChefAsync(text, "main");
            if (!string.IsNullOrWhiteSpace(reply)) { Append("CHEF", reply); _log("chef", reply); }
        }
        catch (BridgeException e)
        {
            string message = e.Code switch
            {
                "no_provider" => "No model provider is ready. Open Models, add a freeLLMAPI URL plus key or a direct provider key, then send again.",
                "no_route" => "No provider with available quota is ready for this request. Check Models and Usage, or wait for a quota reset.",
                "bridge_closed" => "The Python sidecar stopped. Restart JARVIS; the logs are under %LOCALAPPDATA%\\Jarvis\\logs.",
                _ => "The Chef could not answer: " + e.Message,
            };
            Append("SYSTEM", message);
            _log("error", e.Code + ": " + e.Message);
        }
        catch (Exception e)
        {
            Append("SYSTEM", "Something went wrong while contacting the Chef: " + e.Message);
            _log("error", e.Message);
        }
        finally
        {
            SetBusy(false, "Ready");
            if (!IsDisposed) _input.Focus();
        }
    }

    private void SetBusy(bool busy, string status)
    {
        _busy = busy;
        _send.Enabled = !busy;
        _input.Enabled = !busy;
        _send.Text = busy ? "…" : "SEND  ↵";
        _status(status);
    }

    public void UpdateCockpit(IReadOnlyList<AgentSnapshot> agents)
    {
        if (IsDisposed) return;
        var chef = agents.FirstOrDefault(a => a.Role == AgentRoles.Chef);
        var waiting = agents.FirstOrDefault(a => a.State == "WaitingOnAgent");
        bool teamWorking = agents.Any(a => a.Role != AgentRoles.Chef && (a.IsBusy || a.State == "WaitingOnAgent"));
        _core.Mood = _busy || (chef?.IsBusy ?? false) || teamWorking ? Mood.Busy : Mood.Idle;
        _core.Headline = _busy || (chef?.IsBusy ?? false) ? "PROCESSING" : teamWorking ? (waiting != null ? "WAITING ON AGENT" : "TEAM ACTIVE") : "STANDING BY";
        _core.Subline = waiting != null ? $"Waiting on {waiting.Name} → {waiting.WaitingOn}" : teamWorking ? "Agents are working in parallel" : "JARVIS · local first";
        _core.Invalidate();
    }
}
