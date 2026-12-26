using System.Text.Json;
using Jarvis.App.Ui;
using Jarvis.Core.Bridge;
using Jarvis.Core.Providers;

namespace Jarvis.App.Views;

internal sealed class ModelsView : UserControl
{
    private sealed class ProviderChoice
    {
        public string Id { get; init; } = "";
        public string Display { get; init; } = "";
        public override string ToString() => Display;
    }

    private sealed class KeyChoice
    {
        public string Id { get; init; } = "";
        public string Display { get; init; } = "";
        public override string ToString() => Display;
    }

    private readonly AppRuntime _runtime;
    private readonly Action<string, string> _log;
    private readonly DataGridView _grid = new();
    private readonly ComboBox _providerCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat };
    private readonly TextBox _keyBox = new() { PlaceholderText = "paste a key (hidden)", UseSystemPasswordChar = true };
    private readonly TextBox _labelBox = new() { PlaceholderText = "label, e.g. work" };
    private readonly ComboBox _keyCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat };
    private readonly TextBox _baseUrl = new() { PlaceholderText = "https://…/v1" };
    private readonly TextBox _modelsBox = new() { PlaceholderText = "models, comma separated (or use Introspect)" };
    private readonly NumericUpDown _priority = new() { Minimum = 0, Maximum = 100, Value = 50 };
    private readonly CheckBox _enabled = new() { Text = "Enabled", AutoSize = true, ForeColor = Theme.Text, BackColor = Color.Transparent };
    private readonly Label _msg = Theme.MakeLabel("", Theme.Small, Theme.Muted, 0, 0, 600, 18);
    private readonly GlowButton _refresh;
    private readonly GlowButton _introspect;
    private ProviderSnapshot _snapshot = new();
    private bool _updating;
    private bool _busy;

    public ModelsView(AppRuntime runtime, Action<string, string> log)
    {
        _runtime = runtime; _log = log;
        Dock = DockStyle.Fill;
        BackColor = Theme.Bg;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg, ColumnCount = 1, RowCount = 5, Margin = new Padding(0) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 118));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 118));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));

        var header = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        var title = Theme.MakeLabel("MODELS", Theme.Heading, Theme.Text, 2, 8, 110, 28);
        var sub = Theme.MakeLabel("One routing pool across providers and keys. Quota, cooldown and fallback live in the Python provider service.", Theme.Small, Theme.Muted, 116, 15, 560, 20);
        _refresh = new GlowButton("REFRESH", ButtonKind.Ghost, 86) { Anchor = AnchorStyles.Top | AnchorStyles.Right };
        _introspect = new GlowButton("INTROSPECT", ButtonKind.Secondary, 106) { Anchor = AnchorStyles.Top | AnchorStyles.Right };
        _refresh.Click += async (_, _) => await RefreshAsync();
        _introspect.Click += async (_, _) => await IntrospectAsync();
        header.Controls.AddRange(new Control[] { title, sub, _refresh, _introspect });
        header.Resize += (_, _) =>
        {
            _refresh.Location = new Point(Math.Max(0, header.ClientSize.Width - _refresh.Width), 7);
            _introspect.Location = new Point(Math.Max(0, _refresh.Left - _introspect.Width - 8), 7);
            sub.Width = Math.Max(80, _introspect.Left - sub.Left - 8);
        };

        var gridCard = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(6), Margin = new Padding(0, 0, 0, 8) };
        Theme.StyleGrid(_grid);
        _grid.Dock = DockStyle.Fill;
        _grid.Columns.AddRange(new DataGridViewColumn[]
        {
            Theme.Column("provider", "Provider", 125, 105), Theme.Column("type", "Adapter", 85, 70), Theme.Column("enabled", "On", 34, 34),
            Theme.Column("url", "Base URL", 170, 110), Theme.Column("models", "Models", 170, 100), Theme.Column("keys", "Keys (hints only)", 150, 100),
            Theme.Column("priority", "Priority", 48, 48), Theme.Column("quota", "Quota", 95, 80),
        });
        _grid.SelectionChanged += (_, _) =>
        {
            if (_updating) return;
            string? id = _grid.SelectedRows.Count > 0 ? _grid.SelectedRows[0].Cells["provider"].Value?.ToString() : null;
            if (id is null) return;
            for (int i = 0; i < _providerCombo.Items.Count; i++)
                if (_providerCombo.Items[i] is ProviderChoice choice && choice.Id == id) { _updating = true; _providerCombo.SelectedIndex = i; _updating = false; break; }
            LoadProvider();
        };
        gridCard.Controls.Add(_grid);

        var keysCard = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(8, 4, 8, 4), Margin = new Padding(0, 0, 0, 8) };
        var keysFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = true, AutoScroll = false, BackColor = Theme.Panel, Margin = new Padding(0) };
        _providerCombo.Width = 170; _keyBox.Width = 210; _labelBox.Width = 120; _keyCombo.Width = 210;
        _providerCombo.SelectedIndexChanged += (_, _) => { if (!_updating) LoadProvider(); };
        keysFlow.Controls.Add(Field("PROVIDER", _providerCombo, 176));
        keysFlow.Controls.Add(Field("NEW KEY", _keyBox, 216));
        keysFlow.Controls.Add(Field("LABEL", _labelBox, 126));
        keysFlow.Controls.Add(ButtonField(" ", new GlowButton("ADD KEY", ButtonKind.Primary, 96), 104, async () => await AddKeyAsync()));
        keysFlow.Controls.Add(Field("SAVED KEY", _keyCombo, 216));
        keysFlow.Controls.Add(ButtonField(" ", new GlowButton("REMOVE KEY", ButtonKind.Secondary, 112), 120, async () => await RemoveKeyAsync()));
        keysCard.Controls.Add(keysFlow);

        var configCard = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(8, 4, 8, 4), Margin = new Padding(0, 0, 0, 6) };
        var configFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = true, AutoScroll = false, BackColor = Theme.Panel, Margin = new Padding(0) };
        _baseUrl.Width = 260; _modelsBox.Width = 290; _priority.Width = 70; _enabled.Padding = new Padding(0, 6, 0, 0);
        configFlow.Controls.Add(Field("BASE URL (freellmapi or custom endpoint)", _baseUrl, 266));
        configFlow.Controls.Add(Field("MODELS", _modelsBox, 296));
        configFlow.Controls.Add(Field("PRIORITY", _priority, 76));
        configFlow.Controls.Add(Field("STATE", _enabled, 80));
        configFlow.Controls.Add(ButtonField(" ", new GlowButton("SAVE PROVIDER", ButtonKind.Secondary, 126), 134, async () => await SaveProviderAsync()));
        configCard.Controls.Add(configFlow);

        _msg.Dock = DockStyle.Fill;
        _msg.Margin = new Padding(2, 2, 0, 0);

        root.Controls.Add(header, 0, 0);
        root.Controls.Add(gridCard, 0, 1);
        root.Controls.Add(keysCard, 0, 2);
        root.Controls.Add(configCard, 0, 3);
        root.Controls.Add(_msg, 0, 4);
        Controls.Add(root);
        SetMessage("Keys are stored by the sidecar under JARVIS_HOME\\providers.json and are never returned to this window. freellmapi is managed: add its URL and key, then Introspect to load its models.");
        _ = RefreshAsync();
    }

    private static Panel Field(string label, Control input, int width)
    {
        var panel = new Panel { Width = width, Height = 56, BackColor = Theme.Panel, Margin = new Padding(0, 0, 8, 4) };
        var caption = Theme.MakeLabel(label, Theme.SmallBold, Theme.Muted, 0, 0, width, 18);
        StyleInput(input);
        input.Location = new Point(0, 22);
        input.Width = width - 4;
        input.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
        panel.Controls.Add(caption);
        panel.Controls.Add(input);
        return panel;
    }

    private static Panel ButtonField(string label, GlowButton button, int width, Func<Task> onClick)
    {
        var panel = new Panel { Width = width, Height = 56, BackColor = Theme.Panel, Margin = new Padding(0, 0, 8, 4) };
        panel.Controls.Add(Theme.MakeLabel(label, Theme.SmallBold, Theme.Muted, 0, 0, width, 18));
        button.Location = new Point(0, 21);
        button.Click += async (_, _) => await onClick();
        panel.Controls.Add(button);
        return panel;
    }

    private static void StyleInput(Control input)
    {
        input.BackColor = Theme.PanelAlt;
        input.ForeColor = Theme.Text;
        input.Font = Theme.Base;
        if (input is TextBox tb) tb.BorderStyle = BorderStyle.FixedSingle;
        input.Margin = new Padding(0);
    }

    private void SetMessage(string text, bool error = false)
    {
        if (IsDisposed) return;
        _msg.Text = text;
        _msg.ForeColor = error ? Theme.Red : Theme.Muted;
    }

    private ProviderInfo? SelectedProvider()
    {
        string? id = (_providerCombo.SelectedItem as ProviderChoice)?.Id;
        return id == null ? null : _snapshot.Providers.FirstOrDefault(p => p.Id == id);
    }

    private async Task RefreshAsync(string? selectProvider = null)
    {
        if (_busy || IsDisposed) return;
        _busy = true;
        try
        {
            selectProvider ??= (_providerCombo.SelectedItem as ProviderChoice)?.Id;
            _snapshot = await _runtime.Providers.GetAsync();
            _updating = true;
            _grid.SuspendLayout();
            _grid.Rows.Clear();
            foreach (var p in _snapshot.Providers)
            {
                string hint = p.Keys.Count == 0 ? "—" : string.Join(", ", p.Keys.Select(k => string.IsNullOrWhiteSpace(k.Label) ? k.Hint : $"{k.Label} {k.Hint}"));
                string models = p.Models.Count == 0 ? "— (add or Introspect)" : string.Join(", ", p.Models.Take(4)) + (p.Models.Count > 4 ? $" +{p.Models.Count - 4}" : "");
                int row = _grid.Rows.Add(p.Id, p.Type.Replace("_", " "), p.Enabled ? "yes" : "no", string.IsNullOrWhiteSpace(p.BaseUrl) ? "—" : p.BaseUrl, models, hint, p.Priority, p.ManagedQuotas ? "managed" : "direct");
                _grid.Rows[row].Cells["enabled"].Style.ForeColor = p.Enabled ? Theme.Green : Theme.Dim;
                _grid.Rows[row].Cells["keys"].Style.ForeColor = p.Keys.Count > 0 ? Theme.Green : Theme.Muted;
                _grid.Rows[row].Cells["models"].Style.ForeColor = p.Models.Count > 0 ? Theme.Text : Theme.Amber;
            }
            _providerCombo.Items.Clear();
            foreach (var p in _snapshot.Providers) _providerCombo.Items.Add(new ProviderChoice { Id = p.Id, Display = string.IsNullOrWhiteSpace(p.Label) ? p.Id : $"{p.Id} · {p.Label}" });
            int index = _snapshot.Providers.FindIndex(p => p.Id == selectProvider);
            if (_providerCombo.Items.Count > 0) _providerCombo.SelectedIndex = Math.Max(0, index);
            _updating = false;
            _grid.ResumeLayout();
            LoadProvider();
        }
        catch (BridgeException e)
        {
            SetMessage($"Could not load providers [{e.Code}]: {e.Message}", true);
        }
        catch (Exception e)
        {
            SetMessage("Could not load providers: " + e.Message, true);
        }
        finally { _busy = false; }
    }

    private void LoadProvider()
    {
        var p = SelectedProvider();
        _keyCombo.Items.Clear();
        if (p is null)
        {
            _baseUrl.Text = ""; _modelsBox.Text = ""; _enabled.Checked = false;
            return;
        }
        _baseUrl.Text = p.BaseUrl;
        _modelsBox.Text = string.Join(", ", p.Models);
        _priority.Value = Math.Clamp((decimal)p.Priority, _priority.Minimum, _priority.Maximum);
        _enabled.Checked = p.Enabled;
        foreach (var key in p.Keys) _keyCombo.Items.Add(new KeyChoice { Id = key.Id, Display = string.IsNullOrWhiteSpace(key.Label) ? key.Hint : $"{key.Label} · {key.Hint}" });
        if (_keyCombo.Items.Count > 0) _keyCombo.SelectedIndex = 0;
    }

    private async Task AddKeyAsync()
    {
        var p = SelectedProvider();
        if (p is null || _busy) return;
        string key = _keyBox.Text.Trim();
        if (key.Length == 0) { SetMessage("Paste a key into NEW KEY first.", true); return; }
        _busy = true;
        try
        {
            await _runtime.Providers.AddKeyAsync(p.Id, key, _labelBox.Text.Trim());
            _keyBox.Clear(); _labelBox.Clear();
            _log("providers", $"Added a key to {p.Id}. The value was not written to the activity log.");
            _busy = false;
            SetMessage($"Key added to {p.Id}. It stays in the sidecar store; the window only ever sees a hint. Introspect to refresh models.");
            await RefreshAsync(p.Id);
        }
        catch (BridgeException e) { _busy = false; SetMessage($"Key was not added [{e.Code}]: {e.Message}", true); }
        catch (Exception e) { _busy = false; SetMessage("Key was not added: " + e.Message, true); }
    }

    private async Task RemoveKeyAsync()
    {
        var p = SelectedProvider();
        var key = _keyCombo.SelectedItem as KeyChoice;
        if (p is null || key is null || _busy) { SetMessage("Select a provider and a saved key to remove.", true); return; }
        _busy = true;
        try
        {
            await _runtime.Providers.RemoveKeyAsync(p.Id, key.Id);
            _log("providers", $"Removed a key from {p.Id}.");
            _busy = false;
            SetMessage($"Removed the key from {p.Id}.");
            await RefreshAsync(p.Id);
        }
        catch (BridgeException e) { _busy = false; SetMessage($"Key was not removed [{e.Code}]: {e.Message}", true); }
    }

    private async Task SaveProviderAsync()
    {
        var p = SelectedProvider();
        if (p is null || _busy) return;
        _busy = true;
        try
        {
            var models = _modelsBox.Text.Split(new[] { ',', ';', '\n', '\r', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
            var patch = new Dictionary<string, object?>
            {
                ["base_url"] = _baseUrl.Text.Trim(), ["models"] = models, ["priority"] = (double)_priority.Value, ["enabled"] = _enabled.Checked,
            };
            await _runtime.Providers.ConfigureAsync(p.Id, patch);
            _log("providers", $"Configured {p.Id}: {models.Count} model(s), priority {(int)_priority.Value}.");
            _busy = false;
            SetMessage($"Saved {p.Id}. Priority {_priority.Value:0} · {models.Count} model(s).");
            await RefreshAsync(p.Id);
        }
        catch (BridgeException e) { _busy = false; SetMessage($"Provider was not saved [{e.Code}]: {e.Message}", true); }
        catch (Exception e) { _busy = false; SetMessage("Provider was not saved: " + e.Message, true); }
    }

    private async Task IntrospectAsync()
    {
        var p = SelectedProvider();
        if (p is null || _busy) return;
        _busy = true;
        SetMessage($"Introspecting {p.Id}…");
        try
        {
            var snapshot = await _runtime.Providers.IntrospectAsync(p.Id);
            var fresh = snapshot.Providers.FirstOrDefault(x => x.Id == p.Id);
            int count = fresh?.Models.Count ?? 0;
            _log("providers", $"Introspected {p.Id}: {count} model(s) reported.");
            _busy = false;
            SetMessage(count == 0 ? $"{p.Id} returned no models. Add a key or set the correct base URL, then try again." : $"{p.Id}: {count} model(s) — " + string.Join(", ", fresh!.Models.Take(8)) + (count > 8 ? " …" : ""), count == 0);
            await RefreshAsync(p.Id);
        }
        catch (BridgeException e) { _busy = false; SetMessage($"Introspection failed [{e.Code}]: {e.Message}", true); _log("providers", $"Introspect {p.Id} failed [{e.Code}]."); }
        catch (Exception e) { _busy = false; SetMessage("Introspection failed: " + e.Message, true); }
    }
}
