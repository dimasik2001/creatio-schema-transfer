using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Cst.Data;

namespace Cst.Dump;

/// <summary>
/// Reads the structure of a SQL Server database through CstGate (system catalog views) and turns it into the DDL that
/// recreates it on an empty database: schemas, user types, sequences, tables with defaults/identity/computed columns and
/// primary keys, then (after the data) indexes, unique and check constraints, foreign keys, views, routines and triggers.
/// Not dumped: users, roles, permissions, extended properties, full-text and columnstore indexes (warned).
/// </summary>
public sealed class MsSqlSchemaReader(IDumpSource gate)
{
    private static string Q(string name) => "[" + name.Replace("]", "]]") + "]";
    private static string QN(string schema, string name) => Q(schema) + "." + Q(name);
    private static string S(JsonNode? n) => DbCatalog.Str(n);
    private static long L(JsonNode? n) => DbCatalog.Int(n);
    private static bool B(JsonNode? n) => n is JsonValue v && (v.TryGetValue<bool>(out var b) ? b : DbCatalog.Int(n) != 0);
    private static bool Null(JsonNode? n) => n == null;

    public async Task ReadAsync(DumpManifest m, Action<string> progress, bool withExtendedProperties = true)
    {
        progress("Reading the database structure...");
        var db = (await gate.QueryAsync(
            "SELECT CAST(DATABASEPROPERTYEX(DB_NAME(), 'Collation') AS nvarchar(128)), d.compatibility_level, d.is_read_committed_snapshot_on, " +
            "d.snapshot_isolation_state_desc, @@VERSION FROM sys.databases d WHERE d.name = DB_NAME()")).Rows[0];
        m.Database["collation"] = S(db[0]);
        m.Database["compatibilityLevel"] = S(db[1]);
        m.Database["readCommittedSnapshot"] = B(db[2]) ? "on" : "off";
        m.Database["snapshotIsolation"] = S(db[3]);
        m.ServerVersion = S(db[4]).Split('\n')[0].Trim();

        await ReadSchemasAsync(m);
        await ReadTypesAsync(m);
        await ReadSequencesAsync(m);
        await ReadTablesAsync(m);
        await ReadIndexesAsync(m);
        await ReadChecksAsync(m);
        await ReadForeignKeysAsync(m);
        await ReadModulesAsync(m);
        await ReadSynonymsAsync(m);
        await ReadTriggerOrderAsync(m);
        if (withExtendedProperties) await ReadExtendedPropertiesAsync(m, progress);
        await WarnUnsupportedAsync(m);
    }

    /// <summary>sp_settriggerorder: First/Last triggers of a table event.</summary>
    private async Task ReadTriggerOrderAsync(DumpManifest m)
    {
        var res = await gate.QueryAsync(
            "SELECT OBJECT_SCHEMA_NAME(e.object_id), OBJECT_NAME(e.object_id), e.type_desc, e.is_first FROM sys.trigger_events e " +
            "WHERE (e.is_first = 1 OR e.is_last = 1) AND OBJECTPROPERTY(e.object_id, 'IsMsShipped') = 0");
        foreach (var r in res.Rows)
            m.Objects.Add(new DumpObject
            {
                Kind = "after", Name = $"{S(r[1])} order",
                Sql = $"EXEC sp_settriggerorder @triggername = N'{QN(S(r[0]), S(r[1])).Replace("'", "''")}', @order = '{(B(r[3]) ? "First" : "Last")}', @stmttype = '{S(r[2])}'"
            });
    }

    /// <summary>
    /// Extended properties of the database, schemas, types, objects, columns, parameters and indexes. Creatio keeps its own
    /// metadata there (TS.EntitySchemaColumn.UId, TS.ConstraintName, TS.ActionType... — 200 658 on creatio-dev); its DB
    /// structure update reads them, so a copy without them is not the same database.
    /// </summary>
    private async Task ReadExtendedPropertiesAsync(DumpManifest m, Action<string> progress)
    {
        const int page = 50000;
        static string? ObjType(string t) => t switch
        {
            "U" => "TABLE", "V" => "VIEW", "P" => "PROCEDURE", "FN" or "IF" or "TF" => "FUNCTION", "SN" => "SYNONYM", "SO" => "SEQUENCE", _ => null
        };
        for (long offset = 0; ; offset += page)
        {
            var res = await gate.QueryAsync(
                "SELECT ep.class, ep.name, CAST(SQL_VARIANT_PROPERTY(ep.value, 'BaseType') AS nvarchar(128)), CAST(SQL_VARIANT_PROPERTY(ep.value, 'MaxLength') AS int), " +
                "CASE WHEN CAST(SQL_VARIANT_PROPERTY(ep.value, 'BaseType') AS nvarchar(128)) IN ('varbinary', 'binary') THEN CONVERT(nvarchar(max), CAST(ep.value AS varbinary(max)), 1) " +
                "ELSE CONVERT(nvarchar(max), ep.value, 126) END, " +
                "RTRIM(o.type), SCHEMA_NAME(o.schema_id), o.name, RTRIM(po.type), po.name, COL_NAME(ep.major_id, ep.minor_id), i.name, s.name, t.name, SCHEMA_NAME(t.schema_id), par.name, ep.minor_id " +
                "FROM sys.extended_properties ep " +
                "LEFT JOIN sys.objects o ON ep.class IN (1, 2, 7) AND o.object_id = ep.major_id " +
                "LEFT JOIN sys.objects po ON po.object_id = o.parent_object_id " +
                "LEFT JOIN sys.indexes i ON ep.class = 7 AND i.object_id = ep.major_id AND i.index_id = ep.minor_id " +
                "LEFT JOIN sys.schemas s ON ep.class = 3 AND s.schema_id = ep.major_id " +
                "LEFT JOIN sys.types t ON ep.class = 6 AND t.user_type_id = ep.major_id " +
                "LEFT JOIN sys.parameters par ON ep.class = 2 AND par.object_id = ep.major_id AND par.parameter_id = ep.minor_id " +
                "WHERE ep.class IN (0, 1, 2, 3, 6, 7) AND (ep.class NOT IN (1, 2, 7) OR o.is_ms_shipped = 0) " +
                $"ORDER BY ep.class, ep.major_id, ep.minor_id, ep.name OFFSET {offset} ROWS FETCH NEXT {page} ROWS ONLY");
            foreach (var r in res.Rows)
            {
                long cls = L(r[0]);
                string name = S(r[1]), baseType = S(r[2]);
                int maxLen = (int)L(r[3]);
                string? value = Null(r[4]) ? null : S(r[4]);
                ExtendedProperty? p = null;
                switch (cls)
                {
                    case 0: p = new(null, null, null, null, null, null, name, baseType, maxLen, value); break;
                    case 3: p = new("SCHEMA", S(r[12]), null, null, null, null, name, baseType, maxLen, value); break;
                    case 6: p = new("SCHEMA", S(r[14]), "TYPE", S(r[13]), null, null, name, baseType, maxLen, value); break;
                    case 1 when L(r[16]) > 0:   // column
                        p = new("SCHEMA", S(r[6]), ObjType(S(r[5])), S(r[7]), "COLUMN", S(r[10]), name, baseType, maxLen, value); break;
                    case 1:
                    {
                        var type = S(r[5]);
                        if (type is "D" or "PK" or "UQ" or "F" or "C")
                            p = new("SCHEMA", S(r[6]), ObjType(S(r[8])), S(r[9]), "CONSTRAINT", S(r[7]), name, baseType, maxLen, value);
                        else if (type == "TR")
                            p = new("SCHEMA", S(r[6]), ObjType(S(r[8])), S(r[9]), "TRIGGER", S(r[7]), name, baseType, maxLen, value);
                        else if (ObjType(type) is { } ot)
                            p = new("SCHEMA", S(r[6]), ot, S(r[7]), null, null, name, baseType, maxLen, value);
                        break;
                    }
                    case 2: p = new("SCHEMA", S(r[6]), ObjType(S(r[5])), S(r[7]), "PARAMETER", S(r[15]), name, baseType, maxLen, value); break;
                    case 7: p = new("SCHEMA", S(r[6]), ObjType(S(r[5])), S(r[7]), "INDEX", S(r[11]), name, baseType, maxLen, value); break;
                }
                if (p == null || (p.Level1Type == null && p.Level1Name != null)) { m.Warnings.Add($"Extended property {name} (class {cls}) not dumped: unknown owner."); continue; }
                m.ExtendedProperties.Add(p);
            }
            progress($"Extended properties: {m.ExtendedProperties.Count}...");
            if (res.Rows.Count < page) break;
        }
        m.ExtendedPropertyCount = m.ExtendedProperties.Count;
    }

    private async Task ReadSchemasAsync(DumpManifest m)
    {
        var res = await gate.QueryAsync("SELECT name FROM sys.schemas WHERE schema_id BETWEEN 5 AND 16383 ORDER BY name");
        foreach (var r in res.Rows)
            m.Before.Add(new DumpObject { Kind = "schema", Name = S(r[0]), Sql = $"CREATE SCHEMA {Q(S(r[0]))}" });
    }

    /// <summary>SQL type text from sys.columns / sys.types values.</summary>
    private static string TypeText(string type, bool userDefined, string typeSchema, long maxLength, long precision, long scale)
    {
        if (userDefined) return QN(typeSchema, type);
        switch (type)
        {
            case "varchar" or "char" or "varbinary" or "binary":
                return $"{type}({(maxLength == -1 ? "max" : maxLength.ToString(CultureInfo.InvariantCulture))})";
            case "nvarchar" or "nchar":
                return $"{type}({(maxLength == -1 ? "max" : (maxLength / 2).ToString(CultureInfo.InvariantCulture))})";
            case "decimal" or "numeric":
                return $"{type}({precision},{scale})";
            case "datetime2" or "time" or "datetimeoffset":
                return $"{type}({scale})";
            case "float":
                return precision == 53 ? "float" : $"float({precision})";
            default:
                return type;
        }
    }

    private async Task ReadTypesAsync(DumpManifest m)
    {
        var types = await gate.QueryAsync(
            "SELECT SCHEMA_NAME(t.schema_id), t.name, t.is_table_type, TYPE_NAME(t.system_type_id), t.max_length, t.precision, t.scale, t.is_nullable, " +
            "tt.type_table_object_id FROM sys.types t LEFT JOIN sys.table_types tt ON tt.user_type_id = t.user_type_id WHERE t.is_user_defined = 1 AND t.is_assembly_type = 0");
        if (types.Rows.Count == 0) return;
        var cols = await gate.QueryAsync(
            "SELECT tt.type_table_object_id, c.name, TYPE_NAME(c.user_type_id), ty.is_user_defined, SCHEMA_NAME(ty.schema_id), c.max_length, c.precision, c.scale, " +
            "c.is_nullable, c.collation_name, c.is_identity FROM sys.table_types tt JOIN sys.columns c ON c.object_id = tt.type_table_object_id " +
            "JOIN sys.types ty ON ty.user_type_id = c.user_type_id ORDER BY tt.type_table_object_id, c.column_id");
        var keys = await gate.QueryAsync(
            "SELECT i.object_id, i.is_primary_key, i.type_desc, COL_NAME(ic.object_id, ic.column_id), ic.is_descending_key FROM sys.table_types tt " +
            "JOIN sys.indexes i ON i.object_id = tt.type_table_object_id AND (i.is_primary_key = 1 OR i.is_unique_constraint = 1) " +
            "JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id ORDER BY i.object_id, i.index_id, ic.key_ordinal");
        foreach (var t in types.Rows)
        {
            string name = QN(S(t[0]), S(t[1]));
            if (!B(t[2]))
            {
                var baseType = TypeText(S(t[3]), false, "", L(t[4]), L(t[5]), L(t[6]));
                m.Before.Add(new DumpObject { Kind = "type", Name = S(t[1]), Sql = $"CREATE TYPE {name} FROM {baseType}{(B(t[7]) ? " NULL" : " NOT NULL")}" });
                continue;
            }
            long obj = L(t[8]);
            var parts = cols.Rows.Where(c => L(c[0]) == obj).Select(c =>
                $"{Q(S(c[1]))} {TypeText(S(c[2]), B(c[3]), S(c[4]), L(c[5]), L(c[6]), L(c[7]))}" +
                (Null(c[9]) ? "" : " COLLATE " + S(c[9])) + (B(c[10]) ? " IDENTITY(1,1)" : "") + (B(c[8]) ? " NULL" : " NOT NULL")).ToList();
            foreach (var g in keys.Rows.Where(k => L(k[0]) == obj).GroupBy(k => B(k[1])))
                parts.Add($"{(g.Key ? "PRIMARY KEY" : "UNIQUE")} {(S(g.First()[2]) == "CLUSTERED" ? "CLUSTERED" : "NONCLUSTERED")} ({string.Join(", ", g.Select(k => Q(S(k[3])) + (B(k[4]) ? " DESC" : "")))})");
            m.Before.Add(new DumpObject { Kind = "type", Name = S(t[1]), Sql = $"CREATE TYPE {name} AS TABLE ({string.Join(", ", parts)})" });
        }
    }

    private async Task ReadSequencesAsync(DumpManifest m)
    {
        var res = await gate.QueryAsync(
            "SELECT SCHEMA_NAME(schema_id), name, TYPE_NAME(user_type_id), CAST(start_value AS decimal(38,0)), CAST(increment AS decimal(38,0)), " +
            "CAST(minimum_value AS decimal(38,0)), CAST(maximum_value AS decimal(38,0)), is_cycling, is_cached, cache_size, CAST(current_value AS decimal(38,0)), " +
            "last_used_value FROM sys.sequences");
        foreach (var r in res.Rows)
        {
            // Continue where the source is: the next value after the current one (or the start if never used).
            var inc = decimal.Parse(S(r[4]), CultureInfo.InvariantCulture);
            var start = Null(r[11]) ? S(r[3]) : (decimal.Parse(S(r[10]), CultureInfo.InvariantCulture) + inc).ToString(CultureInfo.InvariantCulture);
            var sql = $"CREATE SEQUENCE {QN(S(r[0]), S(r[1]))} AS {S(r[2])} START WITH {start} INCREMENT BY {S(r[4])} MINVALUE {S(r[5])} MAXVALUE {S(r[6])} " +
                      (B(r[7]) ? "CYCLE " : "NO CYCLE ") + (B(r[8]) ? (Null(r[9]) ? "CACHE" : $"CACHE {S(r[9])}") : "NO CACHE");
            m.Before.Add(new DumpObject { Kind = "sequence", Name = S(r[1]), Sql = sql });
        }
    }

    private async Task ReadTablesAsync(DumpManifest m)
    {
        var res = await gate.QueryAsync(
            "SELECT SCHEMA_NAME(t.schema_id), t.name, c.name, TYPE_NAME(c.user_type_id), ty.is_user_defined, SCHEMA_NAME(ty.schema_id), c.max_length, c.precision, c.scale, " +
            "c.is_nullable, c.collation_name, c.is_identity, CAST(ic.seed_value AS decimal(38,0)), CAST(ic.increment_value AS decimal(38,0)), CAST(ic.last_value AS decimal(38,0)), " +
            "c.is_computed, cc.definition, cc.is_persisted, dc.name, dc.definition, c.is_rowguidcol, c.is_sparse, TYPE_NAME(c.system_type_id), ty.is_assembly_type " +
            "FROM sys.tables t JOIN sys.columns c ON c.object_id = t.object_id JOIN sys.types ty ON ty.user_type_id = c.user_type_id " +
            "LEFT JOIN sys.identity_columns ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id " +
            "LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id " +
            "LEFT JOIN sys.default_constraints dc ON dc.parent_object_id = c.object_id AND dc.parent_column_id = c.column_id " +
            "WHERE t.is_ms_shipped = 0 ORDER BY SCHEMA_NAME(t.schema_id), t.name, c.column_id");
        foreach (var g in res.Rows.GroupBy(r => (S(r[0]), S(r[1]))))
        {
            var table = new DumpTable { Schema = g.Key.Item1, Name = g.Key.Item2 };
            var defs = new List<string>();
            foreach (var r in g)
            {
                var type = S(r[3]);
                var baseType = B(r[4]) ? S(r[22]) : type;
                bool computed = B(r[15]);
                var col = new DumpColumn
                {
                    Name = S(r[2]), BaseType = baseType, Nullable = B(r[9]), Identity = B(r[11]),
                    Generated = computed || baseType is "timestamp" or "rowversion",
                    SqlType = TypeText(type, B(r[4]), S(r[5]), L(r[6]), L(r[7]), L(r[8]))
                };
                if (B(r[23])) m.Warnings.Add($"{table.Name}.{col.Name}: CLR type {type} — its values are not dumped correctly.");
                table.Columns.Add(col);
                if (computed) { defs.Add($"{Q(col.Name)} AS {S(r[16])}{(B(r[17]) ? " PERSISTED" : "")}"); continue; }
                var sb = new StringBuilder(Q(col.Name)).Append(' ').Append(baseType is "timestamp" or "rowversion" ? "rowversion" : col.SqlType);
                if (B(r[21])) sb.Append(" SPARSE");
                if (!Null(r[10]) && !B(r[4])) sb.Append(" COLLATE ").Append(S(r[10]));
                if (col.Identity)
                {
                    sb.Append($" IDENTITY({S(r[12])},{S(r[13])})");
                    if (!Null(r[14])) table.After.Add($"DBCC CHECKIDENT ('{QN(table.Schema, table.Name).Replace("'", "''")}', RESEED, {S(r[14])}) WITH NO_INFOMSGS");
                }
                if (B(r[20])) sb.Append(" ROWGUIDCOL");
                sb.Append(col.Nullable ? " NULL" : " NOT NULL");
                if (!Null(r[18])) sb.Append($" CONSTRAINT {Q(S(r[18]))} DEFAULT {S(r[19])}");
                defs.Add(sb.ToString());
            }
            table.Create = $"CREATE TABLE {QN(table.Schema, table.Name)} (\n  {string.Join(",\n  ", defs)}\n)";
            m.Tables.Add(table);
        }
    }

    private async Task ReadIndexesAsync(DumpManifest m)
    {
        var res = await gate.QueryAsync(
            "SELECT SCHEMA_NAME(o.schema_id), o.name, o.type, i.index_id, i.name, i.type_desc, i.is_unique, i.is_primary_key, i.is_unique_constraint, " +
            "i.filter_definition, i.ignore_dup_key, i.is_disabled, ic.is_included_column, ic.is_descending_key, COL_NAME(ic.object_id, ic.column_id) " +
            "FROM sys.indexes i JOIN sys.objects o ON o.object_id = i.object_id JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id " +
            "WHERE o.is_ms_shipped = 0 AND o.type IN ('U', 'V') AND i.type IN (1, 2) AND i.is_hypothetical = 0 " +
            "ORDER BY SCHEMA_NAME(o.schema_id), o.name, i.index_id, ic.is_included_column, ic.key_ordinal, ic.index_column_id");
        var tables = m.Tables.ToDictionary(t => t.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var g in res.Rows.GroupBy(r => (S(r[0]), S(r[1]), L(r[3]))))
        {
            var f = g.First();
            string owner = QN(g.Key.Item1, g.Key.Item2), name = S(f[4]);
            bool isView = S(f[2]).Trim() == "V", clustered = S(f[5]) == "CLUSTERED";
            var keys = string.Join(", ", g.Where(r => !B(r[12])).Select(r => Q(S(r[14])) + (B(r[13]) ? " DESC" : "")));
            var incl = g.Where(r => B(r[12])).Select(r => Q(S(r[14]))).ToList();
            string sql;
            if (B(f[7]) || B(f[8]))
            {
                sql = $"ALTER TABLE {owner} ADD CONSTRAINT {Q(name)} {(B(f[7]) ? "PRIMARY KEY" : "UNIQUE")} {(clustered ? "CLUSTERED" : "NONCLUSTERED")} ({keys})" +
                      (B(f[10]) ? " WITH (IGNORE_DUP_KEY = ON)" : "");
                // The primary key goes with the table: rows are loaded into it.
                if (B(f[7]) && tables.TryGetValue(g.Key.Item1 + "." + g.Key.Item2, out var t))
                {
                    t.PrimaryKey = g.Where(r => !B(r[12])).Select(r => S(r[14])).ToList();
                    t.Create = t.Create.Substring(0, t.Create.Length - 2) +
                               $",\n  CONSTRAINT {Q(name)} PRIMARY KEY {(clustered ? "CLUSTERED" : "NONCLUSTERED")} ({keys})\n)";
                    continue;
                }
            }
            else
                sql = $"CREATE {(B(f[6]) ? "UNIQUE " : "")}{(clustered ? "CLUSTERED" : "NONCLUSTERED")} INDEX {Q(name)} ON {owner} ({keys})" +
                      (incl.Count > 0 ? $" INCLUDE ({string.Join(", ", incl)})" : "") +
                      (Null(f[9]) ? "" : " WHERE " + S(f[9])) + (B(f[10]) ? " WITH (IGNORE_DUP_KEY = ON)" : "");
            var obj = new DumpObject { Kind = isView ? "viewIndex" : "index", Name = $"{g.Key.Item2}.{name}", Sql = sql };
            m.Objects.Add(obj);
            if (B(f[11])) m.Objects.Add(new DumpObject { Kind = "after", Name = $"{g.Key.Item2}.{name} disable", Sql = $"ALTER INDEX {Q(name)} ON {owner} DISABLE" });
        }
    }

    private async Task ReadChecksAsync(DumpManifest m)
    {
        var res = await gate.QueryAsync(
            "SELECT SCHEMA_NAME(t.schema_id), t.name, cc.name, cc.definition, cc.is_disabled, cc.is_not_trusted FROM sys.check_constraints cc " +
            "JOIN sys.tables t ON t.object_id = cc.parent_object_id WHERE t.is_ms_shipped = 0");
        foreach (var r in res.Rows)
        {
            var owner = QN(S(r[0]), S(r[1]));
            bool trusted = !B(r[4]) && !B(r[5]);
            m.Objects.Add(new DumpObject
            {
                Kind = "check", Name = $"{S(r[1])}.{S(r[2])}",
                Sql = $"ALTER TABLE {owner} WITH {(trusted ? "CHECK" : "NOCHECK")} ADD CONSTRAINT {Q(S(r[2]))} CHECK {S(r[3])}"
            });
            if (B(r[4])) m.Objects.Add(new DumpObject { Kind = "after", Name = $"{S(r[2])} disable", Sql = $"ALTER TABLE {owner} NOCHECK CONSTRAINT {Q(S(r[2]))}" });
        }
    }

    private async Task ReadForeignKeysAsync(DumpManifest m)
    {
        var res = await gate.QueryAsync(
            "SELECT fk.object_id, SCHEMA_NAME(p.schema_id), p.name, fk.name, SCHEMA_NAME(r.schema_id), r.name, fk.delete_referential_action_desc, " +
            "fk.update_referential_action_desc, fk.is_disabled, fk.is_not_trusted, COL_NAME(fkc.parent_object_id, fkc.parent_column_id), " +
            "COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id), fk.is_not_for_replication " +
            "FROM sys.foreign_keys fk JOIN sys.tables p ON p.object_id = fk.parent_object_id JOIN sys.tables r ON r.object_id = fk.referenced_object_id " +
            "JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id WHERE p.is_ms_shipped = 0 ORDER BY fk.object_id, fkc.constraint_column_id");
        foreach (var g in res.Rows.GroupBy(r => L(r[0])))
        {
            var f = g.First();
            var owner = QN(S(f[1]), S(f[2]));
            string Action(string s) => s.Replace('_', ' ');
            var body = $"CONSTRAINT {Q(S(f[3]))} FOREIGN KEY ({string.Join(", ", g.Select(r => Q(S(r[10]))))}) REFERENCES {QN(S(f[4]), S(f[5]))} " +
                       $"({string.Join(", ", g.Select(r => Q(S(r[11]))))}) ON DELETE {Action(S(f[6]))} ON UPDATE {Action(S(f[7]))}" + (B(f[12]) ? " NOT FOR REPLICATION" : "");
            bool trusted = !B(f[8]) && !B(f[9]);
            m.Objects.Add(new DumpObject
            {
                Kind = "foreignKey", Name = $"{S(f[2])}.{S(f[3])}",
                Sql = $"ALTER TABLE {owner} WITH {(trusted ? "CHECK" : "NOCHECK")} ADD {body}",
                Fallback = trusted ? $"ALTER TABLE {owner} WITH NOCHECK ADD {body}" : null
            });
            if (B(f[8])) m.Objects.Add(new DumpObject { Kind = "after", Name = $"{S(f[3])} disable", Sql = $"ALTER TABLE {owner} NOCHECK CONSTRAINT {Q(S(f[3]))}" });
        }
    }

    private async Task ReadModulesAsync(DumpManifest m)
    {
        var res = await gate.QueryAsync(
            "SELECT SCHEMA_NAME(o.schema_id), o.name, o.type, m.definition, m.uses_ansi_nulls, m.uses_quoted_identifier, OBJECT_SCHEMA_NAME(o.parent_object_id), " +
            "OBJECT_NAME(o.parent_object_id), tr.is_disabled FROM sys.sql_modules m JOIN sys.objects o ON o.object_id = m.object_id " +
            "LEFT JOIN sys.triggers tr ON tr.object_id = o.object_id WHERE o.is_ms_shipped = 0 AND o.type IN ('V', 'P', 'FN', 'IF', 'TF', 'TR') ORDER BY o.create_date, o.object_id");
        foreach (var r in res.Rows)
        {
            var name = S(r[1]);
            if (Null(r[3])) { m.Warnings.Add($"{name}: encrypted module, not dumped."); continue; }
            m.Objects.Add(new DumpObject { Kind = "module", Name = name, Sql = WithSet(S(r[3]), B(r[4]), B(r[5])), Retry = true });
            if (S(r[2]).Trim() == "TR" && B(r[8]))
                m.Objects.Add(new DumpObject { Kind = "after", Name = $"{name} disable", Sql = $"DISABLE TRIGGER {QN(S(r[0]), name)} ON {QN(S(r[6]), S(r[7]))}" });
        }
        var dbTriggers = await gate.QueryAsync(
            "SELECT t.name, m.definition, t.is_disabled, m.uses_ansi_nulls, m.uses_quoted_identifier FROM sys.triggers t " +
            "JOIN sys.sql_modules m ON m.object_id = t.object_id WHERE t.parent_class = 0 AND t.is_ms_shipped = 0");
        foreach (var r in dbTriggers.Rows)
        {
            if (Null(r[1])) { m.Warnings.Add($"{S(r[0])}: encrypted database trigger, not dumped."); continue; }
            m.Objects.Add(new DumpObject { Kind = "dbTrigger", Name = S(r[0]), Sql = WithSet(S(r[1]), B(r[3]), B(r[4])), Retry = true });
            if (B(r[2])) m.Objects.Add(new DumpObject { Kind = "after", Name = $"{S(r[0])} disable", Sql = $"DISABLE TRIGGER {Q(S(r[0]))} ON DATABASE" });
        }
    }

    /// <summary>A module keeps the ANSI_NULLS / QUOTED_IDENTIFIER it was created with; the restorer runs the SET lines first.</summary>
    private static string WithSet(string definition, bool ansiNulls, bool quotedId) =>
        $"--cst:set ANSI_NULLS {(ansiNulls ? "ON" : "OFF")};QUOTED_IDENTIFIER {(quotedId ? "ON" : "OFF")}\n" + definition;

    private async Task ReadSynonymsAsync(DumpManifest m)
    {
        var res = await gate.QueryAsync("SELECT SCHEMA_NAME(schema_id), name, base_object_name FROM sys.synonyms");
        foreach (var r in res.Rows)
            m.Objects.Add(new DumpObject { Kind = "synonym", Name = S(r[1]), Sql = $"CREATE SYNONYM {QN(S(r[0]), S(r[1]))} FOR {S(r[2])}" });
    }

    private async Task WarnUnsupportedAsync(DumpManifest m)
    {
        var res = await gate.QueryAsync(
            "SELECT 'columnstore index ' + OBJECT_NAME(object_id) + '.' + name FROM sys.indexes WHERE type IN (5, 6) AND OBJECTPROPERTY(object_id, 'IsMsShipped') = 0 " +
            "UNION ALL SELECT 'XML/spatial index ' + OBJECT_NAME(object_id) + '.' + name FROM sys.indexes WHERE type IN (3, 4) AND OBJECTPROPERTY(object_id, 'IsMsShipped') = 0 " +
            "UNION ALL SELECT 'full-text index on ' + OBJECT_NAME(object_id) FROM sys.fulltext_indexes " +
            "UNION ALL SELECT 'CLR assembly ' + name FROM sys.assemblies WHERE is_user_defined = 1 " +
            "UNION ALL SELECT 'database user/role ' + name FROM sys.database_principals WHERE principal_id > 4 AND is_fixed_role = 0 AND name <> 'public' " +
            "UNION ALL SELECT CAST(COUNT(*) AS nvarchar(20)) + ' explicit permissions' FROM sys.database_permissions WHERE grantee_principal_id > 4 HAVING COUNT(*) > 0 " +
            "UNION ALL SELECT 'user statistics ' + OBJECT_NAME(s.object_id) + '.' + s.name FROM sys.stats s WHERE s.user_created = 1 AND OBJECTPROPERTY(s.object_id, 'IsMsShipped') = 0 " +
            "UNION ALL SELECT 'partitioned table ' + OBJECT_NAME(object_id) FROM sys.partitions WHERE partition_number = 2 AND OBJECTPROPERTY(object_id, 'IsMsShipped') = 0");
        foreach (var r in res.Rows) m.Warnings.Add($"Not dumped: {S(r[0])}.");
    }
}
