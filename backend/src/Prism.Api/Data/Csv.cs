using System.Text;

namespace Prism.Api.Data;

/// <summary>Minimal RFC 4180 CSV reader (quoted fields, escaped quotes, newlines inside quotes).</summary>
public static class Csv
{
    public static List<string> ParseLine(string line) => ReadRecord(new StringReader(line)) ?? new List<string>();

    public static List<string>? ReadRecord(TextReader r)
    {
        if (r.Peek() < 0) return null;
        var fields = new List<string>();
        var sb = new StringBuilder();
        var inQuotes = false;
        while (true)
        {
            var c = r.Read();
            if (c < 0) { fields.Add(sb.ToString()); return fields; }
            var ch = (char)c;
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (r.Peek() == '"') { r.Read(); sb.Append('"'); }
                    else inQuotes = false;
                }
                else sb.Append(ch);
            }
            else if (ch == '"') inQuotes = true;
            else if (ch == ',') { fields.Add(sb.ToString()); sb.Clear(); }
            else if (ch == '\r') { if (r.Peek() == '\n') r.Read(); fields.Add(sb.ToString()); return fields; }
            else if (ch == '\n') { fields.Add(sb.ToString()); return fields; }
            else sb.Append(ch);
        }
    }
}
