using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cst.Dump;

/// <summary>
/// Writes rows as ndjson (one JSON array per line) through one small buffer. A long string or a file is encoded in
/// pieces, so its size costs no memory here; Utf8JsonWriter holds a whole value, takes up to 12 bytes per character
/// for escaping and refuses strings above ~166 million characters (a file of ~125 MB in base64).
/// </summary>
internal sealed class RowWriter(Stream output)
{
    private const int Spill = 64 * 1024;
    /// <summary>Characters escaped at once; one can become up to 12 (a surrogate pair as two \uXXXX).</summary>
    private const int CharPiece = 4096;
    /// <summary>Bytes of a file encoded at once: a multiple of 3, so the base64 pieces join without padding.</summary>
    private const int BytePiece = 3 * 4096;

    private static readonly JavaScriptEncoder Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
    private static readonly byte[] NewLine = Encoding.UTF8.GetBytes(Environment.NewLine);

    private readonly MemoryStream _buffer = new(Spill * 2);
    private readonly char[] _in = new char[CharPiece];
    private readonly char[] _chars = new char[CharPiece * 12];
    private readonly byte[] _bytes = new byte[CharPiece * 12 * 3];
    private Utf8JsonWriter? _json;
    private long _written;

    /// <summary>Writes one row and returns its size in bytes.</summary>
    public long Write(JsonArray row)
    {
        long before = _written + _buffer.Length;
        _buffer.WriteByte((byte)'[');
        for (int i = 0; i < row.Count; i++)
        {
            if (i > 0) _buffer.WriteByte((byte)',');
            Value(row[i]);
        }
        _buffer.WriteByte((byte)']');
        _buffer.Write(NewLine, 0, NewLine.Length);
        SpillIfFull();
        return _written + _buffer.Length - before;
    }

    /// <summary>Sends what is left in the buffer; the stream stays open.</summary>
    public void Finish()
    {
        _written += _buffer.Length;
        _buffer.WriteTo(output);
        _buffer.SetLength(0);
    }

    private void SpillIfFull()
    {
        if (_buffer.Length >= Spill) Finish();
    }

    private void Value(JsonNode? node)
    {
        switch (node is JsonValue v ? v.GetValue<object>() : null)
        {
            case string s: Text(s); return;
            case byte[] b: Base64(b); return;
            case JsonElement { ValueKind: JsonValueKind.String } e:
#if NET9_0_OR_GREATER
                Raw(System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(e)); // the answer's own bytes, not decoded
#else
                Text(e.GetString()!);
#endif
                return;
        }
        // Numbers, true/false and null: short, as JsonNode writes them.
        _json ??= new Utf8JsonWriter(_buffer);
        if (node == null) _json.WriteNullValue(); else node.WriteTo(_json);
        _json.Flush();
        _json.Reset();
    }

#if NET9_0_OR_GREATER
    private void Raw(ReadOnlySpan<byte> json)
    {
        if (json.Length <= Spill) { _buffer.Write(json); SpillIfFull(); return; }
        Finish();
        output.Write(json);
        _written += json.Length;
    }
#endif

    private void Text(string s)
    {
        _buffer.WriteByte((byte)'"');
        for (int i = 0; i < s.Length;)
        {
            int n = Math.Min(CharPiece, s.Length - i);
            if (i + n < s.Length && char.IsHighSurrogate(s[i + n - 1])) n--; // a surrogate pair stays in one piece
            s.CopyTo(i, _in, 0, n);
            Encoder.Encode(new ReadOnlySpan<char>(_in, 0, n), _chars, out _, out int chars);
            _buffer.Write(_bytes, 0, Encoding.UTF8.GetBytes(_chars, 0, chars, _bytes, 0));
            SpillIfFull();
            i += n;
        }
        _buffer.WriteByte((byte)'"');
    }

    private void Base64(byte[] b)
    {
        _buffer.WriteByte((byte)'"');
        for (int i = 0; i < b.Length; i += BytePiece)
        {
            int chars = Convert.ToBase64CharArray(b, i, Math.Min(BytePiece, b.Length - i), _chars, 0);
            _buffer.Write(_bytes, 0, Encoding.UTF8.GetBytes(_chars, 0, chars, _bytes, 0));
            SpillIfFull();
        }
        _buffer.WriteByte((byte)'"');
    }
}
