using Jarvis.App.Ui;
using Jarvis.Core.Agents;

namespace Jarvis.App.Views;

internal sealed class TeamsView : UserControl
{
    private sealed record TeamRow(string Id, string Goal, string Leader, string Status, string Members, int Done, int Total, List<TeamTask> Tasks);

    private readonly AppRuntime _runtime;
    private readonly DataGridView _teams = new();
    private readonly DataGridView _tasks = new();
    private readonly Label _empty = Theme.MakeLabel("No teams yet. Ask the Chef for a multi-step or parallel job and it will form a team with a named leader; every task and result appears here.", Theme.Base, Theme.Muted, 14, 14, 600, 44);
    private readonly GlowButton _refresh;
    private List<TeamRow> _rows = new();

    public TeamsView(AppRuntime runtime, Action<string> status)
    {
        _runtime = runtime;
        Dock = DockStyle.Fill;
        BackColor = Theme.Bg;
        Padding = new Padding(0);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg, ColumnCount = 1, RowCount = 3, Margin = new Padding(0) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 228));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var header = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        var title = Theme.MakeLabel("TEAMS", Theme.Heading, Theme.Text, 2, 8, 110, 28);
        var sub = Theme.MakeLabel("Chef forms the team; the leader assigns and tracks work; results land on the board without blocking anyone.", Theme.Small, Theme.Muted, 116, 15, 560, 20);
        _refresh = new GlowButton("REFRESH", ButtonKind.Ghost, 86) { Anchor = AnchorStyles.Top | AnchorStyles.Right };
        _refresh.Click += (_, _) => RefreshData(true);
        header.Controls.AddRange(new Control[] { title, sub, _refresh });
        header.Resize += (_, _) => { _refresh.Location = new Point(Math.Max(0, header.ClientSize.Width - _refresh.Width), 7); sub.Width = Math.Max(80, _refresh.Left - sub.Left - 8); };

        var teamCard = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(6), Margin = new Padding(0, 0, 0, 8) };
        Theme.StyleGrid(_teams);
        _teams.Dock = DockStyle.Fill;
        _teams.Columns.AddRange(new DataGridViewColumn[]
        {
            Theme.Column("id", "Team", 85, 80), Theme.Column("goal", "Goal", 290, 160), Theme.Column("leader", "Leader", 85, 70),
            Theme.Column("status", "Status", 75, 65), Theme.Column("members", "Members", 180, 100), Theme.Column("progress", "Tasks done", 75, 70),
        });
        _teams.SelectionChanged += (_, _) => ShowTasks();
        teamCard.Controls.Add(_teams);
        _empty.BackColor = Theme.Panel;
        _empty.Visible = false;
        teamCard.Controls.Add(_empty);

        var taskCard = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(6), Margin = new Padding(0) };
        Theme.StyleGrid(_tasks);
        _tasks.Dock = DockStyle.Fill;
        _tasks.Columns.AddRange(new DataGridViewColumn[]
        {
            Theme.Column("title", "Task", 240, 150), Theme.Column("assigned", "Assigned to", 95, 80), Theme.Column("by", "Assigned by", 95, 80),
            Theme.Column("status", "Status", 85, 70), Theme.Column("result", "Result / blocker detail", 330, 180),
        });
        taskCard.Controls.Add(_tasks);

        root.Controls.Add(header, 0, 0);
        root.Controls.Add(teamCard, 0, 1);
        root.Controls.Add(taskCard, 0, 2);
        Controls.Add(root);
        RefreshData(true);
    }

    public void RefreshData(bool force = false)
    {
        if (IsDisposed || !Visible && !force) return;
        string? selected = _teams.SelectedRows.Count > 0 ? _teams.SelectedRows[0].Cells["id"].Value?.ToString() : null;
        var rows = new List<TeamRow>();
        foreach (var team in _runtime.Agents.GetTeams().OrderByDescending(t => t.CreatedAt))
        {
            lock (team.SyncRoot)
            {
                var tasks = team.Tasks.Select(t => new TeamTask { Id = t.Id, Title = t.Title, AssignedTo = t.AssignedTo, AssignedBy = t.AssignedBy, Status = t.Status, Result = t.Result, UpdatedAt = t.UpdatedAt }).ToList();
                rows.Add(new TeamRow(team.Id, team.Goal, team.Leader, team.Status, string.Join(", ", team.Members), tasks.Count(t => t.Status == TeamTaskStatus.Done), tasks.Count, tasks));
            }
        }
        _rows = rows;
        _teams.SuspendLayout();
        _teams.Rows.Clear();
        int selectIndex = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            _teams.Rows.Add(r.Id, r.Goal, r.Leader, r.Status, r.Members, $"{r.Done}/{r.Total}");
            _teams.Rows[i].Cells["status"].Style.ForeColor = r.Status == "done" ? Theme.Green : Theme.Amber;
            if (selected != null && r.Id == selected) selectIndex = i;
        }
        if (_teams.Rows.Count > 0) _teams.Rows[selectIndex].Selected = true;
        _teams.ResumeLayout();
        _empty.Visible = rows.Count == 0;
        _teams.Visible = rows.Count > 0;
        if (_empty.Visible) _empty.BringToFront();
        ShowTasks();
    }

    private void ShowTasks()
    {
        _tasks.Rows.Clear();
        if (_teams.SelectedRows.Count == 0) return;
        string? id = _teams.SelectedRows[0].Cells["id"].Value?.ToString();
        var row = _rows.FirstOrDefault(r => r.Id == id);
        if (row is null) return;
        foreach (var task in row.Tasks.OrderBy(t => t.AssignedBy == "Chef" ? 0 : 1).ThenBy(t => t.Title))
        {
            int index = _tasks.Rows.Add(task.Title, task.AssignedTo, task.AssignedBy, task.Status.ToString(), task.Result ?? (task.Status == TeamTaskStatus.Blocked ? "Blocked — helper asked; see the agent's Waiting on field." : "—"));
            _tasks.Rows[index].Cells["status"].Style.ForeColor = task.Status switch
            {
                TeamTaskStatus.Done => Theme.Green, TeamTaskStatus.Blocked => Theme.Red, TeamTaskStatus.InProgress => Theme.Amber, _ => Theme.Muted,
            };
        }
    }
}
