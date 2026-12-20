using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.VisualBasic.FileIO;

namespace Wayu;

internal static class TermFiles
{
    const string Header = "Id,Category,Chinese,English,Japanese,ZhAliases,EnAliases,JaAliases,HongKong,Japan,Incoming,Outgoing,Hotword,Enabled";
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    internal static string Write(GameTerm[] terms, bool csv)
    {
        if (!csv) return JsonSerializer.Serialize(terms, Json);
        var sb = new StringBuilder().AppendLine(Header);
        foreach (var t in terms)
        {
            string[] fields = [t.Id,t.Category,t.Chinese,t.English,t.Japanese,t.ZhAliases,t.EnAliases,t.JaAliases,
                t.HongKong.ToString(),t.Japan.ToString(),t.Incoming.ToString(),t.Outgoing.ToString(),t.Hotword.ToString(),t.Enabled.ToString()];
            sb.AppendLine(string.Join(',', fields.Select(Quote)));
        }
        return sb.ToString();
    }

    static string Quote(string value)
    {
        // Avoid spreadsheet evaluation of formula-looking user entries.
        if (value.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@' or '\'') value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    static IEnumerable<GameTerm> ParseCsv(string raw)
    {
        using var parser = new TextFieldParser(new StringReader(raw));
        parser.SetDelimiters(",");
        if (!Header.Split(',').SequenceEqual(parser.ReadFields() ?? [])) throw new InvalidDataException();
        while (!parser.EndOfData)
        {
            var f = parser.ReadFields()?.Select(x => x.StartsWith('\'') ? x[1..] : x).ToArray();
            if (f?.Length != 14) throw new InvalidDataException();
            yield return new(f[0], f[1], f[2], f[3], f[4], f[5], f[6], f[7], bool.Parse(f[8]), bool.Parse(f[9]),
                bool.Parse(f[10]), bool.Parse(f[11]), bool.Parse(f[12]), bool.Parse(f[13]));
        }
    }

    internal static GameTerm[] Read(string raw, bool csv)
    {
        var terms = csv ? ParseCsv(raw).ToArray() : JsonSerializer.Deserialize<GameTerm[]>(raw);
        if (terms == null || terms.Length > 2000 || terms.Any(t => t?.Valid() != true) ||
            terms.DistinctBy(t => t.Id).Count() != terms.Length) throw new InvalidDataException();
        return terms;
    }
}
