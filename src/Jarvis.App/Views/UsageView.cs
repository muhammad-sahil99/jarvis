using Jarvis.App.Ui;
using Jarvis.Core.Bridge;

namespace Jarvis.App.Views;

internal sealed class UsageView : UserControl
{
    private readonly AppRuntime _runtime;
    private readonly DataGridView _grid = new();
    private readonly Label _note = Theme.MakeLabel("", Theme.Small, Theme.Muted, 0, 0, 600, 20);
    private readonly GlowButton _refresh;
    private bool _busy;

    public UsageView(AppRuntime runtime, Action<string> status)
    {
        _runtime = runtime;
        Dock = DockStyle.Fill;
        BackColor = Theme.Bg;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg, ColumnCount = 1, RowCount = 3, Margin = new Padding(0) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));

        var header = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        var title = Theme.MakeLabel("USAGE", Theme.Heading, Theme.Text, 2, 8, 110, 28);
        var sub = Theme.MakeLabel("Local quota ledger per provider key and model. Cooldowns and remaining limits move routes automatically.", Theme.Small, Theme.Muted, 116, 15, 560, 20);
        _refresh = new GlowButton("REFRESH", ButtonKind.Ghost, 86) { Anchor = AnchorStyles.Top | AnchorStyles.Right };
        _refresh.Click += async (_, _) => await RefreshAsync();
        header.Controls.AddRange(new Control[] { title, sub, _refresh });
        header.Resize += (_, _) => { _refresh.Location = new Point(Math.Max(0, header.ClientSize.Width - _refresh.Width), 7); sub.Width = Math.Max(80, _refresh.Left - sub.Left - 8); };

        var gridCard = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(6), Margin = new Padding(0, 0, 0, 8) };
        Theme.StyleGrid(_grid);
        _grid.Dock = DockStyle.Fill;
        _grid.Columns.AddRange(new DataGridViewColumn[]
        {
            Theme.Column("provider", "Provider", 100, 85), Theme.Column("key", "Key", 110, 90), Theme.Column("model", "Model", 160, 110),
            Theme.Column("tokens", "Tokens", 85, 70), Theme.Column("requests", "Requests", 70, 65), Theme.Column("failed", "Failed", 55, 55),
            Theme.Column("cost", "Cost (USD)", 80, 70), Theme.Column("remaining", "Remaining", 150, 110), Theme.Column("status", "Status", 185, 120),
        });
        gridCard.Controls.Add(_grid);
        _note.Dock = DockStyle.Fill;

        root.Controls.Add(header, 0, 0);
        root.Controls.Add(gridCard, 0, 1);
        root.Controls.Add(_note, 0, 2);
        Controls.Add(root);
        _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        if (_busy || IsDisposed) return;
        _busy = true;
        try
        {
            var quota = await _runtime.Providers.GetQuotaAsync();
            _grid.Rows.Clear();
            foreach (var row in quota.OrderBy(q => q.ProviderId).ThenBy(q => q.KeyId))
            {
                string remaining = "";
                if (row.LimitRequests.HasValue) remaining += $"{row.RemainingRequests ?? 0:0}/{row.LimitRequests:0} req";
                if (row.LimitTokens.HasValue) remaining += (remaining.Length > 0 ? " · " : "") + $"{row.RemainingTokens ?? 0:0}/{row.LimitTokens:0} tok";
                if (row.RemainingRequests.HasValue && !row.LimitRequests.HasValue) remaining = $"{row.RemainingRequests:0} req";
                string status = row.CoolingDown ? $"cooling: {row.CooldownReason}" : (row.Requests == 0 ? "no calls yet" : "ok");
                int index = _grid.Rows.Add(row.ProviderId, row.KeyId, row.Model, row.InputTokens + row.OutputTokens, row.Requests, row.FailedRequests, row.CostUsd.ToString("0.0000"), remaining.Length == 0 ? "—" : remaining, status);
                _grid.Rows[index].Cells["status"].Style.ForeColor = row.CoolingDown ? Theme.Amber : row.FailedRequests > 0 && row.Requests == 0 ? Theme.Red : Theme.Muted;
                _grid.Rows[index].Cells["failed"].Style.ForeColor = row.FailedRequests > 0 ? Theme.Amber : Theme.Dim;
            }
            _note.ForeColor = quota.Count == 0 ? Theme.Muted : Theme.Dim;
            _note.Text = quota.Count == 0
                ? "No usage recorded on this machine yet. Send a chat message or use a provider, then refresh."
                : "Usage is counted on this machine only. Header limits are observed when a provider reports them; freellmapi quotas are managed by the provider.";
        }
        catch (BridgeException e)
        {
            _note.ForeColor = Theme.Red;
            _note.Text = $"Could not load usage [{e.Code}]: {e.Message}";
        }
        catch (Exception e)
        {
            _note.ForeColor = Theme.Red;
            _note.Text = "Could not load usage: " + e.Message;
        }
        finally { _busy = false; }
    }
}
