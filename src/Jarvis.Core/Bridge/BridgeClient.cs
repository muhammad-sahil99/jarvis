using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jarvis.Core.Bridge;

public sealed class BridgeOptions
{
    public string FileName { get; set; } = "python3";
    public string Arguments { get; set; } = "-m jarvis_ai.sidecar";
    public string WorkingDirectory { get; set; } = "";
    public Dictionary<string, string?> Environment { get; set; } = new();
}

public sealed class BridgeException : Exception
{
    public string Code { get; }
    public JsonElement ErrorData { get; }

    public BridgeException(string code, string message, JsonElement data = default) : base(message)
    {
        Code = code;
        ErrorData = data.ValueKind == JsonValueKind.Undefined ? default : data.Clone();
    }
}

/// <summary>
/// One JSON object per line over the Python sidecar's stdin/stdout. Requests run
/// concurrently there, so a slow model call never blocks a status check.
/// </summary>
public sealed class BridgeClient : IAsyncDisposable
{
    public const int ProtocolVersion = 1;
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };

    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private Process? _process;
    private StreamWriter? _stdin;
    private Task? _readLoop;
    private Task? _errorLoop;
    private int _nextId;
    private volatile bool _closed;

    public event Action<string, JsonElement>? Event;
    public event Action<string>? Stderr;

    public bool IsClosed => _closed || _process is null || _process.HasExited;

    public static BridgeClient Start(BridgeOptions options)
    {
        var psi = new ProcessStartInfo(options.FileName, options.Arguments)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = string.IsNullOrWhiteSpace(options.WorkingDirectory) ? Environment.CurrentDirectory : options.WorkingDirectory,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (var pair in options.Environment)
        {
            if (pair.Value is null) psi.Environment.Remove(pair.Key);
            else psi.Environment[pair.Key] = pair.Value;
        }
        var client = new BridgeClient();
        try
        {
            client._process = Process.Start(psi) ?? throw new BridgeException("sidecar_start", "The Python sidecar did not start.");
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new BridgeException("sidecar_start", $"Could not start '{options.FileName}'. Check the Python runtime path. ({e.Message})");
        }
        client._stdin = client._process.StandardInput;
        client._stdin.AutoFlush = true;
        client._readLoop = Task.Run(client.ReadLoopAsync);
        client._errorLoop = Task.Run(client.ErrorLoopAsync);
        return client;
    }

    private static BridgeException ParseError(JsonElement error)
    {
        string code = error.TryGetProperty("code", out var c) ? c.GetString() ?? "error" : "error";
        string message = error.TryGetProperty("message", out var m) ? m.GetString() ?? "The Python side returned an error." : "The Python side returned an error.";
        var data = error.TryGetProperty("data", out var d) ? d.Clone() : default;
        return new BridgeException(code, message, data);
    }

    private async Task ReadLoopAsync()
    {
        var process = _process;
        if (process is null) return;
        try
        {
            while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonElement root;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    root = doc.RootElement.Clone();
                }
                catch (JsonException) { continue; }

                if (root.TryGetProperty("id", out var idElement) && idElement.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                {
                    string? id = idElement.ValueKind == JsonValueKind.String ? idElement.GetString() : idElement.GetRawText();
                    if (id is not null && _pending.TryRemove(id, out var waiter))
                    {
                        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                            waiter.TrySetException(ParseError(error));
                        else
                            waiter.TrySetResult(root.TryGetProperty("result", out var result) ? result.Clone() : default);
                    }
                }
                else if (root.TryGetProperty("event", out var ev))
                {
                    try { Event?.Invoke(ev.GetString() ?? "", root.TryGetProperty("data", out var data) ? data.Clone() : default); }
                    catch { /* an event subscriber must never stop the read loop */ }
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        finally { FailPending("The Python sidecar stopped."); }
    }

    private async Task ErrorLoopAsync()
    {
        var process = _process;
        if (process is null) return;
        try
        {
            while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                try { Stderr?.Invoke(line); } catch { }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    private void FailPending(string reason)
    {
        _closed = true;
        foreach (var key in _pending.Keys)
        {
            if (_pending.TryRemove(key, out var waiter))
                waiter.TrySetException(new BridgeException("bridge_closed", reason));
        }
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        var result = await CallAsync("ping", new { }, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        int protocol = result.TryGetProperty("protocol", out var p) && p.TryGetInt32(out var v) ? v : 0;
        if (protocol != ProtocolVersion)
            throw new BridgeException("protocol_mismatch", $"The Python sidecar speaks protocol {protocol}; this app needs {ProtocolVersion}.");
    }

    public async Task<JsonElement> CallAsync(string method, object? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var process = _process;
        if (_closed || process is null || process.HasExited) throw new BridgeException("bridge_closed", "The Python sidecar is not running.");
        string id = Interlocked.Increment(ref _nextId).ToString(CultureInfo.InvariantCulture);
        var waiter = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiter;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var limit = timeout ?? TimeSpan.FromSeconds(120);
        linked.CancelAfter(limit);
        try
        {
            var frame = new Dictionary<string, object?> { ["id"] = id, ["method"] = method, ["params"] = parameters ?? new { } };
            string line = JsonSerializer.Serialize(frame, Json);
            await _writeLock.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                if (_stdin is null) throw new BridgeException("bridge_closed", "The Python sidecar input pipe is closed.");
                await _stdin.WriteLineAsync(line.AsMemory(), linked.Token).ConfigureAwait(false);
                await _stdin.FlushAsync(linked.Token).ConfigureAwait(false);
            }
            finally { _writeLock.Release(); }
            return await waiter.Task.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _pending.TryRemove(id, out _);
            throw new TimeoutException($"The Python sidecar did not answer '{method}' within {limit.TotalSeconds:0.#} s.");
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
    }

    public async Task<T> CallAsync<T>(string method, object? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var result = await CallAsync(method, parameters, timeout, ct).ConfigureAwait(false);
        if (result.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return default!;
        return result.Deserialize<T>(Json) ?? throw new BridgeException("bad_response", $"The Python side returned an empty result for '{method}'.");
    }

    public async ValueTask DisposeAsync()
    {
        if (_closed && _process is null) return;
        var process = _process;
        try
        {
            if (process is { HasExited: false })
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await CallAsync("system.shutdown", new { }, TimeSpan.FromSeconds(2), cts.Token).ConfigureAwait(false);
            }
        }
        catch { }
        try { _stdin?.Close(); } catch { }
        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                    await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
            }
            process.Dispose();
        }
        _process = null;
        _closed = true;
        FailPending("The bridge was closed.");
    }
}
