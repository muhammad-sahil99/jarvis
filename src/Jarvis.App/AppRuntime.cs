using Jarvis.Core.Actions;
using Jarvis.Core.Agents;
using Jarvis.Core.Bridge;
using Jarvis.Core.Memory;
using Jarvis.Core.Providers;

namespace Jarvis.App;

public sealed class AppRuntime : IAsyncDisposable
{
    public string Home { get; }
    public string PythonDir { get; }
    public string PythonExecutable { get; }
    public BridgeClient Bridge { get; }
    public ProviderClient Providers { get; }
    public MemoryStore Memory { get; }
    public LeaseManager Leases { get; }
    public ApprovalBroker Approvals { get; }
    public TaskHarness Harness { get; }
    public LlmAgentBrain Brain { get; }
    public AgentTeamSystem Agents { get; }

    public string PythonCommand => $"{Path.GetFileName(PythonExecutable)} · protocol {BridgeClient.ProtocolVersion}";

    private AppRuntime(string home, string pythonDir, string pythonExe, BridgeClient bridge, MemoryStore memory, LeaseManager leases, ApprovalBroker approvals, TaskHarness harness, LlmAgentBrain brain, AgentTeamSystem agents)
    {
        Home = home; PythonDir = pythonDir; PythonExecutable = pythonExe; Bridge = bridge; Memory = memory; Leases = leases; Approvals = approvals; Harness = harness; Brain = brain; Agents = agents;
        Providers = new ProviderClient(bridge);
    }

    public static AppRuntime Start()
    {
        string baseDir = AppContext.BaseDirectory;
        string home = Environment.GetEnvironmentVariable("JARVIS_HOME") is { Length: > 0 } envHome
            ? envHome
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Jarvis");
        Directory.CreateDirectory(home);

        string pythonDir = Environment.GetEnvironmentVariable("JARVIS_PYTHONPATH") is { Length: > 0 } envPyDir ? envPyDir : FindPythonDir(baseDir);
        string explicitPython = Environment.GetEnvironmentVariable("JARVIS_PYTHON") ?? "";
        string pythonExe = ResolvePythonExecutable(baseDir, pythonDir, explicitPython);

        var environment = new Dictionary<string, string?>
        {
            ["PYTHONPATH"] = pythonDir,
            ["JARVIS_HOME"] = home,
            ["PYTHONUTF8"] = "1",
            ["PYTHONIOENCODING"] = "utf-8",
            ["PYTHONUNBUFFERED"] = "1",
            ["PYTHONDONTWRITEBYTECODE"] = "1",
        };
        // Packaged builds carry Chromium in <install>\browsers; Playwright looks here for it.
        string browsers = Path.Combine(baseDir, "browsers");
        if (Directory.Exists(browsers)) environment["PLAYWRIGHT_BROWSERS_PATH"] = browsers;

        var options = new BridgeOptions
        {
            FileName = pythonExe,
            Arguments = "-m jarvis_ai.sidecar",
            WorkingDirectory = pythonDir,
            Environment = environment,
        };

        BridgeClient? bridge = null;
        try
        {
            bridge = BridgeClient.Start(options);
            bridge.InitializeAsync().GetAwaiter().GetResult();

            var memory = new MemoryStore(Path.Combine(home, "memory", "jarvis.db"));
            var leases = new LeaseManager();
            var approvals = new ApprovalBroker();
            var harness = new TaskHarness(new BridgeActionGateway(bridge, memory), approvals, leases);
            var brain = new LlmAgentBrain(new BridgeAiChat(bridge));
            var agents = new AgentTeamSystem(brain, harness, memory, Path.Combine(home, "logs", "agents.jsonl"));
            return new AppRuntime(home, pythonDir, pythonExe, bridge, memory, leases, approvals, harness, brain, agents);
        }
        catch
        {
            if (bridge is not null) { try { bridge.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { } }
            throw;
        }
    }

    /// <summary>Bundled layout: &lt;install&gt;\python\python.exe with jarvis_ai next to it. Dev layout: repo\python\jarvis_ai.</summary>
    private static string FindPythonDir(string baseDir)
    {
        var candidates = new List<string> { Path.Combine(baseDir, "python"), Path.Combine(baseDir, "app", "python") };
        var dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < 7 && dir is not null; i++, dir = dir.Parent) candidates.Add(Path.Combine(dir.FullName, "python"));
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            if (File.Exists(Path.Combine(candidate, "jarvis_ai", "sidecar.py"))) return Path.GetFullPath(candidate);
        throw new BridgeException("no_python", "The jarvis_ai Python package was not found. Reinstall JARVIS or set JARVIS_PYTHONPATH to the folder that contains jarvis_ai.");
    }

    private static string ResolvePythonExecutable(string baseDir, string pythonDir, string explicitPython)
    {
        if (!string.IsNullOrWhiteSpace(explicitPython)) return explicitPython;
        string bundled = Path.Combine(baseDir, "python", OperatingSystem.IsWindows() ? "python.exe" : "python3");
        if (File.Exists(bundled)) return bundled;
        string alongside = Path.Combine(pythonDir, OperatingSystem.IsWindows() ? "python.exe" : "python3");
        if (File.Exists(alongside)) return alongside;
        return OperatingSystem.IsWindows() ? "python" : "python3";
    }

    public async ValueTask DisposeAsync()
    {
        try { await Agents.DisposeAsync().ConfigureAwait(false); } catch { }
        try { await Bridge.DisposeAsync().ConfigureAwait(false); } catch { }
    }
}
