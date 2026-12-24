using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Cst.Creatio;
using Cst.Data;
#if NETFRAMEWORK
using System.Data.SqlClient;
#else
using Microsoft.Data.SqlClient;
#endif

namespace Cst.Dump;

public sealed record DumpSourceInfo(string Url, string Engine, string? Database, string GateVersion, string? Note);

/// <summary>Where a dump reads the source database: through CstGate (HTTP) or a direct connection.</summary>
public interface IDumpSource : IDisposable
{
    Task<DumpSourceInfo> OpenAsync();
    /// <summary>One SELECT, all rows. Parameters as CstGate takes them: "p": value or {"type": "guid", "value": ...}.</summary>
    Task<GateResult> QueryAsync(string sql, JsonObject? parameters = null);
    /// <summary>A direct source reads a whole table with one query, streamed; CstGate needs pages.</summary>
    bool CanStream { get; }
    IAsyncEnumerable<List<JsonArray>> StreamAsync(string sql, int chunkRows);
}

public sealed class GateDumpSource(CreatioClient client) : IDumpSource
{
    private readonly GateClient _gate = new(client);

    public async Task<DumpSourceInfo> OpenAsync()
    {
        var info = await _gate.InfoAsync();
        if (!info.CanUse) throw new GateException($"User {info.User} has no CanManageSolution: CstGate refuses SQL.");
        return new DumpSourceInfo(client.Url, info.Engine ?? "?", info.Database, info.Version, null);
    }

    public Task<GateResult> QueryAsync(string sql, JsonObject? parameters = null) => _gate.QueryAsync(sql, parameters);
    public bool CanStream => false;
    public IAsyncEnumerable<List<JsonArray>> StreamAsync(string sql, int chunkRows) => throw new NotSupportedException();
    public void Dispose() { }
}

/// <summary>
/// A direct SQL Server connection to the source. Every query runs in ONE transaction, SNAPSHOT when the database allows it
/// (ALLOW_SNAPSHOT_ISOLATION ON): the whole dump is then a consistent picture even while the stand works. Values are
/// written exactly as CstGate writes them, so the archive is the same.
/// </summary>
public sealed class DirectDumpSource(string connectionString) : IDumpSource
{
    /// <summary>Largest chunk of streamed rows held at once, counted as the values take in memory.</summary>
    private const long ChunkBytes = 8L * 1024 * 1024;

    private SqlConnection? _conn;
    private SqlTransaction? _tx;

    /// <summary>"server/database" of a connection string, never the password.</summary>
    public static string Describe(string connectionString)
    {
        try
        {
            var b = new SqlConnectionStringBuilder(connectionString);
            return $"{b.DataSource}/{b.InitialCatalog}";
        }
        catch (ArgumentException) { return "?"; }
        catch (FormatException) { return "?"; }
        catch (KeyNotFoundException) { return "?"; }
    }

    public async Task<DumpSourceInfo> OpenAsync()
    {
        var b = new SqlConnectionStringBuilder(connectionString) { MultipleActiveResultSets = false, ApplicationName = "cst db-dump" };
        _conn = new SqlConnection(b.ConnectionString);
        await _conn.OpenAsync();
        string? note;
        using (var cmd = new SqlCommand("SELECT snapshot_isolation_state FROM sys.databases WHERE name = DB_NAME()", _conn))
        {
            bool snapshot = System.Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 1;
            _tx = _conn.BeginTransaction(snapshot ? IsolationLevel.Snapshot : IsolationLevel.ReadCommitted);
            note = snapshot
                ? "consistent snapshot (SNAPSHOT isolation)"
                : "no consistent snapshot: ALLOW_SNAPSHOT_ISOLATION is OFF on the source, tables are read one after another";
        }
        return new DumpSourceInfo($"mssql://{_conn.DataSource}/{_conn.Database}", "MSSql", _conn.Database, "direct", note);
    }

    private SqlCommand Command(string sql, JsonObject? parameters)
    {
        if (_conn == null) throw new InvalidOperationException("OpenAsync first.");
        var cmd = new SqlCommand(sql, _conn, _tx) { CommandTimeout = 0 };
        if (parameters != null)
            foreach (var (name, node) in parameters)
            {
                object? value = node;
                string? type = null;
                if (node is JsonObject o) { type = (string?)o["type"]; value = o["value"]; }
                var raw = value is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToJsonString()) : null;
                cmd.Parameters.AddWithValue("@" + name, raw == null ? DBNull.Value : type switch
                {
                    "guid" => Guid.Parse(raw),
                    "int" => int.Parse(raw, CultureInfo.InvariantCulture),
                    "long" => long.Parse(raw, CultureInfo.InvariantCulture),
                    "datetime" => DateTime.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                    "binary" => System.Convert.FromBase64String(raw),
                    _ => raw
                });
            }
        return cmd;
    }

    public async Task<GateResult> QueryAsync(string sql, JsonObject? parameters = null)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var cmd = Command(sql, parameters);
        using var rd = await cmd.ExecuteReaderAsync();
        var cols = Enumerable.Range(0, rd.FieldCount).Select(i => new GateColumn(rd.GetName(i), KindOf(rd.GetFieldType(i)))).ToList();
        var rows = new List<JsonArray>();
        while (await rd.ReadAsync()) rows.Add(Row(rd));
        return new GateResult(cols, rows, false, sw.ElapsedMilliseconds);
    }

    public bool CanStream => true;

    public async IAsyncEnumerable<List<JsonArray>> StreamAsync(string sql, int chunkRows)
    {
        using var cmd = Command(sql, null);
        using var rd = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        var chunk = new List<JsonArray>(Math.Min(chunkRows, 1024));
        long bytes = 0;
        while (await rd.ReadAsync())
        {
            chunk.Add(Row(rd, ref bytes));
            // Rows of very different sizes (files in varbinary(max)): a chunk ends by its size too, not only by rows.
            if (chunk.Count < chunkRows && bytes < ChunkBytes) continue;
            yield return chunk;
            chunk = new List<JsonArray>(Math.Min(chunkRows, 1024));
            bytes = 0;
        }
        if (chunk.Count > 0) yield return chunk;
    }

    private static JsonArray Row(DbDataReader rd, ref long bytes)
    {
        var row = new JsonArray();
        for (int i = 0; i < rd.FieldCount; i++)
        {
            var v = rd.IsDBNull(i) ? null : rd.GetValue(i);
            bytes += v switch { string s => 2L * s.Length, byte[] b => b.Length, null => 8, _ => 48 };
            row.Add(Value(v));
        }
        return row;
    }

    private static JsonArray Row(DbDataReader rd)
    {
        long ignored = 0;
        return Row(rd, ref ignored);
    }

    /// <summary>The same kinds as CstGate (gate/CstGate/CstGateService.cs KindOf).</summary>
    private static string KindOf(Type t)
    {
        if (t == typeof(Guid)) return "guid";
        if (t == typeof(string) || t == typeof(char)) return "string";
        if (t == typeof(int) || t == typeof(short) || t == typeof(byte)) return "int";
        if (t == typeof(long)) return "long";
        if (t == typeof(decimal)) return "decimal";
        if (t == typeof(double) || t == typeof(float)) return "double";
        if (t == typeof(bool)) return "bool";
        if (t == typeof(DateTime) || t == typeof(DateTimeOffset)) return "datetime";
        if (t == typeof(byte[])) return "binary";
        return "other";
    }

    /// <summary>The same text as CstGate's WriteValue, so a direct dump and a gate dump hold identical rows.</summary>
    private static JsonNode? Value(object? v) => v switch
    {
        null => null,
        Guid g => JsonValue.Create(g.ToString("D")),
        string s => JsonValue.Create(s),
        DateTime d => JsonValue.Create(d.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)),
        DateTimeOffset o => JsonValue.Create(o.ToString("o", CultureInfo.InvariantCulture)),
        byte[] b => JsonValue.Create(b), // written as base64 (RowWriter), without a string of it
        decimal m => JsonValue.Create(m.ToString(CultureInfo.InvariantCulture)),
        bool b => JsonValue.Create(b),
        double x => JsonValue.Create(x),
        float f => JsonValue.Create((double)f),
        int or long or short or byte => JsonValue.Create(System.Convert.ToInt64(v, CultureInfo.InvariantCulture)),
        TimeSpan t => JsonValue.Create(t.ToString("c", CultureInfo.InvariantCulture)),
        _ => JsonValue.Create(System.Convert.ToString(v, CultureInfo.InvariantCulture))
    };

    public void Dispose()
    {
        try { _tx?.Rollback(); } catch { /* read-only transaction */ }
        _tx?.Dispose();
        _conn?.Dispose();
    }
}
