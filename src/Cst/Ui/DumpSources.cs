using Cst.Data;
using Cst.Dump;
using static Cst.Ui.L;

namespace Cst.Ui;

/// <summary>
/// Database dump: every table of the source with rows, size, category and how many columns reference it. All tables
/// start in full; Space switches a table: full → needed → null → full (top N / WHERE are set on the summary screen).
/// Enter/→ on a table opens "who references it": the tables whose columns point at it (via which columns, NOT NULL
/// marked with !), where Space changes their mode in place and Enter goes one level further; ←/Backspace/Esc go back to
/// the row that was opened (the browser keeps the filter and scroll of each level). The references come with the
/// overview, so opening a level costs nothing. The modes live in the <see cref="DumpPlan"/> itself (exclude: section).
/// </summary>
public sealed class DumpTableSource(DumpOverview overview, DumpPlan plan, DataSettings settings) : IBrowserSource
{
    private bool _largeOnly;
    /// <summary>The tables opened with Enter, innermost last: the current level lists who references the last one.</summary>
    private readonly List<string> _path = [];
    private readonly Dictionary<string, DumpTableInfo> _byName =
        overview.Tables.GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
    /// <summary>Referenced table → (referencing table → its columns), from tables only (a view is a projection).</summary>
    private readonly Dictionary<string, Dictionary<string, List<DumpEdge>>> _incoming = overview.Edges
        .Where(e => !e.View && !e.Table.Equals(e.RefTable, StringComparison.OrdinalIgnoreCase))
        .GroupBy(e => e.RefTable, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => g.GroupBy(e => e.Table, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.ToList(), StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);

    public string TabTitle => T("Tables");
    public IReadOnlyList<string> Path => _path.Select(p => "← " + p).ToList();
    public bool CanGoUp => _path.Count > 0;
    public bool NeedsLoad(BrowserItem? toggle = null) => false;
    public string? KeyHint => _path.Count > 0
        ? T("Space: full → needed → null · Enter/→ who references it · ←/Bksp back")
        : _largeOnly ? T("Space: full → needed → null · Enter/→ who references it · Ctrl+L all tables")
        : T("Space: full → needed → null · Enter/→ who references it · Ctrl+L large only");
    public bool HasSelection => true;

    public string? SelectionSummary
    {
        get
        {
            var left = overview.Tables.Where(t => plan.ModeOf(t.Name).Kind != DumpModeKind.Full).ToList();
            long full = overview.Tables.Where(t => plan.ModeOf(t.Name).Kind == DumpModeKind.Full).Sum(t => t.Bytes);
            var summary = F("left out: {0} · full tables ~{1} of {2}", left.Count, TableReport.FormatBytes(full), TableReport.FormatBytes(overview.Tables.Sum(t => t.Bytes)));
            return _path.Count == 0 ? summary : F("{0} tables reference {1}", Referencing(_path[^1]).Count, _path[^1]) + " · " + summary;
        }
    }

    private Dictionary<string, List<DumpEdge>> Referencing(string table) =>
        _incoming.TryGetValue(table, out var r) ? r : new Dictionary<string, List<DumpEdge>>(StringComparer.OrdinalIgnoreCase);

    public Task<IReadOnlyList<BrowserItem>> ItemsAsync()
    {
        if (_path.Count == 0)
            return Task.FromResult<IReadOnlyList<BrowserItem>>(overview.Tables
                .Where(t => !_largeOnly || settings.IsLarge(t.Rows, t.Bytes) || plan.ModeOf(t.Name).Kind != DumpModeKind.Full)
                .Select(t => Item(t, null)).ToList());

        // Who references the opened table: largest first, as in the main list.
        var target = _path[^1];
        return Task.FromResult<IReadOnlyList<BrowserItem>>(Referencing(target)
            .Select(r => (Info: _byName.TryGetValue(r.Key, out var i) ? i : new DumpTableInfo(r.Key, 0, 0, DumpCatalog.Category(r.Key)), Edges: r.Value))
            .OrderByDescending(x => x.Info.Bytes)
            .Select(x =>
            {
                var cols = string.Join(", ", x.Edges.OrderBy(e => e.Column, StringComparer.OrdinalIgnoreCase).Select(e => e.Column + (e.Required ? "!" : "")));
                var follows = DumpCatalog.CompanionOf(x.Info.Name, _byName.ContainsKey) is { } main && main.Equals(target, StringComparison.OrdinalIgnoreCase)
                    ? T("rights/translations: follow its rows") + " · " : "";
                return Item(x.Info, follows + T("via") + " " + cols);
            }).ToList());
    }

    private BrowserItem Item(DumpTableInfo t, string? via)
    {
        var mode = plan.ModeOf(t.Name);
        var large = settings.IsLarge(t.Rows, t.Bytes) ? " · " + T("large") : "";
        return new BrowserItem
        {
            Id = t.Name, Label = t.Name, IsContainer = true,
            Detail = (via != null ? via + " · " : "") +
                     $"{t.Rows} {T("rows")} · {TableReport.FormatBytes(t.Bytes)} · {Category(t.Category)}{large} · ← {t.ReferencedBy} · {Describe(mode)}",
            Mark = mode.Kind == DumpModeKind.Full ? Mark.All : mode.Kind == DumpModeKind.Null ? Mark.None : Mark.Partial
        };
    }

    public static string Category(string c) => c switch { "config" => T("config"), "log" => T("log"), _ => T("data") };

    public static string Describe(DumpMode m) => m.Kind switch
    {
        DumpModeKind.Full => T("full"),
        DumpModeKind.Needed => T("needed rows"),
        DumpModeKind.Null => T("no rows, references → NULL"),
        _ => m.ToString()
    };

    public void Enter(BrowserItem item) => _path.Add(item.Id);

    public string? Up()
    {
        if (_path.Count == 0) return null;
        var left = _path[^1];
        _path.RemoveAt(_path.Count - 1);
        return left;
    }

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
        if (key.Key != ConsoleKey.L || (key.Modifiers & ConsoleModifiers.Control) == 0 || _path.Count > 0) return null;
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
