using static Cst.Ui.L;

namespace Cst.Ui;

public enum Mark { None, Partial, All }

/// <summary>One row of the current level.</summary>
public sealed class BrowserItem
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    /// <summary>Grey text after the label (a count, a type).</summary>
    public string? Detail { get; init; }
    public bool IsContainer { get; init; }
    public Mark Mark { get; init; }
}

/// <summary>
/// One tab of the selection browser (Packages, Files): a tree walked one level at a time.
/// Methods may block on the network (the browser shows "Loading..." first when <see cref="NeedsLoad"/> says so).
/// </summary>
public interface IBrowserSource
{
    string TabTitle { get; }
    /// <summary>Breadcrumb labels below the stand name, e.g. ["UtkIntegration", "User tasks"].</summary>
    IReadOnlyList<string> Path { get; }
    bool CanGoUp { get; }
    /// <summary>True when showing the current level (or toggling <paramref name="toggle"/>) has to load data first.</summary>
    bool NeedsLoad(BrowserItem? toggle = null);
    Task<IReadOnlyList<BrowserItem>> ItemsAsync();
    void Enter(BrowserItem item);
    /// <summary>Goes one level up; returns the Id of the item that was left (to put the cursor on it).</summary>
    string? Up();
    Task ToggleAsync(BrowserItem item);
    /// <summary>Source-specific keys (Ctrl+A on Packages). Returns a status message or null when not handled.</summary>
    string? HandleKey(ConsoleKeyInfo key);
    /// <summary>"12 schemas" / "3 files" for the footer; null when nothing is selected.</summary>
    string? SelectionSummary { get; }
    bool HasSelection { get; }
    /// <summary>Hint shown in the footer for this tab (e.g. "Ctrl+A all packages").</summary>
    string? KeyHint { get; }
}

public enum BrowserResult { Done, Back }

/// <summary>
/// File-manager style selection over one or more tabs: one level on screen, breadcrumbs on top, key hints at the
/// bottom, type-to-filter, Space to mark, three-state marks, F2 to finish.
/// </summary>
public sealed class SelectionBrowser(string standHeader, IReadOnlyList<IBrowserSource> tabs)
{
    private readonly Screen _screen = new();
    private int _tab;
    private string _filter = "";
    private int _cursor, _top;
    private string? _status;
    private string? _restoreId;
    /// <summary>Filter and scroll of the levels above the current one: going up gives them back, so the user returns to
    /// exactly the list (and the row) they left — e.g. a dump table they opened "who references it" on.</summary>
    private readonly Stack<(string Filter, int Cursor, int Top)> _levels = new();

    public async Task<BrowserResult> RunAsync()
    {
        try
        {
            while (true)
            {
                var source = tabs[_tab];
                if (source.NeedsLoad()) { _status = T("Loading..."); Draw(source, []); }
                IReadOnlyList<BrowserItem> all;
                try { all = await source.ItemsAsync(); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _status = T("Cannot load:") + " " + ex.Message;
                    all = [];
                    if (source.CanGoUp) { _restoreId = source.Up(); BackLevel(); Draw(source, all); WaitKey(); continue; }
                }
                if (_status == T("Loading...")) _status = null;
                var items = Filter(all);
                if (_restoreId != null)
                {
                    var i = items.ToList().FindIndex(x => x.Id == _restoreId);
                    _cursor = Math.Max(0, i);
                    _restoreId = null;
                }
                _cursor = items.Count == 0 ? 0 : Math.Min(Math.Max(0, _cursor), items.Count - 1);
                Draw(source, items);

                var key = UiInput.ReadKey();
                var current = items.Count > 0 ? items[_cursor] : null;
                _status = null;
                bool ctrl = (key.Modifiers & ConsoleModifiers.Control) != 0;
                switch (key.Key)
                {
                    case ConsoleKey.UpArrow: _cursor--; break;
                    case ConsoleKey.DownArrow: _cursor++; break;
                    case ConsoleKey.PageUp: _cursor -= PageSize; break;
                    case ConsoleKey.PageDown: _cursor += PageSize; break;
                    case ConsoleKey.Home: _cursor = 0; break;
                    case ConsoleKey.End: _cursor = items.Count - 1; break;
                    case ConsoleKey.Enter or ConsoleKey.RightArrow when current != null && current.IsContainer:
                        _levels.Push((_filter, _cursor, _top));
                        source.Enter(current); ResetLevel(); break;
                    case ConsoleKey.Enter when current != null:
                        await ToggleAsync(source, current, items); break;
                    case ConsoleKey.LeftArrow when source.CanGoUp:
                        _restoreId = source.Up(); BackLevel(); break;
                    case ConsoleKey.Backspace when _filter.Length > 0:
                        _filter = _filter.Substring(0, _filter.Length - 1); _cursor = 0; break;
                    case ConsoleKey.Backspace when source.CanGoUp:
                        _restoreId = source.Up(); BackLevel(); break;
                    case ConsoleKey.Spacebar when current != null:
                        await ToggleAsync(source, current, items); _cursor++; break;
                    case ConsoleKey.Tab when tabs.Count > 1:
                        _tab = (_tab + ((key.Modifiers & ConsoleModifiers.Shift) != 0 ? tabs.Count - 1 : 1)) % tabs.Count;
                        _filter = ""; _cursor = 0; _top = 0; _levels.Clear(); break;
                    case ConsoleKey.F2:
                    case ConsoleKey.S when ctrl:
                        if (tabs.Any(t => t.HasSelection)) return BrowserResult.Done;
                        _status = T("Nothing is selected yet (Space marks an item)."); break;
                    case ConsoleKey.Escape when _filter.Length > 0:
                        _filter = ""; _cursor = 0; break;
                    case ConsoleKey.Escape when source.CanGoUp:
                        _restoreId = source.Up(); BackLevel(); break;
                    case ConsoleKey.Escape:
                        if (!tabs.Any(t => t.HasSelection) || Confirm(source, items, T("Discard the selection and go back? [y/N]"))) return BrowserResult.Back;
                        break;
                    default:
                        if (ctrl || (key.Modifiers & ConsoleModifiers.Alt) != 0)
                        {
                            _status = source.HandleKey(key);
                            if (_status != null) { _cursor = 0; _top = 0; }
                        }
                        else if (!char.IsControl(key.KeyChar))
                        {
                            _filter += key.KeyChar; _cursor = 0;
                        }
                        break;
                }
            }
        }
        finally { _screen.Leave(); }
    }

    private int PageSize => Math.Max(3, _screen.Height - 6);

    private void ResetLevel() { _filter = ""; _cursor = 0; _top = 0; }

    /// <summary>Up one level: the filter and scroll it had (the cursor goes to the item that was opened, via _restoreId).</summary>
    private void BackLevel()
    {
        if (_levels.Count == 0) { ResetLevel(); return; }
        (_filter, _cursor, _top) = _levels.Pop();
    }

    private List<BrowserItem> Filter(IReadOnlyList<BrowserItem> all) => _filter.Length == 0
        ? all.ToList()
        : all.Where(i => i.Label.IndexOf(_filter, StringComparison.OrdinalIgnoreCase) >= 0).ToList();

    private async Task ToggleAsync(IBrowserSource source, BrowserItem item, IReadOnlyList<BrowserItem> items)
    {
        if (source.NeedsLoad(item)) { _status = F("Loading {0}...", item.Label); Draw(source, items); }
        try { await source.ToggleAsync(item); _status = null; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _status = F("Cannot mark {0}: {1}", item.Label, ex.Message); }
    }

    private bool Confirm(IBrowserSource source, IReadOnlyList<BrowserItem> items, string question)
    {
        _status = question;
        Draw(source, items);
        var k = UiInput.ReadKey();
        _status = null;
        return k.Key == ConsoleKey.Y;
    }

    private static void WaitKey() => UiInput.ReadKey();

    private void Draw(IBrowserSource source, IReadOnlyList<BrowserItem> items)
    {
        var lines = new List<IReadOnlyList<Seg>>();
        // Tabs and stand.
        var head = new List<Seg>();
        for (int i = 0; i < tabs.Count; i++)
        {
            // Brackets as well as colour: the active tab stays visible without colours (and in recordings).
            head.Add(i == _tab ? new Seg($"[{tabs[i].TabTitle}]", "black on aqua") : new Seg($" {tabs[i].TabTitle} ", "grey"));
            head.Add(new Seg(" "));
        }
        head.Add(new Seg("  " + standHeader, "grey"));
        lines.Add(head);
        // Breadcrumbs and filter.
        var crumbs = new List<Seg> { new(string.Join(" / ", new[] { standHeader.Split(' ')[0] }.Concat(source.Path)), "bold") };
        if (_filter.Length > 0) crumbs.Add(new Seg("   " + F("filter: {0}", _filter), "yellow"));
        lines.Add(crumbs);
        lines.Add([new Seg(new string('─', Math.Max(0, _screen.Width)), "grey")]);

        int rows = PageSize;
        if (_cursor < _top) _top = _cursor;
        if (_cursor >= _top + rows) _top = _cursor - rows + 1;
        _top = Math.Max(0, Math.Min(_top, Math.Max(0, items.Count - rows)));
        if (items.Count == 0)
            lines.Add([new Seg("  " + (_filter.Length > 0 ? T("(nothing matches the filter)") : T("(empty)")), "grey")]);
        for (int i = _top; i < Math.Min(items.Count, _top + rows); i++)
        {
            var it = items[i];
            bool sel = i == _cursor;
            var (box, color) = it.Mark switch
            {
                Mark.All => ("[x]", "green"),
                Mark.Partial => ("[~]", "yellow"),
                _ => ("[ ]", (string?)null)
            };
            string? Style(string? baseStyle) => sel ? ((baseStyle ?? "default") + " on grey23") : baseStyle;
            var row = new List<Seg>
            {
                new(sel ? "> " : "  ", Style("aqua")),
                new(box + " ", Style(color)),
                new(it.Label + (it.IsContainer ? "/" : ""), Style(color == null ? (it.IsContainer ? "bold" : null) : "bold " + color))
            };
            if (it.Detail != null) row.Add(new Seg("  " + it.Detail, Style("grey")));
            lines.Add(row);
        }
        while (lines.Count < 3 + Math.Max(rows, 1)) lines.Add([]);

        // Footer: position, selection, status, keys.
        var selection = string.Join(", ", tabs.Select(t => t.SelectionSummary).Where(s => s != null));
        var info = new List<Seg>
        {
            new(items.Count == 0 ? "" : $"{_cursor + 1}/{items.Count}   ", "grey"),
            new(T("Selected:") + " " + (selection.Length == 0 ? T("nothing") : selection), selection.Length == 0 ? "grey" : "green")
        };
        lines.Add([new Seg(new string('─', Math.Max(0, _screen.Width)), "grey")]);
        lines.Add(info);
        if (_status != null) lines.Add([new Seg(_status, "yellow")]);
        else
        {
            lines.Add([new Seg(KeyHints(source), "grey")]);
        }
        _screen.Render(lines);
    }

    /// <summary>
    /// Key hints that fit the window: shown in a fixed order, but in a narrow window the least important are left
    /// out first, so F2 / Space / Enter / Esc always stay visible.
    /// </summary>
    private string KeyHints(IBrowserSource source)
    {
        // (text, priority: lower = more important)
        var hints = new List<(string Text, int Priority)>
        {
            (T("↑↓ move"), 7), (T("Enter/→ open"), 2), (T("←/Bksp up"), 5), (T("Space mark"), 1), (T("type to filter"), 6), (T("Esc back"), 3), (T("F2 done"), 0)
        };
        if (tabs.Count > 1) hints.Add((T("Tab switch"), 4));
        if (source.KeyHint != null) hints.Add((source.KeyHint, 4));
        int width = _screen.Width;
        var shown = hints.ToList();
        while (shown.Count > 1 && string.Join("  ", shown.Select(h => h.Text)).Length > width)
            shown.Remove(shown.OrderByDescending(h => h.Priority).First());
        return string.Join("  ", shown.Select(h => h.Text));
    }
}
