using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ClosedXML.Excel;

namespace FileConverter.Infrastructure.Documents;

public static class DataWriters
{
    public static readonly JsonSerializerOptions CompactJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions IndentedJson = new(CompactJson) { WriteIndented = true };

    public static void WriteJson(DataBook book, string path) =>
        File.WriteAllText(path, book.Tree?.ToJsonString(IndentedJson) ?? "null");

    /// <summary>One file, or one per sheet when there are several: these formats hold a single table.</summary>
    public static IReadOnlyList<string> WriteDelimited(DataBook book, string path, char separator)
    {
        // Excel only recognises UTF-8 in a CSV file when it starts with a byte order mark.
        return ForEachSheet(book, path, (sheet, file) =>
        {
            using var writer = new StreamWriter(file, false, new UTF8Encoding(separator == ','));
            foreach (var row in sheet.Rows.Prepend(sheet.Header))
            {
                var cells = Enumerable.Range(0, sheet.ColumnCount).Select(c => Quote(c < row.Count ? row[c].Raw : ""));
                writer.Write(string.Join(separator, cells) + "\r\n");
            }
        });

        string Quote(string s) => s.IndexOfAny(new[] { separator, '"', '\n', '\r' }) >= 0 || s != s.Trim() ? $"\"{s.Replace("\"", "\"\"")}\"" : s;
    }

    private static IReadOnlyList<string> ForEachSheet(DataBook book, string path, Action<DataTableSheet, string> write)
    {
        var outputs = new List<string>();
        foreach (var sheet in book.Sheets)
        {
            var file = path;
            if (book.Sheets.Count > 1)
            {
                var safeName = string.Concat(sheet.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
                file = Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)} - {safeName}{Path.GetExtension(path)}");
                for (int n = 2; outputs.Contains(file, StringComparer.OrdinalIgnoreCase); n++)
                    file = Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)} - {safeName} {n}{Path.GetExtension(path)}");
            }
            write(sheet, file);
            outputs.Add(file);
        }
        return outputs;
    }

    public static IReadOnlyList<string> WriteXlsx(DataBook book, string path)
    {
        using var workbook = new XLWorkbook();
        foreach (var sheet in book.Sheets)
        {
            var name = Regex.Replace(sheet.Name, @"[\[\]\*\?/\\:]", "_").Trim('\'', ' ');
            name = name.Length == 0 ? "Data" : name[..Math.Min(name.Length, 28)];
            var unique = name;
            for (int n = 2; workbook.Worksheets.Contains(unique); n++) unique = $"{name} {n}";

            var ws = workbook.Worksheets.Add(unique);
            for (int c = 0; c < sheet.Header.Count; c++) SetCell(ws.Cell(1, c + 1), sheet.Header[c]);
            for (int r = 0; r < sheet.Rows.Count; r++)
                for (int c = 0; c < sheet.Rows[r].Count; c++) SetCell(ws.Cell(r + 2, c + 1), sheet.Rows[r][c]);
            ws.Row(1).Style.Font.Bold = true;
            ws.SheetView.FreezeRows(1);
            ws.Columns().AdjustToContents(1, Math.Min(sheet.Rows.Count + 1, 200), 6.0, 60.0);
        }
        workbook.SaveAs(path);
        return new[] { path };

        static void SetCell(IXLCell cell, DataCell data)
        {
            switch (data.Value)
            {
                case null or "": return;
                case bool b: cell.Value = b; return;
                case decimal d: cell.Value = d; return;
                case double d: cell.Value = d; return;
                case int i: cell.Value = i; return;
                case DateTime t: cell.Value = t; return;
                case string s when DateTime.TryParseExact(s, "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var date) && date.Year >= 1900:
                    cell.Value = date;
                    cell.Style.DateFormat.Format = "yyyy-mm-dd";
                    return;
                default: cell.Value = Clean(data.Raw)[..Math.Min(Clean(data.Raw).Length, 32767)]; return;
            }
        }
    }

    private static string Clean(string s) => s.All(XmlConvert.IsXmlChar) ? s : new string(s.Where(XmlConvert.IsXmlChar).ToArray());

    // ---------------------------------------------------------------- XML

    public static void WriteXml(DataBook book, string path)
    {
        var tree = book.Tree;
        XElement root;
        if (tree is JsonObject { Count: 1 } single && single.First().Value is JsonObject inner)
        {
            root = new XElement(ElementName(single.First().Key));
            Fill(root, inner);
        }
        else
        {
            root = new XElement("root");
            Fill(root, tree);
        }

        using var writer = XmlWriter.Create(path, new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false) });
        new XDocument(root).Save(writer);
    }

    private static void Fill(XElement element, JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj)
                {
                    if (key == "#text") element.Add(Clean(value?.ToString() ?? ""));
                    else if (key.StartsWith('@') && key.Length > 1 && value is null or JsonValue && element.Attribute(ElementName(key[1..])) == null)
                        element.SetAttributeValue(ElementName(key[1..]), Clean(value?.ToString() ?? ""));
                    else if (value is JsonArray { Count: > 0 } list)
                        foreach (var item in list) AddChild(key, item);
                    else AddChild(key, value);
                }
                break;
            case JsonArray array:
                foreach (var item in array) AddChild("item", item);
                break;
            case not null:
                element.Add(Clean(node.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? node.ToJsonString() : node.ToString()));
                break;
        }

        void AddChild(string name, JsonNode? value)
        {
            var child = new XElement(ElementName(name));
            Fill(child, value);
            element.Add(child);
        }
    }

    private static string ElementName(string key)
    {
        var name = Regex.Replace(key.Trim(), @"[^\w\-.]", "_");
        if (name.Length == 0 || !(char.IsLetter(name[0]) || name[0] == '_')) name = "_" + name;
        return XmlConvert.EncodeLocalName(name)!;
    }

    // ---------------------------------------------------------------- YAML

    public static void WriteYaml(DataBook book, string path)
    {
        var sb = new StringBuilder();
        Yaml(sb, book.Tree, 0, false);
        File.WriteAllText(path, sb.ToString().TrimStart('\n').TrimEnd() + "\n");
    }

    private static void Yaml(StringBuilder sb, JsonNode? node, int indent, bool afterDash)
    {
        var pad = new string(' ', indent);
        bool first = true;
        switch (node)
        {
            case JsonObject { Count: > 0 } obj:
                foreach (var (key, value) in obj)
                {
                    if (!(first && afterDash)) sb.Append('\n').Append(pad);
                    first = false;
                    sb.Append(YamlString(key)).Append(':');
                    if (value is not (JsonObject { Count: > 0 } or JsonArray { Count: > 0 })) sb.Append(' ');
                    Yaml(sb, value, indent + 2, false);
                }
                break;
            case JsonArray { Count: > 0 } list:
                foreach (var item in list)
                {
                    if (!(first && afterDash)) sb.Append('\n').Append(pad);
                    first = false;
                    sb.Append("- ");
                    Yaml(sb, item, indent + 2, true);
                }
                break;
            case JsonObject: sb.Append("{}"); break;
            case JsonArray: sb.Append("[]"); break;
            case null: sb.Append("null"); break;
            default:
                sb.Append(node.GetValueKind() == JsonValueKind.String ? YamlString(node.GetValue<string>()) : node.ToJsonString());
                break;
        }
    }

    /// <summary>Plain when unmistakably text; otherwise quoted, so "007", "yes" and "a: b" come back as the same strings.</summary>
    private static string YamlString(string s)
    {
        bool plain = Regex.IsMatch(s, @"^[\p{L}_/][\p{L}\p{N}_ ./()@+\-]*$") && !s.EndsWith(' ')
                     && !Regex.IsMatch(s, @"^(true|false|yes|no|on|off|y|n|null)$", RegexOptions.IgnoreCase);
        return plain ? s : JsonSerializer.Serialize(s, CompactJson); // JSON strings are valid double-quoted YAML
    }

    // ---------------------------------------------------------------- readable text

    public static void WriteText(DataBook book, string path) =>
        File.WriteAllText(path, string.Join("\n\n", book.Sheets.Select(s =>
            (book.Sheets.Count > 1 ? s.Name + "\n\n" : "") +
            HtmlText.AlignColumns(s.Rows.Prepend(s.Header).Select(r => r.Select(c => OneLine(c.Shown)).ToList()).ToList()))) + "\n");

    public static void WriteMarkdown(DataBook book, string path) =>
        File.WriteAllText(path, string.Join("\n", book.Sheets.Select(s =>
        {
            string Line(List<DataCell> row) => "| " + string.Join(" | ", Enumerable.Range(0, s.ColumnCount)
                .Select(c => c < row.Count ? OneLine(row[c].Shown).Replace("\\", "\\\\").Replace("|", "\\|") : "")) + " |\n";
            return (book.Sheets.Count > 1 ? $"## {s.Name}\n\n" : "") + Line(s.Header) +
                   "|" + string.Concat(Enumerable.Repeat(" --- |", s.ColumnCount)) + "\n" + string.Concat(s.Rows.Select(Line));
        })));

    private static string OneLine(string s) => Regex.Replace(s, @"\s*[\r\n]+\s*", " ");

    public static string ToHtml(DataBook book, string title)
    {
        var body = new StringBuilder();
        foreach (var sheet in book.Sheets)
        {
            if (book.Sheets.Count > 1) body.Append("<h2>").Append(WebUtility.HtmlEncode(sheet.Name)).Append("</h2>\n");
            body.Append("<table>\n<thead><tr>");
            for (int c = 0; c < sheet.ColumnCount; c++) body.Append("<th>").Append(Cell(sheet.Header, c)).Append("</th>");
            body.Append("</tr></thead>\n<tbody>\n");
            foreach (var row in sheet.Rows)
            {
                body.Append("<tr>");
                for (int c = 0; c < sheet.ColumnCount; c++)
                    body.Append(c < row.Count && row[c].Value is decimal or double or int ? "<td class=\"n\">" : "<td>").Append(Cell(row, c)).Append("</td>");
                body.Append("</tr>\n");
            }
            body.Append("</tbody>\n</table>\n");
        }

        int columns = book.Sheets.Max(s => s.ColumnCount);
        var style = "body{max-width:none}.n{text-align:right}";
        if (columns > 6) style += "@page{size:A4 landscape;margin:12mm}@media print{table{font-size:" + (columns > 16 ? "5pt" : columns > 10 ? "7pt" : "9pt") + "}td,th{overflow-wrap:anywhere}}";
        return HtmlTemplate.Page(title, body.ToString(), style);

        static string Cell(List<DataCell> row, int c) => c < row.Count ? WebUtility.HtmlEncode(row[c].Shown).Replace("\n", "<br>") : "";
    }
}
