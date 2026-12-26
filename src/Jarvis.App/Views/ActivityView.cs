using Jarvis.App.Ui;

namespace Jarvis.App.Views;

internal sealed class ActivityView : UserControl
{
    private readonly RichTextBox _log = new();
    private readonly Action<string> _status;

    public ActivityView(Action<string> status)
    {
        _status = status;
        Dock = DockStyle.Fill;
        BackColor = Theme.Bg;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg, ColumnCount = 1, RowCount = 2, Margin = new Padding(0) };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var header = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
        var title = Theme.MakeLabel("ACTIVITY", Theme.Heading, Theme.Text, 2, 8, 130, 28);
        var sub = Theme.MakeLabel("Chat, verified actions, bridge events, approvals and connector calls. Secrets are never written here.", Theme.Small, Theme.Muted, 136, 15, 560, 20);
        var clear = new GlowButton("CLEAR", ButtonKind.Ghost, 80) { Anchor = AnchorStyles.Top | AnchorStyles.Right };
        clear.Click += (_, _) => { _log.Clear(); _status("Activity log cleared."); };
        header.Controls.AddRange(new Control[] { title, sub, clear });
        header.Resize += (_, _) => { clear.Location = new Point(Math.Max(0, header.ClientSize.Width - clear.Width), 7); sub.Width = Math.Max(80, clear.Left - sub.Left - 8); };

        var card = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(10), Margin = new Padding(0) };
        _log.Dock = DockStyle.Fill;
        _log.BorderStyle = BorderStyle.None;
        _log.BackColor = Theme.Panel;
        _log.ForeColor = Theme.Text;
        _log.Font = Theme.Mono;
        _log.ReadOnly = true;
        _log.DetectUrls = false;
        _log.WordWrap = true;
        card.Controls.Add(_log);

        root.Controls.Add(header, 0, 0);
        root.Controls.Add(card, 0, 1);
        Controls.Add(root);
    }

    public void Add(string source, string text)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(new Action(() => Add(source, text))); return; }
        if (_log.TextLength > 180_000) _log.Text = _log.Text[^90_000..];
        Color color = source switch
        {
            "chat" or "chef" => Theme.Cyan, "approval" => Theme.Amber, "error" => Theme.Red, "inspect" or "connector" => Theme.Violet, _ => Theme.Muted,
        };
        _log.SelectionStart = _log.TextLength;
        _log.SelectionLength = 0;
        _log.SelectionColor = Theme.Dim;
        _log.AppendText(DateTime.Now.ToString("HH:mm:ss") + "  ");
        _log.SelectionColor = color;
        _log.AppendText($"{source.ToUpperInvariant(),-10} ");
        _log.SelectionColor = source == "bridge" ? Theme.Muted : Theme.Text;
        string clean = (text ?? "").Replace('\r', ' ').Replace('\n', ' ');
        if (clean.Length > 2000) clean = clean[..2000] + "…";
        _log.AppendText(clean + "\n");
        _log.SelectionStart = _log.TextLength;
        _log.ScrollToCaret();
    }
}
