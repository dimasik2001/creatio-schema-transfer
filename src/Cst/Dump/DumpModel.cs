using System.Globalization;
using System.Text;
using Cst.Data;

namespace Cst.Dump;

/// <summary>A physical column of a dumped table, enough to recreate and bulk load it on the same engine.</summary>
public sealed class DumpColumn
{
    public string Name { get; set; } = "";
    /// <summary>Full SQL type as written in CREATE TABLE (nvarchar(250), decimal(18,2), [dbo].[MyType]).</summary>
    public string SqlType { get; set; } = "";
    /// <summary>Base type name used to convert archive values when loading (nvarchar, uniqueidentifier, bytea...).</summary>
    public string BaseType { get; set; } = "";
    public bool Nullable { get; set; }
    /// <summary>Not loaded: computed or rowversion; the engine fills it.</summary>
    public bool Generated { get; set; }
    public bool Identity { get; set; }
}

/// <summary>A table of the dump: its CREATE statement (with the primary key), columns and what was taken.</summary>
public sealed class DumpTable
{
    public string Schema { get; set; } = "dbo";
    public string Name { get; set; } = "";
    /// <summary>CREATE TABLE ... incl. defaults, identity, computed columns and the primary key.</summary>
    public string Create { get; set; } = "";
    public List<DumpColumn> Columns { get; set; } = [];
    /// <summary>Primary key columns (rows are read in pages ordered by them).</summary>
    public List<string> PrimaryKey { get; set; } = [];
    /// <summary>Rows were taken for a non-full main table: this companion (Sys&lt;T&gt;Right/Lcz) follows it.</summary>
    public string? CompanionOf { get; set; }
    /// <summary>full | needed | null | top N by C desc | where ... (see <see cref="DumpPlan"/>).</summary>
    public string Mode { get; set; } = "full";
    public long SourceRows { get; set; }
    public long SourceBytes { get; set; }
    public long Rows { get; set; }
    /// <summary>Statements run after the load (identity reseed and the like).</summary>
    public List<string> After { get; set; } = [];
    public List<string> Files { get; set; } = [];
    /// <summary>Lookup columns whose values were set to NULL because the referenced row is not in the dump: column → count.</summary>
    public Dictionary<string, long> Nulled { get; set; } = [];

    public string Key => Schema + "." + Name;
    public IEnumerable<DumpColumn> LoadColumns => Columns.Where(c => !c.Generated);
}

/// <summary>A schema object created after the data: index, constraint, foreign key, view, routine, trigger...</summary>
public sealed class DumpObject
{
    /// <summary>schema | type | sequence | synonym | index | check | foreignKey | module | viewIndex | dbTrigger | after</summary>
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public string Sql { get; set; } = "";
    /// <summary>Modules: created in a retry loop because their dependency order is unknown.</summary>
    public bool Retry { get; set; }
    /// <summary>Foreign keys: SQL to create it WITH NOCHECK when the checked one fails.</summary>
    public string? Fallback { get; set; }
}

public sealed class DumpManifest
{
    public int Format { get; set; } = 1;
    public string Kind { get; set; } = "db-dump";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string SourceUrl { get; set; } = "";
    public string Engine { get; set; } = "";
    public string? SourceDatabase { get; set; }
    public string? ServerVersion { get; set; }
    public string GateVersion { get; set; } = "";
    /// <summary>Database settings that matter on the target (collation, compatibility level, read committed snapshot).</summary>
    public Dictionary<string, string> Database { get; set; } = [];
    /// <summary>Objects before the tables: schemas, types, sequences.</summary>
    public List<DumpObject> Before { get; set; } = [];
    public List<DumpTable> Tables { get; set; } = [];
    /// <summary>Objects after the data, in creation order.</summary>
    public List<DumpObject> Objects { get; set; } = [];
    public string Plan { get; set; } = "";
    public List<string> Warnings { get; set; } = [];
    /// <summary>Extended properties (Creatio keeps its TS.* metadata of columns, defaults and indexes there), stored in
    /// <see cref="ExtendedPropertiesFile"/>: one JSON array per property, see <see cref="ExtendedProperty"/>.</summary>
    public int ExtendedPropertyCount { get; set; }
    public string? ExtendedPropertiesFile { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public List<ExtendedProperty> ExtendedProperties { get; set; } = [];
}

/// <summary>An extended property as sp_addextendedproperty takes it (levels may be null).</summary>
public sealed record ExtendedProperty(string? Level0Type, string? Level0Name, string? Level1Type, string? Level1Name,
    string? Level2Type, string? Level2Name, string Name, string? BaseType, int MaxLength, string? Value)
{
    public string?[] ToArray() => [Level0Type, Level0Name, Level1Type, Level1Name, Level2Type, Level2Name, Name, BaseType,
        MaxLength.ToString(CultureInfo.InvariantCulture), Value];

    public static ExtendedProperty FromArray(string?[] a) =>
        new(a[0], a[1], a[2], a[3], a[4], a[5], a[6]!, a[7], int.Parse(a[8] ?? "0", CultureInfo.InvariantCulture), a[9]);

    private static string Lit(string? s) => s == null ? "NULL" : "N'" + s.Replace("'", "''") + "'";

    /// <summary>EXEC sys.sp_addextendedproperty ... keeping the value's base type.</summary>
    public string ToSql()
    {
        string value;
        if (Value == null) value = "NULL";
        else if (BaseType is "nvarchar" or "nchar" or null) value = Lit(Value);
        else if (BaseType is "varchar" or "char")
            value = $"CAST({Lit(Value)} AS {BaseType}({(MaxLength <= 0 || MaxLength > 8000 ? "max" : MaxLength.ToString(CultureInfo.InvariantCulture))}))";
        else if (BaseType is "varbinary" or "binary")   // the reader stores binary values as 0x... (CONVERT style 1)
            value = $"CONVERT(varbinary(max), '{Value.Replace("'", "")}', 1)";
        else value = $"CAST({Lit(Value)} AS {BaseType})";
        // sp_addextendedproperty takes a sql_variant @value; an expression must go through a variable.
        return $"SET @v = {value}; EXEC sys.sp_addextendedproperty @name = {Lit(Name)}, @value = @v, " +
               $"@level0type = {Lit(Level0Type)}, @level0name = {Lit(Level0Name)}, @level1type = {Lit(Level1Type)}, @level1name = {Lit(Level1Name)}, " +
               $"@level2type = {Lit(Level2Type)}, @level2name = {Lit(Level2Name)};";
    }
}

public enum DumpModeKind { Full, Needed, Null, Top, Where }

/// <summary>How rows of an excluded (non-full) table are taken.</summary>
public sealed record DumpMode(DumpModeKind Kind, long Top = 0, string? OrderColumn = null, bool Descending = true, string? Where = null)
{
    public static DumpMode Full { get; } = new(DumpModeKind.Full);
    public static DumpMode Needed { get; } = new(DumpModeKind.Needed);

    public override string ToString() => Kind switch
    {
        DumpModeKind.Full => "full",
        DumpModeKind.Needed => "needed",
        DumpModeKind.Null => "null",
        DumpModeKind.Top => $"top {Top} by {OrderColumn} {(Descending ? "desc" : "asc")}",
        DumpModeKind.Where => "where " + Where,
        _ => Kind.ToString()
    };

    /// <summary>Default policy of references INTO a table of this mode: null mode → null, otherwise pull.</summary>
    public string DefaultRefPolicy => Kind == DumpModeKind.Null ? RefPolicy.Null : RefPolicy.Pull;

    public static DumpMode Parse(string text)
    {
        var t = text.Trim();
        if (t.Length == 0 || t.Equals("needed", StringComparison.OrdinalIgnoreCase) || t.Equals("empty", StringComparison.OrdinalIgnoreCase)) return Needed;
        if (t.Equals("full", StringComparison.OrdinalIgnoreCase)) return Full;
        if (t.Equals("null", StringComparison.OrdinalIgnoreCase)) return new(DumpModeKind.Null);
        if (t.StartsWith("where ", StringComparison.OrdinalIgnoreCase)) return new(DumpModeKind.Where, Where: t.Substring(6).Trim());
        var m = System.Text.RegularExpressions.Regex.Match(t, @"^top\s+(\d+)\s+by\s+([A-Za-z_][A-Za-z0-9_]*)(?:\s+(asc|desc))?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (m.Success)
            return new(DumpModeKind.Top, long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), m.Groups[2].Value,
                !m.Groups[3].Success || m.Groups[3].Value.Equals("desc", StringComparison.OrdinalIgnoreCase));
        throw new FormatException($"Unknown dump mode '{text}' (needed | null | top N by Column [asc|desc] | where <SQL> | full).");
    }
}

/// <summary>
/// What a dump leaves out. Everything not listed is dumped in full:
/// <code>
/// exclude:
///  - ConfActivityLog        null        # no rows; references to it become NULL
///  - SysFile                needed      # only rows the dump references (the default)
///  - EmailTemplate          top 10 by CreatedOn desc   # these rows + the needed ones
///  - Activity               where CreatedOn > '2026-01-01'
/// refs:
///  - ActivityFile.SysFileId  null       # per reference: pull | null
/// </code>
/// </summary>
public sealed class DumpPlan
{
    public List<(string Table, DumpMode Mode)> Exclude { get; } = [];
    public List<(string Table, string Column, string Policy)> Refs { get; } = [];
    /// <summary>Table name → comment written next to it (sizes, category) when the plan is saved.</summary>
    public Dictionary<string, string> Comments { get; } = new(StringComparer.OrdinalIgnoreCase);

    public DumpMode ModeOf(string table)
    {
        foreach (var (t, m) in Exclude) if (t.Equals(table, StringComparison.OrdinalIgnoreCase)) return m;
        return DumpMode.Full;
    }

    public string? PolicyFor(string table, string column)
    {
        foreach (var (t, c, p) in Refs)
            if ((t == "*" || t.Equals(table, StringComparison.OrdinalIgnoreCase)) && DataPlan.SameColumn(c, column)) return p;
        return null;
    }

    public static DumpPlan Parse(string text)
    {
        var plan = new DumpPlan();
        string? section = null;
        int lineNo = 0;
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            lineNo++;
            var line = raw;
            if (line.TrimStart().StartsWith("#")) continue;
            var comment = line.IndexOf(" #", StringComparison.Ordinal);
            if (comment >= 0) line = line.Substring(0, comment);
            var trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            if (trimmed.EndsWith(":") && !trimmed.StartsWith("-"))
            {
                section = trimmed.TrimEnd(':').Trim().ToLowerInvariant();
                if (section is not ("exclude" or "refs")) throw new FormatException($"Line {lineNo}: unknown section '{trimmed}' (exclude:, refs:).");
                continue;
            }
            if (!trimmed.StartsWith("-")) throw new FormatException($"Line {lineNo}: expected '- item' or 'section:'.");
            var item = trimmed.Substring(1).Trim();
            var sp = item.IndexOfAny([' ', '\t']);
            var head = sp < 0 ? item : item.Substring(0, sp);
            var rest = sp < 0 ? "" : item.Substring(sp + 1).Trim();
            switch (section)
            {
                case "exclude":
                    if (!SqlDialect.IsSafeName(head)) throw new FormatException($"Line {lineNo}: bad table name '{head}'.");
                    plan.Exclude.Add((head, DumpMode.Parse(rest)));
                    break;
                case "refs":
                {
                    var parts = head.Split('.');
                    if (parts.Length != 2 || !(parts[0] == "*" || SqlDialect.IsSafeName(parts[0])) || !SqlDialect.IsSafeName(parts[1]))
                        throw new FormatException($"Line {lineNo}: expected Table.Column, got '{head}'.");
                    var policy = rest.ToLowerInvariant();
                    if (policy is not (RefPolicy.Pull or RefPolicy.Null)) throw new FormatException($"Line {lineNo}: policy '{rest}' (pull | null).");
                    plan.Refs.Add((parts[0], parts[1], policy));
                    break;
                }
                default: throw new FormatException($"Line {lineNo}: item outside a section.");
            }
        }
        return plan;
    }

    public string ToText()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# cst dump plan: every table of the database is dumped in full except the ones below.");
        sb.AppendLine("# Modes: needed (only rows the dump references) | null (no rows, references become NULL) |");
        sb.AppendLine("#        top N by Column desc | where <SQL>  (top/where also add the needed rows) | full");
        sb.AppendLine("exclude:");
        if (Exclude.Count > 0)
        {
            int w = Exclude.Max(e => e.Table.Length) + 2, wm = Exclude.Max(e => e.Mode.ToString().Length) + 2;
            foreach (var (t, m) in Exclude)
                sb.AppendLine(" - " + t.PadRight(w) + (Comments.TryGetValue(t, out var c) ? m.ToString().PadRight(wm) + "# " + c : m.ToString()));
        }
        if (Refs.Count > 0) { sb.AppendLine("refs:"); foreach (var (t, c, p) in Refs) sb.AppendLine($" - {t}.{c}  {p}"); }
        return sb.ToString();
    }
}
