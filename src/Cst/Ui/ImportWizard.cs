using System.Net.Http;
using Cst.Config;
using Cst.Creatio;
using Cst.Packaging;
using Cst.Transfer;
using Spectre.Console;
using Spectre.Console.Rendering;
using static Cst.Ui.L;

namespace Cst.Ui;

/// <summary>
/// Import wizard: target stand → archive (or a list, exported first) → preview → data binding conflicts →
/// options → dry run (always) → confirm → import with stage progress → result (Restore on failure).
/// </summary>
public sealed class ImportWizard(EnvPicker envs, UiState state, UiLog log, string baseDir)
{
    public async Task RunAsync(StandSession? target = null, string? archive = null)
    {
        target ??= await envs.PickAsync(StandPurpose.Target, T("Import into which stand?"));
        if (target == null) return;
        while (true)
        {
            archive ??= await PickArchiveAsync(target);
            if (archive == null) return;
            var next = await RunForArchiveAsync(target, archive);
            if (next != Next.OtherArchive) return;
            archive = null;
        }
    }

    private enum Next { Done, OtherArchive }

    private void Header(StandSession target, string step)
    {
        AnsiConsole.Clear();
        AnsiConsole.Write(new Rule($"[bold]{Markup.Escape(T("Import"))} · {Markup.Escape(T(step))}[/] [grey]→[/] {Markup.Escape(target.Header)}").LeftJustified());
    }

    // ---------- 2. archive ----------

    private async Task<string?> PickArchiveAsync(StandSession target)
    {
        Header(target, "archive");
        var choice = FilePicker.Pick(T("Which archive (or list) to import?"), state, baseDir, archives: true, lists: true);
        if (choice == null) return null;
        if (choice.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) return await ExportListAsync(target, choice);
        return choice;
    }

    /// <summary>A list file is exported first (asks the source stand), then imported.</summary>
    private async Task<string?> ExportListAsync(StandSession target, string listPath)
    {
        var source = await envs.PickAsync(StandPurpose.Source, F("Export {0} from which stand?", Path.GetFileName(listPath)), exclude: target.Name);
        if (source == null) return null;
        var list = SchemaList.ParseFile(listPath);
        var files = SchemaList.ParseFilesSection(listPath);
        var whole = SchemaList.ParseWholePackagesSection(listPath);
        var archive = Path.Combine(baseDir, "archives", $"{source.Name}-{DateTime.Now:yyyyMMdd-HHmm}.zip");
        if (!await FsmPrompt.AskAndLoadAsync(source, FsmLoader.PackagesOf(list, whole), log)) return null;
        try
        {
            await Progress.RunAsync(log, T("Exporting the list..."), () => new Exporter(source.Client).ExportAsync(list, archive, files, whole));
        }
        catch (TransferException ex)
        {
            foreach (var e in ex.Errors) AnsiConsole.MarkupLine($"[red]{Markup.Escape(e)}[/]");
            UiInput.Pause();
            return null;
        }
        UiState.Remember(state.RecentLists, listPath);
        UiState.Remember(state.RecentArchives, archive);
        AnsiConsole.MarkupLine($"[green]{Markup.Escape(T("Exported:"))}[/] {Markup.Escape(archive)}");
        return archive;
    }

    // ---------- 3..8 ----------

    private async Task<Next> RunForArchiveAsync(StandSession target, string archive)
    {
        // 3. Preview
        Manifest manifest;
        try { (manifest, _) = TransferArchive.Read(archive); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or System.Text.Json.JsonException)
        {
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(F("Cannot read {0}:", archive))}[/] {Markup.Escape(ex.Message)}");
            UiInput.Pause();
            return Next.OtherArchive;
        }
        Header(target, "preview");
        bool blocked = Preview(manifest, target);
        const string go = "go", other = "other", cancel = "cancel";
        var choice = AnsiConsole.Prompt(Select<string>()
            .UseConverter(c => Markup.Escape(c switch { go => T("Continue"), other => T("Choose another archive"), _ => T("Cancel") }))
            .AddChoices(blocked ? [other, cancel] : [go, other, cancel]));
        if (choice == other) return Next.OtherArchive;
        if (choice == cancel) return Next.Done;
        UiState.Remember(state.RecentArchives, archive);

        // 4. Data binding conflicts
        if (manifest.Items.Any(i => i.Kind == ItemKind.Data))
        {
            var resolved = await ResolveBindingsAsync(target, archive, manifest);
            if (resolved == null) return Next.Done;
            archive = resolved;
        }

        // 5. Options
        Header(target, "options");
        static string Option(string name, string note) => $"{Markup.Escape(T(name))} [grey]({Markup.Escape(T(note))})[/]";
        var optNoCompile = Option("No compile", "schemas unchanged since the last successful compile");
        var optRebuild = Option("Rebuild", "full compilation instead of an incremental one");
        var optDesigner = Option("Data designer", "old path for data bindings");
        var chosen = AnsiConsole.Prompt(Multi<string>()
            .Title($"{Markup.Escape(T("Options"))} [grey]({Markup.Escape(T("Space toggles, Enter continues"))})[/]")
            .NotRequired()
            .AddChoices(optNoCompile, optRebuild, optDesigner));
        var defaultWorkDir = Path.Combine(Path.GetDirectoryName(archive)!,
            Path.GetFileNameWithoutExtension(archive) + "_import_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
        var workDir = AnsiConsole.Prompt(L.Text(Markup.Escape(T("Work dir (backups, restore.json, log):"))).DefaultValue(defaultWorkDir)).Trim().Trim('"');
        var allowUpward = false; // set after the user agrees to install pages with upward template references
        var unlock = false; // set after the user agrees to unlock locked target packages for the install
        var allowDeps = false; // set after the user agrees to install without missing package dependencies
        ImportOptions Options(bool dry) => new()
        {
            DryRun = dry, NoCompile = chosen.Contains(optNoCompile), FullRebuild = chosen.Contains(optRebuild),
            DataDesigner = chosen.Contains(optDesigner), WorkDir = workDir, AllowUpwardClientRefs = allowUpward,
            UnlockLockedPackages = unlock, AllowMissingPackageDependencies = allowDeps,
            // Conflicts were resolved above; one left now means the target changed meanwhile: stop safely.
            ResolveBindingConflict = c =>
            {
                Log.Warn($"Data binding {c.Name} in {c.Package} conflicts on the target (UId {c.TargetUId}); import aborted.");
                return new ElementInstaller.ConflictDecision(ElementInstaller.ConflictAction.Abort, null);
            }
        };

        // 6. Dry run (always; once more after the user allows upward client references)
        dryRun:
        Header(target, "dry run");
        var plan = new List<string>();
        void Collect(string line) => plan.Add(line);
        ImportResult dry;
        log.InfoWritten += Collect;
        try { dry = await Progress.RunAsync(log, T("Checking the target (dry run)..."), () => new Importer(target.Client).ImportAsync(archive, Options(true))); }
        catch (LockedPackagesException ex)
        {
            // Locked target packages (installed from repository or locked): the user may unlock them for the install.
            AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(T("These target packages are locked:"))}[/]");
            foreach (var p in ex.Packages) AnsiConsole.MarkupLine($"  [yellow]•[/] {Markup.Escape(p)}");
            AnsiConsole.MarkupLine(Markup.Escape(T("cst can unlock them for the install and lock them again afterwards (also if the import fails).")));
            if (!UiInput.Confirm(T("Unlock them for the install?"), false))
            {
                AnsiConsole.MarkupLine($"[red]{Markup.Escape(T("Nothing was installed."))}[/]");
                UiInput.Pause();
                return Next.Done;
            }
            unlock = true;
            goto dryRun;
        }
        catch (TransferException ex)
        {
            foreach (var e in ex.Errors) AnsiConsole.MarkupLine($"[red]{Markup.Escape(e)}[/]");
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(T("Nothing was installed."))}[/]");
            UiInput.Pause();
            return Next.Done;
        }
        finally { log.InfoWritten -= Collect; }
        if (dry.OnlyUpwardClientRefsMissing)
        {
            // Pages whose template/parent lives only in a package above their target package: a dependency would be a
            // cycle. Creatio loads all client schemas at run time, so such stands work; the user decides.
            AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(T("Pages reference templates that live only in a package above their target package:"))}[/]");
            foreach (var u in dry.UpwardClientRefs) AnsiConsole.MarkupLine($"  [yellow]•[/] {Markup.Escape(u)}");
            AnsiConsole.MarkupLine(Markup.Escape(T("A dependency cannot be added (it would be a cycle). Creatio loads all pages at run time, so they work if the target stand is built this way (for example, a theme package ships Freedom templates); the page designer of the target package may not offer that package's elements.")));
            if (!UiInput.Confirm(T("Install these pages anyway (with a warning)?"), false)) return Next.Done;
            allowUpward = true;
            goto dryRun;
        }
        if (dry.OnlyPackageDependencyGapsMissing)
        {
            // The target packages lack a dependency, but the referenced elements are on the target and both packages
            // compile into Terrasoft.Configuration: the elements work without it. The user decides.
            AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(F("Target packages on {0} do not depend on packages their elements reference:", target.Name))}[/]");
            foreach (var g in dry.PackageDependencyGaps) AnsiConsole.MarkupLine($"  [yellow]•[/] {Markup.Escape(g)}");
            AnsiConsole.MarkupLine(Markup.Escape(T("The referenced elements already exist on the target and both packages compile into Terrasoft.Configuration, so the elements work without the dependency. The designers of the target package will not offer the other package's elements, and a package exported from this stand keeps the gap; adding the dependency is cleaner.")));
            if (!UiInput.Confirm(T("Install without these dependencies (with a warning)?"), false)) return Next.Done;
            allowDeps = true;
            goto dryRun;
        }
        if (dry.MissingDependencies.Count > 0)
        {
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(F("Missing on {0} ({1}); nothing can be installed:", target.Name, dry.MissingDependencies.Count))}[/]");
            foreach (var m in dry.MissingDependencies) AnsiConsole.MarkupLine($"  [red]•[/] {Markup.Escape(m.Replace("**", ""))}");
            if (dry.MissingReportPath != null) AnsiConsole.MarkupLine($"[grey]{Markup.Escape(F("Report: {0}", dry.MissingReportPath))}[/]");
            UiInput.Pause();
            return Next.Done;
        }
        AnsiConsole.Write(new Panel(new Text(string.Join(Environment.NewLine, plan.Where(l => l.StartsWith("  ") || l.StartsWith("Dry run")))))
            .Header(Markup.Escape(T("Plan"))).Expand());
        foreach (var n in dry.Notes) AnsiConsole.MarkupLine($"[grey]{Markup.Escape(T("Note:"))}[/] {Markup.Escape(n)}");
        foreach (var w in dry.Warnings) AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(T("Warning:"))}[/] {Markup.Escape(w)}");

        // 7. Confirm → import
        if (!UiInput.Confirm(F("Install into {0}?", target.Header), false)) return Next.Done;
        Directory.CreateDirectory(workDir);
        UiState.Remember(state.RecentWorkDirs, Path.GetFullPath(workDir));
        log.FilePath = Path.Combine(workDir, "cst-ui.log");
        Header(target, "installing");
        ImportResult? result = null;
        int code;
        string? failure = null;
        try
        {
            result = await Progress.RunStagesAsync(log, F("Importing into {0}", target.Name), () => new Importer(target.Client).ImportAsync(archive, Options(false)));
            code = result.MissingDependencies.Count > 0 ? 3 : result.CompileErrors.Count > 0 ? 5 : 0;
        }
        catch (TransferException ex) { code = 2; failure = string.Join(Environment.NewLine, ex.Errors); }
        catch (InstallException ex) { code = 4; failure = ex.Message; }
        catch (Exception ex) when (ex is CreatioException or IOException or HttpRequestException or TaskCanceledException) { code = 4; failure = ex.Message; }
        finally { log.FilePath = null; }

        // 8. Result
        await ResultAsync(target, workDir, code, result, failure);
        return Next.Done;
    }

    /// <summary>Shows the archive content; returns true when the import cannot go on (files without a target Path).</summary>
    private static bool Preview(Manifest m, StandSession target)
    {
        AnsiConsole.MarkupLine($"[grey]{Markup.Escape(F("From {0}, created {1:yyyy-MM-dd HH:mm}", m.SourceUrl, m.CreatedUtc.ToLocalTime()))}[/]");
        var t = new Table().Border(TableBorder.Rounded).AddColumn(Markup.Escape(T("What"))).AddColumn(Markup.Escape(T("Details")));
        foreach (var w in m.WholePackages)
            t.AddRow($"[bold]{Markup.Escape(T("whole package"))}[/]", Markup.Escape(F("{0} {1} — zip installer, installed first (schemas: {2})", w.Name, w.Version, w.Schemas.Count)));
        foreach (var p in m.Packages)
            t.AddRow(Markup.Escape(T("package")), Markup.Escape(p.Source == p.Target ? p.Source : $"{p.Source} → {p.Target}"));
        foreach (var g in m.Items.GroupBy(i => ElementFolders.Of(i.Kind, i.Manager)).OrderBy(g => g.Key))
            t.AddRow(Markup.Escape(T(ElementFolders.Title(g.Key))), Markup.Escape(UiApp.Fit(string.Join(", ", g.Select(i => i.Name)), 30)));
        if (m.Files.Count > 0)
            t.AddRow(Markup.Escape(T("files")), Markup.Escape(F("files: {0}, {1} KB", m.Files.Count, m.Files.Sum(f => f.Size) / 1024)));
        if (m.External.Count > 0)
            t.AddRow(Markup.Escape(T("required on target")), Markup.Escape(F("elements not in the archive: {0}", m.External.Count)));
        AnsiConsole.Write(t);
        foreach (var w in m.Warnings) AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(T("Warning:"))}[/] {Markup.Escape(w)}");
        if (m.Files.Count > 0 && !target.HasPath)
        {
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(F("The archive carries files, but {0} has no \"Path\" (Creatio folder) in appsettings.json: it cannot be imported there.", target.Name))}[/]");
            return true;
        }
        return false;
    }

    // ---------- 4. data binding conflicts ----------

    /// <summary>Returns the archive to import (the original or a resolved copy), or null when the user aborts.</summary>
    private async Task<string?> ResolveBindingsAsync(StandSession target, string archive, Manifest manifest)
    {
        Header(target, "data bindings");
        List<BindingCheckRow> rows = [];
        await Progress.RunAsync(log, T("Comparing data bindings with the target packages..."), async () => rows = await BindingCheck.CheckAsync(target.Client, manifest));
        var t = new Table().Border(TableBorder.Rounded).AddColumn(Markup.Escape(T("Binding"))).AddColumn(Markup.Escape(T("Target package"))).AddColumn(Markup.Escape(T("State")));
        foreach (var r in rows)
            t.AddRow(Markup.Escape(r.Item.Name), Markup.Escape(r.Item.TargetPackage), r.State switch
            {
                BindingState.New => $"[green]{Markup.Escape(T("new"))}[/]",
                BindingState.Same => Markup.Escape(T("update (same UId)")),
                BindingState.Conflict => $"[yellow]{Markup.Escape(T("CONFLICT: same name, another UId"))}[/]",
                _ => $"[grey]{Markup.Escape(F("unknown: {0}", r.Error ?? ""))}[/]"
            });
        AnsiConsole.Write(t);
        var conflicts = rows.Where(r => r.State == BindingState.Conflict).ToList();
        if (conflicts.Count == 0) return archive;

        const string useUid = "uid", rename = "rename", skip = "skip", abort = "abort";
        var fixes = new List<BindingFix>();
        foreach (var c in conflicts)
        {
            var name = c.Item.Name;
            var answer = AnsiConsole.Prompt(Select<string>()
                .Title($"[yellow]{Markup.Escape(name)}[/] {Markup.Escape(F("already exists in {0} under another UId. What to do?", c.Item.TargetPackage))}")
                .UseConverter(a => a switch
                {
                    useUid => $"{Markup.Escape(T("Use target UId"))} [grey]({Markup.Escape(T("update the target's binding in place"))})[/]",
                    rename => $"{Markup.Escape(T("Rename"))} [grey]({Markup.Escape(F("save as {0}", BindingFix.DefaultRename(name)))})[/]",
                    skip => $"{Markup.Escape(T("Skip"))} [grey]({Markup.Escape(T("leave the target's binding as it is"))})[/]",
                    _ => $"[red]{Markup.Escape(T("Abort import"))}[/]"
                })
                .AddChoices(useUid, rename, skip, abort));
            if (answer == abort) return null;
            fixes.Add(answer switch
            {
                useUid => new BindingFix { Package = c.Item.SourcePackage, Name = name, Action = BindingFixAction.UseTargetUId, TargetUId = c.TargetUId },
                rename => new BindingFix { Package = c.Item.SourcePackage, Name = name, Action = BindingFixAction.Rename, NewName = BindingFix.DefaultRename(name) },
                _ => new BindingFix { Package = c.Item.SourcePackage, Name = name, Action = BindingFixAction.Skip }
            });
        }
        var resolved = Path.Combine(Path.GetDirectoryName(archive)!, Path.GetFileNameWithoutExtension(archive) + "-resolved.zip");
        BindingCheck.WriteResolvedArchive(archive, resolved, fixes);
        AnsiConsole.MarkupLine($"[green]{Markup.Escape(T("Conflicts resolved into"))}[/] {Markup.Escape(resolved)}");
        return resolved;
    }

    // ---------- 8. result ----------

    private async Task ResultAsync(StandSession target, string workDir, int code, ImportResult? r, string? failure)
    {
        Header(target, "result");
        var (text, color) = code switch
        {
            0 => (T("Imported successfully."), "green"),
            2 => (T("Stopped by a check; nothing was installed."), "red"),
            3 => (T("Missing dependencies; nothing was installed."), "red"),
            4 => (T("The installation failed part-way. Backups are in the work dir; Restore rolls the stand back."), "red"),
            _ => (T("Imported, but the imported schemas do not compile."), "red")
        };
        AnsiConsole.MarkupLine($"[bold {color}]{Markup.Escape(text)}[/]");
        if (failure != null) AnsiConsole.MarkupLine($"[red]{Markup.Escape(failure)}[/]");
        if (r != null)
        {
            if (r.Installed.Count > 0) AnsiConsole.MarkupLine(Markup.Escape(F("Installed into: {0}", string.Join(", ", r.Installed))));
            foreach (var n in r.Notes) AnsiConsole.MarkupLine($"[grey]{Markup.Escape(T("Note:"))}[/] {Markup.Escape(n)}");
            foreach (var w in r.Warnings) AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(T("Warning:"))}[/] {Markup.Escape(w)}");
            foreach (var e in r.CompileErrors.Take(20)) AnsiConsole.MarkupLine($"  [red]{Markup.Escape(e)}[/]");
            if (r.CompileErrors.Count > 20) AnsiConsole.MarkupLine($"  [red]{Markup.Escape(F("... {0} more", r.CompileErrors.Count - 20))}[/]");
            if (r.StoppedAfterCompile) AnsiConsole.MarkupLine($"[red]{Markup.Escape(T("SQL AfterPackage/AfterSchemaData scripts and data bindings were NOT installed."))}[/]");
        }
        AnsiConsole.MarkupLine($"[grey]{Markup.Escape(F("Work dir: {0}", workDir))}[/]");
        await AfterRunAsync(target, workDir, offerRestore: code is 4 or 5 && File.Exists(Restorer.InfoPath(workDir)));
    }

    private async Task AfterRunAsync(StandSession target, string workDir, bool offerRestore)
    {
        const string restore = "restore", showLog = "log", done = "done";
        while (true)
        {
            var choices = new List<string>();
            if (offerRestore) choices.Add(restore);
            choices.Add(showLog);
            choices.Add(done);
            var c = AnsiConsole.Prompt(Select<string>()
                .UseConverter(x => x switch
                {
                    restore => $"[yellow]{Markup.Escape(T("Restore"))}[/] [grey]({Markup.Escape(T("roll the stand back from this work dir"))})[/]",
                    showLog => Markup.Escape(T("Show the log")),
                    _ => Markup.Escape(T("Done"))
                })
                .AddChoices(choices));
            if (c == done) return;
            if (c == showLog)
            {
                foreach (var (level, line) in log.Tail(40))
                    AnsiConsole.MarkupLine(level switch
                    {
                        LogLevel.Warn => $"[yellow]{Markup.Escape(line)}[/]",
                        LogLevel.Error => $"[red]{Markup.Escape(line)}[/]",
                        LogLevel.Stage => $"[aqua]── {Markup.Escape(T(line))}[/]",
                        _ => $"[grey]{Markup.Escape(line)}[/]"
                    });
                continue;
            }
            await new RestoreFlow(log).RunAsync(target, workDir);
            return;
        }
    }
}

/// <summary>Restore from an import's work dir (main menu Restore, and after a failed import).</summary>
public sealed class RestoreFlow(UiLog log)
{
    public async Task RunAsync(StandSession target, string workDir)
    {
        AnsiConsole.MarkupLine($"{Markup.Escape(T("Restore"))} [bold]{Markup.Escape(target.Header)}[/] {Markup.Escape(T("from"))} [bold]{Markup.Escape(workDir)}[/].");
        AnsiConsole.MarkupLine($"[grey]{Markup.Escape(T("Executed SQL scripts are not undone; elements, rows and packages the import created are listed, not removed."))}[/]");
        var noCompile = UiInput.Confirm(T("Skip the compilation afterwards?"), false);
        if (!UiInput.Confirm(T("Start the restore?"), false)) return;
        RestoreResult r;
        try { r = await Progress.RunStagesAsync(log, F("Restoring {0}", target.Name), () => new Restorer(target.Client).RestoreAsync(workDir, noCompile)); }
        catch (Exception ex) when (ex is ArgumentException or CreatioException or IOException or HttpRequestException or TaskCanceledException or TransferException)
        {
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(T("Restore failed:"))}[/] {Markup.Escape(ex.Message)}");
            UiInput.Pause();
            return;
        }
        AnsiConsole.MarkupLine(r.CompileErrors.Count == 0 ? $"[bold green]{Markup.Escape(T("Restored."))}[/]" : $"[bold red]{Markup.Escape(T("Restored, but the configuration does not compile."))}[/]");
        if (r.Restored.Count > 0) AnsiConsole.MarkupLine(Markup.Escape(F("Restored: {0}", string.Join(", ", r.Restored))));
        if (r.NotRemoved.Count > 0)
        {
            AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(T("Created by the import and NOT removed (delete manually if needed):"))}[/]");
            foreach (var n in r.NotRemoved) AnsiConsole.MarkupLine($"  • {Markup.Escape(n)}");
        }
        foreach (var w in r.Warnings) AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(T("Warning:"))}[/] {Markup.Escape(w)}");
        foreach (var e in r.CompileErrors.Take(20)) AnsiConsole.MarkupLine($"  [red]{Markup.Escape(e)}[/]");
        UiInput.Pause();
    }
}

/// <summary>Progress views over cst's log: a spinner with the latest line, or the list of stages with their times.</summary>
public static class Progress
{
    public static async Task<T> RunAsync<T>(UiLog log, string title, Func<Task<T>> work)
    {
        T result = default!;
        await AnsiConsole.Status().StartAsync(Markup.Escape(title), async ctx =>
        {
            void OnInfo(string line) => ctx.Status(Markup.Escape(UiApp.Fit(line, 6)));
            log.InfoWritten += OnInfo;
            var quiet = log.Quiet;
            log.Quiet = true;
            try { result = await work(); }
            finally { log.InfoWritten -= OnInfo; log.Quiet = quiet; }
        });
        return result;
    }

    public static Task RunAsync(UiLog log, string title, Func<Task> work) =>
        RunAsync<bool>(log, title, async () => { await work(); return true; });

    /// <summary>Long operations (import, restore): every stage reached with its duration, the current one ticking.</summary>
    public static async Task<T> RunStagesAsync<T>(UiLog log, string title, Func<Task<T>> work)
    {
        var started = DateTime.Now;
        var stages = new List<(string Name, DateTime Start)>();
        string last = "";
        void OnStage(string s) { lock (stages) stages.Add((s, DateTime.Now)); }
        void OnInfo(string line) => last = line;
        IRenderable Render()
        {
            var rows = new List<IRenderable> { new Markup($"[bold]{Markup.Escape(title)}[/]  [grey]{Elapsed(DateTime.Now - started)}[/]") };
            List<(string Name, DateTime Start)> copy;
            lock (stages) copy = stages.ToList();
            for (int i = 0; i < copy.Count; i++)
            {
                bool current = i == copy.Count - 1;
                var end = current ? DateTime.Now : copy[i + 1].Start;
                rows.Add(new Markup(current
                    ? $"  [aqua]▶ {Markup.Escape(L.T(copy[i].Name))}[/]  [grey]{Elapsed(end - copy[i].Start)}[/]"
                    : $"  [green]✓[/] {Markup.Escape(L.T(copy[i].Name))}  [grey]{Elapsed(end - copy[i].Start)}[/]"));
            }
            rows.Add(new Markup($"  [grey]{Markup.Escape(UiApp.Fit(last, 6))}[/]"));
            return new Rows(rows);
        }
        log.StageChanged += OnStage;
        log.InfoWritten += OnInfo;
        var quiet = log.Quiet;
        log.Quiet = true;
        try
        {
            var task = work();
            await AnsiConsole.Live(Render()).StartAsync(async ctx =>
            {
                while (!task.IsCompleted)
                {
                    ctx.UpdateTarget(Render());
                    await Task.WhenAny(task, Task.Delay(500));
                }
                ctx.UpdateTarget(Render());
            });
            return await task;
        }
        finally
        {
            log.StageChanged -= OnStage;
            log.InfoWritten -= OnInfo;
            log.Quiet = quiet;
        }
    }

    private static string Elapsed(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
}
