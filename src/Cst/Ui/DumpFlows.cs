using System.Data.Common;
using System.Net.Http;
using Cst.Config;
using Cst.Creatio;
using Cst.Data;
using Cst.Dump;
using Cst.Transfer;
using Spectre.Console;
using Spectre.Console.Rendering;
using static Cst.Ui.L;

namespace Cst.Ui;

/// <summary>
/// Main menu → Database dump: a whole Creatio database (big tables left out, references kept consistent) into an archive,
/// read through CstGate on a stand or directly by connection string; and the restore of a dump into an EMPTY SQL Server
/// database by connection string (docs/db-dump.md).
/// </summary>
public sealed class DumpFlows(EnvPicker envs, UiState state, UiLog log, string baseDir, AppSettings settings)
{
    private const string DumpItem = "dump", RestoreItem = "restore", BackItem = "back";
    private readonly DataFlows _data = new(envs, state, log, baseDir, settings.DbData);
    private DataSettings Db => settings.DbData;

    public async Task RunAsync()
    {
        while (true)
        {
            AnsiConsole.Clear();
            AnsiConsole.Write(new Rule($"[bold]{Markup.Escape(T("Database dump"))}[/]").LeftJustified());
            AnsiConsole.MarkupLine($"[grey]{Markup.Escape(T("A whole Creatio database (MSSql) into an empty one; big tables can be left out, references stay consistent."))}[/]");
            AnsiConsole.WriteLine();
            var col = UiApp.NameColumn(T("Dump a database"), T("Restore a dump"));
            var choice = AnsiConsole.Prompt(Select<string>()
                .Title(T("What do you want to do?"))
                .UseConverter(c => c switch
                {
                    DumpItem => UiApp.MenuLine(T("Dump a database"), T("choose what to leave out, check references, write a dump archive"), col),
                    RestoreItem => UiApp.MenuLine(T("Restore a dump"), T("create the tables and load the rows into an empty database"), col),
                    _ => $"[grey]{Markup.Escape(T("← Back"))}[/]"
                })
                .AddChoices(DumpItem, RestoreItem, BackItem));
            switch (choice)
            {
                case DumpItem: await DumpAsync(); break;
                case RestoreItem: await RestoreAsync(null); break;
                default: return;
            }
        }
    }

    private static void Header(string source, string flow)
    {
        AnsiConsole.Clear();
        AnsiConsole.Write(new Rule(source.Length == 0 ? $"[bold]{Markup.Escape(flow)}[/]" : $"[bold]{Markup.Escape(flow)}[/] [grey]·[/] {Markup.Escape(source)}").LeftJustified());
    }

    private static void Error(string text) => AnsiConsole.MarkupLine($"[red]{Markup.Escape(text)}[/]");

    // ------------------------------------------------------------------ connections

    /// <summary>A saved connection (appsettings "DbConnections"), the CST_* variable, or a typed one (hidden). Null = back.</summary>
    private (string Name, string ConnectionString)? PickConnection(string title, string envVariable)
    {
        const string typed = "\u0000typed", env = "\u0000env", back = "\u0000back";
        var choices = settings.DbConnections.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        var fromEnv = Environment.GetEnvironmentVariable(envVariable);
        if (!string.IsNullOrWhiteSpace(fromEnv)) choices.Add(env);
        choices.Add(typed);
        choices.Add(back);
        var choice = AnsiConsole.Prompt(Select<string>()
            .Title(title)
            .PageSize(12)
            .UseConverter(c => c switch
            {
                typed => $"[grey]{Markup.Escape(T("Enter a connection string… (hidden)"))}[/]",
                env => Markup.Escape(F("{0} (variable {1})", DirectDumpSource.Describe(fromEnv!), envVariable)),
                back => $"[grey]{Markup.Escape(T("← Back"))}[/]",
                _ => Markup.Escape($"{c}  —  {DirectDumpSource.Describe(settings.DbConnections[c])}")
            })
            .AddChoices(choices));
        switch (choice)
        {
            case back: return null;
            case env: return (DirectDumpSource.Describe(fromEnv!), fromEnv!);
            case typed:
                AnsiConsole.MarkupLine($"[grey]{Markup.Escape(T("Saved connections go to appsettings.json, section \"DbConnections\": { \"name\": \"connection string\" }."))}[/]");
                var cs = UiInput.ReadSecret(Markup.Escape(T("Connection string:")) + " ");
                return string.IsNullOrWhiteSpace(cs) ? null : (DirectDumpSource.Describe(cs), cs.Trim());
            default: return (choice, settings.DbConnections[choice]);
        }
    }

    // ------------------------------------------------------------------ dump

    private sealed class DumpSession(string name, string header, Func<IDumpSource> make)
    {
        public string Name { get; } = name;
        public string Header { get; } = header;
        public Func<IDumpSource> Make { get; } = make;
        public DumpOverview Overview { get; set; } = null!;
        public DumpPlan Plan { get; set; } = new();
        public List<DumpPreviewTable>? Preview { get; set; }
    }

    private async Task<DumpSession?> PickSourceAsync()
    {
        const string stand = "stand", direct = "direct";
        var col = UiApp.NameColumn(T("A stand, through CstGate"), T("Direct connection"));
        var how = AnsiConsole.Prompt(Select<string>()
            .Title(T("Read the source database how?"))
            .UseConverter(c => c == stand
                ? UiApp.MenuLine(T("A stand, through CstGate"), T("only HTTP to Creatio; CstGate is installed when you agree"), col)
                : UiApp.MenuLine(T("Direct connection"), T("a connection string to the source SQL Server: faster, one consistent snapshot"), col))
            .AddChoices(stand, direct));
        if (how == stand)
        {
            var s = await envs.PickAsync(StandPurpose.Source, T("Dump the database of which stand?"));
            if (s == null) return null;
            Header(s.Header, T("Dump a database"));
            if (!await _data.EnsureGateAsync(s)) return null;
            return new DumpSession(s.Name, s.Header, () => new GateDumpSource(s.Client));
        }
        var c = PickConnection(T("Dump which database?"), "CST_DUMP_SOURCE_CONNECTION");
        if (c == null) return null;
        var (name, cs) = c.Value;
        return new DumpSession(Safe(name), name + " · " + T("direct"), () => new DirectDumpSource(cs));
    }

    private static string Safe(string name) => string.Concat(name.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_'));

    private async Task DumpAsync()
    {
        var session = await PickSourceAsync();
        if (session == null) return;
        Header(session.Header, T("Dump a database"));

        const string select = "select", load = "load";
        var col = UiApp.NameColumn(T("Select"), T("Load a plan"));
        var how = AnsiConsole.Prompt(Select<string>()
            .Title(T("What to leave out?"))
            .UseConverter(c => c == select
                ? UiApp.MenuLine(T("Select"), T("all tables are dumped; unmark the ones that are too big"), col)
                : UiApp.MenuLine(T("Load a plan"), T("take a saved dump plan"), col))
            .AddChoices(select, load));
        if (how == load)
        {
            var path = _data.PickFile(T("Which dump plan?"), state.RecentDumpPlans, "dump-plans", "*.txt");
            if (path == null) return;
            try { session.Plan = DumpPlan.Parse(await Io.ReadAllTextAsync(path)); }
            catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
            {
                Error(T("Cannot read the plan:") + " " + ex.Message);
                UiInput.Pause();
                return;
            }
            UiState.Remember(state.RecentDumpPlans, path);
        }

        try
        {
            using var source = session.Make();
            session.Overview = (await _data.WithStatusAsync(T("Reading the tables, their sizes and references..."), p => DumpCatalog.LoadOverviewAsync(source, p)))!;
        }
        catch (Exception ex) when (IsSourceError(ex))
        {
            ShowError(ex);
            UiInput.Pause();
            return;
        }
        var unknown = session.Plan.Exclude.Where(e => !session.Overview.Tables.Any(t => t.Name.Equals(e.Table, StringComparison.OrdinalIgnoreCase))).Select(e => e.Table).ToList();
        if (unknown.Count > 0)
        {
            AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(F("Not in this database, removed from the plan: {0}", string.Join(", ", unknown)))}[/]");
            session.Plan.Exclude.RemoveAll(e => unknown.Contains(e.Table));
            UiInput.Pause();
        }
        if (how == select && !await ChooseTablesAsync(session)) return;
        await SummaryAsync(session);
    }

    private static bool IsSourceError(Exception ex) =>
        ex is TransferException or CreatioException or GateException or GateMissingException or DbException or InvalidOperationException or ArgumentException or IOException
            or HttpRequestException or TaskCanceledException or UnauthorizedAccessException or System.Text.Json.JsonException;

    private static void ShowError(Exception ex)
    {
        if (ex is TransferException t) foreach (var e in t.Errors) Error(e);
        else if (IsSourceError(ex)) Error(ex.Message);
        else UiApp.ShowUnexpected(ex, "UI: Dump");
    }

    private async Task<bool> ChooseTablesAsync(DumpSession session)
    {
        var tables = new DumpTableSource(session.Overview, session.Plan, Db);
        var result = await new SelectionBrowser(session.Header, [tables]).RunAsync();
        session.Preview = null;
        return result != BrowserResult.Back;
    }

    private const string SDump = "dump", SPreview = "preview", SMode = "mode", SRefs = "refs", STables = "tables", SSave = "save", SMenu = "menu";

    private async Task SummaryAsync(DumpSession session)
    {
        while (true)
        {
            Header(session.Header, T("Dump a database"));
            var o = session.Overview;
            long total = o.Tables.Sum(t => t.Bytes);
            long full = o.Tables.Where(t => session.Plan.ModeOf(t.Name).Kind == DumpModeKind.Full).Sum(t => t.Bytes);
            AnsiConsole.Write(new Panel(Markup.Escape(session.Plan.ToText().TrimEnd())).Header(Markup.Escape(T("Dump plan"))).Border(BoxBorder.Rounded));
            AnsiConsole.MarkupLine(Markup.Escape(F("{0} tables, {1}; dumped in full: {2} tables, ~{3} (+ the needed rows of the others).",
                o.Tables.Count, TableReport.FormatBytes(total), o.Tables.Count - session.Plan.Exclude.Count, TableReport.FormatBytes(full))));
            var config = session.Plan.Exclude.Where(e => DumpCatalog.Category(e.Table) == "config").Select(e => e.Table).ToList();
            if (config.Count > 0)
                AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(F("Configuration tables left out: {0}. Creatio may not start on the restored database.", string.Join(", ", config)))}[/]");

            var col = UiApp.NameColumn(T("Dump archive"), T("Preview"), T("Table mode"), T("References"), T("Tables"), T("Save plan"));
            var choice = AnsiConsole.Prompt(Select<string>()
                .Title(T("Next step:"))
                .PageSize(12)
                .UseConverter(c => c switch
                {
                    SDump => UiApp.MenuLine(T("Dump archive"), T("read the structure and rows, write the dump"), col),
                    SPreview => UiApp.MenuLine(T("Preview"), T("what stays in the left-out tables and who references them"), col),
                    SMode => UiApp.MenuLine(T("Table mode"), T("full, needed rows, no rows (NULL), top N, WHERE"), col),
                    SRefs => UiApp.MenuLine(T("References"), T("pull or NULL for one reference into a left-out table"), col),
                    STables => UiApp.MenuLine(T("Tables"), T("back to the table list"), col),
                    SSave => UiApp.MenuLine(T("Save plan"), T("keep the plan as a text file (CLI: db-dump --plan)"), col),
                    _ => $"[grey]{Markup.Escape(T("Main menu"))}[/]"
                })
                .AddChoices(SDump, SPreview, SMode, SRefs, STables, SSave, SMenu));
            switch (choice)
            {
                case SDump:
                    var archive = await RunDumpAsync(session);
                    if (archive != null && AfterDump()) { await RestoreAsync(archive); return; }
                    break;
                case SPreview:
                    if (await LoadPreviewAsync(session)) { ShowPreview(session.Preview!); UiInput.Pause(); }
                    break;
                case SMode: EditMode(session); break;
                case SRefs: await EditRefsAsync(session); break;
                case STables: await ChooseTablesAsync(session); break;
                case SSave: SavePlan(session); break;
                default: return;
            }
        }
    }

    private async Task<bool> LoadPreviewAsync(DumpSession session)
    {
        if (session.Preview != null) return true;
        try
        {
            using var source = session.Make();
            var exporter = new DumpExporter(source, Db);
            await _data.WithStatusAsync(T("Computing the rows the left-out tables keep..."), p => exporter.ExportAsync(session.Plan, null, true, p));
            session.Preview = exporter.Preview;
            return true;
        }
        catch (Exception ex) when (IsSourceError(ex))
        {
            ShowError(ex);
            UiInput.Pause();
            return false;
        }
    }

    private static void ShowPreview(List<DumpPreviewTable> preview)
    {
        if (preview.Count == 0) { AnsiConsole.MarkupLine(Markup.Escape(T("Every table is dumped in full."))); return; }
        var t = new Table().Border(TableBorder.Rounded)
            .AddColumn(Markup.Escape(T("Table"))).AddColumn(new TableColumn(Markup.Escape(T("Size"))).RightAligned())
            .AddColumn(new TableColumn(Markup.Escape(T("Rows"))).RightAligned()).AddColumn(Markup.Escape(T("Mode")))
            .AddColumn(new TableColumn(Markup.Escape(T("Keeps"))).RightAligned()).AddColumn(Markup.Escape(T("Referenced by")));
        foreach (var p in preview)
        {
            var refs = Cli.GroupIncoming(p.Incoming).ToList();
            var shown = string.Join("\n", refs.Take(6)) + (refs.Count > 6 ? "\n" + F("… {0} more", refs.Count - 6) : "");
            var keeps = p.CompanionOf != null ? F("rows of {0}", p.CompanionOf) : p.KeptIds + (p.KeepsAlmostAll ? " " + T("(~all)") : "");
            t.AddRow(Markup.Escape(p.Name), TableReport.FormatBytes(p.SourceBytes), p.SourceRows.ToString(), Markup.Escape(p.Mode), Markup.Escape(keeps), Markup.Escape(shown));
        }
        AnsiConsole.Write(t);
        AnsiConsole.MarkupLine($"[grey]{Markup.Escape(T("Keeps = distinct Ids the dump references (pull) plus the rows of the mode; references to rows missing on the source count too."))}[/]");
    }

    private void EditMode(DumpSession session)
    {
        var names = session.Overview.Tables.Select(t => t.Name).ToList();
        const string back = "\u0000back";
        var table = AnsiConsole.Prompt(Select<string>()
            .Title(T("Which table?"))
            .PageSize(15)
            .EnableSearch()
            .SearchPlaceholderText(T("(Type to search)"))
            .UseConverter(c => c == back ? $"[grey]{Markup.Escape(T("← Back"))}[/]"
                : Markup.Escape($"{c}  —  {TableReport.FormatBytes(session.Overview.Tables.First(x => x.Name == c).Bytes)} · {DumpTableSource.Describe(session.Plan.ModeOf(c))}"))
            .AddChoices(names.Append(back)));
        if (table == back) return;
        var kinds = new[] { DumpModeKind.Full, DumpModeKind.Needed, DumpModeKind.Null, DumpModeKind.Top, DumpModeKind.Where };
        var kind = AnsiConsole.Prompt(Select<DumpModeKind>()
            .Title(F("Mode of {0}:", table))
            .UseConverter(k => Markup.Escape(k switch
            {
                DumpModeKind.Full => T("full — every row"),
                DumpModeKind.Needed => T("needed — only the rows the dump references"),
                DumpModeKind.Null => T("null — no rows; references to it become NULL"),
                DumpModeKind.Top => T("top N — the first N rows by a column, plus the needed ones"),
                _ => T("where — rows matching an SQL condition, plus the needed ones")
            }))
            .AddChoices(kinds));
        try
        {
            var mode = kind switch
            {
                DumpModeKind.Top => DumpMode.Parse("top " + AnsiConsole.Prompt(L.Text(Markup.Escape(T("How many rows, and by which column? (e.g. 500 by CreatedOn desc)")))
                    .DefaultValue($"{Db.DefaultTop} by {Db.DefaultTopOrder}"))),
                DumpModeKind.Where => DumpMode.Parse("where " + AnsiConsole.Prompt(L.Text(Markup.Escape(T("SQL condition (e.g. CreatedOn > '2026-01-01'):"))))),
                _ => new DumpMode(kind)
            };
            DumpTableSource.SetMode(session.Plan, table, mode);
            session.Preview = null;
        }
        catch (FormatException ex) { Error(ex.Message); UiInput.Pause(); }
    }

    private async Task EditRefsAsync(DumpSession session)
    {
        if (session.Plan.Exclude.Count == 0)
        {
            AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(T("Every table is dumped in full: there are no references into left-out tables."))}[/]");
            UiInput.Pause();
            return;
        }
        if (!await LoadPreviewAsync(session)) return;
        // Table.Column → referenced table, for references into left-out tables (a view appears only when the plan pulls it).
        var refs = session.Preview!.Where(p => p.CompanionOf == null)
            .SelectMany(p => p.Incoming.Select(i => (Key: i.Substring(0, i.LastIndexOf(' ')), Ref: p.Name)))
            .GroupBy(x => x.Key).Select(g => g.First()).OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase).ToList();
        const string typed = "\u0000typed", back = "\u0000back";
        string Line(string key, string refTable)
        {
            var parts = key.Split('.');
            var p = session.Plan.PolicyFor(parts[0], parts[1]);
            return $"{key} → {refTable}   {p ?? session.Plan.ModeOf(refTable).DefaultRefPolicy}{(p != null ? "" : " " + T("(default)"))}";
        }
        var choice = AnsiConsole.Prompt(Select<string>()
            .Title(T("Which reference? (default: null for a table in null mode, otherwise pull)"))
            .PageSize(15)
            .EnableSearch()
            .SearchPlaceholderText(T("(Type to search)"))
            .UseConverter(c => c switch
            {
                typed => $"[grey]{Markup.Escape(T("Type Table.Column…"))}[/]",
                back => $"[grey]{Markup.Escape(T("← Back"))}[/]",
                _ => Markup.Escape(UiApp.Fit(Line(c, refs.First(r => r.Key == c).Ref), 6))
            })
            .AddChoices(refs.Select(r => r.Key).Append(typed).Append(back)));
        if (choice == back) return;
        if (choice == typed)
            choice = AnsiConsole.Prompt(L.Text(Markup.Escape(T("Table.Column (Table may be *):"))).Validate(s =>
                s.Trim().Split('.') is [var tt, var cc] && (tt == "*" || SqlDialect.IsSafeName(tt)) && SqlDialect.IsSafeName(cc)
                    ? ValidationResult.Success() : ValidationResult.Error(Markup.Escape(T("Expected Table.Column."))))).Trim();
        var parts = choice.Split('.');
        const string def = "default";
        var policy = AnsiConsole.Prompt(Select<string>()
            .Title(F("Policy for {0}:", choice))
            .UseConverter(p => Markup.Escape(p switch
            {
                RefPolicy.Pull => T("pull — take the referenced rows into the dump; for a view: run it and take what it shows"),
                RefPolicy.Null => T("null — write NULL where the row is not in the dump (not for NOT NULL columns)"),
                _ => T("default")
            }))
            .AddChoices(RefPolicy.Pull, RefPolicy.Null, def));
        session.Plan.Refs.RemoveAll(r => r.Table.Equals(parts[0], StringComparison.OrdinalIgnoreCase) && DataPlan.SameColumn(r.Column, parts[1]));
        if (policy != def) session.Plan.Refs.Add((parts[0], parts[1], policy));
        session.Preview = null;
    }

    private void SavePlan(DumpSession session)
    {
        var def = Path.Combine(baseDir, "dump-plans", $"{session.Name}_{DateTime.Now:yyyyMMdd_HHmm}.txt");
        var path = AnsiConsole.Prompt(L.Text(Markup.Escape(T("Plan file:"))).DefaultValue(def).ShowDefaultValue(true)).Trim().Trim('"');
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path, session.Plan.ToText());
            UiState.Remember(state.RecentDumpPlans, Path.GetFullPath(path));
            AnsiConsole.MarkupLine($"[green]{Markup.Escape(F("Saved: {0}", Path.GetFullPath(path)))}[/]");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Error(ex.Message);
        }
        UiInput.Pause();
    }

    private async Task<string?> RunDumpAsync(DumpSession session)
    {
        var def = Path.Combine(baseDir, "dumps", $"{session.Name}_{DateTime.Now:yyyyMMdd_HHmm}.zip");
        var path = AnsiConsole.Prompt(L.Text(Markup.Escape(T("Dump file:"))).DefaultValue(def).ShowDefaultValue(true)).Trim().Trim('"');
        if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) path += ".zip";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var source = session.Make();
            var exporter = new DumpExporter(source, Db);
            var m = await RunWithProgressAsync(exporter, session.Plan, path);
            session.Preview = exporter.Preview;
            UiState.Remember(state.RecentDumps, Path.GetFullPath(path));
            ShowManifest(m);
            AnsiConsole.MarkupLine($"[green]{Markup.Escape(F("Dump: {0} ({1}, {2:0} s)", Path.GetFullPath(path), TableReport.FormatBytes(new FileInfo(path).Length), sw.Elapsed.TotalSeconds))}[/]");
            return Path.GetFullPath(path);
        }
        catch (Exception ex) // any error: back to the dump menu, the plan is kept
        {
            ShowError(ex);
        }
        UiInput.Pause();
        return null;
    }

    /// <summary>
    /// The dump with a progress bar: before the rows (structure, references) the bar is indeterminate and shows the step;
    /// while rows are written it shows the share done, the time spent and the time left (Spectre estimates it from the speed).
    /// </summary>
    private async Task<DumpManifest> RunWithProgressAsync(DumpExporter exporter, DumpPlan plan, string path)
    {
        DumpManifest? result = null;
        log.Quiet = true;
        try
        {
            await AnsiConsole.Progress()
                .AutoClear(false)
                .HideCompleted(false)
                .Columns(new FixedDescriptionColumn(Math.Max(20, UiInput.Width - 75)), new ProgressBarColumn(), new PercentageColumn(),
                    new ElapsedTimeColumn(), new RemainingTimeColumn(), new SpinnerColumn())
                .StartAsync(async ctx =>
                {
                    var task = ctx.AddTask(Markup.Escape(T("Dumping...")), maxValue: 100);
                    task.IsIndeterminate = true;
                    string Line(string text) => Markup.Escape(text);
                    exporter.DataProgress = p =>
                    {
                        if (task.IsIndeterminate) { task.IsIndeterminate = false; task.MaxValue = Math.Max(1, p.Total); }
                        task.Value = Math.Min(p.Done, task.MaxValue);
                        task.Description = Line($"[{p.TableIndex}/{p.TableCount}] {p.Table}: {p.Rows}");
                    };
                    result = await exporter.ExportAsync(plan, path, false, line => { if (task.IsIndeterminate) task.Description = Line(line); });
                    task.Value = task.MaxValue;
                    task.Description = Line(T("Dump written."));
                });
        }
        finally { log.Quiet = false; }
        return result!;
    }

    /// <summary>The task description in a column of fixed width, so the bar does not jump with the table name.</summary>
    private sealed class FixedDescriptionColumn(int width) : ProgressColumn
    {
        protected override bool NoWrap => true;
        public override int? GetColumnWidth(RenderOptions options) => width;
        public override IRenderable Render(RenderOptions options, ProgressTask task, TimeSpan deltaTime) =>
            new Markup(task.Description).Overflow(Overflow.Ellipsis);
    }

    private static void ShowManifest(DumpManifest m)
    {
        AnsiConsole.MarkupLine(Markup.Escape(F("{0} tables, {1} rows; {2} objects; {3} extended properties.",
            m.Tables.Count, m.Tables.Sum(t => t.Rows), m.Before.Count + m.Objects.Count, m.ExtendedPropertyCount)));
        var partial = m.Tables.Where(t => t.Mode != "full" || t.Nulled.Count > 0).ToList();
        if (partial.Count > 0)
        {
            var t = new Table().Border(TableBorder.Rounded)
                .AddColumn(Markup.Escape(T("Table"))).AddColumn(Markup.Escape(T("Mode")))
                .AddColumn(new TableColumn(Markup.Escape(T("Rows"))).RightAligned()).AddColumn(new TableColumn(Markup.Escape(T("Of"))).RightAligned())
                .AddColumn(Markup.Escape(T("Set to NULL")));
            foreach (var x in partial)
                t.AddRow(Markup.Escape(x.Name), Markup.Escape(x.Mode), x.Rows.ToString(), x.SourceRows.ToString(),
                    Markup.Escape(string.Join(", ", x.Nulled.Select(n => $"{n.Key}: {n.Value}"))));
            AnsiConsole.Write(t);
        }
        foreach (var w in m.Warnings) AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(T("Warning:"))}[/] {Markup.Escape(w)}");
    }

    private static bool AfterDump()
    {
        const string restore = "restore", back = "back";
        return AnsiConsole.Prompt(Select<string>()
            .Title(T("What next?"))
            .UseConverter(c => c == restore ? Markup.Escape(T("Restore it into an empty database now")) : Markup.Escape(T("Back to the plan")))
            .AddChoices(back, restore)) == restore;
    }

    // ------------------------------------------------------------------ restore

    private async Task RestoreAsync(string? archive)
    {
        Header("", T("Restore a dump"));
        archive ??= _data.PickFile(T("Which dump?"), state.RecentDumps, "dumps", "*.zip");
        if (archive == null) return;
        DumpManifest m;
        try { m = DumpArchive.ReadManifest(archive); }
        catch (Exception ex) when (ex is FormatException or IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            Error(T("Not a database dump:") + " " + ex.Message);
            UiInput.Pause();
            return;
        }
        UiState.Remember(state.RecentDumps, archive);
        AnsiConsole.MarkupLine(Markup.Escape(F("Dump of {0} ({1}), {2:yyyy-MM-dd HH:mm} UTC.", m.SourceUrl, m.SourceDatabase, m.CreatedUtc)));
        ShowManifest(m);

        var c = PickConnection(T("Restore into which database? It must exist and be empty."), "CST_DUMP_CONNECTION");
        if (c == null) return;
        var (name, cs) = c.Value;
        Header(name, T("Restore a dump"));
        var restorer = new DumpRestorer(cs);
        DumpRestoreResult? dry;
        try { dry = await _data.WithStatusAsync(T("Checking the target database..."), p => restorer.RestoreAsync(archive, true, p)); }
        catch (Exception ex) when (ex is DumpTargetException or DbException or ArgumentException or InvalidOperationException or FormatException)
        {
            Error(ex.Message);
            UiInput.Pause();
            return;
        }
        foreach (var w in dry!.Warnings) AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(T("Warning:"))}[/] {Markup.Escape(w)}");
        AnsiConsole.MarkupLine(Markup.Escape(F("The database is empty. Would create {0} tables, load {1} rows, create {2} objects.", dry.Tables, dry.Rows, dry.Objects)));
        if (!UiInput.Confirm(F("Restore the dump into {0}?", name), false)) return;

        DumpRestoreResult? r;
        try { r = await _data.WithStatusAsync(T("Restoring the dump..."), p => restorer.RestoreAsync(archive, false, p)); }
        catch (Exception ex) when (ex is DumpTargetException or DbException or IOException or InvalidOperationException or FormatException)
        {
            Error(T("The restore stopped:") + " " + ex.Message);
            AnsiConsole.MarkupLine(Markup.Escape(T("Drop and recreate the database, then restore again.")));
            UiInput.Pause();
            return;
        }
        foreach (var e in r!.Errors) Error(e);
        foreach (var w in r.Warnings) AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(T("Warning:"))}[/] {Markup.Escape(w)}");
        AnsiConsole.MarkupLine((r.Errors.Count == 0 ? "[green]" : "[yellow]") + Markup.Escape(F("Restored {0} tables, {1} rows, {2} objects, {3} extended properties in {4:0} s.",
            r.Tables, r.Rows, r.Objects, r.ExtendedProperties, r.Ms / 1000.0)) + "[/]");
        if (r.Errors.Count > 0) AnsiConsole.MarkupLine(Markup.Escape(T("Some objects failed (above): fix them by hand, or drop the database and restore again.")));
        AnsiConsole.MarkupLine($"[grey]{Markup.Escape(T("Point the Creatio application at this database (ConnectionStrings.config), use an app folder with the same configuration, and flush Redis."))}[/]");
        UiInput.Pause();
    }
}
