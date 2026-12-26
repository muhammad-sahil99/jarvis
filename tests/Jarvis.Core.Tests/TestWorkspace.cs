using System.Diagnostics;

namespace Jarvis.Core.Tests;

internal static class TestWorkspace
{
    public static string RepoRoot { get; } = FindRoot();

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "python", "jarvis_ai", "sidecar.py"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not find the repository root from " + AppContext.BaseDirectory);
    }

    public static string TempDir(string tag)
    {
        string path = Path.Combine(Path.GetTempPath(), "jarvis-core-tests", tag + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public static string NewDbPath(string tag = "memory") => Path.Combine(TempDir(tag), "jarvis.db");

    public static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 8000)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) throw new Xunit.Sdk.XunitException($"Timed out after {timeoutMs} ms waiting for: {what}");
            await Task.Delay(20);
        }
    }
}
