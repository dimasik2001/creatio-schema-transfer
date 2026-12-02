using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json.Nodes;
using Cst.Data;
#if NETFRAMEWORK
using System.Data.SqlClient;
#else
using Microsoft.Data.SqlClient;
#endif

namespace Cst.Dump;

public sealed class DumpRestoreResult
{
    public bool DryRun { get; set; }
    public List<string> Errors { get; } = [];
    public List<string> Warnings { get; } = [];
    public int Tables { get; set; }
    public long Rows { get; set; }
    public int Objects { get; set; }
    public int ExtendedProperties { get; set; }
    public long Ms { get; set; }
}

/// <summary>Thrown when the target database is not usable for a dump restore (not empty, other engine): nothing was written.</summary>
public sealed class DumpTargetException(string message) : Exception(message);

/// <summary>
/// db-dump-restore: recreates a dump in an EMPTY SQL Server database over a direct connection: schemas, types and sequences,
/// tables with their primary keys, bulk load of the rows (identity values and NULLs kept, no triggers, no constraint checks),
/// then indexes, constraints, foreign keys, views/routines/triggers (retried until their dependencies exist).
/// There is nothing to roll back to: on failure drop and recreate the database and run it again.
/// </summary>
public sealed class DumpRestorer(string connectionString)
{
    private const int ChunkRows = 5000;
    private const long ChunkBytes = 32L * 1024 * 1024;

    public async Task<DumpRestoreResult> RestoreAsync(string archive, bool dryRun, Action<string>? progress = null)
    {
        progress ??= _ => { };
        var sw = Stopwatch.StartNew();
        var m = DumpArchive.ReadManifest(archive);
        var r = new DumpRestoreResult { DryRun = dryRun };
        if (m.Engine != "MSSql") throw new DumpTargetException($"The dump is from {m.Engine}; only MSSql dumps can be restored for now.");

        using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        progress($"Connected to {conn.DataSource}, database {conn.Database}.");
        var existing = System.Convert.ToInt32(await ScalarAsync(conn, "SELECT COUNT(*) FROM sys.objects WHERE is_ms_shipped = 0"));
        if (existing > 0)
            throw new DumpTargetException($"Database {conn.Database} is not empty ({existing} user objects). A dump is restored only into an empty database.");
        CheckDatabase(conn, m, r);
        if (dryRun)
        {
            r.Tables = m.Tables.Count;
            r.Rows = m.Tables.Sum(t => t.Rows);
            r.Objects = m.Before.Count + m.Objects.Count;
            r.Ms = sw.ElapsedMilliseconds;
            return r;
        }

        // 1. Schemas, types, sequences; tables with primary keys.
        progress($"Creating {m.Before.Count} schemas/types/sequences and {m.Tables.Count} tables...");
        foreach (var o in m.Before) { await ExecAsync(conn, o.Sql); r.Objects++; }
        foreach (var t in m.Tables) await ExecAsync(conn, t.Create);

        // 2. Rows.
        using (var zip = ZipFile.OpenRead(archive))
        {
            int i = 0;
            foreach (var t in m.Tables)
            {
                i++;
                if (t.Rows == 0) continue;
                var tw = Stopwatch.StartNew();
                await LoadAsync(conn, zip, t);
                foreach (var s in t.After) await ExecAsync(conn, s);
                r.Rows += t.Rows;
                progress($"[{i}/{m.Tables.Count}] {t.Name}: {t.Rows} rows, {tw.Elapsed.TotalSeconds:0.0} s");
            }
        }
        r.Tables = m.Tables.Count;

        // 3. Objects after the data. Modules, indexes of views and database triggers share one retry loop: their order is
        // unknown, and a procedure with WITH (NOEXPAND) needs the index of its view (seen on creatio-dev).
        var groups = new[] { "index", "check", "foreignKey", "synonym", "module", "after" };
        foreach (var kind in groups)
        {
            var list = kind == "module"
                ? m.Objects.Where(o => o.Kind is "module" or "viewIndex" or "dbTrigger").ToList()
                : m.Objects.Where(o => o.Kind == kind).ToList();
            if (kind == "after" && m.ExtendedPropertyCount > 0)
            {
                progress($"Adding {m.ExtendedPropertyCount} extended properties...");
                using var zip = ZipFile.OpenRead(archive);
                await AddExtendedPropertiesAsync(DumpArchive.ReadExtendedProperties(zip, m), r);
            }
            if (list.Count == 0) continue;
            progress($"Creating {list.Count} {(kind == "module" ? "views/routines/triggers/view indexes" : kind)} objects...");
            if (kind == "module") { await RunRetryAsync(conn, list, r); continue; }
            foreach (var o in list)
            {
                try { await ExecAsync(conn, o.Sql); r.Objects++; }
                catch (SqlException ex) when (o.Fallback != null)
                {
                    await ExecAsync(conn, o.Fallback);
                    r.Objects++;
                    r.Warnings.Add($"{o.Name}: created WITH NOCHECK, the rows do not satisfy it ({ex.Message.Split('\n')[0]}).");
                }
                catch (SqlException ex) { r.Errors.Add($"{kind} {o.Name}: {ex.Message.Split('\n')[0]}"); }
            }
        }
        r.Ms = sw.ElapsedMilliseconds;
        return r;
    }

    /// <summary>
    /// sp_addextendedproperty in batches of 500 over 4 connections (one connection: ~7.5 min for 200 658 properties on
    /// creatio-dev). A failed batch is repeated one by one to name the bad properties.
    /// </summary>
    private async Task AddExtendedPropertiesAsync(IEnumerable<ExtendedProperty> props, DumpRestoreResult r)
    {
        const string head = "SET NOCOUNT ON; DECLARE @v sql_variant;\n";
        const int workers = 4, size = 500;
        var chunks = new System.Collections.Concurrent.ConcurrentQueue<List<ExtendedProperty>>();
        var chunk = new List<ExtendedProperty>(size);
        foreach (var p in props)
        {
            chunk.Add(p);
            if (chunk.Count == size) { chunks.Enqueue(chunk); chunk = new List<ExtendedProperty>(size); }
        }
        if (chunk.Count > 0) chunks.Enqueue(chunk);
        int done = 0, failed = 0;
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();

        async Task WorkerAsync()
        {
            using var conn = new SqlConnection(connectionString);
            await conn.OpenAsync();
            async Task RunAsync(List<ExtendedProperty> batch)
            {
                try { await ExecAsync(conn, head + string.Join("\n", batch.Select(p => p.ToSql()))); Interlocked.Add(ref done, batch.Count); return; }
                catch (SqlException) when (batch.Count > 1) { }
                catch (SqlException ex)
                {
                    if (Interlocked.Increment(ref failed) <= 20)
                        errors.Enqueue($"extended property {batch[0].Name} on {batch[0].Level1Name}.{batch[0].Level2Name}: {ex.Message.Split('\n')[0]}");
                    return;
                }
                foreach (var p in batch) await RunAsync([p]);
            }
            while (chunks.TryDequeue(out var b)) await RunAsync(b);
        }

        await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => WorkerAsync()));
        r.ExtendedProperties += done;
        r.Errors.AddRange(errors);
        if (failed > 20) r.Errors.Add($"... {failed - 20} more extended properties failed.");
    }

    private static void CheckDatabase(SqlConnection conn, DumpManifest m, DumpRestoreResult r)
    {
        using var cmd = new SqlCommand("SELECT CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128)), compatibility_level, is_read_committed_snapshot_on " +
                                       "FROM sys.databases WHERE name = DB_NAME()", conn);
        using var rd = cmd.ExecuteReader();
        if (!rd.Read()) return;
        string collation = rd.GetString(0), level = rd.GetByte(1).ToString(CultureInfo.InvariantCulture), rcsi = rd.GetBoolean(2) ? "on" : "off";
        var db = "[" + conn.Database.Replace("]", "]]") + "]";
        if (m.Database.TryGetValue("collation", out var c) && !c.Equals(collation, StringComparison.OrdinalIgnoreCase))
            r.Warnings.Add($"Database collation {collation} differs from the source's {c}: columns keep the source collation, but temp tables and literals use the database's. Recreate the database with COLLATE {c}.");
        if (m.Database.TryGetValue("compatibilityLevel", out var l) && l != level)
            r.Warnings.Add($"Compatibility level {level} differs from the source's {l}: ALTER DATABASE {db} SET COMPATIBILITY_LEVEL = {l}");
        if (m.Database.TryGetValue("readCommittedSnapshot", out var s) && s != rcsi)
            r.Warnings.Add($"READ_COMMITTED_SNAPSHOT is {rcsi}, the source has {s}: ALTER DATABASE {db} SET READ_COMMITTED_SNAPSHOT {s.ToUpperInvariant()} WITH ROLLBACK IMMEDIATE");
    }

    private static async Task RunRetryAsync(SqlConnection conn, List<DumpObject> objects, DumpRestoreResult r)
    {
        var pending = objects.ToList();
        var errors = new Dictionary<DumpObject, string>();
        while (pending.Count > 0)
        {
            var failed = new List<DumpObject>();
            foreach (var o in pending)
            {
                try { await ExecModuleAsync(conn, o.Sql); r.Objects++; }
                catch (SqlException ex) { failed.Add(o); errors[o] = ex.Message.Split('\n')[0]; }
            }
            if (failed.Count == pending.Count) break;
            pending = failed;
        }
        foreach (var o in pending) r.Errors.Add($"{o.Kind} {o.Name}: {errors[o]}");
    }

    private static async Task ExecModuleAsync(SqlConnection conn, string sql)
    {
        if (sql.StartsWith("--cst:set ", StringComparison.Ordinal))
        {
            int nl = sql.IndexOf('\n');
            var sets = sql.Substring(10, nl - 10).Split(';').Select(x => "SET " + x.Trim());
            await ExecAsync(conn, string.Join("; ", sets));
            sql = sql.Substring(nl + 1);
        }
        await ExecAsync(conn, sql);
    }

    private static async Task ExecAsync(SqlConnection conn, string sql)
    {
        using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 0 };
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(SqlConnection conn, string sql)
    {
        using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 0 };
        return await cmd.ExecuteScalarAsync();
    }

    private static async Task LoadAsync(SqlConnection conn, ZipArchive zip, DumpTable t)
    {
        var cols = t.LoadColumns.ToList();
        var table = new DataTable();
        foreach (var c in cols) table.Columns.Add(c.Name, ClrType(c.BaseType));
        using var bulk = new SqlBulkCopy(conn, SqlBulkCopyOptions.KeepIdentity | SqlBulkCopyOptions.KeepNulls | SqlBulkCopyOptions.TableLock, null)
        {
            DestinationTableName = "[" + t.Schema.Replace("]", "]]") + "].[" + t.Name.Replace("]", "]]") + "]",
            BulkCopyTimeout = 0
        };
        foreach (var c in cols) bulk.ColumnMappings.Add(c.Name, c.Name);
        long bytes = 0;
        foreach (var row in DumpArchive.ReadRows(zip, t))
        {
            var values = new object[cols.Count];
            for (int i = 0; i < cols.Count; i++)
            {
                values[i] = Convert(row[i], cols[i].BaseType);
                if (values[i] is string s) bytes += s.Length * 2; else if (values[i] is byte[] b) bytes += b.Length; else bytes += 8;
            }
            table.Rows.Add(values);
            if (table.Rows.Count >= ChunkRows || bytes >= ChunkBytes)
            {
                await bulk.WriteToServerAsync(table);
                table.Clear();
                bytes = 0;
            }
        }
        if (table.Rows.Count > 0) await bulk.WriteToServerAsync(table);
    }

    private static Type ClrType(string baseType) => baseType switch
    {
        "uniqueidentifier" => typeof(Guid),
        "bit" => typeof(bool),
        "tinyint" => typeof(byte),
        "smallint" => typeof(short),
        "int" => typeof(int),
        "bigint" => typeof(long),
        "decimal" or "numeric" or "money" or "smallmoney" => typeof(decimal),
        "float" => typeof(double),
        "real" => typeof(float),
        "date" or "datetime" or "datetime2" or "smalldatetime" => typeof(DateTime),
        "datetimeoffset" => typeof(DateTimeOffset),
        "time" => typeof(TimeSpan),
        "binary" or "varbinary" or "image" or "timestamp" or "rowversion" => typeof(byte[]),
        _ => typeof(string)
    };

    private static object Convert(JsonNode? n, string baseType)
    {
        if (n == null) return DBNull.Value;
        var v = (JsonValue)n;
        string Str() => v.TryGetValue<string>(out var s) ? s : v.ToJsonString();
        return ClrType(baseType) switch
        {
            var t when t == typeof(Guid) => Guid.Parse(Str()),
            var t when t == typeof(bool) => v.TryGetValue<bool>(out var b) ? b : Str() is "1" or "true" or "True",
            var t when t == typeof(byte) => (byte)v.GetValue<long>(),
            var t when t == typeof(short) => (short)v.GetValue<long>(),
            var t when t == typeof(int) => (int)v.GetValue<long>(),
            var t when t == typeof(long) => v.GetValue<long>(),
            var t when t == typeof(decimal) => decimal.Parse(Str(), NumberStyles.Float, CultureInfo.InvariantCulture),
            var t when t == typeof(double) => v.TryGetValue<double>(out var d) ? d : double.Parse(Str(), CultureInfo.InvariantCulture),
            var t when t == typeof(float) => (float)(v.TryGetValue<double>(out var f) ? f : double.Parse(Str(), CultureInfo.InvariantCulture)),
            var t when t == typeof(DateTime) => DateTime.Parse(Str(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
            var t when t == typeof(DateTimeOffset) => DateTimeOffset.Parse(Str(), CultureInfo.InvariantCulture),
            var t when t == typeof(TimeSpan) => TimeSpan.Parse(Str(), CultureInfo.InvariantCulture),
            var t when t == typeof(byte[]) => System.Convert.FromBase64String(Str()),
            _ => Str()
        };
    }
}
