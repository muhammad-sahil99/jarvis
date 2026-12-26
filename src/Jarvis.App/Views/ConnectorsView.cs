using System.Text.Json;
using Jarvis.App.Ui;
using Jarvis.Core.Bridge;

namespace Jarvis.App.Views;

internal sealed class ConnectorsView : UserControl
{
    private sealed record ConnectorRow(
        string Id, string Name, string Build, string State, string Mode, string Transport, string Detail,
        bool RequiresUser, string LastError, string Account, List<string> Capabilities, List<string> Missing);

    private readonly AppRuntime _runtime;
    private readonly Action<string, string> _log;
    private readonly Action<string> _status;
    private readonly DataGridView _grid = new();
    private readonly Label _detail = Theme.MakeLabel("", Theme.Small, Theme.Text, 0, 0, 300, 150);
    private readonly RichTextBox _result = new();
    private readonly TextBox _token = new() { PlaceholderText = "token / bot token / OAuth token", UseSystemPasswordChar = true };
    private readonly TextBox _key = new() { PlaceholderText = "Trello key (optional)", UseSystemPasswordChar = true };
    private readonly GlowButton _refresh;
    private List<ConnectorRow> _rows = new();
    private bool _busy;

    public ConnectorsView(AppRuntime runtime, Action<string, string> log, Action<string> status)
    {
        _runtime = runtime; _log = log; _status = status;
        Dock = DockStyle.Fill;
        BackColor = Theme.Bg;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg, ColumnCount = 1, RowCount = 4, Margin = new Padding(0) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 124));

        var header = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        var title = Theme.MakeLabel("CONNECTORS", Theme.Heading, Theme.Text, 2, 8, 150, 28);
        var sub = Theme.MakeLabel("build = API logic tested against a fake service · beta = browser automation, needs live testing · shell / planned = not built", Theme.Small, Theme.Muted, 156, 15, 680, 20);
        _refresh = new GlowButton("REFRESH", ButtonKind.Ghost, 86) { Anchor = AnchorStyles.Top | AnchorStyles.Right };
        _refresh.Click += async (_, _) => await RefreshListAsync(true);
        header.Controls.AddRange(new Control[] { title, sub, _refresh });
        header.Resize += (_, _) => { _refresh.Location = new Point(Math.Max(0, header.ClientSize.Width - _refresh.Width), 7); sub.Width = Math.Max(80, _refresh.Left - sub.Left - 8); };

        var body = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg, ColumnCount = 2, RowCount = 1, Margin = new Padding(0) };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 62));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 38));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var gridCard = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(6), Margin = new Padding(0, 0, 8, 8) };
        Theme.StyleGrid(_grid);
        _grid.Dock = DockStyle.Fill;
        _grid.ReadOnly = false; // only so cells can show rich detail via selection; editing is blocked in CellBeginEdit
        _grid.CellBeginEdit += (_, e) => e.Cancel = true;
        _grid.Columns.AddRange(new DataGridViewColumn[]
        {
            Theme.Column("name", "Connector", 105, 95), Theme.Column("build", "Build", 62, 55), Theme.Column("state", "State", 92, 75),
            Theme.Column("mode", "Control", 68, 60), Theme.Column("transport", "Transport", 70, 60), Theme.Column("detail", "Detail", 250, 130),
        });
        _grid.SelectionChanged += (_, _) => ShowSelected();
        gridCard.Controls.Add(_grid);

        var side = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg, ColumnCount = 1, RowCount = 2, Margin = new Padding(0, 0, 0, 8) };
        side.RowStyles.Add(new RowStyle(SizeType.Absolute, 164));
        side.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var detailCard = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(10), Margin = new Padding(0, 0, 0, 8) };
        _detail.Dock = DockStyle.Fill;
        _detail.Font = Theme.Small;
        _detail.ForeColor = Theme.Muted;
        detailCard.Controls.Add(_detail);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = true, BackColor = Theme.Bg, AutoScroll = true, Margin = new Padding(0) };
        buttons.Controls.Add(MakeAction("CONNECT", ButtonKind.Primary, async () => await RunAsync("connect", () => _runtime.Bridge.CallAsync("connectors.connect", ConnectParameters()))));
        buttons.Controls.Add(MakeAction("DISCONNECT", ButtonKind.Secondary, async () => await RunAsync("disconnect", () => _runtime.Bridge.CallAsync("connectors.disconnect", new { connector_id = SelectedId() }))));
        buttons.Controls.Add(MakeAction("OBSERVE", ButtonKind.Secondary, async () => await RunAsync("observe", () => _runtime.Bridge.CallAsync("connectors.observe", new { connector_id = SelectedId() }))));
        buttons.Controls.Add(MakeAction("RECOVER", ButtonKind.Secondary, async () => await RunAsync("recover", () => _runtime.Bridge.CallAsync("connectors.recover", new { connector_id = SelectedId() }))));
        buttons.Controls.Add(MakeAction("PAUSE", ButtonKind.Secondary, async () => await RunAsync("pause", () => _runtime.Bridge.CallAsync("connectors.pause", new { connector_id = SelectedId() }))));
        buttons.Controls.Add(MakeAction("RESUME", ButtonKind.Secondary, async () => await RunAsync("resume", () => _runtime.Bridge.CallAsync("connectors.resume", new { connector_id = SelectedId() }))));
        buttons.Controls.Add(MakeAction("TAKE OVER", ButtonKind.Secondary, async () => await RunAsync("take_over", () => _runtime.Bridge.CallAsync("connectors.take_over", new { connector_id = SelectedId() }))));
        buttons.Controls.Add(MakeAction("HAND BACK", ButtonKind.Secondary, async () => await RunAsync("hand_back", () => _runtime.Bridge.CallAsync("connectors.hand_back", new { connector_id = SelectedId() }))));
        side.Controls.Add(detailCard, 0, 0);
        side.Controls.Add(buttons, 0, 1);
        body.Controls.Add(gridCard, 0, 0);
        body.Controls.Add(side, 1, 0);

        // Credentials strip. Tokens are sent once to the sidecar and stored protected there; they are never shown again.
        var creds = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg, WrapContents = false, Margin = new Padding(0, 0, 0, 4), Padding = new Padding(2, 5, 0, 0) };
        creds.Controls.Add(Theme.MakeLabel("TOKEN", Theme.SmallBold, Theme.Muted));
        _token.Width = 240; _token.BackColor = Theme.PanelAlt; _token.ForeColor = Theme.Text; _token.BorderStyle = BorderStyle.FixedSingle; _token.Font = Theme.Base; _token.Margin = new Padding(0, 2, 10, 0);
        creds.Controls.Add(_token);
        creds.Controls.Add(Theme.MakeLabel("TRELLO KEY", Theme.SmallBold, Theme.Muted));
        _key.Width = 130; _key.BackColor = Theme.PanelAlt; _key.ForeColor = Theme.Text; _key.BorderStyle = BorderStyle.FixedSingle; _key.Font = Theme.Base; _key.Margin = new Padding(0, 2, 10, 0);
        creds.Controls.Add(_key);
        creds.Controls.Add(Theme.MakeLabel("Slack / Notion / Linear / Telegram: paste token, then Connect. Trello: key + token. WhatsApp and browser sites: no token; press Connect.", Theme.Small, Theme.Dim));

        var resultCard = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(8), Margin = new Padding(0) };
        _result.Dock = DockStyle.Fill;
        _result.BorderStyle = BorderStyle.None;
        _result.BackColor = Theme.Panel;
        _result.ForeColor = Theme.Text;
        _result.Font = Theme.Mono;
        _result.ReadOnly = true;
        _result.DetectUrls = false;
        _result.Text = "Select a connector, then use Connect / Observe / Recover / Pause / Take over / Hand back. Results and error details appear here.\r\nWhatsApp: personal WhatsApp has no official full-control API. The browser connector is beta and can break when WhatsApp changes its page. Never attach two agents to the same account at once (a lease prevents it). Automatic two-way call audio is not built; start_call opens the call and uses text-to-speech prompts only.";
        resultCard.Controls.Add(_result);

        root.Controls.Add(header, 0, 0);
        root.Controls.Add(body, 0, 1);
        root.Controls.Add(creds, 0, 2);
        root.Controls.Add(resultCard, 0, 3);
        Controls.Add(root);
        _ = RefreshListAsync(true);
    }

    private GlowButton MakeAction(string text, ButtonKind kind, Func<Task> handler)
    {
        var button = new GlowButton(text, kind, 104) { Margin = new Padding(0, 0, 8, 8) };
        button.Click += async (_, _) => await handler();
        return button;
    }

    private string SelectedId() => _grid.SelectedRows.Count > 0 ? _grid.SelectedRows[0].Cells["id"].Value?.ToString() ?? "" : "";

    private Dictionary<string, object?> ConnectParameters()
    {
        var args = new Dictionary<string, object?>();
        string id = SelectedId();
        if (id == "trello") args["key"] = _key.Text.Trim();
        args["token"] = _token.Text.Trim();
        return new Dictionary<string, object?> { ["connector_id"] = id, ["args"] = args };
    }

    private static string Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static bool Flag(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    private static List<string> Strings(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
        ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").ToList() : new();

    private async Task RefreshListAsync(bool force = false)
    {
        if (IsDisposed || _busy || !Visible && !force) return;
        try
        {
            var data = await _runtime.Bridge.CallAsync("connectors.list", new { }, TimeSpan.FromSeconds(20));
            string? selected = _grid.SelectedRows.Count > 0 ? _grid.SelectedRows[0].Cells["id"].Value?.ToString() : null;
            var rows = new List<ConnectorRow>();
            if (data.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in data.EnumerateArray())
                    rows.Add(new ConnectorRow(Str(c, "id"), Str(c, "name"), Str(c, "build_level"), Str(c, "state"), Str(c, "mode"), Str(c, "transport"), Str(c, "detail"), Flag(c, "requires_user"), Str(c, "last_error"), Str(c, "account"), Strings(c, "capabilities"), Strings(c, "missing")));
            }
            _rows = rows;
            _grid.SuspendLayout();
            _grid.Rows.Clear();
            int selectIndex = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                _grid.Rows.Add(r.Id, r.Build, r.State, r.Mode, r.Transport, r.Detail);
                _grid.Rows[i].Cells["build"].Style.ForeColor = Theme.BuildLevelColor(r.Build);
                _grid.Rows[i].Cells["state"].Style.ForeColor = r.State == "ready" ? Theme.Green : r.RequiresUser ? Theme.Amber : r.State is "error" or "needs_auth" ? Theme.Red : Theme.Muted;
                if (selected != null && r.Id == selected) selectIndex = i;
            }
            if (_grid.Rows.Count > 0) _grid.Rows[selectIndex].Selected = true;
            _grid.ResumeLayout();
            ShowSelected();
        }
        catch (BridgeException e)
        {
            _result.Text = $"Could not list connectors [{e.Code}]\r\n{e.Message}";
        }
        catch (Exception e)
        {
            _result.Text = "Could not list connectors: " + e.Message;
        }
    }

    private void ShowSelected()
    {
        string id = SelectedId();
        var row = _rows.FirstOrDefault(r => r.Id == id);
        if (row is null) { _detail.Text = "Select a connector to see its state, capabilities and limits."; return; }
        _detail.Text =
            $"{row.Name}  ·  build: {row.Build}  ·  transport: {row.Transport}\r\n" +
            $"state: {row.State}   control: {row.Mode}{(row.RequiresUser ? "   NEEDS YOU" : "")}{(row.Account.Length > 0 ? "   account: " + row.Account : "")}\r\n" +
            $"{row.Detail}\r\n" +
            (row.LastError.Length > 0 ? $"last error: {row.LastError}\r\n" : "") +
            $"can: {string.Join(", ", row.Capabilities)}\r\n" +
            $"missing: {string.Join(", ", row.Missing)}";
    }

    private async Task RunAsync(string action, Func<Task<JsonElement>> call)
    {
        if (_busy) return;
        string id = SelectedId();
        if (id.Length == 0) { _status("Select a connector first."); return; }
        _busy = true;
        _status($"{id}: {action}…");
        try
        {
            var data = await call();
            if (action == "connect") { _token.Clear(); _key.Clear(); }
            _result.Text = $"{id}.{action} OK\r\n" + JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
            _log("connector", $"{id}.{action} completed.");
            _status($"{id}: {action} completed.");
        }
        catch (BridgeException e)
        {
            string raw = e.ErrorData.ValueKind == JsonValueKind.Undefined ? "" : "\r\n" + JsonSerializer.Serialize(e.ErrorData, new JsonSerializerOptions { WriteIndented = true });
            _result.Text = $"{id}.{action} failed [{e.Code}]\r\n{e.Message}{raw}";
            _log("connector", $"{id}.{action} failed [{e.Code}]: {e.Message}");
            _status($"{id}: {action} needs attention.");
        }
        catch (Exception e)
        {
            _result.Text = $"{id}.{action} failed\r\n{e.Message}";
            _log("connector", $"{id}.{action} failed: {e.Message}");
            _status($"{id}: {action} failed.");
        }
        finally
        {
            _busy = false;
            await RefreshListAsync(true);
        }
    }
}
