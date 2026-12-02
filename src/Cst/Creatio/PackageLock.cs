using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cst.Creatio;

/// <summary>One package whose lock state cst changed (or left alone: <see cref="Changed"/> false).</summary>
public sealed record LockChange(string Name, Guid UId, string Before, string After, string How)
{
    public bool Changed => How != "none";
}

/// <summary>
/// Makes packages writable for the designers and locks them again.
///
/// Creatio lets the designers and ImportWorkspaceItem change a package only when it is not "foreign"
/// (PackageDBProvider.GetIsPackageForeign, decompiled 10.0.0.801): SysPackage.Maintainer equals the "Maintainer"
/// system setting AND SysPackage.InstallType is 0. Otherwise: "created by a third-party publisher or installed from
/// a file archive". So unlocking means changing both, and locking again means putting both back.
///
/// Unlock: Creatio's own hotfix mode (PackageService/StartPackageHotfix, exists on 8.3 and 10.0) sets the current
/// Maintainer and InstallType 0, keeps the originals in SysPackageHotfixInfo and refreshes the session's package
/// editability cache; FinishPackageHotfix puts the originals back. Cores without it (404) fall back to a temporary
/// SQL script (CstTmp_*, in an editable host package) that does the same and keeps the originals in a marker at the
/// start of SysPackage.Description. DataService itself refuses to update SysPackage.
/// Lock of a package that was not unlocked this way: InstallType 1 by SQL (Maintainer unchanged).
/// </summary>
public sealed class PackageLock(CreatioClient client)
{
    private const string MaintainerSetting = "Maintainer";
    private static readonly Regex Marker = new(@"^\{cst-unlocked maintainer=""((?:[^""]|"""")*)"" installType=(\d+)\} ?", RegexOptions.Compiled);

    private sealed record Pkg(Guid Id, Guid UId, string Name, string Maintainer, int InstallType, string Description, bool UnderHotfix)
    {
        public string State(string current) => InstallType == 0 && Maintainer == current
            ? "unlocked" + (UnderHotfix ? " (hotfix)" : "")
            : $"locked (InstallType {InstallType}, Maintainer {Maintainer})";
    }

    /// <summary>The "Maintainer" system setting: packages of this maintainer with InstallType 0 are writable.</summary>
    public static async Task<string> GetCurrentMaintainerAsync(CreatioClient client)
    {
        var json = await client.PostJsonAsync("DataService/json/SyncReply/QuerySysSettings",
            new JsonObject { ["sysSettingsNameCollection"] = new JsonArray(MaintainerSetting) });
        var value = json?["values"]?[MaintainerSetting]?["value"]?.ToString();
        if (string.IsNullOrWhiteSpace(value)) throw new CreatioException($"The \"{MaintainerSetting}\" system setting is empty or unreadable on {client.Url}.");
        return value;
    }

    /// <summary>Writable for the designers: the current maintainer's package with InstallType 0.</summary>
    public static bool IsWritable(PackageInfo p, string currentMaintainer) => p.InstallType == 0 && p.Maintainer == currentMaintainer;

    /// <summary>Makes the packages writable (see the class summary). Already writable ones are left alone.</summary>
    public async Task<List<LockChange>> UnlockAsync(IEnumerable<string> names, string? hostPackage = null)
    {
        var current = await GetCurrentMaintainerAsync(client);
        var pkgs = await LoadAsync(names);
        var result = new List<LockChange>();
        var sqlFallback = new List<Pkg>();
        // Unknown until the first call. CST_NO_HOTFIX=1 forces the SQL path (to test what cores without hotfix mode get).
        bool? hotfix = Environment.GetEnvironmentVariable("CST_NO_HOTFIX") == "1" ? false : null;
        foreach (var p in pkgs)
        {
            if (p.InstallType == 0 && p.Maintainer == current) { result.Add(new(p.Name, p.UId, p.State(current), p.State(current), "none")); continue; }
            if (hotfix != false)
            {
                Log.Info($"Unlocking {p.Name} (Creatio hotfix mode: StartPackageHotfix)...");
                var (found, error) = await HotfixAsync("StartPackageHotfix", p.UId);
                hotfix = found;
                if (found && error != null) throw new CreatioException($"StartPackageHotfix({p.Name}): {error}");
                if (found) { result.Add(new(p.Name, p.UId, p.State(current), "", "hotfix")); continue; }
                Log.Info("  this core has no PackageService/StartPackageHotfix; using a temporary SQL script instead.");
            }
            sqlFallback.Add(p);
        }
        if (sqlFallback.Count > 0)
        {
            await RunSqlAsync(sqlFallback, hostPackage, "Unlocking", p =>
            {
                // Keep the originals in a marker (once: an older marker means it is already recorded).
                var desc = Marker.IsMatch(p.Description) ? p.Description
                    : $"{{cst-unlocked maintainer=\"{p.Maintainer.Replace("\"", "\"\"")}\" installType={p.InstallType}}} {p.Description}";
                return [("InstallType", "0"), ("Maintainer", Str(current)), ("Description", Str(desc))];
            });
            result.AddRange(sqlFallback.Select(p => new LockChange(p.Name, p.UId, p.State(current), "", "sql")));
        }
        return await VerifyAsync(result, current, p => p.InstallType == 0 && p.Maintainer == current, "unlocked");
    }

    /// <summary>
    /// Locks the packages again: finishes Creatio's hotfix (originals back) or undoes cst's SQL unlock (originals
    /// from the Description marker); a package unlocked otherwise gets InstallType 1. Locked ones are left alone.
    /// </summary>
    public async Task<List<LockChange>> LockAsync(IEnumerable<string> names, string? hostPackage = null)
    {
        var current = await GetCurrentMaintainerAsync(client);
        var pkgs = await LoadAsync(names);
        var result = new List<LockChange>();
        var sql = new List<Pkg>();
        foreach (var p in pkgs)
        {
            if (p.UnderHotfix)
            {
                Log.Info($"Locking {p.Name} (Creatio hotfix mode: FinishPackageHotfix)...");
                var (found, error) = await HotfixAsync("FinishPackageHotfix", p.UId);
                if (!found || error != null) throw new CreatioException($"FinishPackageHotfix({p.Name}): {error ?? "service not found"}");
                result.Add(new(p.Name, p.UId, p.State(current), "", "hotfix"));
            }
            else if (Marker.IsMatch(p.Description) || p.InstallType == 0) sql.Add(p);
            else result.Add(new(p.Name, p.UId, p.State(current), p.State(current), "none"));
        }
        if (sql.Count > 0)
        {
            await RunSqlAsync(sql, hostPackage, "Locking", p =>
            {
                var m = Marker.Match(p.Description);
                if (!m.Success) return [("InstallType", "1")];
                return [("InstallType", m.Groups[2].Value), ("Maintainer", Str(m.Groups[1].Value.Replace("\"\"", "\""))),
                    ("Description", Str(p.Description.Substring(m.Length)))];
            });
            result.AddRange(sql.Select(p => new LockChange(p.Name, p.UId, p.State(current), "", "sql")));
        }
        return await VerifyAsync(result, current, p => !p.UnderHotfix && !Marker.IsMatch(p.Description) && !(p.InstallType == 0 && p.Maintainer == current), "locked");
    }

    private async Task<List<LockChange>> VerifyAsync(List<LockChange> changes, string current, Func<Pkg, bool> ok, string what)
    {
        if (!changes.Any(c => c.Changed)) return changes;
        var now = (await LoadAsync(changes.Select(c => c.Name))).ToDictionary(p => p.UId);
        var failed = changes.Where(c => c.Changed && !ok(now[c.UId])).ToList();
        if (failed.Count > 0)
            throw new CreatioException($"Still not {what}: {string.Join("; ", failed.Select(c => $"{c.Name} — {now[c.UId].State(current)}"))}.");
        return changes.Select(c => c with { After = now[c.UId].State(current) }).ToList();
    }

    /// <summary>PackageService hotfix call. found = false when the core has no such service (404).</summary>
    private async Task<(bool Found, string? Error)> HotfixAsync(string method, Guid uId)
    {
        var (status, body) = await client.RawPostAsync($"ServiceModel/PackageService.svc/{method}", new JsonObject { ["uId"] = uId.ToString() }.ToJsonString());
        if (status == 404) return (false, null);
        JsonNode? json = null;
        try { json = JsonNode.Parse(body); } catch (System.Text.Json.JsonException) { }
        if (status >= 200 && status < 300 && json?["success"]?.GetValue<bool>() == true) return (true, null);
        return (true, json?["errorInfo"]?["message"]?.ToString() ?? $"HTTP {status}: {body}");
    }

    private async Task RunSqlAsync(List<Pkg> pkgs, string? hostPackage, string verb, Func<Pkg, (string Column, string Value)[]> set)
    {
        var engine = client.DbEngineType;
        if (engine is not (0 or 2)) throw new ArgumentException($"Locking/unlocking packages by SQL is not implemented for DB engine {engine} (MSSql and PostgreSql only).");
        string Q(string id) => engine == 0 ? $"[{id}]" : $"\"{id}\"";
        var sql = string.Join("\n", pkgs.Select(p =>
            $"UPDATE {Q("SysPackage")} SET {string.Join(", ", set(p).Select(s => $"{Q(s.Column)} = {(engine == 0 && s.Value.StartsWith("'") ? "N" : "")}{s.Value}"))} WHERE {Q("Id")} = '{p.Id}';"));
        var host = await PickHostAsync(hostPackage, pkgs.Select(p => p.Name));
        Log.Info($"{verb} {string.Join(", ", pkgs.Select(p => p.Name))} (temporary SQL script in {host.Name})...");
        if (await client.RunTemporarySqlAsync(host.UId, sql, engine) is { } notDeleted) Log.Warn(notDeleted);
    }

    private static string Str(string s) => "'" + s.Replace("'", "''") + "'";

    /// <summary>
    /// The package that holds the temporary SQL script: <paramref name="name"/> if given, else Custom, else any writable
    /// package. Never one being changed (a script left in a package that becomes locked could not be deleted).
    /// </summary>
    private async Task<PackageInfo> PickHostAsync(string? name, IEnumerable<string> changing)
    {
        var current = await GetCurrentMaintainerAsync(client);
        var packages = await new Catalog(client).LoadPackagesAsync();
        var skip = changing.ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Ok(PackageInfo p) => IsWritable(p, current) && !skip.Contains(p.Name);
        if (name != null)
        {
            var p = packages.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException($"Host package {name} not found.");
            if (!Ok(p)) throw new ArgumentException($"Host package {name} must be writable (Maintainer {current}, InstallType 0) and not one of the packages being locked/unlocked.");
            return p;
        }
        return packages.FirstOrDefault(p => p.Name.Equals("Custom", StringComparison.OrdinalIgnoreCase) && Ok(p))
            ?? packages.Where(Ok).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault()
            ?? throw new ArgumentException($"No writable package (Maintainer {current}, InstallType 0) to hold the temporary SQL script; pass --host <package>.");
    }

    private async Task<List<Pkg>> LoadAsync(IEnumerable<string> names)
    {
        var wanted = names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var rows = await client.SelectAsync(Select("SysPackage", ["Id", "UId", "Name", "Maintainer", "InstallType", "Description"]));
        var byName = rows.GroupBy(r => r["Name"]?.ToString() ?? "", StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var unknown = wanted.Where(n => !byName.ContainsKey(n)).ToList();
        if (unknown.Count > 0) throw new ArgumentException($"Package(s) not found on {client.Url}: {string.Join(", ", unknown)}.");
        HashSet<Guid> underHotfix = [];
        try
        {
            foreach (var r in await client.SelectAsync(Select("SysPackageHotfixInfo", ["Package.UId", "IsUnderHotfix"])))
                if (r["IsUnderHotfix"]?.GetValue<bool>() == true && Guid.TryParse(r["Package.UId"]?.ToString(), out var g)) underHotfix.Add(g);
        }
        catch (CreatioException ex) { Log.Debug($"SysPackageHotfixInfo: {ex.Message}"); } // cores without hotfix mode
        return wanted.Select(n => byName[n]).Select(r => new Pkg(Guid.Parse(r["Id"]!.ToString()), Guid.Parse(r["UId"]!.ToString()),
            r["Name"]!.ToString(), r["Maintainer"]?.ToString() ?? "", r["InstallType"]?.GetValue<int>() ?? 0, r["Description"]?.ToString() ?? "",
            underHotfix.Contains(Guid.Parse(r["UId"]!.ToString())))).ToList();
    }

    private static JsonObject Select(string schema, string[] columns)
    {
        var items = new JsonObject();
        foreach (var c in columns) items[c] = new JsonObject { ["Expression"] = new JsonObject { ["ExpressionType"] = 0, ["ColumnPath"] = c } };
        return new JsonObject { ["RootSchemaName"] = schema, ["OperationType"] = 0, ["AllColumns"] = false, ["Columns"] = new JsonObject { ["Items"] = items } };
    }
}
