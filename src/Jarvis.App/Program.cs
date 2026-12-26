using Jarvis.App.Ui;

namespace Jarvis.App;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        AppRuntime? runtime = null;
        try
        {
            runtime = AppRuntime.Start();
            using var form = new MainForm(runtime);
            Application.Run(form);
        }
        catch (Exception e)
        {
            MessageBox.Show(
                "JARVIS could not start.\n\n" + e.Message + "\n\nCheck that the bundled Python runtime is present (see windows\\INSTALL.md) and that %LOCALAPPDATA%\\Jarvis\\logs is writable.",
                "JARVIS — startup problem", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (runtime is not null) { try { runtime.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { } }
        }
    }
}
