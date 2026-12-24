using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cst.Data;

namespace Cst.Dump;

/// <summary>
/// The database dump archive: data/&lt;schema&gt;.&lt;table&gt;/NNNNNN.ndjson (one JSON array per row, columns in the order of
/// <see cref="DumpTable.LoadColumns"/>), plan.txt and manifest.json (written last). Rows are streamed: the dump never holds
/// a whole table in memory.
/// </summary>
public sealed class DumpArchiveWriter : IDisposable
{
    public const int RowsPerFile = 50000;
    public const long BytesPerFile = 128L * 1024 * 1024;

    private readonly ZipArchive _zip;
    private Stream? _file;
    private RowWriter? _rows;
    private DumpTable? _table;
    private long _fileRows, _fileBytes;

    public DumpArchiveWriter(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (File.Exists(path)) File.Delete(path);
        _zip = ZipFile.Open(path, ZipArchiveMode.Create);
    }

    public void BeginTable(DumpTable table)
    {
        EndTable();
        _table = table;
        table.Files.Clear();
        table.Rows = 0;
    }

    public void Write(JsonArray row)
    {
        if (_table == null) throw new InvalidOperationException("BeginTable first.");
        if (_file == null || _rows == null || _fileRows >= RowsPerFile || _fileBytes >= BytesPerFile)
        {
            CloseFile();
            var name = $"data/{_table.Schema}.{_table.Name}/{_table.Files.Count + 1:D6}.ndjson";
            _table.Files.Add(name);
            _file = _zip.CreateEntry(name, CompressionLevel.Fastest).Open();
            _rows = new RowWriter(_file);
            _fileRows = _fileBytes = 0;
        }
        _fileBytes += _rows.Write(row);
        _fileRows++;
        _table.Rows++;
    }

    private void CloseFile()
    {
        if (_file == null) return;
        try { _rows?.Finish(); }
        finally
        {
            _rows = null;
            _file.Dispose();
            _file = null;
        }
    }

    public void EndTable()
    {
        CloseFile();
        _table = null;
    }

    /// <summary>Writes the extended properties and drops them from memory (200 000+ on a Creatio database): before the rows.</summary>
    public void WriteExtendedProperties(DumpManifest manifest)
    {
        EndTable();
        if (manifest.ExtendedProperties.Count == 0) return;
        manifest.ExtendedPropertiesFile = "schema/extended-properties.ndjson";
        using (var w = new StreamWriter(_zip.CreateEntry(manifest.ExtendedPropertiesFile, CompressionLevel.Optimal).Open(), new UTF8Encoding(false)))
            foreach (var p in manifest.ExtendedProperties) w.WriteLine(JsonSerializer.Serialize(p.ToArray()));
        manifest.ExtendedProperties = [];
    }

    public void Finish(DumpManifest manifest)
    {
        WriteExtendedProperties(manifest);
        using (var w = new StreamWriter(_zip.CreateEntry("plan.txt").Open(), new UTF8Encoding(false))) w.Write(manifest.Plan);
        using (var w = new StreamWriter(_zip.CreateEntry("manifest.json").Open(), new UTF8Encoding(false)))
            w.Write(JsonSerializer.Serialize(manifest, DataArchive.Json));
    }

    public void Dispose()
    {
        CloseFile();
        _zip.Dispose();
    }
}

public static class DumpArchive
{
    public static DumpManifest ReadManifest(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry("manifest.json") ?? throw new FormatException($"{path}: no manifest.json (an unfinished dump?).");
        using var r = new StreamReader(entry.Open(), Encoding.UTF8);
        var m = JsonSerializer.Deserialize<DumpManifest>(r.ReadToEnd(), DataArchive.Json) ?? throw new FormatException($"{path}: bad manifest.");
        if (m.Kind != "db-dump") throw new FormatException($"{path} is not a database dump (kind '{m.Kind}').");
        if (m.Format > 1) throw new FormatException($"{path}: dump format {m.Format} is newer than this cst understands (1).");
        return m;
    }

    public static IEnumerable<ExtendedProperty> ReadExtendedProperties(ZipArchive zip, DumpManifest m)
    {
        if (m.ExtendedPropertiesFile == null) yield break;
        var entry = zip.GetEntry(m.ExtendedPropertiesFile) ?? throw new FormatException($"{m.ExtendedPropertiesFile} is missing in the dump.");
        using var r = new StreamReader(entry.Open(), Encoding.UTF8);
        string? line;
        while ((line = r.ReadLine()) != null)
            if (line.Length > 0) yield return ExtendedProperty.FromArray(JsonSerializer.Deserialize<string?[]>(line)!);
    }

    /// <summary>Rows of one table, streamed file by file.</summary>
    public static IEnumerable<JsonArray> ReadRows(ZipArchive zip, DumpTable table)
    {
        foreach (var file in table.Files)
        {
            var entry = zip.GetEntry(file) ?? throw new FormatException($"{file} is missing in the dump.");
            using var r = new StreamReader(entry.Open(), Encoding.UTF8);
            string? line;
            while ((line = r.ReadLine()) != null)
                if (line.Length > 0) yield return (JsonArray)JsonNode.Parse(line)!;
        }
    }
}
