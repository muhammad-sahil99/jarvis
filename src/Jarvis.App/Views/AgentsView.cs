using Jarvis.App.Ui;
using Jarvis.Core.Agents;

namespace Jarvis.App.Views;

/// <summary>Live inspection of every agent. Chef can ask any agent for a status at any time.</summary>
internal sealed class AgentsView : UserControl
{
    private readonly AppRuntime _runtime;
    private readonly Action<string, string> _log;
    private readonly Action<string> _status;
    private readonly DataGridView _grid = new();
    private readonly RichTextBox _detail = new();
    private readonly GlowButton _ask;
    private readonly GlowButton _refresh;
    private IReadOnlyList<AgentSnapshot> _cache = Array.Empty<AgentSnapshot>();

    public AgentsView(AppRuntime runtime, Action<string, string> log, Action<string> status)
    {
        _runtime = runtime; _log = log; _status = status;
        Dock = DockStyle.Fill;
        BackColor = Theme.Bg;
        Padding = new Padding(0);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg, ColumnCount = 1, RowCount = 3, Margin = new Padding(0) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 168));

        var header = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        var title = Theme.MakeLabel("AGENTS", Theme.Heading, Theme.Text, 2, 8, 130, 28);
        var sub = Theme.MakeLabel("Each agent has its own role, inbox and private memory namespace.", Theme.Small, Theme.Muted, 136, 15, 520, 20);
        _ask = new GlowButton("ASK STATUS", ButtonKind.Secondary, 118) { Location = new Point(0, 7), Anchor = AnchorStyles.Top | AnchorStyles.Right };
        _refresh = new GlowButton("REFRESH", ButtonKind.Ghost, 86) { Anchor = AnchorStyles.Top | AnchorStyles.Right };
        _ask.Click += (_, _) => AskSelected();
        _refresh.Click += (_, _) => RefreshData(true);
        header.Controls.AddRange(new Control[] { title, sub, _ask, _refresh });
        header.Resize += (_, _) =>
        {
            _refresh.Location = new Point(Math.Max(0, header.ClientSize.Width - _refresh.Width), 7);
            _ask.Location = new Point(Math.Max(0, _refresh.Left - _ask.Width - 8), 7);
            sub.Width = Math.Max(80, _ask.Left - sub.Left - 8);
        };

        Theme.StyleGrid(_grid);
        _grid.Dock = DockStyle.Fill;
        _grid.Columns.AddRange(new DataGridViewColumn[]
        {
            Theme.Column("name", "Agent", 100, 80),
            Theme.Column("role", "Role", 105, 90),
            Theme.Column("team", "Team / Leader", 120, 90),
            Theme.Column("state", "State", 95, 80),
            Theme.Column("work", "Current work", 240, 120),
            Theme.Column("verified", "Last verified result", 230, 120),
            Theme.Column("failed", "Failed tries", 55, 55),
        });
        _grid.SelectionChanged += (_, _) => ShowSelected();

        var detailCard = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(10), Margin = new Padding(0, 8, 0, 0) };
        _detail.Dock = DockStyle.Fill;
        _detail.BorderStyle = BorderStyle.None;
        _detail.BackColor = Theme.Panel;
        _detail.ForeColor = Theme.Text;
        _detail.Font = Theme.Mono;
        _detail.ReadOnly = true;
        _detail.DetectUrls = false;
        detailCard.Controls.Add(_detail);

        root.Controls.Add(header, 0, 0);
        root.Controls.Add(_grid, 0, 1);
        root.Controls.Add(detailCard, 0, 2);
        Controls.Add(root);
        RefreshData(true);
    }

    public void RefreshData(bool force = false)
    {
        if (IsDisposed || !Visible && !force) return;
        string? selected = SelectedName();
        _cache = _runtime.Agents.GetAgents();
        _grid.SuspendLayout();
        _grid.Rows.Clear();
        int selectIndex = 0;
        for (int i = 0; i < _cache.Count; i++)
        {
            var a = _cache[i];
            string team = a.TeamId == null ? (a.Leader != null ? "ad-hoc → " + a.Leader : "—") : (a.IsLeader ? a.TeamId + " ★ leader" : a.TeamId + " → " + (a.Leader ?? "?"));
            _grid.Rows.Add(a.Name, a.Role.Replace('_', ' '), team, a.State, a.CurrentWork, a.LastVerifiedResult, a.FailedAttempts);
            _grid.Rows[i].Cells["state"].Style.ForeColor = Theme.StateColor(a.State);
            _grid.Rows[i].Cells["failed"].Style.ForeColor = a.FailedAttempts > 0 ? Theme.Amber : Theme.Dim;
            if (selected != null && a.Name.Equals(selected, StringComparison.OrdinalIgnoreCase)) selectIndex = i;
        }
        if (_grid.Rows.Count > 0) _grid.Rows[selectIndex].Selected = true;
        _grid.ResumeLayout();
        ShowSelected();
    }

    private string? SelectedName() => _grid.SelectedRows.Count > 0 ? _grid.SelectedRows[0].Cells["name"].Value?.ToString() : null;

    private AgentSnapshot? Selected => _cache.FirstOrDefault(a => a.Name.Equals(SelectedName(), StringComparison.OrdinalIgnoreCase));

    private void ShowSelected()
    {
        var a = Selected;
        if (a is null) { _detail.Text = "No agent selected."; return; }
        _detail.Text =
            $"AGENT  {a.Name}   ({a.Role.Replace('_', ' ')})\r\n" +
            $"Team   {(a.TeamId ?? "none")}{(a.IsLeader ? "   ★ team leader" : "")}     Leader   {(a.Leader ?? "—")}\r\n" +
            $"State  {a.State}{(a.IsBusy ? " (busy)" : "")}     Waiting on   {(string.IsNullOrWhiteSpace(a.WaitingOn) ? "—" : a.WaitingOn)}     Failed tries   {a.FailedAttempts}\r\n" +
            $"Work   {(string.IsNullOrWhiteSpace(a.CurrentWork) ? "—" : a.CurrentWork)}\r\n" +
            $"Verified   {(string.IsNullOrWhiteSpace(a.LastVerifiedResult) ? "no verified action result yet" : a.LastVerifiedResult)}\r\n" +
            $"Updated   {a.UpdatedAt.ToLocalTime():HH:mm:ss}\r\n\r\n" +
            "Memory: private namespace agent:" + a.Name + ", plus shared" + (a.TeamId != null ? " and team:" + a.TeamId : "") + ". Private notes are never visible to other agents.";
    }

    private void AskSelected()
    {
        string? name = SelectedName();
        if (name == null) return;
        if (name.Equals("Chef", StringComparison.OrdinalIgnoreCase)) { _status("Chef's own status is already shown here."); return; }
        try
        {
            var snapshot = _runtime.Agents.AskStatus("Chef", name, "Chef requests a brief status update. Reply with a status.reply message to Chef, then continue your task.");
            _log("inspect", $"Chef requested status from {name} (state {snapshot.State}).");
            _status($"{name} was asked for a status reply. The live snapshot above does not wait for it.");
            RefreshData(true);
        }
        catch (Exception e)
        {
            _status("Could not ask " + name + ": " + e.Message);
        }
    }
}
