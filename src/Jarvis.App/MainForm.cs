using System.Runtime.InteropServices;
using Jarvis.App.Ui;
using Jarvis.App.Views;
using Jarvis.Core.Actions;
using Jarvis.Core.Agents;
using Jarvis.Core.Bridge;

namespace Jarvis.App;

public sealed class MainForm : Form
{
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 2, HTCLIENT = 1, HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14, HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, IntPtr lParam);

    private readonly AppRuntime _runtime;
    private readonly Dictionary<string, NavButton> _nav = new();
    private readonly Dictionary<string, Control> _views = new();
    private readonly ChatView _chat;
    private readonly AgentsView _agentsView;
    private readonly TeamsView _teamsView;
    private readonly UsageView _usageView;
    private readonly ActivityView _activity;
    private readonly AgentRosterList _roster = new();
    private readonly TableLayoutPanel _centerLayout = new();
    private readonly Label _topStatus = Theme.MakeLabel("● CONNECTING", Theme.SmallBold, Theme.Amber);
    private readonly Label _statusLeft = Theme.MakeLabel("Ready", Theme.Small, Theme.Muted);
    private readonly Label _statusRight = Theme.MakeLabel("", Theme.Small, Theme.Dim);
    private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 500 };
    private readonly Queue<ApprovalRequest> _approvalQueue = new();
    private readonly Label _approvalTitle = Theme.MakeLabel("", Theme.Bold, Theme.Text);
    private readonly Label _approvalMeta = Theme.MakeLabel("", Theme.Small, Theme.Muted);
    private readonly GlowButton _approveButton;
    private readonly GlowButton _denyButton;
    private ApprovalRequest? _currentApproval;
    private int _agentsDirty = 1;
    private string _section = "Chat";

    public MainForm(AppRuntime runtime)
    {
        _runtime = runtime;
        Text = "JARVIS — Desktop Cockpit";
        BackColor = Theme.Bg;
        ForeColor = Theme.Text;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(1180, 740);
        Size = new Size(1440, 900);
        WindowState = FormWindowState.Maximized;
        DoubleBuffered = true;
        Padding = new Padding(0);

        _activity = new ActivityView(SetStatus);

        // Root shell: custom title bar, three-column body, status bar.
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg, ColumnCount = 1, RowCount = 3, Margin = new Padding(0), Padding = new Padding(0) };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));

        // ---------- title bar ----------
        var top = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Panel, Margin = new Padding(0) };
        top.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Line);
            e.Graphics.DrawLine(pen, 0, top.Height - 1, top.Width, top.Height - 1);
            using var accent = new SolidBrush(Theme.Cyan);
            e.Graphics.FillRectangle(accent, 0, top.Height - 2, 188, 2);
        };
        var brand = Theme.MakeLabel("J.A.R.V.I.S", Theme.MonoBold, Theme.Cyan, 20, 15, 130, 24);
        var slash = Theme.MakeLabel("//", Theme.Mono, Theme.Dim, 146, 18, 22, 20);
        var chip = Theme.MakeLabel("DESKTOP COCKPIT", Theme.SmallBold, Theme.Muted, 172, 18, 180, 20);
        _topStatus.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _topStatus.TextAlign = ContentAlignment.MiddleRight;
        _topStatus.AutoSize = false;
        _topStatus.Height = 22;
        _topStatus.Width = 310;

        var btnMin = WindowButton("—", false);
        var btnMax = WindowButton("▢", false);
        var btnClose = WindowButton("✕", true);
        btnMin.Click += (_, _) => WindowState = FormWindowState.Minimized;
        btnMax.Click += (_, _) => ToggleMaximize();
        btnClose.Click += (_, _) => Close();
        top.Controls.AddRange(new Control[] { brand, slash, chip, _topStatus, btnMin, btnMax, btnClose });
        top.Resize += (_, _) =>
        {
            btnClose.Location = new Point(top.Width - btnClose.Width, 0);
            btnMax.Location = new Point(btnClose.Left - btnMax.Width, 0);
            btnMin.Location = new Point(btnMax.Left - btnMin.Width, 0);
            _topStatus.Location = new Point(Math.Max(370, btnMin.Left - _topStatus.Width - 14), 17);
        };
        foreach (var drag in new Control[] { top, brand, slash, chip, _topStatus }) EnableDrag(drag);

        // ---------- body ----------
        var body = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg, ColumnCount = 3, RowCount = 1, Margin = new Padding(0), Padding = new Padding(0) };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 196));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 306));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        // Left rail.
        var railCard = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(8, 10, 8, 8), Margin = new Padding(10, 10, 8, 8), BackColor = Theme.Panel };
        var railTitle = Theme.MakeLabel("WORKSPACE", Theme.SmallBold, Theme.Dim, 10, 6, 150, 18);
        railCard.Controls.Add(railTitle);
        var sections = new (string Name, string Glyph)[]
        {
            ("Chat", "◆"), ("Agents", "●"), ("Teams", "◌"), ("Connectors", "⇄"), ("Models", "◇"), ("Usage", "▦"), ("Activity", "≡"),
        };
        int y = 32;
        foreach (var (name, glyph) in sections)
        {
            var button = new NavButton(name, glyph) { Location = new Point(8, y), Width = 148, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            string section = name;
            button.Click += (_, _) => SelectSection(section);
            _nav[name] = button;
            railCard.Controls.Add(button);
            y += 46;
        }
        var railFooter = Theme.MakeLabel("v0.1.0 · local-first\r\nC# host + Python sidecar", Theme.Small, Theme.Dim, 10, 10, 150, 36);
        railFooter.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
        railCard.Controls.Add(railFooter);
        railCard.Resize += (_, _) =>
        {
            int w = Math.Max(100, railCard.ClientSize.Width - 16);
            foreach (var button in _nav.Values) button.Width = w;
            railFooter.Location = new Point(10, Math.Max(32 + sections.Length * 46 + 8, railCard.ClientSize.Height - 50));
        };

        // Center: approval strip + content.
        var centerWrap = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Padding = new Padding(8, 10, 8, 8), Margin = new Padding(0) };
        _centerLayout.Dock = DockStyle.Fill;
        _centerLayout.BackColor = Theme.Bg;
        _centerLayout.ColumnCount = 1;
        _centerLayout.RowCount = 2;
        _centerLayout.Margin = new Padding(0);
        _centerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _centerLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));
        _centerLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var approvalWrap = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Padding = new Padding(0, 0, 0, 8), Visible = false };
        var approvalCard = new CardPanel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(33, 27, 21), BorderColor = Theme.Amber, Padding = new Padding(14, 8, 12, 8), Radius = 10 };
        var approvalTag = Theme.MakeLabel("APPROVAL NEEDED", Theme.SmallBold, Theme.Amber, 0, 4, 160, 18);
        _approvalTitle.Location = new Point(0, 22);
        _approvalTitle.Size = new Size(600, 24);
        _approvalMeta.Location = new Point(0, 46);
        _approvalMeta.Size = new Size(600, 20);
        _approveButton = new GlowButton("APPROVE", ButtonKind.Primary, 106) { Anchor = AnchorStyles.Top | AnchorStyles.Right };
        _denyButton = new GlowButton("DENY", ButtonKind.Danger, 88) { Anchor = AnchorStyles.Top | AnchorStyles.Right };
        _approveButton.Click += (_, _) => ResolveApproval(true);
        _denyButton.Click += (_, _) => ResolveApproval(false);
        approvalCard.Controls.AddRange(new Control[] { approvalTag, _approvalTitle, _approvalMeta, _approveButton, _denyButton });
        approvalCard.Resize += (_, _) =>
        {
            _approveButton.Location = new Point(approvalCard.ClientSize.Width - 14 - _approveButton.Width, 26);
            _denyButton.Location = new Point(_approveButton.Left - 10 - _denyButton.Width, 26);
            int textWidth = Math.Max(160, _denyButton.Left - 24);
            _approvalTitle.Width = textWidth; _approvalMeta.Width = textWidth;
        };
        approvalCard.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Amber, 3);
            e.Graphics.DrawLine(pen, 1, 14, 1, approvalCard.Height - 14);
        };
        approvalWrap.Controls.Add(approvalCard);

        var contentHost = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg, Margin = new Padding(0) };
        _chat = new ChatView(_runtime, _activity.Add, SetStatus);
        _agentsView = new AgentsView(_runtime, _activity.Add, SetStatus);
        _teamsView = new TeamsView(_runtime, SetStatus);
        var connectorsView = new ConnectorsView(_runtime, _activity.Add, SetStatus);
        var modelsView = new ModelsView(_runtime, _activity.Add);
        _usageView = new UsageView(_runtime, SetStatus);
        foreach (var (name, view) in new (string, Control)[]
        {
            ("Chat", _chat), ("Agents", _agentsView), ("Teams", _teamsView), ("Connectors", connectorsView),
            ("Models", modelsView), ("Usage", _usageView), ("Activity", _activity),
        })
        {
            view.Dock = DockStyle.Fill;
            view.Visible = false;
            _views[name] = view;
            contentHost.Controls.Add(view);
        }
        _centerLayout.Controls.Add(approvalWrap, 0, 0);
        _centerLayout.Controls.Add(contentHost, 0, 1);
        centerWrap.Controls.Add(_centerLayout);

        // Right: live roster.
        var rail = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(8, 10, 8, 8), Margin = new Padding(0, 10, 10, 8), BackColor = Theme.Panel };
        var rosterHeader = new Panel { Dock = DockStyle.Top, Height = 46, BackColor = Theme.Panel };
        rosterHeader.Controls.Add(Theme.MakeLabel("AGENT ROSTER", Theme.SmallBold, Theme.Cyan, 4, 2, 200, 18));
        rosterHeader.Controls.Add(Theme.MakeLabel("live snapshot · ★ marks a team leader", Theme.Small, Theme.Dim, 4, 21, 260, 18));
        var rosterNote = new Panel { Dock = DockStyle.Bottom, Height = 52, BackColor = Theme.Panel };
        rosterNote.Controls.Add(Theme.MakeLabel("Chef can inspect any agent at any time.\r\nRisky actions wait for your approval.", Theme.Small, Theme.Dim, 4, 6, 270, 38));
        _roster.Dock = DockStyle.Fill;
        rail.Controls.Add(_roster);
        rail.Controls.Add(rosterHeader);
        rail.Controls.Add(rosterNote);
        _roster.BringToFront();

        body.Controls.Add(railCard, 0, 0);
        body.Controls.Add(centerWrap, 1, 0);
        body.Controls.Add(rail, 2, 0);

        // ---------- status bar ----------
        var status = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(10, 17, 30), Margin = new Padding(0) };
        status.Paint += (_, e) => { using var pen = new Pen(Theme.Line); e.Graphics.DrawLine(pen, 0, 0, status.Width, 0); };
        _statusLeft.AutoSize = false;
        _statusLeft.Location = new Point(16, 5);
        _statusLeft.Size = new Size(700, 18);
        _statusLeft.Font = Theme.Small;
        _statusRight.AutoSize = false;
        _statusRight.TextAlign = ContentAlignment.MiddleRight;
        _statusRight.Location = new Point(760, 5);
        _statusRight.Size = new Size(600, 18);
        _statusRight.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        status.Controls.AddRange(new Control[] { _statusLeft, _statusRight });
        _statusRight.Text = "home " + _runtime.Home;

        root.Controls.Add(top, 0, 0);
        root.Controls.Add(body, 0, 1);
        root.Controls.Add(status, 0, 2);
        Controls.Add(root);

        _runtime.Agents.UserFacing += OnUserFacing;
        _runtime.Agents.AgentUpdated += OnAgentUpdated;
        _runtime.Approvals.Requested += OnApprovalRequested;
        _runtime.Bridge.Event += OnBridgeEvent;
        _runtime.Bridge.Stderr += OnBridgeStderr;
        _uiTimer.Tick += (_, _) => OnUiTimer();
        _uiTimer.Start();
        FormClosing += OnFormClosing;

        SelectSection("Chat");
        RefreshAgents(true);
        _activity.Add("system", "JARVIS desktop cockpit started. Python sidecar connected; protocol " + BridgeClient.ProtocolVersion + ".");
    }

    private static Button WindowButton(string glyph, bool close)
    {
        var button = new Button
        {
            Text = glyph, Width = 46, Height = 54, FlatStyle = FlatStyle.Flat, BackColor = Theme.Panel, ForeColor = Theme.Muted,
            Font = new Font("Segoe UI Symbol", 10f, FontStyle.Regular, GraphicsUnit.Point), TabStop = false, Cursor = Cursors.Hand, UseVisualStyleBackColor = false,
            FlatAppearance = { BorderSize = 0, MouseOverBackColor = close ? Color.FromArgb(170, 52, 64) : Theme.PanelAlt, MouseDownBackColor = close ? Color.FromArgb(196, 58, 70) : Theme.PanelHot },
        };
        return button;
    }

    private void EnableDrag(Control control)
    {
        control.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            if (e.Clicks == 2) { ToggleMaximize(); return; }
            ReleaseCapture();
            SendMessage(Handle, WM_NCLBUTTONDOWN, HTCAPTION, IntPtr.Zero);
        };
    }

    private void ToggleMaximize() => WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;

    private void SetStatus(string text)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(new Action(() => SetStatus(text))); return; }
        _statusLeft.Text = text;
    }

    private void SelectSection(string section)
    {
        if (!_views.ContainsKey(section)) return;
        _section = section;
        foreach (var pair in _nav) pair.Value.Active = pair.Key == section;
        foreach (var pair in _views) pair.Value.Visible = pair.Key == section;
        _views[section].BringToFront();
        if (section == "Agents") _agentsView.RefreshData(true);
        else if (section == "Teams") _teamsView.RefreshData(true);
        else if (section == "Usage") _ = _usageView.RefreshAsync();
        else if (section == "Chat") RefreshAgents(true);
    }

    // ---------- runtime events (background threads) ----------
    private void OnUserFacing(string text)
    {
        if (IsDisposed) return;
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed) return;
                _chat.AddAssistantBroadcast(text);
                _activity.Add("chef", text);
                SetStatus("Chef posted an update.");
            }));
        }
        catch { }
    }

    private void OnAgentUpdated(AgentSnapshot snapshot) => Interlocked.Exchange(ref _agentsDirty, 1);

    private void OnApprovalRequested(ApprovalRequest request)
    {
        if (IsDisposed) return;
        try { BeginInvoke(new Action(() => EnqueueApproval(request))); } catch { }
    }

    private void OnBridgeEvent(string name, System.Text.Json.JsonElement data)
    {
        if (IsDisposed) return;
        try
        {
            string raw = data.ValueKind == System.Text.Json.JsonValueKind.Undefined ? "" : data.GetRawText();
            BeginInvoke(new Action(() => _activity.Add("bridge", $"{name} {raw}")));
        }
        catch { }
    }

    private void OnBridgeStderr(string line)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(line)) return;
        try
        {
            bool problem = line.Contains("Traceback", StringComparison.OrdinalIgnoreCase) || line.Contains("Error", StringComparison.OrdinalIgnoreCase) || line.Contains("Exception", StringComparison.OrdinalIgnoreCase);
            if (!problem && !line.StartsWith("warning", StringComparison.OrdinalIgnoreCase)) return;
            BeginInvoke(new Action(() => _activity.Add(problem ? "error" : "sidecar", line)));
        }
        catch { }
    }

    // ---------- approvals ----------
    private void EnqueueApproval(ApprovalRequest request)
    {
        if (_currentApproval is not null && _currentApproval.Id == request.Id) return;
        if (_currentApproval is null && _approvalQueue.Count == 0) { ShowApproval(request); return; }
        _approvalQueue.Enqueue(request);
        UpdateApprovalBadge();
    }

    private void ShowApproval(ApprovalRequest request)
    {
        _currentApproval = request;
        _approvalTitle.Text = $"{request.Agent} wants to  {request.Method}  →  {request.Target}";
        _approvalMeta.Text = $"risk: {request.Risk.ToUpperInvariant()}   ·   {request.Summary}";
        _centerLayout.RowStyles[0].Height = 102;
        _centerLayout.Controls[0]!.Visible = true;
        _approveButton.Enabled = true;
        _denyButton.Enabled = true;
        _activity.Add("approval", $"Waiting for you: {request.Agent} → {request.Method} on {request.Target} (risk {request.Risk}).");
        _statusLeft.Text = "Approval needed: " + request.Method;
        UpdateApprovalBadge();
        _approveButton.Focus();
    }

    private void ResolveApproval(bool approved)
    {
        var request = _currentApproval;
        if (request is null) return;
        _currentApproval = null;
        _runtime.Approvals.Resolve(request.Id, approved);
        _activity.Add("approval", $"{(approved ? "Approved" : "Denied")}: {request.Method} on {request.Target} for {request.Agent}.");
        _approveButton.Enabled = false;
        _denyButton.Enabled = false;
        if (_approvalQueue.Count > 0) ShowApproval(_approvalQueue.Dequeue());
        else
        {
            _centerLayout.Controls[0]!.Visible = false;
            _centerLayout.RowStyles[0].Height = 0;
            SetStatus(approved ? "Approved. The agent is continuing." : "Denied. The agent will stop that action and report honestly.");
            UpdateApprovalBadge();
        }
    }

    private void UpdateApprovalBadge()
    {
        int pending = _approvalQueue.Count + (_currentApproval is null ? 0 : 1);
        if (pending > 0)
        {
            _topStatus.Text = $"● APPROVAL NEEDED ({pending})";
            _topStatus.ForeColor = Theme.Amber;
        }
    }

    // ---------- periodic UI refresh ----------
    private void OnUiTimer()
    {
        if (IsDisposed) return;
        if (Interlocked.Exchange(ref _agentsDirty, 0) == 1) RefreshAgents(false);
        else if (_currentApproval is null && _approvalQueue.Count == 0 && _topStatus.Text.StartsWith("● APPROVAL", StringComparison.Ordinal)) RefreshAgents(true);
    }

    private void RefreshAgents(bool force)
    {
        if (IsDisposed) return;
        IReadOnlyList<AgentSnapshot> agents;
        try { agents = _runtime.Agents.GetAgents(); } catch { return; }
        _roster.SetSnapshots(agents, force);
        _chat.UpdateCockpit(agents);
        if (_currentApproval is null && _approvalQueue.Count == 0)
        {
            bool active = agents.Any(a => a.IsBusy || a.State == "WaitingOnAgent");
            _topStatus.Text = active ? "● AGENTS ACTIVE" : "● PYTHON CONNECTED";
            _topStatus.ForeColor = active ? Theme.Amber : Theme.Green;
        }
        if (_section == "Agents") _agentsView.RefreshData();
        else if (_section == "Teams") _teamsView.RefreshData();
    }

    // ---------- window plumbing ----------
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg != WM_NCHITTEST || WindowState != FormWindowState.Normal || (int)m.Result != HTCLIENT) return;
        Point p = PointToClient(Cursor.Position);
        const int grip = 7;
        bool left = p.X <= grip, right = p.X >= ClientSize.Width - grip, top = p.Y <= grip, bottom = p.Y >= ClientSize.Height - grip;
        int hit = left && top ? HTTOPLEFT : right && top ? HTTOPRIGHT : left && bottom ? HTBOTTOMLEFT : right && bottom ? HTBOTTOMRIGHT
            : left ? HTLEFT : right ? HTRIGHT : top ? HTTOP : bottom ? HTBOTTOM : 0;
        if (hit != 0) m.Result = (IntPtr)hit;
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        _uiTimer.Stop();
        if (_currentApproval is not null) { _runtime.Approvals.Resolve(_currentApproval.Id, false); _currentApproval = null; }
        while (_approvalQueue.Count > 0) _runtime.Approvals.Resolve(_approvalQueue.Dequeue().Id, false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _uiTimer.Stop();
            _uiTimer.Dispose();
            _runtime.Agents.UserFacing -= OnUserFacing;
            _runtime.Agents.AgentUpdated -= OnAgentUpdated;
            _runtime.Approvals.Requested -= OnApprovalRequested;
            _runtime.Bridge.Event -= OnBridgeEvent;
            _runtime.Bridge.Stderr -= OnBridgeStderr;
        }
        base.Dispose(disposing);
    }
}
