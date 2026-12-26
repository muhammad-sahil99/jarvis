using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Jarvis.Core.Memory;

public sealed record ShortTermEntry(long Id, string Session, string Scope, string Agent, string Role, string Content, DateTimeOffset CreatedAt);

public sealed class MemoryEntry
{
    public long Id { get; set; }
    public string Namespace { get; set; } = "";
    public string Key { get; set; } = "";
    public string Content { get; set; } = "";
    public string Tags { get; set; } = "";
    public double Importance { get; set; }
    public string Source { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
    public double Score { get; set; }
}

/// <summary>Deterministic hashed token vector. Local, fast and provider-independent.</summary>
public static class TextEmbedding
{
    public const int Dimensions = 128;

    public static float[] Embed(string text)
    {
        var vector = new float[Dimensions];
        foreach (Match match in Regex.Matches((text ?? "").ToLowerInvariant(), @"[\p{L}\p{N}]+"))
        {
            string token = match.Value;
            Add(vector, "w:" + token, 1.0f);
            // Character trigrams help with spelling variants and languages without spaces.
            string padded = "^" + token + "$";
            for (int i = 0; i + 3 <= padded.Length; i++) Add(vector, "g:" + padded.Substring(i, 3), 0.35f);
        }
        double norm = 0;
        foreach (float value in vector) norm += value * value;
        norm = Math.Sqrt(norm);
        if (norm > 0) for (int i = 0; i < vector.Length; i++) vector[i] = (float)(vector[i] / norm);
        return vector;
    }

    private static void Add(float[] vector, string feature, float weight)
    {
        uint hash = 2166136261;
        foreach (char ch in feature) { hash ^= ch; hash *= 16777619; }
        int index = (int)(hash % Dimensions);
        float sign = ((hash >> 16) & 1) == 0 ? 1f : -1f;
        vector[index] += sign * weight;
    }

    public static float Cosine(float[] a, float[] b)
    {
        if (a.Length != b.Length) return 0;
        float dot = 0;
        for (int i = 0; i < a.Length; i++) dot += a[i] * b[i];
        return dot;
    }

    public static string Serialize(float[] vector) => string.Join(",", vector.Select(v => v.ToString("R", CultureInfo.InvariantCulture)));

    public static float[] Deserialize(string? text)
    {
        var vector = new float[Dimensions];
        if (string.IsNullOrWhiteSpace(text)) return vector;
        var parts = text.Split(',');
        for (int i = 0; i < Math.Min(parts.Length, Dimensions); i++)
            float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out vector[i]);
        return vector;
    }
}

public static partial class SecretRedactor
{
    [GeneratedRegex(@"sk-[A-Za-z0-9_\-]{16,}|AIza[A-Za-z0-9_\-]{20,}|xox[abprs]-[A-Za-z0-9\-]{10,}|gh[pousr]_[A-Za-z0-9]{20,}|lin_api_[A-Za-z0-9_]{12,}|secret_[A-Za-z0-9]{20,}|-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----", RegexOptions.Compiled)]
    private static partial Regex TokenPattern();

    public static bool ContainsSecret(string? text) => !string.IsNullOrEmpty(text) && TokenPattern().IsMatch(text);

    public static string Redact(string? text) => string.IsNullOrEmpty(text) ? "" : TokenPattern().Replace(text, "[redacted secret]");
}

/// <summary>
/// One SQLite file holds short-term turns and long-term facts. Agents read their
/// own namespace plus shared/team namespaces; private notes stay private.
/// </summary>
public sealed class MemoryStore
{
    private readonly string _connectionString;
    private readonly bool _fts;
    private readonly object _initLock = new();

    public string DatabasePath { get; }

    public MemoryStore(string databasePath)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = DatabasePath, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Shared }.ToString();
        bool fts = true;
        try { Initialize(ref fts); } catch (SqliteException) when (fts) { fts = false; Initialize(ref fts); }
        _fts = fts;
    }

    public bool FullTextSearchEnabled => _fts;

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    private void Initialize(ref bool fts)
    {
        lock (_initLock)
        {
            using var connection = Open();
            using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = """
                    PRAGMA journal_mode=WAL;
                    CREATE TABLE IF NOT EXISTS short_term (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        session TEXT NOT NULL, scope TEXT NOT NULL, agent TEXT NOT NULL, role TEXT NOT NULL,
                        content TEXT NOT NULL, created_at TEXT NOT NULL);
                    CREATE INDEX IF NOT EXISTS ix_short_session ON short_term(session, id);
                    CREATE TABLE IF NOT EXISTS long_term (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        namespace TEXT NOT NULL, key TEXT NOT NULL, content TEXT NOT NULL, tags TEXT NOT NULL DEFAULT '',
                        importance REAL NOT NULL DEFAULT 0.5, source TEXT NOT NULL DEFAULT '', embedding TEXT NOT NULL DEFAULT '',
                        created_at TEXT NOT NULL, updated_at TEXT NOT NULL, access_count INTEGER NOT NULL DEFAULT 0,
                        UNIQUE(namespace, key));
                    CREATE INDEX IF NOT EXISTS ix_long_updated ON long_term(updated_at);
                    """;
                cmd.ExecuteNonQuery();
            }
            if (fts)
            {
                try
                {
                    using var ftsCmd = connection.CreateCommand();
                    ftsCmd.CommandText = """
                        CREATE VIRTUAL TABLE IF NOT EXISTS long_term_fts USING fts5(content, tags, content='long_term', content_rowid='id');
                        CREATE TRIGGER IF NOT EXISTS long_term_ai AFTER INSERT ON long_term BEGIN
                          INSERT INTO long_term_fts(rowid, content, tags) VALUES (new.id, new.content, new.tags);
                        END;
                        CREATE TRIGGER IF NOT EXISTS long_term_ad AFTER DELETE ON long_term BEGIN
                          INSERT INTO long_term_fts(long_term_fts, rowid, content, tags) VALUES('delete', old.id, old.content, old.tags);
                        END;
                        CREATE TRIGGER IF NOT EXISTS long_term_au AFTER UPDATE ON long_term BEGIN
                          INSERT INTO long_term_fts(long_term_fts, rowid, content, tags) VALUES('delete', old.id, old.content, old.tags);
                          INSERT INTO long_term_fts(rowid, content, tags) VALUES (new.id, new.content, new.tags);
                        END;
                        """;
                    ftsCmd.ExecuteNonQuery();
                }
                catch (SqliteException) { fts = false; }
            }
        }
    }

    // ---------- short-term ----------
    public async Task<long> AddShortTermAsync(string session, string scope, string agent, string role, string content, CancellationToken ct = default)
    {
        string safe = SecretRedactor.Redact(content);
        await using var connection = Open();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "INSERT INTO short_term(session, scope, agent, role, content, created_at) VALUES ($session,$scope,$agent,$role,$content,$at); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$session", session);
        cmd.Parameters.AddWithValue("$scope", scope);
        cmd.Parameters.AddWithValue("$agent", agent);
        cmd.Parameters.AddWithValue("$role", role);
        cmd.Parameters.AddWithValue("$content", safe);
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        object? result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyList<ShortTermEntry>> RecentShortTermAsync(string session, int limit = 20, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 200);
        var rows = new List<ShortTermEntry>();
        await using var connection = Open();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT id, session, scope, agent, role, content, created_at FROM short_term WHERE session=$session ORDER BY id DESC LIMIT $limit";
        cmd.Parameters.AddWithValue("$session", session);
        cmd.Parameters.AddWithValue("$limit", limit);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new ShortTermEntry(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture)));
        }
        rows.Reverse();
        return rows;
    }

    public async Task<int> ClearShortTermAsync(string session, CancellationToken ct = default)
    {
        await using var connection = Open();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM short_term WHERE session=$session; SELECT changes();";
        cmd.Parameters.AddWithValue("$session", session);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    // ---------- long-term ----------
    public async Task<MemoryEntry> RememberAsync(string ns, string key, string content, string tags = "", double importance = 0.5, string source = "", CancellationToken ct = default)
    {
        ns = RequireNamespace(ns);
        key = (key ?? "").Trim();
        content = (content ?? "").Trim();
        if (key.Length == 0 || key.Length > 200) throw new ArgumentException("A memory key is required (up to 200 characters).", nameof(key));
        if (content.Length == 0) throw new ArgumentException("Memory content is required.", nameof(content));
        if (content.Length > 20000) content = content[..20000];
        if (SecretRedactor.ContainsSecret(content) || SecretRedactor.ContainsSecret(key))
            throw new InvalidOperationException("Do not store keys, tokens or passwords in memory. Keep secrets in Models or Settings.");
        tags = (tags ?? "").Trim();
        importance = Math.Clamp(importance, 0, 1);
        string now = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
        string embedding = TextEmbedding.Serialize(TextEmbedding.Embed(content + " " + tags + " " + key));
        await using var connection = Open();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO long_term(namespace, key, content, tags, importance, source, embedding, created_at, updated_at)
            VALUES($ns,$key,$content,$tags,$importance,$source,$embedding,$now,$now)
            ON CONFLICT(namespace, key) DO UPDATE SET
              content=excluded.content, tags=excluded.tags, importance=excluded.importance, source=excluded.source,
              embedding=excluded.embedding, updated_at=excluded.updated_at;
            """;
        cmd.Parameters.AddWithValue("$ns", ns);
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$content", content);
        cmd.Parameters.AddWithValue("$tags", tags);
        cmd.Parameters.AddWithValue("$importance", importance);
        cmd.Parameters.AddWithValue("$source", source ?? "");
        cmd.Parameters.AddWithValue("$embedding", embedding);
        cmd.Parameters.AddWithValue("$now", now);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await using var read = connection.CreateCommand();
        read.CommandText = "SELECT id, namespace, key, content, tags, importance, source, updated_at FROM long_term WHERE namespace=$ns AND key=$key";
        read.Parameters.AddWithValue("$ns", ns);
        read.Parameters.AddWithValue("$key", key);
        await using var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) throw new InvalidOperationException("The memory was not saved.");
        return ReadEntry(reader);
    }

    public async Task<MemoryEntry?> GetAsync(string ns, string key, CancellationToken ct = default)
    {
        await using var connection = Open();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT id, namespace, key, content, tags, importance, source, updated_at FROM long_term WHERE namespace=$ns AND key=$key";
        cmd.Parameters.AddWithValue("$ns", RequireNamespace(ns));
        cmd.Parameters.AddWithValue("$key", (key ?? "").Trim());
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadEntry(reader) : null;
    }

    public async Task<bool> ForgetAsync(string ns, string key, CancellationToken ct = default)
    {
        await using var connection = Open();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "DELETE FROM long_term WHERE namespace=$ns AND key=$key; SELECT changes();";
        cmd.Parameters.AddWithValue("$ns", RequireNamespace(ns));
        cmd.Parameters.AddWithValue("$key", (key ?? "").Trim());
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture) > 0;
    }

    public async Task<IReadOnlyList<MemoryEntry>> RecallAsync(string query, IEnumerable<string> namespaces, int limit = 6, CancellationToken ct = default)
    {
        var nsList = namespaces.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct().Take(24).ToList();
        if (nsList.Count == 0) return Array.Empty<MemoryEntry>();
        limit = Math.Clamp(limit, 1, 30);
        query = query ?? "";
        var candidates = new Dictionary<long, (MemoryEntry Entry, float[] Vector, double Lexical)>();
        await using var connection = Open();
        string nsParams = string.Join(",", nsList.Select((_, i) => "$ns" + i));
        if (_fts)
        {
            var tokens = Regex.Matches(query.ToLowerInvariant(), @"[\p{L}\p{N}]+").Select(m => m.Value).Where(t => t.Length >= 2).Distinct().Take(8).ToList();
            if (tokens.Count > 0)
            {
                try
                {
                    await using var ftsCmd = connection.CreateCommand();
                    var ranked = new List<long>();
                    ftsCmd.CommandText = $"SELECT l.id, l.namespace, l.key, l.content, l.tags, l.importance, l.source, l.updated_at, l.embedding FROM long_term l JOIN long_term_fts f ON f.rowid = l.id WHERE long_term_fts MATCH $match AND l.namespace IN ({nsParams}) ORDER BY bm25(long_term_fts) LIMIT 40";
                    ftsCmd.Parameters.AddWithValue("$match", string.Join(" OR ", tokens.Select(t => "\"" + t.Replace("\"", "") + "\"")));
                    for (int i = 0; i < nsList.Count; i++) ftsCmd.Parameters.AddWithValue("$ns" + i, nsList[i]);
                    await using var reader = await ftsCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    int rank = 0;
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        float[] vec = TextEmbedding.Deserialize(reader.IsDBNull(8) ? "" : reader.GetString(8));
                        candidates[reader.GetInt64(0)] = (ReadEntry(reader), vec, 1.0 / (1.0 + rank++ * 0.15));
                    }
                }
                catch (SqliteException) { /* fall through to vector scanning */ }
            }
        }
        // Recent rows make recall useful even without exact keyword matches.
        await using (var recentCmd = connection.CreateCommand())
        {
            recentCmd.CommandText = $"SELECT id, namespace, key, content, tags, importance, source, updated_at, embedding FROM long_term WHERE namespace IN ({nsParams}) ORDER BY updated_at DESC LIMIT 300";
            for (int i = 0; i < nsList.Count; i++) recentCmd.Parameters.AddWithValue("$ns" + i, nsList[i]);
            await using var reader = await recentCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                long id = reader.GetInt64(0);
                if (candidates.ContainsKey(id)) continue;
                float[] vec = TextEmbedding.Deserialize(reader.IsDBNull(8) ? "" : reader.GetString(8));
                candidates[id] = (ReadEntry(reader), vec, 0);
            }
        }
        if (candidates.Count == 0) return Array.Empty<MemoryEntry>();
        float[] queryVector = TextEmbedding.Embed(query);
        var now = DateTimeOffset.UtcNow;
        var results = new List<MemoryEntry>();
        foreach (var (entry, vector, lexical) in candidates.Values)
        {
            float cosine = TextEmbedding.Cosine(queryVector, vector);
            double similarity = Math.Max(0, cosine);
            double ageDays = Math.Max(0, (now - entry.UpdatedAt).TotalDays);
            double recency = Math.Exp(-ageDays / 30.0);
            entry.Score = Math.Round(lexical * 0.45 + similarity * 0.35 + entry.Importance * 0.15 + recency * 0.05, 4);
            results.Add(entry);
        }
        return results.OrderByDescending(e => e.Score).ThenByDescending(e => e.UpdatedAt).Take(limit).ToList();
    }

    private static MemoryEntry ReadEntry(SqliteDataReader r) => new()
    {
        Id = r.GetInt64(0), Namespace = r.GetString(1), Key = r.GetString(2), Content = r.GetString(3), Tags = r.GetString(4),
        Importance = r.GetDouble(5), Source = r.GetString(6), UpdatedAt = DateTimeOffset.Parse(r.GetString(7), CultureInfo.InvariantCulture),
    };

    private static string RequireNamespace(string ns)
    {
        ns = (ns ?? "").Trim();
        if (ns.Length == 0 || ns.Length > 120) throw new ArgumentException("A memory namespace is required.", nameof(ns));
        return ns;
    }
}
