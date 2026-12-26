using System.Text.Json;
using Jarvis.Core.Bridge;
using Jarvis.Core.Providers;

namespace Jarvis.Core.Tests;

/// <summary>Runs against the real Python sidecar over stdio; no model keys or network are used.</summary>
public class BridgeIntegrationTests
{
    private static BridgeClient StartSidecar(string home)
    {
        var options = new BridgeOptions
        {
            FileName = "python3",
            Arguments = "-m jarvis_ai.sidecar",
            WorkingDirectory = TestWorkspace.RepoRoot,
            Environment = new Dictionary<string, string?>
            {
                ["PYTHONPATH"] = Path.Combine(TestWorkspace.RepoRoot, "python"),
                ["JARVIS_HOME"] = home,
                ["PYTHONDONTWRITEBYTECODE"] = "1",
                ["PYTHONUNBUFFERED"] = "1",
            },
        };
        return BridgeClient.Start(options);
    }

    [Fact]
    public async Task Sidecar_roundtrip_configures_providers_without_leaking_keys()
    {
        string home = TestWorkspace.TempDir("bridge-home");
        await using var bridge = StartSidecar(home);
        await bridge.InitializeAsync();
        var providers = new ProviderClient(bridge);

        var snapshot = await providers.GetAsync();
        Assert.Contains(snapshot.Providers, p => p.Id == "freellmapi");
        Assert.Contains(snapshot.Providers, p => p.Id == "openai");
        Assert.Contains(snapshot.Providers, p => p.Id == "gemini");
        Assert.Contains(snapshot.Providers, p => p.Id == "anthropic");
        var free = snapshot.Providers.Single(p => p.Id == "freellmapi");
        Assert.True(free.ManagedQuotas);
        Assert.NotNull(snapshot.Voice);
        Assert.False(snapshot.Voice!.CallAudioReady);

        const string secret = "free-secret-key-for-bridge-test-123456789";
        await providers.AddKeyAsync("freellmapi", secret, "test key");
        await providers.AddKeyAsync("freellmapi", "second-free-key-for-bridge-test-987654321", "second");
        var after = await providers.GetAsync();
        var withKeys = after.Providers.Single(p => p.Id == "freellmapi");
        Assert.Equal(2, withKeys.Keys.Count);
        Assert.Contains("...", withKeys.Keys[0].Hint);
        Assert.Equal("test key", withKeys.Keys[0].Label);

        var configured = await providers.ConfigureAsync("freellmapi", new Dictionary<string, object?> { ["priority"] = 7, ["base_url"] = "https://free.example/v1" });
        var configuredFree = configured.Providers.Single(p => p.Id == "freellmapi");
        Assert.Equal(7, configuredFree.Priority);
        Assert.Equal("https://free.example/v1", configuredFree.BaseUrl);
        Assert.Equal(2, configuredFree.Keys.Count); // reconfiguring keeps every key

        // The redacted config is what crosses the bridge; keys stay in the Python-side store.
        var raw = await bridge.CallAsync("providers.get");
        string rawText = raw.GetRawText();
        Assert.DoesNotContain(secret, rawText);
        Assert.DoesNotContain("second-free-key-for-bridge-test", rawText);
        string fileText = File.ReadAllText(Path.Combine(home, "providers.json"));
        Assert.Contains(secret, fileText); // owned by the sidecar store, never sent back to C#
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(after, BridgeClient.Json));

        // No provider has models configured here, so chat fails cleanly before any network call.
        var error = await Assert.ThrowsAsync<BridgeException>(() => bridge.CallAsync("ai.chat", new { messages = new[] { new { role = "user", content = "hello" } } }, TimeSpan.FromSeconds(20)));
        Assert.Equal("no_provider", error.Code);
        Assert.False(string.IsNullOrWhiteSpace(error.Message));

        var info = await bridge.CallAsync("system.info");
        Assert.Equal(1, info.GetProperty("protocol").GetInt32());
        Assert.True(info.GetProperty("automation").TryGetProperty("platform", out _) || info.GetProperty("automation").TryGetProperty("os", out _) || info.GetProperty("automation").ValueKind == JsonValueKind.Object);
    }

    [Fact]
    public async Task Sidecar_handles_concurrent_requests_and_clean_error_shapes()
    {
        string home = TestWorkspace.TempDir("bridge-concurrent");
        await using var bridge = StartSidecar(home);
        await bridge.InitializeAsync();

        var pings = Enumerable.Range(0, 8).Select(_ => bridge.CallAsync("ping"));
        var infos = Enumerable.Range(0, 4).Select(_ => bridge.CallAsync("system.info"));
        var quotas = Enumerable.Range(0, 4).Select(_ => bridge.CallAsync("providers.quota"));
        await Task.WhenAll(pings.Concat(infos).Concat(quotas)).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.All(pings, p => Assert.True(p.Result.GetProperty("ok").GetBoolean()));

        var error = await Assert.ThrowsAsync<BridgeException>(() => bridge.CallAsync("definitely.not.a.method", new { }));
        Assert.Equal("unknown_method", error.Code);

        var missing = await Assert.ThrowsAsync<BridgeException>(() => bridge.CallAsync("connectors.act", new { connector_id = "whatsapp", action = "send_message", args = new { } }, TimeSpan.FromSeconds(30)));
        Assert.False(string.IsNullOrWhiteSpace(missing.Code));

        var after = await bridge.CallAsync("ping");
        Assert.True(after.GetProperty("ok").GetBoolean()); // errors do not break the bridge
    }
}
