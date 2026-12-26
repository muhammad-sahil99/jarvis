using System.Text.Json;
using System.Text.Json.Serialization;
using Jarvis.Core.Bridge;

namespace Jarvis.Core.Providers;

public sealed class ProviderKeyHint
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string Hint { get; set; } = "";
    [JsonIgnore] public string Display => string.IsNullOrWhiteSpace(Label) ? Hint : $"{Label} ({Hint})";
}

public sealed class ProviderInfo
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string Type { get; set; } = "openai_compatible";
    [JsonPropertyName("base_url")] public string BaseUrl { get; set; } = "";
    [JsonPropertyName("models_path")] public string? ModelsPath { get; set; }
    public List<string> Models { get; set; } = new();
    public bool Enabled { get; set; } = true;
    [JsonPropertyName("managed_quotas")] public bool ManagedQuotas { get; set; }
    [JsonPropertyName("requires_key")] public bool RequiresKey { get; set; } = true;
    public double Priority { get; set; }
    public List<ProviderKeyHint> Keys { get; set; } = new();
    public Dictionary<string, JsonElement>? ModelInfo { get; set; }
    internal JsonElement Raw { get; set; }
}

public sealed class QuotaRow
{
    [JsonPropertyName("provider_id")] public string ProviderId { get; set; } = "";
    [JsonPropertyName("key_id")] public string KeyId { get; set; } = "";
    public string Model { get; set; } = "";
    public int Requests { get; set; }
    [JsonPropertyName("failed_requests")] public int FailedRequests { get; set; }
    [JsonPropertyName("input_tokens")] public int InputTokens { get; set; }
    [JsonPropertyName("output_tokens")] public int OutputTokens { get; set; }
    [JsonPropertyName("cost_usd")] public double CostUsd { get; set; }
    [JsonPropertyName("cooldown_until")] public double CooldownUntil { get; set; }
    [JsonPropertyName("cooldown_reason")] public string CooldownReason { get; set; } = "";
    [JsonPropertyName("remaining_requests")] public double? RemainingRequests { get; set; }
    [JsonPropertyName("remaining_tokens")] public double? RemainingTokens { get; set; }
    public bool Managed { get; set; }
    [JsonPropertyName("limit_requests")] public double? LimitRequests { get; set; }
    [JsonPropertyName("limit_tokens")] public double? LimitTokens { get; set; }

    [JsonIgnore] public bool CoolingDown => CooldownUntil > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    [JsonIgnore] public string Summary => CoolingDown ? $"Cooling down: {CooldownReason}"
        : $"↑{InputTokens + OutputTokens:N0} tok · {Requests} req · {FailedRequests} failed" + (CostUsd > 0 ? $" · ${CostUsd:0.0000}" : "");
}

public sealed class AuthStatus
{
    public bool Available { get; set; }
    [JsonPropertyName("natural_voice")] public bool NaturalVoice { get; set; }
    public string Voice { get; set; } = "";
    public string Model { get; set; } = "";
    [JsonPropertyName("call_audio_ready")] public bool CallAudioReady { get; set; }
    public string Note { get; set; } = "";
}

public sealed class ProviderSnapshot
{
    public List<ProviderInfo> Providers { get; set; } = new();
    public List<QuotaRow> Quota { get; set; } = new();
    public AuthStatus? Voice { get; set; }
}

/// <summary>Typed access to the provider config that the Python side owns.</summary>
public sealed class ProviderClient
{
    private readonly BridgeClient _bridge;

    public ProviderClient(BridgeClient bridge) { _bridge = bridge; }

    private static List<ProviderInfo> ParseProviders(JsonElement config)
    {
        var list = config.ValueKind == JsonValueKind.Object && config.TryGetProperty("providers", out var ps)
            ? ps.Deserialize<List<ProviderInfo>>(BridgeClient.Json) ?? new()
            : new();
        if (config.ValueKind == JsonValueKind.Object && config.TryGetProperty("providers", out ps) && ps.ValueKind == JsonValueKind.Array)
        {
            int i = 0;
            foreach (var raw in ps.EnumerateArray())
            {
                if (i < list.Count) list[i].Raw = raw.Clone();
                i++;
            }
        }
        return list;
    }

    public async Task<ProviderSnapshot> GetAsync(CancellationToken ct = default)
    {
        var r = await _bridge.CallAsync("providers.get", new { }, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        return new ProviderSnapshot
        {
            Providers = ParseProviders(r.GetProperty("config")),
            Quota = r.TryGetProperty("quota", out var q) ? q.Deserialize<List<QuotaRow>>(BridgeClient.Json) ?? new() : new(),
            Voice = r.TryGetProperty("voice", out var v) ? v.Deserialize<AuthStatus>(BridgeClient.Json) : null,
        };
    }

    public async Task<ProviderSnapshot> AddKeyAsync(string providerId, string key, string label = "", CancellationToken ct = default)
    {
        var r = await _bridge.CallAsync("providers.add_key", new Dictionary<string, object?> { ["provider_id"] = providerId, ["key"] = key, ["label"] = label }, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        return new ProviderSnapshot { Providers = ParseProviders(r.GetProperty("config")) };
    }

    public async Task<ProviderSnapshot> RemoveKeyAsync(string providerId, string keyId, CancellationToken ct = default)
    {
        var r = await _bridge.CallAsync("providers.remove_key", new Dictionary<string, object?> { ["provider_id"] = providerId, ["key_id"] = keyId }, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        return new ProviderSnapshot { Providers = ParseProviders(r.GetProperty("config")) };
    }

    public async Task<ProviderSnapshot> ConfigureAsync(string providerId, Dictionary<string, object?> patch, CancellationToken ct = default)
    {
        var r = await _bridge.CallAsync("providers.configure", new Dictionary<string, object?> { ["provider_id"] = providerId, ["patch"] = patch }, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        return new ProviderSnapshot
        {
            Providers = ParseProviders(r.GetProperty("config")),
            Quota = r.TryGetProperty("quota", out var q) ? q.Deserialize<List<QuotaRow>>(BridgeClient.Json) ?? new() : new(),
        };
    }

    public async Task<ProviderSnapshot> IntrospectAsync(string providerId, CancellationToken ct = default)
    {
        var r = await _bridge.CallAsync("providers.introspect", new Dictionary<string, object?> { ["provider_id"] = providerId }, TimeSpan.FromSeconds(45), ct).ConfigureAwait(false);
        return new ProviderSnapshot
        {
            Providers = ParseProviders(r.GetProperty("config")),
            Quota = r.TryGetProperty("quota", out var q) ? q.Deserialize<List<QuotaRow>>(BridgeClient.Json) ?? new() : new(),
        };
    }

    public async Task<List<QuotaRow>> GetQuotaAsync(CancellationToken ct = default)
    {
        var r = await _bridge.CallAsync("providers.quota", new { }, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        return r.TryGetProperty("quota", out var q) ? q.Deserialize<List<QuotaRow>>(BridgeClient.Json) ?? new() : new();
    }
}
