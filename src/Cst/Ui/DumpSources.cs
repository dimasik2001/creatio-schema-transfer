using Cst.Data;
using Cst.Dump;
using static Cst.Ui.L;

namespace Cst.Ui;

/// <summary>
/// Database dump: every table of the source with rows, size, category and how many columns reference it. All tables
/// start in full; Space switches a table: full → needed → null → full (top N / WHERE are set on the summary screen).
/// The modes live in the <see cref="DumpPlan"/> itself (exclude: section).
/// </summary>
public sealed class DumpTableSource(DumpOverview overview, DumpPlan plan, DataSettings settings) : IBrowserSource
{
    private bool _largeOnly;

    public string TabTitle => T("Tables");
    public IReadOnlyList<string> Path => [];
    public bool CanGoUp => false;
    public bool NeedsLoad(BrowserItem? toggle = null) => false;
    public string? KeyHint => _largeOnly ? T("Space: full → needed → null · Ctrl+L all tables") : T("Space: full → needed → null · Ctrl+L large only");
    public bool HasSelection => true;

    public string? SelectionSummary
    {
        get
        {
            var left = overview.Tables.Where(t => plan.ModeOf(t.Name).Kind != DumpModeKind.Full).ToList();
            long full = overview.Tables.Where(t => plan.ModeOf(t.Name).Kind == DumpModeKind.Full).Sum(t => t.Bytes);
            return F("left out: {0} · full tables ~{1} of {2}", left.Count, TableReport.FormatBytes(full), TableReport.FormatBytes(overview.Tables.Sum(t => t.Bytes)));
        }
    }

    public Task<IReadOnlyList<BrowserItem>> ItemsAsync() => Task.FromResult<IReadOnlyList<BrowserItem>>(overview.Tables
        .Where(t => !_largeOnly || settings.IsLarge(t.Rows, t.Bytes) || plan.ModeOf(t.Name).Kind != DumpModeKind.Full)
        .Select(t =>
        {
            var mode = plan.ModeOf(t.Name);
            var large = settings.IsLarge(t.Rows, t.Bytes) ? " · " + T("large") : "";
            return new BrowserItem
            {
                Id = t.Name, Label = t.Name,
                Detail = $"{t.Rows} {T("rows")} · {TableReport.FormatBytes(t.Bytes)} · {Category(t.Category)}{large} · ← {t.ReferencedBy} · {Describe(mode)}",
                Mark = mode.Kind == DumpModeKind.Full ? Mark.All : mode.Kind == DumpModeKind.Null ? Mark.None : Mark.Partial
            };
        }).ToList());

    public static string Category(string c) => c switch { "config" => T("config"), "log" => T("log"), _ => T("data") };

    public static string Describe(DumpMode m) => m.Kind switch
    {
        DumpModeKind.Full => T("full"),
        DumpModeKind.Needed => T("needed rows"),
        DumpModeKind.Null => T("no rows, references → NULL"),
        _ => m.ToString()
    };

    public void Enter(BrowserItem item) { }
    public string? Up() => null;

    public Task ToggleAsync(BrowserItem item)
    {
        var next = plan.ModeOf(item.Id).Kind switch
        {
            DumpModeKind.Full => DumpMode.Needed,
            DumpModeKind.Needed => new DumpMode(DumpModeKind.Null),
            _ => DumpMode.Full
        };
        SetMode(plan, item.Id, next);
        return Task.CompletedTask;
    }

    public string? HandleKey(ConsoleKeyInfo key)
    {
        if (key.Key != ConsoleKey.L || (key.Modifiers & ConsoleModifiers.Control) == 0) return null;
        _largeOnly = !_largeOnly;
        return _largeOnly ? F("Showing large and left-out tables (large: ≥ {0} MB).", settings.LargeTableMb) : F("Showing all tables ({0}).", overview.Tables.Count);
    }

    /// <summary>Full removes the table from exclude:, any other mode puts it there (in place, or at the end).</summary>
    public static void SetMode(DumpPlan plan, string table, DumpMode mode)
    {
        int i = plan.Exclude.FindIndex(e => e.Table.Equals(table, StringComparison.OrdinalIgnoreCase));
        if (mode.Kind == DumpModeKind.Full) { if (i >= 0) plan.Exclude.RemoveAt(i); }
        else if (i >= 0) plan.Exclude[i] = (plan.Exclude[i].Table, mode);
        else plan.Exclude.Add((table, mode));
    }
}
