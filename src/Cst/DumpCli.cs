using System.Text;
using Cst;
using Cst.Config;
using Cst.Data;
using Cst.Dump;

/// <summary>db-dump-* commands: dump a whole Creatio database (big tables left out) and restore it into an empty one.</summary>
static partial class Cli
{
    /// <summary>
    /// The dump source: --source-connection (or CST_DUMP_SOURCE_CONNECTION when no --env is given) = a direct SQL Server
    /// connection; otherwise the stand of --env through CstGate.
    /// </summary>
    static async Task<IDumpSource> OpenDumpSourceAsync(Args a)
    {
        var cs = a.Value("source-connection") ?? (a.Value("env") == null ? Environment.GetEnvironmentVariable("CST_DUMP_SOURCE_CONNECTION") : null);
        if (cs != null) return new DirectDumpSource(cs);
        return new GateDumpSource(await ConnectAsync(a));
    }

    /// <summary>The text of a dump plan with the large tables as commented suggestions.</summary>
    public static string DefaultDumpPlan(DumpOverview o, DataSettings settings)
    {
        var large = o.Tables.Where(t => settings.IsLarge(t.Rows, t.Bytes)).ToList();
        int w = Math.Max(20, large.Select(t => t.Name.Length).DefaultIfEmpty(20).Max());
        var sb = new StringBuilder();
        sb.AppendLine($"# cst dump plan for {o.Source.Url}, {DateTime.Now:yyyy-MM-dd HH:mm}. Every table is dumped in full except the ones under exclude:.");
        sb.AppendLine("# Modes: needed (only rows the dump references) | null (no rows, references become NULL) |");
        sb.AppendLine("#        top N by Column desc | where <SQL>  (top/where also add the needed rows)");
        sb.AppendLine("# config = Creatio configuration metadata: the restored Creatio does not work without these rows.");
        sb.AppendLine("# Large tables (uncomment to leave them out):");
        sb.AppendLine("exclude:");
        foreach (var t in large)
            sb.AppendLine($"# - {t.Name.PadRight(w)} {(t.Category == "log" ? "null" : "needed"),-7} # {TableReport.FormatBytes(t.Bytes)}, {t.Rows} rows, {t.Category}, referenced by {t.ReferencedBy} columns");
        sb.AppendLine("# refs:");
        sb.AppendLine("#  - SomeTable.SomeColumnId  null     # per reference: pull (take the rows) | null");
        return sb.ToString();
    }

    /// <summary>cst db-dump-tables (--env x | --source-connection cs) [--out plan.txt]: tables by size with category and incoming references.</summary>
    static async Task<int> DbDumpTablesAsync(Args a, bool json)
    {
        var settings = AppSettings.Load(a.Value("settings"));
        using var source = await OpenDumpSourceAsync(a);
        var o = await DumpCatalog.LoadOverviewAsync(source, s => Log.Info(s));
        if (json)
        {
            PrintJson(new { source = o.Source, tables = o.Tables.Select(t => new { t.Name, t.Rows, t.Bytes, t.Category, t.ReferencedBy, large = settings.DbData.IsLarge(t.Rows, t.Bytes) }) });
            return 0;
        }
        long total = o.Tables.Sum(t => t.Bytes);
        Console.WriteLine($"{o.Tables.Count} tables, {TableReport.FormatBytes(total)} (data + indexes). Large (>= {settings.DbData.LargeTableMb} MB):");
        int w = Math.Max(20, o.Tables.Select(t => t.Name.Length).DefaultIfEmpty(20).Max());
        var large = o.Tables.Where(t => settings.DbData.IsLarge(t.Rows, t.Bytes)).ToList();
        foreach (var t in large)
            Console.WriteLine($"  {t.Name.PadRight(w)} {t.Rows,10} rows {TableReport.FormatBytes(t.Bytes),10}  {t.Category,-6}  referenced by {t.ReferencedBy} columns");
        Console.WriteLine($"Rest: {o.Tables.Count - large.Count} tables, {TableReport.FormatBytes(total - large.Sum(t => t.Bytes))}.");
        if (a.Value("out") is { } outPath)
        {
            await Io.WriteAllTextAsync(outPath, DefaultDumpPlan(o, settings.DbData));
            Console.WriteLine($"Plan: {Path.GetFullPath(outPath)}");
        }
        return 0;
    }

    /// <summary>cst db-dump (--env x | --source-connection cs) [--plan p.txt] (--out dump.zip | --preview)</summary>
    static async Task<int> DbDumpAsync(Args a, bool json)
    {
        var settings = AppSettings.Load(a.Value("settings"));
        var plan = a.Value("plan") is { } p ? DumpPlan.Parse(await Io.ReadAllTextAsync(p)) : new DumpPlan();
        bool preview = a.Flag("preview");
        var output = preview ? null : a.Required("out");
        using var source = await OpenDumpSourceAsync(a);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var exporter = new DumpExporter(source, settings.DbData);
        if (!preview && !json)
        {
            // A line with the share done and the time left, at most every 10 s (the time left follows the speed so far).
            var data = new System.Diagnostics.Stopwatch();
            var last = TimeSpan.Zero;
            exporter.DataProgress = pr =>
            {
                if (!data.IsRunning) data.Start();
                bool end = pr.Done >= pr.Total;
                if (!end && data.Elapsed - last < TimeSpan.FromSeconds(10)) return;
                last = data.Elapsed;
                Log.Info($"{pr.Done / pr.Total * 100,5:0.0}%  {FormatEta(data.Elapsed, pr.Done, pr.Total)}  [{pr.TableIndex}/{pr.TableCount}] {pr.Table}: {pr.Rows} rows");
            };
        }
        var m = await exporter.ExportAsync(plan, output, preview, s => Log.Info(s));
        if (json) { PrintJson(new { ok = true, archive = output != null ? Path.GetFullPath(output) : null, preview = exporter.Preview, manifest = preview ? null : m }); return 0; }
        PrintDumpPreview(exporter.Preview);
        if (!preview)
        {
            var nulled = m.Tables.SelectMany(t => t.Nulled.Select(n => $"{t.Name}.{n.Key}: {n.Value}")).ToList();
            if (nulled.Count > 0) Console.WriteLine("References set to NULL (row not in the dump): " + string.Join(", ", nulled));
            Console.WriteLine($"Tables: {m.Tables.Count}, rows: {m.Tables.Sum(t => t.Rows)}, objects: {m.Before.Count + m.Objects.Count}.");
        }
        foreach (var wn in m.Warnings) Console.WriteLine("WARNING: " + wn);
        if (output != null) Console.WriteLine($"Dump: {Path.GetFullPath(output)} ({TableReport.FormatBytes(new FileInfo(output).Length)}, {sw.Elapsed.TotalSeconds:0} s)");
        return 0;
    }

    static void PrintDumpPreview(List<DumpPreviewTable> preview)
    {
        if (preview.Count == 0) { Console.WriteLine("Every table is dumped in full."); return; }
        Console.WriteLine("Left out (not full):");
        int w = Math.Max(20, preview.Select(t => t.Name.Length).Max());
        foreach (var t in preview)
        {
            var take = t.CompanionOf != null ? $"rows of the {t.CompanionOf} rows kept" : $"keeps <= {t.KeptIds} rows" + (t.OwnRows > 0 ? $" ({t.OwnRows} by mode)" : "") + (t.KeepsAlmostAll ? " (~all of them)" : "");
            Console.WriteLine($"  {t.Name.PadRight(w)} {TableReport.FormatBytes(t.SourceBytes),10}  {t.SourceRows,10} rows  {t.Mode,-10} -> {take}");
            foreach (var line in GroupIncoming(t.Incoming)) Console.WriteLine($"  {"".PadRight(w)}   <- {line}");
        }
    }

    /// <summary>"Table.Column policy" lines; a column name used by more than 3 tables (CreatedById...) becomes one line.</summary>
    /// <summary>"elapsed 3:10, ~5:20 left" from the share done so far (no estimate before 1 %).</summary>
    internal static string FormatEta(TimeSpan elapsed, double done, double total)
    {
        static string F(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
        if (total <= 0 || done / total < 0.01) return $"elapsed {F(elapsed)}";
        var left = TimeSpan.FromSeconds(elapsed.TotalSeconds * (total - done) / done);
        return $"elapsed {F(elapsed)}, ~{F(left)} left";
    }

    internal static IEnumerable<string> GroupIncoming(List<string> incoming)
    {
        var parsed = incoming.Select(s => { var sp = s.LastIndexOf(' '); var tc = s.Substring(0, sp); var dot = tc.IndexOf('.');
            return (Table: tc.Substring(0, dot), Column: tc.Substring(dot + 1), Policy: s.Substring(sp + 1)); }).ToList();
        foreach (var g in parsed.GroupBy(p => (p.Column, p.Policy)).OrderByDescending(g => g.Count()))
        {
            if (g.Count() > 3) yield return $"{g.Key.Column} of {g.Count()} tables  {g.Key.Policy}";
            else foreach (var p in g) yield return $"{p.Table}.{p.Column}  {p.Policy}";
        }
    }

    static int DbDumpInspect(Args a, bool json)
    {
        var m = DumpArchive.ReadManifest(a.Required("archive"));
        if (json) { PrintJson(m); return 0; }
        Console.WriteLine($"Dump of {m.SourceUrl} ({m.Engine}, {m.SourceDatabase}), {m.CreatedUtc:yyyy-MM-dd HH:mm} UTC, {m.ServerVersion}");
        Console.WriteLine("Database: " + string.Join(", ", m.Database.Select(d => $"{d.Key} {d.Value}")));
        Console.WriteLine($"Tables: {m.Tables.Count}, rows: {m.Tables.Sum(t => t.Rows)}; objects before: {m.Before.Count}, extended properties: {m.ExtendedPropertyCount}, after: " +
                          string.Join(", ", m.Objects.GroupBy(o => o.Kind).Select(g => $"{g.Count()} {g.Key}")));
        foreach (var t in m.Tables.Where(t => t.Mode != "full"))
            Console.WriteLine($"  {t.Name}: {t.Mode}, {t.Rows} of {t.SourceRows} rows" + (t.Nulled.Count > 0 ? "; nulled " + string.Join(", ", t.Nulled.Select(n => $"{n.Key} {n.Value}")) : ""));
        foreach (var n in m.Tables.Where(t => t.Mode == "full" && t.Nulled.Count > 0))
            Console.WriteLine($"  {n.Name}: nulled " + string.Join(", ", n.Nulled.Select(x => $"{x.Key} {x.Value}")));
        foreach (var wn in m.Warnings) Console.WriteLine("WARNING: " + wn);
        Console.WriteLine();
        Console.WriteLine(m.Plan);
        return 0;
    }

    /// <summary>cst db-dump-restore --archive dump.zip [--connection cs | CST_DUMP_CONNECTION] [--dry-run]</summary>
    static async Task<int> DbDumpRestoreAsync(Args a, bool json)
    {
        var cs = a.Value("connection") ?? Environment.GetEnvironmentVariable("CST_DUMP_CONNECTION")
                 ?? throw new ArgumentException("--connection \"<connection string>\" or the CST_DUMP_CONNECTION variable is required.");
        DumpRestoreResult r;
        try { r = await new DumpRestorer(cs).RestoreAsync(a.Required("archive"), a.Flag("dry-run"), s => Log.Info(s)); }
        catch (DumpTargetException ex) { return Fail(2, ex.Message, json); }
        int code = r.Errors.Count > 0 ? 4 : 0;
        if (json) { PrintJson(new { ok = code == 0, exitCode = code, result = r }); return code; }
        foreach (var e in r.Errors) Console.WriteLine("ERROR: " + e);
        foreach (var wn in r.Warnings) Console.WriteLine("WARNING: " + wn);
        Console.WriteLine(r.DryRun
            ? $"Dry run: the database is empty and usable; would create {r.Tables} tables, load {r.Rows} rows, create {r.Objects} objects."
            : $"Restored {r.Tables} tables, {r.Rows} rows, {r.Objects} objects, {r.ExtendedProperties} extended properties in {r.Ms / 1000.0:0} s." +
              (code != 0 ? " Some objects failed (above): fix them by hand, or drop the database and restore again." : ""));
        if (!r.DryRun && code == 0)
            Console.WriteLine("Point the Creatio application at this database (ConnectionStrings.config), use an app folder with the same configuration, and flush Redis.");
        return code;
    }
}
