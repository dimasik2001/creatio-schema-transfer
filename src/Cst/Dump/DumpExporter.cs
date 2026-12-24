using System.Diagnostics;
using System.Text.Json.Nodes;
using Cst.Creatio;
using Cst.Data;
using Cst.Transfer;

namespace Cst.Dump;

/// <summary>What a non-full table will hold, computed before any data is read (db-dump --preview and the UI).</summary>
public sealed class DumpPreviewTable
{
    public string Name { get; set; } = "";
    public string Mode { get; set; } = "";
    public long SourceRows { get; set; }
    public long SourceBytes { get; set; }
    /// <summary>Rows chosen by the mode itself (top/where).</summary>
    public long OwnRows { get; set; }
    /// <summary>Distinct Ids the dump references (pull), incl. own rows; dangling references count too.</summary>
    public long KeptIds { get; set; }
    public string? CompanionOf { get; set; }
    /// <summary>The pulled rows are ~all the table has (≥ 90 % of at least 10 000 rows): excluding it saves almost nothing.</summary>
    public bool KeepsAlmostAll => CompanionOf == null && SourceRows >= 10000 && KeptIds >= SourceRows * 0.9;
    /// <summary>References into this table: "Table.Column pull|null (n ids)".</summary>
    public List<string> Incoming { get; set; } = [];
}

/// <summary>
/// Progress of the data phase of a dump. Done/Total are in estimated bytes: a table weighs its size in the database
/// (data + indexes), a left-out table the share of its rows it keeps; a table is done by the share of its rows written.
/// </summary>
public sealed record DumpProgress(double Done, double Total, string Table, int TableIndex, int TableCount, long Rows);

/// <summary>
/// db-dump: the structure and rows of a whole Creatio database (MSSql) through CstGate, except what the plan excludes.
/// References into an excluded table are kept consistent: "pull" takes the referenced rows (closure over other excluded
/// tables), "null" writes NULL instead of an Id the dump does not hold. Record rights and translations (Sys&lt;T&gt;Right/Lcz)
/// of an excluded table follow the rows kept in it.
/// </summary>
public sealed class DumpExporter(IDumpSource source, DataSettings settings)
{
    private readonly IDumpSource _gate = source;
    private readonly SqlDialect _sql = new("MSSql");
    private readonly List<string> _warnings = [];
    private Dictionary<string, DumpTable> _tables = null!;
    /// <summary>Kept Ids of every non-full table (own rows + pulled).</summary>
    private readonly Dictionary<string, HashSet<Guid>> _kept = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _ownRows = new(StringComparer.OrdinalIgnoreCase);
    private List<(DumpEdge Edge, string Policy)> _edges = [];
    /// <summary>References from database views into non-full tables that the plan pulls (refs: - View.Column pull).</summary>
    private readonly List<DumpEdge> _viewEdges = [];

    public List<DumpPreviewTable> Preview { get; } = [];

    /// <summary>Called while rows are written (after every page and table), for a progress bar with the time left.</summary>
    public Action<DumpProgress>? DataProgress { get; set; }

    /// <summary>Rows a table is expected to give and its weight in the progress (at least 64 KB: every table costs a query).</summary>
    private (long Rows, double Weight) Expected(DumpTable t)
    {
        double share = 1;
        if (t.CompanionOf != null && _tables.TryGetValue(t.CompanionOf, out var main))
            share = main.SourceRows > 0 ? Math.Min(1, (double)Kept(main.Name).Count / main.SourceRows) : 0;
        else if (!IsFull(t))
            share = t.SourceRows > 0 ? Math.Min(1, (double)Kept(t.Name).Count / t.SourceRows) : 0;
        long rows = (long)Math.Ceiling(t.SourceRows * share);
        return (rows, Math.Max(65536, t.SourceBytes * share));
    }

    public async Task<DumpManifest> ExportAsync(DumpPlan plan, string? output, bool previewOnly, Action<string>? progress = null)
    {
        progress ??= _ => { };
        var sw = Stopwatch.StartNew();
        var info = await _gate.OpenAsync();
        if (info.Engine != "MSSql") throw new TransferException([$"db-dump supports MSSql sources only for now; this stand is {info.Engine}."]);
        var m = new DumpManifest { SourceUrl = info.Url, Engine = info.Engine, SourceDatabase = info.Database, GateVersion = info.GateVersion, Plan = plan.ToText() };
        if (info.Note != null) { progress($"Source: {info.Url}, {info.Note}."); if (info.Note.StartsWith("no ")) _warnings.Add(info.Note + "."); }

        // 1. Structure (extended properties only for a real dump: 200 000+ of them on a Creatio database), sizes.
        await new MsSqlSchemaReader(_gate).ReadAsync(m, progress, withExtendedProperties: !previewOnly && output != null);
        _tables = m.Tables.GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var s in await DumpCatalog.LoadSizesAsync(_gate))
            if (_tables.TryGetValue(s.Name, out var t)) { t.SourceRows = s.Rows; t.SourceBytes = s.Bytes; }

        // 2. Modes from the plan; companions of non-full tables follow them.
        var errors = plan.Exclude.Where(e => !_tables.ContainsKey(e.Table)).Select(e => $"exclude: table '{e.Table}' is not in the database.").ToList();
        if (errors.Count > 0) throw new TransferException(errors);
        foreach (var t in m.Tables) t.Mode = plan.ModeOf(t.Name).ToString();
        foreach (var t in m.Tables.Where(t => IsFull(t)))
        {
            var main = DumpCatalog.CompanionOf(t.Name, _tables.ContainsKey);
            if (main != null && !IsFull(_tables[main]) && HasColumn(t, "RecordId")) { t.CompanionOf = main; t.Mode = "rows of " + main; }
        }

        // 3. References into non-full tables and their policies.
        progress("Reading references...");
        var notes = new List<string>();
        foreach (var e in await DumpCatalog.LoadEdgesAsync(_gate, m.Tables, notes))
        {
            if (e.View)
            {
                if (IsFull(_tables[e.RefTable]) || _tables[e.RefTable].CompanionOf != null) continue;
                // A view is a projection: its references are ignored unless the plan pulls one (refs: - View.Column pull),
                // e.g. VwProcessLib.StartOptionsImageId → SysImage, whose Ids come from a function (process icons).
                if (plan.PolicyFor(e.Table, e.Column) == RefPolicy.Pull) _viewEdges.Add(e);
                continue;
            }
            var from = _tables[e.Table];
            var to = _tables[e.RefTable];
            if (IsFull(to) || to.CompanionOf != null) continue;
            if (from.CompanionOf != null && e.Column.Equals("RecordId", StringComparison.OrdinalIgnoreCase)) continue;
            var policy = plan.PolicyFor(e.Table, e.Column) ?? plan.ModeOf(to.Name).DefaultRefPolicy;
            if (policy == RefPolicy.Null && e.Required)
            {
                errors.Add($"{e.Table}.{e.Column} → {e.RefTable}: the column is NOT NULL, so its references cannot become NULL. " +
                           $"Take the needed rows (refs: - {e.Table}.{e.Column} pull) or exclude {e.Table} as well.");
                continue;
            }
            _edges.Add((e, policy));
        }
        if (errors.Count > 0) throw new TransferException(errors);
        foreach (var n in notes) progress(n);
        foreach (var t in m.Tables.Where(t => !IsFull(t) && t.CompanionOf == null && !HasId(t)))
            if (_edges.Any(x => x.Edge.RefTable.Equals(t.Name, StringComparison.OrdinalIgnoreCase) && x.Policy == RefPolicy.Pull))
                _warnings.Add($"{t.Name} has no Id column: rows referenced by the dump cannot be pulled.");

        // 4. Kept Ids: own rows of top/where tables, then the pull closure.
        await CloseAsync(m, plan, progress);
        BuildPreview(m);
        if (previewOnly || output == null) { m.Warnings.AddRange(_warnings); return m; }

        // 5. Data: non-full tables, companions, then full tables (null references replaced on the way).
        using (var w = new DumpArchiveWriter(output))
        {
            w.WriteExtendedProperties(m);
            var order = m.Tables.Where(t => !IsFull(t) && t.CompanionOf == null)
                .Concat(m.Tables.Where(t => t.CompanionOf != null))
                .Concat(m.Tables.Where(t => IsFull(t) && t.CompanionOf == null)).ToList();
            var expected = order.ToDictionary(t => t, Expected);
            double total = expected.Values.Sum(x => x.Weight), done = 0;
            int i = 0;
            foreach (var t in order)
            {
                i++;
                var tw = Stopwatch.StartNew();
                w.BeginTable(t);
                var nullers = NullersOf(t);
                var (expRows, weight) = expected[t];
                DataProgress?.Invoke(new DumpProgress(done, total, t.Name, i, order.Count, 0));
                await foreach (var page in ReadAsync(t))
                {
                    foreach (var row in page)
                    {
                        foreach (var (index, column, kept) in nullers)
                            if (row[index] != null && Guid.TryParse(DbCatalog.Str(row[index]), out var g) && !kept.Contains(g))
                            {
                                row[index] = null;
                                t.Nulled[column] = t.Nulled.TryGetValue(column, out var n) ? n + 1 : 1;
                            }
                        w.Write(row);
                    }
                    // Statistics can be behind: a table that gives more rows than expected stays just below its weight.
                    var part = expRows > 0 ? Math.Min(0.99, (double)t.Rows / expRows) : 0.99;
                    DataProgress?.Invoke(new DumpProgress(done + weight * part, total, t.Name, i, order.Count, t.Rows));
                }
                w.EndTable();
                done += weight;
                DataProgress?.Invoke(new DumpProgress(done, total, t.Name, i, order.Count, t.Rows));
                if (t.Rows > 0 || !IsFull(t))
                    progress($"[{i}/{order.Count}] {t.Name}: {t.Rows} rows{(IsFull(t) ? "" : $" ({t.Mode})")}, {tw.Elapsed.TotalSeconds:0.0} s");
            }
            m.Warnings.AddRange(_warnings);
            w.Finish(m);
        }
        progress($"Dump written in {sw.Elapsed.TotalSeconds:0} s.");
        return m;
    }

    private static bool IsFull(DumpTable t) => t.Mode == "full";
    private static bool HasColumn(DumpTable t, string c) => t.Columns.Any(x => !x.Generated && x.Name.Equals(c, StringComparison.OrdinalIgnoreCase));
    private static bool HasId(DumpTable t) => t.Columns.Any(x => x.Name.Equals("Id", StringComparison.OrdinalIgnoreCase) && x.BaseType == "uniqueidentifier");
    private string Q(string n) => _sql.Q(n);
    private static string Tbl(DumpTable t) => "[" + t.Schema.Replace("]", "]]") + "].[" + t.Name.Replace("]", "]]") + "]";

    /// <summary>Ids per page when collecting referenced rows. A whole result in one answer ran out of memory on a 19 GB
    /// production database (2026-12-04): CstGate buffers the answer in the Creatio process, cst held it several times over.</summary>
    private int IdPage => Math.Max(1, settings.DumpIdPage);

    /// <summary>
    /// Reads a single-column Guid result in keyset pages: <paramref name="sql"/>(false) is the first page,
    /// <paramref name="sql"/>(true) the next ones, filtering on "&gt; @after" and ordered by the value. Returns the count read.
    /// </summary>
    private async Task<long> CollectIdsAsync(Func<bool, string> sql, Action<List<Guid>> add, Action<long> progress)
    {
        long total = 0;
        Guid? after = null;
        while (true)
        {
            var p = after == null ? null : new JsonObject { ["after"] = new JsonObject { ["type"] = "guid", ["value"] = after.Value.ToString() } };
            var rows = (await _gate.QueryAsync(sql(after != null), p)).Rows;
            var ids = rows.Select(r => Guid.Parse(DbCatalog.Str(r[0]))).ToList();
            add(ids);
            total += ids.Count;
            if (ids.Count < IdPage) return total;
            progress(total);
            // The server ordered the page; its last value is the largest in SQL Server's uniqueidentifier order.
            after = ids[^1];
        }
    }

    private HashSet<Guid> Kept(string table) =>
        _kept.TryGetValue(table, out var s) ? s : _kept[table] = [];

    private async Task CloseAsync(DumpManifest m, DumpPlan plan, Action<string> progress)
    {
        var frontier = new Dictionary<string, List<Guid>>(StringComparer.OrdinalIgnoreCase);
        void AddIds(string table, IEnumerable<Guid> ids)
        {
            var set = Kept(table);
            foreach (var id in ids)
                if (set.Add(id))
                {
                    if (!frontier.TryGetValue(table, out var f)) frontier[table] = f = [];
                    f.Add(id);
                }
        }

        foreach (var t in m.Tables.Where(t => !IsFull(t) && t.CompanionOf == null))
        {
            Kept(t.Name);
            var mode = plan.ModeOf(t.Name);
            if (mode.Kind is not (DumpModeKind.Top or DumpModeKind.Where) || !HasId(t)) continue;
            if (mode.Kind == DumpModeKind.Top && !HasColumn(t, mode.OrderColumn!))
                throw new TransferException([$"{t.Name}: no column '{mode.OrderColumn}' to order the top rows by."]);
            progress($"Choosing {t.Name} rows ({mode})...");
            var inner = mode.Kind == DumpModeKind.Top
                ? $"SELECT TOP ({mode.Top}) {Q("Id")} AS v FROM {Tbl(t)} ORDER BY {Q(mode.OrderColumn!)} {(mode.Descending ? "DESC" : "ASC")}"
                : $"SELECT {Q("Id")} AS v FROM {Tbl(t)} WHERE ({mode.Where})";
            _ownRows[t.Name] = await CollectIdsAsync(after => $"SELECT TOP ({IdPage}) v FROM ({inner}) x{(after ? " WHERE v > @after" : "")} ORDER BY v",
                ids => AddIds(t.Name, ids), n => progress($"Choosing {t.Name} rows ({mode}): {n}..."));
        }

        // References from full tables: the distinct values, computed by the server.
        // (Statistics can lag, so empty-looking tables are asked too; UNION of 50 references per query.)
        foreach (var g in _edges.Where(x => x.Policy == RefPolicy.Pull && IsFull(_tables[x.Edge.Table]) && _tables[x.Edge.Table].CompanionOf == null
                                            && HasId(_tables[x.Edge.RefTable]))
                     .GroupBy(x => x.Edge.RefTable, StringComparer.OrdinalIgnoreCase))
        {
            var list = g.Select(x => x.Edge).ToList();
            progress($"Collecting {g.Key} rows referenced by {list.Count} columns of full tables...");
            long total = 0;
            for (int i = 0; i < list.Count; i += 50)
            {
                var batch = list.Skip(i).Take(50).ToList();
                // Keyset pages over the UNION: the "> @after" condition goes into every branch, so each page reads only
                // the values above the last one (an index on the column makes that a seek).
                total += await CollectIdsAsync(after => $"SELECT TOP ({IdPage}) v FROM (" +
                        string.Join(" UNION ", batch.Select(e => $"SELECT {Q(e.Column)} AS v FROM {Tbl(_tables[e.Table])} WHERE {Q(e.Column)} IS NOT NULL{(after ? $" AND {Q(e.Column)} > @after" : "")}")) +
                        ") u ORDER BY v",
                    ids => AddIds(g.Key, ids), n => progress($"Collecting {g.Key} rows referenced by {list.Count} columns of full tables: {total + n} Ids..."));
            }
        }

        // References from views the plan asked for: what the view returns on the source is pulled. A view that fails is a warning.
        foreach (var g in _viewEdges.Where(e => HasId(_tables[e.RefTable])).GroupBy(e => e.RefTable, StringComparer.OrdinalIgnoreCase))
        {
            progress($"Collecting {g.Key} rows referenced by {g.Count()} view columns...");
            foreach (var e in g)
            {
                try
                {
                    await CollectIdsAsync(after => $"SELECT DISTINCT TOP ({IdPage}) {Q(e.Column)} FROM [dbo].{Q(e.Table)} WHERE {Q(e.Column)} IS NOT NULL{(after ? $" AND {Q(e.Column)} > @after" : "")} ORDER BY {Q(e.Column)}",
                        ids => AddIds(g.Key, ids), n => progress($"Collecting {g.Key} rows referenced by view {e.Table}.{e.Column}: {n} Ids..."));
                }
                catch (GateException ex) { _warnings.Add($"View {e.Table}.{e.Column} → {e.RefTable}: not read ({ex.Message}); its rows may be missing."); }
            }
        }

        // Closure: new rows of a non-full table (and of its companions) may reference other non-full tables.
        var companions = m.Tables.Where(t => t.CompanionOf != null).ToLookup(t => t.CompanionOf!, StringComparer.OrdinalIgnoreCase);
        for (int pass = 1; frontier.Count > 0; pass++)
        {
            if (pass > 100) throw new TransferException(["The reference closure did not settle after 100 passes."]);
            var current = frontier;
            frontier = new Dictionary<string, List<Guid>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (table, ids) in current)
            {
                var sources = new[] { (Table: _tables[table], KeyColumn: "Id") }
                    .Concat(companions[table].Select(c => (Table: c, KeyColumn: "RecordId")));
                foreach (var (src, key) in sources)
                    foreach (var (e, _) in _edges.Where(x => x.Policy == RefPolicy.Pull && x.Edge.Table.Equals(src.Name, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (!HasId(_tables[e.RefTable])) continue;
                        var found = new List<Guid>();
                        for (int i = 0; i < ids.Count; i += 1000)
                        {
                            var res = await _gate.QueryAsync(
                                $"SELECT DISTINCT {Q(e.Column)} FROM {Tbl(src)} WHERE {Q(key)} IN ({SqlDialect.GuidList(ids.Skip(i).Take(1000))}) AND {Q(e.Column)} IS NOT NULL");
                            found.AddRange(res.Rows.Select(r => Guid.Parse(DbCatalog.Str(r[0]))));
                        }
                        AddIds(e.RefTable, found);
                    }
            }
        }
    }

    private void BuildPreview(DumpManifest m)
    {
        foreach (var t in m.Tables.Where(t => !IsFull(t)).OrderByDescending(t => t.SourceBytes))
        {
            var p = new DumpPreviewTable
            {
                Name = t.Name, Mode = t.Mode, SourceRows = t.SourceRows, SourceBytes = t.SourceBytes, CompanionOf = t.CompanionOf,
                OwnRows = _ownRows.GetValueOrDefault(t.Name), KeptIds = _kept.TryGetValue(t.Name, out var k) ? k.Count : 0
            };
            foreach (var (e, policy) in _edges.Where(x => x.Edge.RefTable.Equals(t.Name, StringComparison.OrdinalIgnoreCase)))
                p.Incoming.Add($"{e.Table}.{e.Column} {policy}");
            foreach (var e in _viewEdges.Where(x => x.RefTable.Equals(t.Name, StringComparison.OrdinalIgnoreCase)))
                p.Incoming.Add($"{e.Table}.{e.Column} pull(view)");
            Preview.Add(p);
            if (p.KeepsAlmostAll)
                _warnings.Add($"{t.Name}: the dump references {p.KeptIds} of its {t.SourceRows} rows, so leaving it out saves almost nothing. " +
                              "Dump it in full, or set the references into it to null.");
        }
    }

    /// <summary>Columns of <paramref name="t"/> whose values must be in a kept set, else NULL (policy "null").</summary>
    private List<(int Index, string Column, HashSet<Guid> Kept)> NullersOf(DumpTable t)
    {
        var cols = t.LoadColumns.Select(c => c.Name).ToList();
        return _edges.Where(x => x.Policy == RefPolicy.Null && x.Edge.Table.Equals(t.Name, StringComparison.OrdinalIgnoreCase))
            .Select(x => (cols.FindIndex(c => c.Equals(x.Edge.Column, StringComparison.OrdinalIgnoreCase)), x.Edge.Column, Kept(x.Edge.RefTable)))
            .Where(x => x.Item1 >= 0).ToList();
    }

    /// <summary>Rows of a table in pages, by its mode.</summary>
    private async IAsyncEnumerable<List<JsonArray>> ReadAsync(DumpTable t)
    {
        var cols = t.LoadColumns.Select(c => c.Name).ToList();
        if (cols.Count == 0) yield break;
        string select = $"SELECT {_sql.Cols(cols)} FROM {Tbl(t)}";

        if (t.CompanionOf != null || !IsFull(t))
        {
            var ids = Kept(t.CompanionOf ?? t.Name);
            var key = t.CompanionOf != null ? "RecordId" : "Id";
            if (!HasId(t) && t.CompanionOf == null)
            {
                // No Id: only the mode itself (top/where) can choose rows.
                var mode = DumpMode.Parse(t.Mode);
                if (mode.Kind == DumpModeKind.Top)
                    yield return (await _gate.QueryAsync($"SELECT TOP ({mode.Top}) {_sql.Cols(cols)} FROM {Tbl(t)} ORDER BY {Q(mode.OrderColumn!)} {(mode.Descending ? "DESC" : "ASC")}")).Rows;
                else if (mode.Kind == DumpModeKind.Where)
                    yield return (await _gate.QueryAsync($"{select} WHERE ({mode.Where})")).Rows;
                yield break;
            }
            // Batches straight from the kept set (nothing changes it while rows are written): no copy of millions of Ids.
            int batch = (int)Math.Max(1, Math.Min(1000, PageRows(t)));
            var part = new List<Guid>(batch);
            foreach (var id in ids)
            {
                part.Add(id);
                if (part.Count < batch) continue;
                await foreach (var rows in ReadByIdsAsync(t, select, key, part)) yield return rows;
                part.Clear();
            }
            if (part.Count > 0) await foreach (var rows in ReadByIdsAsync(t, select, key, part)) yield return rows;
            yield break;
        }

        if (t.SourceRows == 0)
        {
            // Statistics can lag: one cheap check.
            var probe = await _gate.QueryAsync($"SELECT TOP (1) 1 FROM {Tbl(t)}");
            if (probe.Rows.Count == 0) yield break;
        }
        long page = PageRows(t);
        if (_gate.CanStream)
        {
            // Direct connection: one query per table, rows streamed (no pages, no ORDER BY).
            await foreach (var chunk in _gate.StreamAsync(select, (int)Math.Min(page, 5000))) yield return chunk;
            yield break;
        }
        if (t.PrimaryKey.Count > 0)
        {
            bool byId = t.PrimaryKey.Count == 1 && t.PrimaryKey[0].Equals("Id", StringComparison.OrdinalIgnoreCase) && HasId(t);
            await foreach (var rows in byId ? ReadKeysetAsync(t, cols, page) : ReadOffsetAsync(t, select, page)) yield return rows;
            yield break;
        }
        if (t.SourceBytes > 64L * 1024 * 1024) _warnings.Add($"{t.Name}: no primary key, read in one query ({TableReport.FormatBytes(t.SourceBytes)}).");
        yield return (await _gate.QueryAsync(select)).Rows;
    }

    /// <summary>A whole table in pages by its Id: every page starts after the last Id of the one before.</summary>
    private async IAsyncEnumerable<List<JsonArray>> ReadKeysetAsync(DumpTable t, List<string> cols, long page)
    {
        int idIndex = cols.FindIndex(c => c.Equals("Id", StringComparison.OrdinalIgnoreCase));
        Guid? after = null;
        string Sql(long top, string what) => $"SELECT TOP ({top}) {what} FROM {Tbl(t)}{(after == null ? "" : $" WHERE {Q("Id")} > @after")} ORDER BY {Q("Id")}";
        JsonObject? After() => after == null ? null : new JsonObject { ["after"] = new JsonObject { ["type"] = "guid", ["value"] = after.Value.ToString() } };
        while (true)
        {
            var parts = await PartsAsync(t, page, size => Sql(page, size), After());
            foreach (var take in parts)
            {
                var res = await _gate.QueryAsync(Sql(take, _sql.Cols(cols)), After());
                if (res.Rows.Count > 0) yield return res.Rows;
                if (res.Rows.Count < take) yield break;
                after = Guid.Parse(DbCatalog.Str(res.Rows[^1][idIndex]));
            }
            if (parts.Sum() < page) yield break;
        }
    }

    /// <summary>A whole table in pages by offset, ordered by its primary key.</summary>
    private async IAsyncEnumerable<List<JsonArray>> ReadOffsetAsync(DumpTable t, string select, long page)
    {
        var order = string.Join(", ", t.PrimaryKey.Select(Q));
        long offset = 0;
        string Page(long rows) => $" ORDER BY {order} OFFSET {offset} ROWS FETCH NEXT {rows} ROWS ONLY";
        while (true)
        {
            var parts = await PartsAsync(t, page, size => $"SELECT {size} FROM {Tbl(t)}{Page(page)}");
            foreach (var take in parts)
            {
                var res = await _gate.QueryAsync(select + Page(take));
                if (res.Rows.Count > 0) yield return res.Rows;
                if (res.Rows.Count < take) yield break;
                offset += take;
            }
            if (parts.Sum() < page) yield break;
        }
    }

    /// <summary>The rows with these keys: streamed by a direct source, else in answers of at most ~DumpPageMb.</summary>
    private async IAsyncEnumerable<List<JsonArray>> ReadByIdsAsync(DumpTable t, string select, string key, List<Guid> ids)
    {
        string where = $" WHERE {Q(key)} IN ({SqlDialect.GuidList(ids)})";
        if (_gate.CanStream)
        {
            await foreach (var chunk in _gate.StreamAsync(select + where, 5000)) yield return chunk;
            yield break;
        }
        // Several rows can share a RecordId: the batch is halved until its rows fit, not split by row.
        if (ids.Count > 1 && SizeOf(t) is { } size)
        {
            var total = await _gate.QueryAsync($"SELECT SUM({size}) FROM {Tbl(t)}{where}");
            if (total.Rows.Count > 0 && DbCatalog.Int(total.Rows[0][0]) > PageBytes)
            {
                int half = ids.Count / 2;
                await foreach (var rows in ReadByIdsAsync(t, select, key, ids.GetRange(0, half))) yield return rows;
                await foreach (var rows in ReadByIdsAsync(t, select, key, ids.GetRange(half, ids.Count - half))) yield return rows;
                yield break;
            }
        }
        yield return (await _gate.QueryAsync(select + where)).Rows;
    }

    private long PageBytes => (long)Math.Max(1, settings.DumpPageMb * 1024 * 1024);

    /// <summary>SQL for the bytes of a row's unlimited columns (files, long texts); null when the table has none, so its
    /// average row size is good enough to choose a page.</summary>
    private string? SizeOf(DumpTable t)
    {
        var big = t.LoadColumns.Where(c => c.BaseType is "image" or "text" or "ntext" or "xml" || c.SqlType.EndsWith("(max)", StringComparison.OrdinalIgnoreCase)).ToList();
        return big.Count == 0 ? null : string.Join(" + ", big.Select(c => $"ISNULL(CAST(DATALENGTH({Q(c.Name)}) AS bigint), 0)"));
    }

    /// <summary>
    /// Row counts of the answers one page is read in, each at most <see cref="PageBytes"/> (a larger row is an answer of its
    /// own). <paramref name="sql"/> selects the given size of every row of the page. Without unlimited columns: the page itself.
    /// </summary>
    private async Task<List<long>> PartsAsync(DumpTable t, long page, Func<string, string> sql, JsonObject? parameters = null)
    {
        if (SizeOf(t) is not { } size) return [page];
        var parts = new List<long>();
        long rows = 0, bytes = 0;
        foreach (var r in (await _gate.QueryAsync(sql(size), parameters)).Rows)
        {
            long s = DbCatalog.Int(r[0]);
            if (rows > 0 && bytes + s > PageBytes) { parts.Add(rows); rows = bytes = 0; }
            rows++;
            bytes += s;
        }
        if (rows > 0) parts.Add(rows);
        return parts;
    }

    private long PageRows(DumpTable t)
    {
        double avg = t.SourceRows > 0 ? (double)t.SourceBytes / t.SourceRows : 512;
        return (long)Math.Max(1, Math.Min(settings.DumpPageRows, settings.DumpPageMb * 1024 * 1024 / Math.Max(avg, 1)));
    }
}
