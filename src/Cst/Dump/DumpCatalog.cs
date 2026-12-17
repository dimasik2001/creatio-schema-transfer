using Cst.Data;

namespace Cst.Dump;

/// <summary>A reference between tables: Table.Column → RefTable.Id (from Creatio metadata or a physical foreign key).</summary>
/// <para>View = true: Table is a database view (Creatio entity on a view). Its values can come from code (functions with
/// constant Ids, e.g. VwProcessLib.StartOptionsImageId → SysImage), so the dump pulls whatever the view returns on the source.</para>
public sealed record DumpEdge(string Table, string Column, string RefTable, bool Required, bool PhysicalFk, bool View = false);

/// <summary>Size and category of a table, for the list the user excludes tables from.</summary>
public sealed record DumpTableInfo(string Name, long Rows, long Bytes, string Category, int ReferencedBy = 0);

/// <summary>Everything the table list needs: sizes, categories and how many columns reference each table.</summary>
/// <para>Edges: every reference between tables (and from views), kept for the table list's "who references it" level.</para>
public sealed record DumpOverview(DumpSourceInfo Source, List<DumpTableInfo> Tables, List<DumpEdge> Edges);

/// <summary>Table sizes, categories and the reference graph of a stand, read through CstGate (MSSql).</summary>
public static class DumpCatalog
{
    /// <summary>Configuration metadata: Creatio itself does not work without these rows.</summary>
    private static readonly string[] ConfigPrefixes =
    [
        "SysSchema", "SysPackage", "SysLocalizableValue", "SysWorkspace", "SysEntitySchema", "SysClientUnitSchema",
        "SysInstalledApp", "SysRepository", "SysPrcFlowSchema", "SysProcessSchema", "SysDcm", "SysModule", "SysSettings",
        "SysAdminUnit", "SysCulture", "SysLanguage", "SysImage"
    ];

    public static string Category(string table)
    {
        if (ConfigPrefixes.Any(p => table.StartsWith(p, StringComparison.OrdinalIgnoreCase))) return "config";
        if (table.EndsWith("Log", StringComparison.OrdinalIgnoreCase) || table.EndsWith("LogItem", StringComparison.OrdinalIgnoreCase) ||
            table.EndsWith("Audit", StringComparison.OrdinalIgnoreCase) || table.Contains("Log_") || table.EndsWith("History", StringComparison.OrdinalIgnoreCase))
            return "log";
        return "data";
    }

    /// <summary>Opens the source and reads sizes + structure + references (no extended properties): ~5 s on creatio-dev.</summary>
    public static async Task<DumpOverview> LoadOverviewAsync(IDumpSource source, Action<string> progress)
    {
        var info = await source.OpenAsync();
        if (info.Engine != "MSSql") throw new Cst.Transfer.TransferException([$"db-dump supports MSSql sources only for now; this source is {info.Engine}."]);
        var sizes = await LoadSizesAsync(source);
        var m = new DumpManifest();
        await new MsSqlSchemaReader(source).ReadAsync(m, progress, withExtendedProperties: false);
        progress("Reading references...");
        var edges = await LoadEdgesAsync(source, m.Tables);
        var incoming = edges.Where(e => !e.View).GroupBy(e => e.RefTable, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        return new DumpOverview(info, sizes.Select(t => t with { ReferencedBy = incoming.TryGetValue(t.Name, out var n) ? n : 0 }).ToList(), edges);
    }

    public static async Task<List<DumpTableInfo>> LoadSizesAsync(IDumpSource gate)
    {
        var res = await gate.QueryAsync(
            "SELECT t.name, SUM(CASE WHEN ps.index_id IN (0, 1) THEN ps.row_count ELSE 0 END), SUM(ps.used_page_count) * 8192 " +
            "FROM sys.tables t JOIN sys.dm_db_partition_stats ps ON ps.object_id = t.object_id WHERE t.is_ms_shipped = 0 GROUP BY t.name");
        return res.Rows.Select(r => new DumpTableInfo(DbCatalog.Str(r[0]), DbCatalog.Int(r[1]), DbCatalog.Int(r[2]), Category(DbCatalog.Str(r[0]))))
            .OrderByDescending(t => t.Bytes).ToList();
    }

    /// <summary>
    /// Lookup references from SysEntitySchemaReference (Creatio metadata, incl. weak references without a foreign key such as
    /// CreatedBy) plus single-column physical foreign keys to an Id column. Only columns that exist in <paramref name="tables"/>.
    /// </summary>
    public static async Task<List<DumpEdge>> LoadEdgesAsync(IDumpSource gate, IReadOnlyList<DumpTable> tables, List<string>? notes = null)
    {
        var byName = tables.GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var edges = new Dictionary<(string, string), DumpEdge>();
        void Add(string table, string column, string refTable, bool fk)
        {
            if (!byName.TryGetValue(table, out var t) || !byName.TryGetValue(refTable, out var r)) return;
            if (!r.Columns.Any(c => c.Name.Equals("Id", StringComparison.OrdinalIgnoreCase))) return;
            var col = t.Columns.FirstOrDefault(c => c.Name.Equals(column + "Id", StringComparison.OrdinalIgnoreCase))
                      ?? t.Columns.FirstOrDefault(c => c.Name.Equals(column, StringComparison.OrdinalIgnoreCase));
            if (col == null || col.Generated || col.BaseType != "uniqueidentifier") return;
            var key = (t.Name.ToLowerInvariant(), col.Name.ToLowerInvariant());
            edges[key] = edges.TryGetValue(key, out var e) ? e with { PhysicalFk = e.PhysicalFk || fk } : new DumpEdge(t.Name, col.Name, r.Name, !col.Nullable, fk);
        }

        var viewCols = (await gate.QueryAsync(
                "SELECT v.name, c.name FROM sys.views v JOIN sys.columns c ON c.object_id = v.object_id " +
                "WHERE v.is_ms_shipped = 0 AND TYPE_NAME(c.system_type_id) = 'uniqueidentifier'")).Rows
            .Select(r => (DbCatalog.Str(r[0]).ToLowerInvariant(), DbCatalog.Str(r[1]).ToLowerInvariant())).ToHashSet();
        bool ViewHas(string v, string c) => viewCols.Contains((v.ToLowerInvariant(), c.ToLowerInvariant()));

        // References from views are only reported (View = true): a view is a projection with no rows of its own, so the
        // dump ignores them unless the plan asks for one (refs: - View.Column pull) — decision of the user, 2026-12-04.
        void AddView(string view, string column, string refTable)
        {
            if (byName.ContainsKey(view) || !byName.TryGetValue(refTable, out var r)) return;
            var col = ViewHas(view, column + "Id") ? column + "Id" : ViewHas(view, column) ? column : null;
            if (col == null) return;
            edges[(view.ToLowerInvariant(), col.ToLowerInvariant())] = new DumpEdge(view, col, r.Name, false, false, View: true);
        }

        var meta = await gate.QueryAsync(
            "SELECT DISTINCT s.Name, r.ColumnName, rs.Name FROM SysEntitySchemaReference r " +
            "JOIN SysSchema s ON s.Id = r.SysSchemaId JOIN SysSchema rs ON rs.Id = r.ReferenceSchemaId");
        foreach (var r in meta.Rows)
        {
            Add(DbCatalog.Str(r[0]), DbCatalog.Str(r[1]), DbCatalog.Str(r[2]), false);
            AddView(DbCatalog.Str(r[0]), DbCatalog.Str(r[1]), DbCatalog.Str(r[2]));
        }

        var fks = await gate.QueryAsync(
            "SELECT p.name, COL_NAME(fkc.parent_object_id, fkc.parent_column_id), r.name FROM sys.foreign_keys fk " +
            "JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id JOIN sys.tables p ON p.object_id = fk.parent_object_id " +
            "JOIN sys.tables r ON r.object_id = fk.referenced_object_id " +
            "WHERE COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id) = 'Id' " +
            "AND (SELECT COUNT(*) FROM sys.foreign_key_columns x WHERE x.constraint_object_id = fk.object_id) = 1");
        foreach (var r in fks.Rows) Add(DbCatalog.Str(r[0]), DbCatalog.Str(r[1]), DbCatalog.Str(r[2]), true);
        return edges.Values.ToList();
    }

    /// <summary>Record rights and translations of a table: Sys&lt;T&gt;Right / Sys&lt;T&gt;Lcz with RecordId → T.</summary>
    public static string? CompanionOf(string table, Func<string, bool> exists)
    {
        foreach (var suffix in new[] { "Right", "Lcz" })
            if (table.StartsWith("Sys", StringComparison.Ordinal) && table.EndsWith(suffix, StringComparison.Ordinal) && table.Length > 3 + suffix.Length)
            {
                var main = table.Substring(3, table.Length - 3 - suffix.Length);
                if (exists(main)) return main;
            }
        return null;
    }
}
