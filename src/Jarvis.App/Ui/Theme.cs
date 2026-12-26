using System.ComponentModel;
using System.Drawing.Drawing2D;
using Jarvis.Core.Agents;

namespace Jarvis.App.Ui;

internal enum ButtonKind { Primary, Secondary, Danger, Ghost }
internal enum Mood { Idle, Busy, Alert }

internal static class Theme
{
    public static readonly Color Bg = Color.FromArgb(8, 13, 24);
    public static readonly Color Panel = Color.FromArgb(14, 23, 39);
    public static readonly Color PanelAlt = Color.FromArgb(20, 32, 52);
    public static readonly Color PanelHot = Color.FromArgb(27, 45, 70);
    public static readonly Color Line = Color.FromArgb(36, 56, 84);
    public static readonly Color Text = Color.FromArgb(228, 238, 250);
    public static readonly Color Muted = Color.FromArgb(132, 152, 180);
    public static readonly Color Dim = Color.FromArgb(88, 106, 132);
    public static readonly Color Cyan = Color.FromArgb(72, 224, 208);
    public static readonly Color Amber = Color.FromArgb(255, 186, 102);
    public static readonly Color Red = Color.FromArgb(255, 112, 122);
    public static readonly Color Green = Color.FromArgb(124, 230, 166);
    public static readonly Color Violet = Color.FromArgb(166, 142, 255);

    public static readonly Font Base = new("Segoe UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
    public static readonly Font Small = new("Segoe UI", 8.25f, FontStyle.Regular, GraphicsUnit.Point);
    public static readonly Font SmallBold = new("Segoe UI", 8.25f, FontStyle.Bold, GraphicsUnit.Point);
    public static readonly Font Bold = new("Segoe UI", 9.5f, FontStyle.Bold, GraphicsUnit.Point);
    public static readonly Font Heading = new("Segoe UI", 14f, FontStyle.Bold, GraphicsUnit.Point);
    public static readonly Font Hero = new("Segoe UI", 22f, FontStyle.Bold, GraphicsUnit.Point);
    public static readonly Font Mono = new("Cascadia Mono", 8.75f, FontStyle.Regular, GraphicsUnit.Point);
    public static readonly Font MonoBold = new("Cascadia Mono", 11f, FontStyle.Bold, GraphicsUnit.Point);

    public static GraphicsPath RoundRect(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        if (r.Width <= 0 || r.Height <= 0) return path;
        int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0) { path.AddRectangle(r); return path; }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public static string Clip(string? text, int max) => string.IsNullOrEmpty(text) ? "" : (text.Length <= max ? text.Replace('\n', ' ').Replace('\r', ' ') : text[..max].Replace('\n', ' ').Replace('\r', ' ') + "…");

    public static Color StateColor(string state) => state switch
    {
        "Working" => Amber,
        "Thinking" => Cyan,
        "WaitingOnAgent" => Violet,
        "Error" => Red,
        _ => Dim,
    };

    public static Color BuildLevelColor(string level) => level switch
    {
        "built" => Green, "beta" => Amber, "shell" => Violet, _ => Red,
    };

    public static Color RiskColor(string? risk) => (risk ?? "").ToLowerInvariant() switch
    {
        "read" or "write" => Green, "send" or "call" => Amber, "delete" or "spend" or "publish" => Red, _ => Violet,
    };

    public static Button MakeButton(string text, ButtonKind kind = ButtonKind.Secondary, int width = 110)
    {
        Color back = kind switch { ButtonKind.Primary => Cyan, ButtonKind.Danger => Color.FromArgb(74, 30, 42), ButtonKind.Ghost => Color.Transparent, _ => PanelAlt };
        Color fore = kind switch { ButtonKind.Primary => Bg, ButtonKind.Danger => Red, ButtonKind.Ghost => Muted, _ => Text };
        Color hover = kind switch { ButtonKind.Primary => Color.FromArgb(120, 240, 226), ButtonKind.Danger => Color.FromArgb(104, 40, 54), ButtonKind.Ghost => PanelHot, _ => PanelHot };
        Color border = kind switch { ButtonKind.Primary => Cyan, ButtonKind.Danger => Color.FromArgb(112, 52, 66), ButtonKind.Ghost => Theme.Line, _ => Theme.Line };
        var button = new Button
        {
            Text = text, Font = Bold, FlatStyle = FlatStyle.Flat, BackColor = back, ForeColor = fore,
            Width = width, Height = 32, Cursor = Cursors.Hand, UseVisualStyleBackColor = false, TabStop = true,
            FlatAppearance = { BorderSize = 1, BorderColor = border, MouseOverBackColor = hover, MouseDownBackColor = hover },
            Margin = new Padding(0, 0, 8, 0),
        };
        if (kind == ButtonKind.Ghost) button.FlatAppearance.BorderSize = 0;
        return button;
    }

    public static Label MakeLabel(string text, Font? font = null, Color? color = null, int x = 0, int y = 0, int w = 0, int h = 22)
    {
        var label = new Label { Text = text, Font = font ?? Base, ForeColor = color ?? Text, BackColor = Color.Transparent, AutoSize = w <= 0, Location = new Point(x, y), Margin = new Padding(0, 0, 8, 4) };
        if (w > 0) { label.AutoSize = false; label.Width = w; label.Height = h; label.AutoEllipsis = true; }
        return label;
    }

    public static void StyleGrid(DataGridView grid)
    {
        grid.BackgroundColor = Theme.Panel;
        grid.BorderStyle = BorderStyle.None;
        grid.GridColor = Theme.PanelAlt;
        grid.EnableHeadersVisualStyles = false;
        grid.RowHeadersVisible = false;
        grid.AllowUserToAddRows = false;
        grid.AllowUserToDeleteRows = false;
        grid.AllowUserToResizeRows = false;
        grid.ReadOnly = true;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.MultiSelect = false;
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        grid.ColumnHeadersHeight = 34;
        grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle { BackColor = Theme.PanelAlt, ForeColor = Theme.Muted, Font = SmallBold, Alignment = DataGridViewContentAlignment.MiddleLeft, Padding = new Padding(6, 0, 6, 0), SelectionBackColor = Theme.PanelAlt, SelectionForeColor = Theme.Muted };
        grid.DefaultCellStyle = new DataGridViewCellStyle { BackColor = Theme.Panel, ForeColor = Theme.Text, Font = Base, SelectionBackColor = Color.FromArgb(28, 62, 74), SelectionForeColor = Theme.Text, Padding = new Padding(6, 0, 6, 0), WrapMode = DataGridViewTriState.False };
        grid.AlternatingRowsDefaultCellStyle = new DataGridViewCellStyle { BackColor = Color.FromArgb(16, 27, 45), ForeColor = Theme.Text, SelectionBackColor = Color.FromArgb(28, 62, 74), SelectionForeColor = Theme.Text };
        grid.RowTemplate.Height = 30;
        grid.ColumnStateChanged += (_, _) => { }; // keep default layout; columns are sized by FillWeight
    }

    public static DataGridViewTextBoxColumn Column(string name, string header, float weight, int minWidth = 50)
    {
        return new DataGridViewTextBoxColumn { Name = name, HeaderText = header, FillWeight = weight, MinimumWidth = minWidth, SortMode = DataGridViewColumnSortMode.NotSortable };
    }
}

internal sealed class GlowButton : Button
{
    public GlowButton(string text, ButtonKind kind = ButtonKind.Secondary, int width = 110) : base()
    {
        var template = Theme.MakeButton(text, kind, width);
        Text = template.Text; Font = template.Font; FlatStyle = template.FlatStyle; BackColor = template.BackColor; ForeColor = template.ForeColor;
        Width = template.Width; Height = template.Height; Cursor = template.Cursor; UseVisualStyleBackColor = false;
        FlatAppearance.BorderSize = template.FlatAppearance.BorderSize;
        FlatAppearance.BorderColor = template.FlatAppearance.BorderColor;
        FlatAppearance.MouseOverBackColor = template.FlatAppearance.MouseOverBackColor;
        FlatAppearance.MouseDownBackColor = template.FlatAppearance.MouseDownBackColor;
        template.Dispose();
    }
}

internal sealed class NavButton : Button
{
    private bool _active;
    public string Section { get; }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Active
    {
        get => _active;
        set { _active = value; BackColor = value ? Color.FromArgb(22, 54, 64) : Theme.Panel; ForeColor = value ? Theme.Cyan : Theme.Muted; Invalidate(); }
    }

    public NavButton(string section, string glyph)
    {
        Section = section;
        Text = "  " + glyph + "   " + section;
        Font = Theme.Bold;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        FlatAppearance.MouseOverBackColor = Theme.PanelAlt;
        FlatAppearance.MouseDownBackColor = Theme.PanelHot;
        BackColor = Theme.Panel;
        ForeColor = Theme.Muted;
        TextAlign = ContentAlignment.MiddleLeft;
        Padding = new Padding(8, 0, 0, 0);
        Height = 40;
        Cursor = Cursors.Hand;
        UseVisualStyleBackColor = false;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (_active)
        {
            using var brush = new SolidBrush(Theme.Cyan);
            e.Graphics.FillRectangle(brush, 0, 8, 3, Height - 16);
        }
    }
}

internal sealed class CardPanel : Panel
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Radius { get; set; } = 10;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BorderColor { get; set; } = Theme.Line;

    public CardPanel()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Theme.Panel;
        Padding = new Padding(12);
    }

    protected override void OnResize(EventArgs eventargs)
    {
        base.OnResize(eventargs);
        if (Width > 0 && Height > 0)
        {
            using var path = Theme.RoundRect(new Rectangle(0, 0, Width, Height), Radius);
            Region = new Region(path);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(BorderColor, 1);
        using var path = Theme.RoundRect(new Rectangle(0, 0, Width - 1, Height - 1), Radius);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.DrawPath(pen, path);
    }
}

/// <summary>
/// Neutral reactor-ring HUD for the cockpit. It uses ticks, arcs and orbiting
/// nodes; it deliberately contains no anime eye motifs or borrowed branding.
/// </summary>
internal sealed class CockpitCore : Control
{
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 40 };
    private float _angle;
    private Mood _mood = Mood.Idle;
    private string _headline = "STANDING BY";
    private string _subline = "JARVIS · local first";

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Mood Mood { get => _mood; set { if (_mood == value && Visible) return; _mood = value; Invalidate(); } }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Headline { get => _headline; set { if (_headline != value) { _headline = value; Invalidate(); } } }
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Subline { get => _subline; set { if (_subline != value) { _subline = value; Invalidate(); } } }

    public CockpitCore()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Theme.Bg;
        MinimumSize = new Size(220, 200);
        _timer.Tick += (_, _) => { _angle += _mood == Mood.Busy ? 3.4f : 0.35f; if (_angle > 360f) _angle -= 360f; Invalidate(); };
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); _timer.Start(); }
    protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); _timer.Enabled = Visible && IsHandleCreated; }
    protected override void Dispose(bool disposing) { if (disposing) _timer.Dispose(); base.Dispose(disposing); }

    private Color Accent => _mood switch { Mood.Busy => Theme.Violet, Mood.Alert => Theme.Red, _ => Theme.Cyan };

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(BackColor);
        int cx = Width / 2, cy = Height / 2;
        int radius = Math.Max(40, Math.Min(Width, Height) / 2 - 16);
        Color accent = Accent;

        // Faint radial spokes.
        using (var spoke = new Pen(Color.FromArgb(26, Theme.Line), 1))
        {
            for (int i = 0; i < 12; i++)
            {
                double a = i * Math.PI / 6 + Math.PI / 12;
                g.DrawLine(spoke, cx + (float)Math.Cos(a) * (radius * 0.42f), cy + (float)Math.Sin(a) * (radius * 0.42f), cx + (float)Math.Cos(a) * radius, cy + (float)Math.Sin(a) * radius);
            }
        }

        // Dial ticks: every fifth tick is longer.
        for (int i = 0; i < 60; i++)
        {
            double a = (i * 6 - 90) * Math.PI / 180.0;
            bool major = i % 5 == 0;
            float inner = radius * (major ? 0.86f : 0.91f);
            using var pen = new Pen(major ? Color.FromArgb(150, Theme.Muted) : Color.FromArgb(70, Theme.Muted), major ? 1.6f : 1f);
            g.DrawLine(pen, cx + (float)Math.Cos(a) * inner, cy + (float)Math.Sin(a) * inner, cx + (float)Math.Cos(a) * radius, cy + (float)Math.Sin(a) * radius);
        }

        using (var basePen = new Pen(Theme.Line, 1.4f))
        {
            g.DrawEllipse(basePen, cx - radius * 0.82f, cy - radius * 0.82f, radius * 1.64f, radius * 1.64f);
            g.DrawEllipse(basePen, cx - radius * 0.58f, cy - radius * 0.58f, radius * 1.16f, radius * 1.16f);
        }
        using (var arcPen = new Pen(accent, 3.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            float r = radius * 0.82f;
            g.DrawArc(arcPen, cx - r, cy - r, r * 2, r * 2, _angle, _mood == Mood.Alert ? 40 : 78);
            g.DrawArc(arcPen, cx - r, cy - r, r * 2, r * 2, _angle + 170, 22);
        }
        using (var innerArc = new Pen(Color.FromArgb(180, accent), 2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
        {
            float r = radius * 0.58f;
            g.DrawArc(innerArc, cx - r, cy - r, r * 2, r * 2, -_angle * 0.7f, 110);
        }

        // Orbiting nodes.
        for (int i = 0; i < 3; i++)
        {
            double a = (_angle * 0.8 + i * 120) * Math.PI / 180.0;
            float r = radius * 0.82f;
            float x = cx + (float)Math.Cos(a) * r, y = cy + (float)Math.Sin(a) * r;
            using var node = new SolidBrush(i == 0 ? accent : Theme.PanelAlt);
            g.FillEllipse(node, x - 3.2f, y - 3.2f, 6.4f, 6.4f);
        }

        // Core disc with a soft two-tone gradient.
        var core = new Rectangle(cx - (int)(radius * 0.40f), cy - (int)(radius * 0.40f), (int)(radius * 0.80f), (int)(radius * 0.80f));
        using (var fill = new LinearGradientBrush(core, Color.FromArgb(28, 54, 78), Color.FromArgb(10, 18, 32), 55f))
            g.FillEllipse(fill, core);
        using (var rim = new Pen(Color.FromArgb(110, accent), 1.2f))
            g.DrawEllipse(rim, core);

        var titleRect = new Rectangle(cx - radius, cy - 26, radius * 2, 26);
        TextRenderer.DrawText(g, "J.A.R.V.I.S", Theme.MonoBold, titleRect, Theme.Text, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        var headRect = new Rectangle(cx - radius, cy + 2, radius * 2, 20);
        TextRenderer.DrawText(g, Clip(_headline, 26), Theme.SmallBold, headRect, accent, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        var subRect = new Rectangle(0, cy + (int)(radius * 0.40f) + 8, Width, 20);
        TextRenderer.DrawText(g, Clip(_subline, 44), Theme.Small, subRect, Theme.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
    }

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}

/// <summary>Live roster shown at the right of every screen. One row per agent.</summary>
internal sealed class AgentRosterList : Panel
{
    private string _signature = "";
    private readonly List<AgentRow> _rows = new();

    public AgentRosterList()
    {
        DoubleBuffered = true;
        BackColor = Theme.Panel;
        AutoScroll = true;
        Padding = new Padding(0, 2, 0, 2);
    }

    public void SetSnapshots(IReadOnlyList<AgentSnapshot> snapshots, bool force = false)
    {
        string signature = string.Join("\n", snapshots.Select(s => $"{s.Name}|{s.Role}|{s.TeamId}|{s.State}|{s.IsBusy}|{s.CurrentWork}|{s.WaitingOn}|{s.FailedAttempts}|{s.LastVerifiedResult}"));
        if (!force && signature == _signature) return;
        _signature = signature;
        SuspendLayout();
        foreach (var row in _rows) row.Dispose();
        _rows.Clear();
        Controls.Clear();
        foreach (var snapshot in snapshots) _rows.Add(new AgentRow(snapshot));
        Controls.AddRange(_rows.ToArray());
        ResumeLayout();
        LayoutRows();
    }

    protected override void OnResize(EventArgs eventargs) { base.OnResize(eventargs); LayoutRows(); }

    private void LayoutRows()
    {
        if (_rows.Count == 0) { AutoScrollMinSize = Size.Empty; return; }
        int y = 4;
        int width = Math.Max(120, ClientSize.Width - (VerticalScroll.Visible ? SystemInformation.VerticalScrollBarWidth + 2 : 2));
        foreach (var row in _rows)
        {
            row.SetBounds(2, y, width, 64);
            y += 68;
        }
        AutoScrollMinSize = new Size(0, y + 4);
    }

    private sealed class AgentRow : Control
    {
        private readonly AgentSnapshot _snapshot;
        public AgentRow(AgentSnapshot snapshot)
        {
            _snapshot = snapshot;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.PanelAlt;
            Margin = new Padding(0);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (Width > 0 && Height > 0) { using var path = Theme.RoundRect(new Rectangle(0, 0, Width, Height), 8); Region = new Region(path); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(BackColor);
            Color dotColor = Theme.StateColor(_snapshot.State);
            using (var dot = new SolidBrush(dotColor)) g.FillRectangle(dot, 0, 8, 3, Height - 16);

            string name = _snapshot.IsLeader ? _snapshot.Name + "  ★" : _snapshot.Name;
            TextRenderer.DrawText(g, name, Theme.Bold, new Rectangle(12, 6, Width - 92, 20), Theme.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            string state = _snapshot.IsBusy ? _snapshot.State.ToUpperInvariant() : _snapshot.State.ToUpperInvariant();
            TextRenderer.DrawText(g, state, Theme.SmallBold, new Rectangle(Width - 96, 7, 86, 18), dotColor, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            string role = _snapshot.Role.Replace('_', ' ') + (_snapshot.Leader != null && !_snapshot.IsLeader ? " · reports to " + _snapshot.Leader : _snapshot.IsLeader ? " · team leader" : "");
            TextRenderer.DrawText(g, role, Theme.Small, new Rectangle(12, 25, Width - 22, 17), Theme.Muted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            string line2 = !string.IsNullOrWhiteSpace(_snapshot.CurrentWork) ? _snapshot.CurrentWork
                : (!string.IsNullOrWhiteSpace(_snapshot.WaitingOn) ? "Waiting on " + _snapshot.WaitingOn : (!string.IsNullOrWhiteSpace(_snapshot.LastVerifiedResult) ? _snapshot.LastVerifiedResult : "Idle"));
            TextRenderer.DrawText(g, Theme.Clip(line2, 64), Theme.Small, new Rectangle(12, 43, Width - 22, 17), !string.IsNullOrWhiteSpace(_snapshot.WaitingOn) ? Theme.Violet : Theme.Dim, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        }
    }
}
