// JARVIS installer and uninstaller. One file, compiled with the C# compiler that ships with Windows
// (C# 5, .NET Framework 4.8), so JARVIS-Setup.exe runs on a clean Windows 10/11 PC with no .NET SDK,
// no Python and no admin rights. The program, the embedded Python runtime, the jarvis_ai package and
// (when packaged) Playwright Chromium travel inside this executable as payload.zip.
// Adapted from the MIT-licensed ITACHI Setup.cs (see THIRD_PARTY_NOTICES.md); branding, layout and
// payload paths are JARVIS-specific.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("JARVIS Setup")]
[assembly: AssemblyProduct("JARVIS")]
[assembly: AssemblyDescription("JARVIS desktop cockpit installer")]
[assembly: AssemblyVersion("0.1.0.0")]
[assembly: AssemblyFileVersion("0.1.0.0")]

static class Setup
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\JARVIS";
    const string List = "installed.txt";
    const string ExeName = "Jarvis.exe";

    public static string Version { get { return Assembly.GetExecutingAssembly().GetName().Version.ToString(3); } }

    // Data lives outside the install folder so upgrades and uninstall keep it unless /ALL is passed.
    public static string Home { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Jarvis"); } }
    static string Menu { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "JARVIS.lnk"); } }
    static string Desk { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "JARVIS.lnk"); } }
    static string Boot { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "JARVIS.lnk"); } }

    [DllImport("ntdll.dll")] static extern int RtlGetVersion(ref OS v);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] struct OS { public int Size, Major, Minor, Build, Platform; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Pack; }
    static int Build() { var v = new OS(); v.Size = Marshal.SizeOf(v); return RtlGetVersion(ref v) == 0 ? v.Build : 0; }
    static Stream Payload() { return Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"); }

    // JARVIS-Setup.exe                          normal window
    // JARVIS-Setup.exe /S [/D=folder] [/N]      silent; /N leaves shortcuts and the Windows app list alone
    // Uninstall.exe [/S] [/ALL]                 /ALL also deletes memory, provider keys, tokens and browser profiles
    [STAThread]
    static int Main(string[] a)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        var silent = a.Contains("/S");
        var plain = a.Contains("/N");
        var at = a.Where(x => x.StartsWith("/D=")).Select(x => x.Substring(3)).FirstOrDefault();
        bool remove;
        using (var p = Payload()) remove = p == null;
        try
        {
            if (remove)
            {
                var here = a.Where(x => x.StartsWith("/FROM=")).Select(x => x.Substring(6)).FirstOrDefault();
                // A program cannot delete itself while it runs, so a copy in the temporary folder does the work.
                if (here == null)
                {
                    here = Path.GetDirectoryName(Application.ExecutablePath);
                    if (!File.Exists(Path.Combine(here, List))) throw new InvalidOperationException("This is not an installed copy of JARVIS.");
                    var copy = Path.Combine(Path.GetTempPath(), "JARVIS-Uninstall-" + Guid.NewGuid().ToString("n").Substring(0, 8) + ".exe");
                    File.Copy(Application.ExecutablePath, copy);
                    Process.Start(new ProcessStartInfo(copy, "\"/FROM=" + here + "\" " + string.Join(" ", a)) { UseShellExecute = false, WorkingDirectory = Path.GetTempPath() });
                    return 0;
                }
                if (silent) { Remove(here, a.Contains("/ALL"), plain); return 0; }
                Application.Run(new Window(true, here));
                return 0;
            }
            if (!Environment.Is64BitOperatingSystem || Build() < 19041) throw new InvalidOperationException("JARVIS needs 64-bit Windows 11, or Windows 10 version 2004 or newer.");
            if (silent) { Install(at ?? Default(), !plain, !plain, false, delegate { }); return 0; }
            Application.Run(new Window(false, at ?? Default()));
            return 0;
        }
        catch (Exception e)
        {
            if (silent)
            {
                Console.Error.WriteLine(e.Message);
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "JARVIS-setup-error.txt"), e.ToString());
            }
            else MessageBox.Show(e.Message, "JARVIS Setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
    }

    public static string Default()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(Key))
        {
            var was = k == null ? null : k.GetValue("InstallLocation") as string;
            if (!string.IsNullOrEmpty(was) && File.Exists(Path.Combine(was, List))) return was;
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "JARVIS");
    }

    /// <summary>Never mixes itself into a folder that already holds someone else's files.</summary>
    public static string Proper(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) throw new InvalidOperationException("Choose an install folder.");
        dir = Path.GetFullPath(dir.Trim());
        if (File.Exists(Path.Combine(dir, List)) || !Directory.Exists(dir) || !Directory.EnumerateFileSystemEntries(dir).Any()) return dir;
        var own = Path.Combine(dir, "JARVIS");
        if (File.Exists(Path.Combine(own, List)) || !Directory.Exists(own) || !Directory.EnumerateFileSystemEntries(own).Any()) return own;
        throw new InvalidOperationException("That folder already has other files in it. Choose an empty one.");
    }

    /// <summary>Asks a running JARVIS from this exact folder to close, then ends what is left. Only programs from this folder are touched.</summary>
    static void Quit(string dir)
    {
        var root = dir.TrimEnd('\\') + "\\";
        Func<List<Process>> mine = delegate
        {
            var found = new List<Process>();
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    if (p.Id == Process.GetCurrentProcess().Id) continue;
                    if (p.MainModule.FileName.StartsWith(root, StringComparison.OrdinalIgnoreCase)) found.Add(p);
                }
                catch { }
            }
            return found;
        };
        var running = mine();
        if (running.Count == 0) return;
        foreach (var p in running) { try { if (p.MainWindowHandle != IntPtr.Zero) p.CloseMainWindow(); } catch { } }
        for (int i = 0; i < 30 && mine().Count > 0; i++) Thread.Sleep(200);
        foreach (var p in mine()) { try { p.Kill(); p.WaitForExit(4000); } catch { } }
        // The Python sidecar and Chromium helpers exit when JARVIS closes; give them a moment.
        for (int i = 0; i < 15 && mine().Count > 0; i++) Thread.Sleep(200);
        foreach (var p in mine()) { try { p.Kill(); } catch { } }
    }

    public static void Install(string dir, bool menu, bool desktop, bool startup, Action<int> step)
    {
        dir = Proper(dir);
        long need = 0;
        using (var s = Payload()) using (var z = new ZipArchive(s)) need = z.Entries.Sum(e => e.Length);
        var drive = new DriveInfo(Path.GetPathRoot(dir));
        if (drive.AvailableFreeSpace < need + 300000000) throw new InvalidOperationException("There is not enough room on " + drive.Name + " JARVIS needs about " + (need / 1000000 + 300) + " MB free.");
        var list = Path.Combine(dir, List);
        var before = File.Exists(list) ? File.ReadAllLines(list) : new string[0];
        if (before.Length > 0) Quit(dir);
        Directory.CreateDirectory(dir);
        var root = dir.TrimEnd('\\') + "\\";
        var now = new List<string>();
        long done = 0;
        // The file list is written before extraction, so even an interrupted installation can be removed completely.
        using (var s = Payload()) using (var z = new ZipArchive(s))
        {
            foreach (var e in z.Entries) if (e.Name.Length > 0) now.Add(e.FullName.Replace('/', '\\'));
            File.WriteAllLines(list, before.Union(now).ToArray());
            step(1);
            foreach (var e in z.Entries)
            {
                if (e.Name.Length == 0) continue;
                var to = Path.GetFullPath(Path.Combine(dir, e.FullName.Replace('/', '\\')));
                if (!to.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The installer is damaged. Download it again.");
                Directory.CreateDirectory(Path.GetDirectoryName(to));
                e.ExtractToFile(to, true);
                done += e.Length;
                if (need > 0) step((int)(done * 96 / need));
            }
        }
        foreach (var old in before.Except(now, StringComparer.OrdinalIgnoreCase)) Delete(root, old);
        File.WriteAllLines(list, now.ToArray());
        var exe = Path.Combine(dir, ExeName);
        if (!File.Exists(exe)) throw new InvalidDataException("The installer payload is missing " + ExeName + ". Build it again with windows\\package.ps1.");
        if (!menu) { step(100); return; }
        Link(Menu, exe, "");
        if (desktop) Link(Desk, exe, "");
        if (startup) Link(Boot, exe, "");
        using (var k = Registry.CurrentUser.CreateSubKey(Key))
        {
            var un = Path.Combine(dir, "Uninstall.exe");
            k.SetValue("DisplayName", "JARVIS");
            k.SetValue("DisplayVersion", Version);
            k.SetValue("Publisher", "JARVIS (local build)");
            k.SetValue("DisplayIcon", exe);
            k.SetValue("InstallLocation", dir);
            k.SetValue("UninstallString", "\"" + un + "\"");
            k.SetValue("QuietUninstallString", "\"" + un + "\" /S");
            k.SetValue("EstimatedSize", (int)(need / 1024), RegistryValueKind.DWord);
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        step(100);
    }

    static void Link(string at, string exe, string args)
    {
        var t = Type.GetTypeFromProgID("WScript.Shell");
        var shell = Activator.CreateInstance(t);
        var l = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { at });
        Action<string, string> set = delegate(string n, string v) { l.GetType().InvokeMember(n, BindingFlags.SetProperty, null, l, new object[] { v }); };
        set("TargetPath", exe);
        set("Arguments", args);
        set("WorkingDirectory", Path.GetDirectoryName(exe));
        set("Description", "JARVIS desktop cockpit");
        l.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, l, null);
    }

    /// <summary>A shortcut is ours only if it leads into this folder.</summary>
    static void Unlink(string at, string dir)
    {
        if (!File.Exists(at)) return;
        var t = Type.GetTypeFromProgID("WScript.Shell");
        var shell = Activator.CreateInstance(t);
        var l = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { at });
        var to = l.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, l, null) as string ?? "";
        if (to.StartsWith(dir.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) File.Delete(at);
    }

    static void Delete(string root, string f)
    {
        var p = Path.GetFullPath(Path.Combine(root, f));
        if (!p.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return;
        for (int i = 0; File.Exists(p); i++)
        {
            try { File.SetAttributes(p, FileAttributes.Normal); File.Delete(p); }
            catch (Exception e)
            {
                if (i > 15 || !(e is IOException || e is UnauthorizedAccessException)) throw;
                Thread.Sleep(200);
            }
        }
        for (var d = Path.GetDirectoryName(p); d != null && d.Length >= root.Length && Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any(); d = Path.GetDirectoryName(d)) Directory.Delete(d);
    }

    public static void Remove(string dir, bool all, bool plain)
    {
        var list = Path.Combine(dir, List);
        if (!File.Exists(list)) throw new InvalidOperationException("This is not an installed copy of JARVIS.");
        var root = Path.GetFullPath(dir).TrimEnd('\\') + "\\";
        Quit(dir);
        foreach (var f in File.ReadAllLines(list).Where(x => x.Length > 0)) Delete(root, f);
        Delete(root, List);
        if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        if (!plain)
        {
            Unlink(Menu, dir);
            Unlink(Desk, dir);
            Unlink(Boot, dir);
            Registry.CurrentUser.DeleteSubKeyTree(Key, false);
        }
        if (all && !plain && Directory.Exists(Home))
        {
            // Memory, provider keys, connector tokens, browser profiles, logs and the lease state all live here.
            try { Directory.Delete(Home, true); }
            catch (Exception e) { throw new InvalidOperationException("JARVIS was removed, but some data in " + Home + " could not be deleted: " + e.Message); }
        }
    }
}

sealed class Window : Form
{
    static readonly Color Ground = Color.FromArgb(8, 13, 24), PanelColor = Color.FromArgb(14, 23, 39), Ice = Color.FromArgb(228, 238, 250);
    static readonly Color Mist = Color.FromArgb(132, 152, 180), Cyan = Color.FromArgb(72, 224, 208), Amber = Color.FromArgb(255, 186, 102), LineColor = Color.FromArgb(36, 56, 84);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int a, ref int v, int n);
    readonly Label _say;
    readonly Button _go;
    readonly TextBox _dir;
    readonly CheckBox _a, _b, _c;
    readonly Panel _bar, _fill;
    readonly bool _remove;
    bool _busy, _done;
    string _at;

    public Window(bool remove, string dir)
    {
        _remove = remove;
        _at = dir;
        Text = remove ? "Remove JARVIS" : "JARVIS Setup";
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(620, remove ? 306 : 468);
        BackColor = Ground;
        ForeColor = Ice;
        Font = new Font("Segoe UI", 10.5f);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        Padding = new Padding(0);

        // Header band with a reactor-style accent (cyan line + ticks), no borrowed eye motifs.
        var head = new Panel { Left = 0, Top = 0, Width = ClientSize.Width, Height = 104, BackColor = PanelColor };
        head.Paint += delegate(object s, PaintEventArgs e)
        {
            using (var pen = new Pen(LineColor)) e.Graphics.DrawLine(pen, 0, head.Height - 1, head.Width, head.Height - 1);
            using (var accent = new Pen(Cyan, 2)) e.Graphics.DrawLine(accent, 0, head.Height - 1, 170, head.Height - 1);
            for (int i = 0; i < 24; i++)
            {
                int x = ClientSize.Width - 30 - i * 7;
                int h = i % 4 == 0 ? 20 : 10;
                using (var tick = new SolidBrush(i % 4 == 0 ? Cyan : LineColor)) e.Graphics.FillRectangle(tick, x, 28 - h / 2, 3, h);
            }
        };
        Controls.Add(head);
        var brand = Say("J.A.R.V.I.S", 42, 20, 26, Cyan, FontStyle.Bold);
        brand.BackColor = Color.Transparent;
        var tag = Say(remove ? "Remove JARVIS from this PC" : "Desktop cockpit installer  ·  version " + Setup.Version, 44, 64, 10.5f, Mist, FontStyle.Regular);
        tag.BackColor = Color.Transparent;

        if (!remove)
        {
            Say("Install for this Windows account. No administrator rights are needed.", 44, 126, 10.5f, Ice, FontStyle.Regular);
            Say("Install in", 44, 164, 9.5f, Mist, FontStyle.Bold);
            _dir = new TextBox { Text = dir, Left = 44, Top = 190, Width = 430, BackColor = PanelColor, ForeColor = Ice, BorderStyle = BorderStyle.FixedSingle, AccessibleName = "Install folder" };
            Controls.Add(_dir);
            var other = Press("Change", 486, 187, 96, false);
            other.Click += delegate
            {
                using (var d = new FolderBrowserDialog { Description = "Where should JARVIS be installed?" })
                    if (d.ShowDialog(this) == DialogResult.OK)
                        try { _dir.Text = Setup.Proper(d.SelectedPath); } catch (Exception e) { _say.Text = e.Message; }
            };
            _a = Tick("Shortcut on the desktop", 234, true);
            _b = Tick("Start JARVIS with Windows", 266, false);
            _c = Tick("Open JARVIS when this is done", 298, true);
        }
        else
        {
            Say("Your files stay unless you ask for them to be deleted.", 44, 126, 10.5f, Ice, FontStyle.Regular);
            Say("The install folder and shortcuts are removed either way.", 44, 154, 9.5f, Mist, FontStyle.Regular);
            _a = Tick("Also delete memory, provider keys, connector tokens, browser profiles and logs", 196, false);
        }

        _bar = new Panel { Left = 44, Top = ClientSize.Height - 122, Width = 538, Height = 4, BackColor = Color.FromArgb(30, 43, 64), Visible = false };
        _fill = new Panel { Left = 0, Top = 0, Width = 0, Height = 4, BackColor = Cyan };
        _bar.Controls.Add(_fill);
        Controls.Add(_bar);

        _say = Say(remove ? "Files you made yourself are never touched." : "Bundled: Python runtime, jarvis_ai, Playwright browser when packaged. Nothing is sent anywhere until you ask.", 42, ClientSize.Height - 102, 9.5f, Mist, FontStyle.Regular);
        _say.AutoSize = false;
        _say.Size = new Size(542, 44);
        _go = Press(remove ? "Remove" : "Install", 438, ClientSize.Height - 52, 138, true);
        _go.Click += async delegate { await Go(); };
        AcceptButton = _go;

        HandleCreated += delegate
        {
            int on = 1, ground = 0x180D08; // COLORREF for Ground (dark title bar when Windows supports it)
            DwmSetWindowAttribute(Handle, 20, ref on, 4);
            DwmSetWindowAttribute(Handle, 35, ref ground, 4);
        };
        FormClosing += delegate(object s, FormClosingEventArgs e) { if (_busy) e.Cancel = true; };
    }

    Label Say(string t, int x, int y, float size, Color c, FontStyle style)
    {
        var l = new Label { Text = t, Left = x, Top = y, AutoSize = true, ForeColor = c, Font = new Font("Segoe UI", size, style) };
        Controls.Add(l);
        return l;
    }

    CheckBox Tick(string t, int y, bool on)
    {
        var c = new CheckBox { Text = t, Left = 44, Top = y, AutoSize = true, Checked = on, ForeColor = Ice };
        Controls.Add(c);
        return c;
    }

    Button Press(string t, int x, int y, int w, bool main)
    {
        var b = new Button { Text = t, Left = x, Top = y, Width = w, Height = 36, FlatStyle = FlatStyle.Flat, ForeColor = main ? Ground : Ice, BackColor = main ? Cyan : PanelColor };
        b.FlatAppearance.BorderColor = main ? Cyan : LineColor;
        b.FlatAppearance.MouseOverBackColor = main ? Color.FromArgb(120, 240, 226) : Color.FromArgb(27, 45, 70);
        Controls.Add(b);
        return b;
    }

    async Task Go()
    {
        if (_done) { Close(); return; }
        _busy = true;
        foreach (Control c in Controls) if (c is Button || c is CheckBox || c is TextBox) c.Enabled = false;
        _bar.Visible = !_remove;
        _say.ForeColor = Mist;
        _say.Text = _remove ? "Removing and closing JARVIS if it is running." : "Installing. This can take a few minutes while the bundled browser is extracted.";
        Exception bad = null;
        try
        {
            if (_remove)
            {
                var all = _a.Checked;
                await Task.Run(delegate { Setup.Remove(_at, all, false); });
                _say.Text = all ? "JARVIS and its data are gone." : "JARVIS is removed. Your data is still in " + Setup.Home;
            }
            else
            {
                _at = Setup.Proper(_dir.Text);
                _dir.Text = _at;
                bool desk = _a.Checked, boot = _b.Checked;
                int last = -1;
                Action<int> step = delegate(int n) { if (n == last) return; last = n; BeginInvoke((Action)delegate { _fill.Width = _bar.Width * n / 100; }); };
                await Task.Run(delegate { Setup.Install(_at, true, desk, boot, step); });
                _say.Text = "JARVIS is installed. Find it in the Start menu" + (desk ? " or on the desktop." : ".");
                if (_c.Checked) { try { Process.Start(new ProcessStartInfo(Path.Combine(_at, "Jarvis.exe")) { UseShellExecute = true, WorkingDirectory = _at }); } catch { } }
            }
            _done = true;
            _go.Text = "Close";
        }
        catch (Exception e) { bad = e; }
        if (bad != null)
        {
            _say.ForeColor = Amber;
            _say.Text = bad.Message;
            foreach (Control c in Controls) c.Enabled = true;
        }
        _busy = false;
        _go.Enabled = true;
    }
}
