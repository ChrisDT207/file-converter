using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ExcelDataReader;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace FileConverter.Infrastructure.Documents;

public static class DataReaders
{
    public static DataBook Read(string path, string extension) => extension switch
    {
        "csv" => ReadDelimited(TextFile.Read(path), null, Path.GetFileNameWithoutExtension(path)),
        "tsv" => ReadDelimited(TextFile.Read(path), '\t', Path.GetFileNameWithoutExtension(path)),
        "json" => new DataBook(ParseJson(TextFile.Read(path))),
        "jsonl" => new DataBook(new JsonArray(TextFile.Read(path).Split('\n').Where(l => l.Trim().Length > 0).Select(ParseJson).ToArray())),
        "yaml" or "yml" => new DataBook(ReadYaml(TextFile.Read(path))),
        "xml" => new DataBook(ReadXml(path)),
        _ => ReadWorkbook(path)
    };

    private static JsonNode? ParseJson(string text) => JsonNode.Parse(text, null, new JsonDocumentOptions
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    });

    // ---------------------------------------------------------------- CSV / TSV

    private static DataBook ReadDelimited(string text, char? delimiter, string name)
    {
        text = TextFile.NormalizeNewLines(text);
        var declared = Regex.Match(text, @"^sep=(.)\n");
        if (declared.Success)
        {
            delimiter = declared.Groups[1].Value[0];
            text = text[declared.Length..];
        }
        var separator = delimiter ?? DetectDelimiter(text);

        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        bool quoted = false;

        void EndRow()
        {
            row.Add(field.ToString());
            field.Clear();
            if (row.Count > 1 || row[0].Length > 0) rows.Add(row);
            row = new List<string>();
        }

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quoted)
            {
                if (c != '"') field.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"' && field.Length == 0) quoted = true;
            else if (c == separator) { row.Add(field.ToString()); field.Clear(); }
            else if (c == '\n') EndRow();
            else field.Append(c);
        }
        if (field.Length > 0 || row.Count > 0) EndRow();

        if (rows.Count == 0) throw new InvalidDataException("The file contains no data.");
        return new DataBook(new List<DataTableSheet> { DataTableSheet.FromRows(name, rows) });
    }

    private static char DetectDelimiter(string text)
    {
        var counts = new Dictionary<char, int> { [','] = 0, [';'] = 0, ['\t'] = 0, ['|'] = 0 };
        bool quoted = false;
        foreach (var c in text)
        {
            if (c == '"') quoted = !quoted;
            else if (c == '\n' && !quoted) break; // the header row decides
            else if (!quoted && counts.ContainsKey(c)) counts[c]++;
        }
        var best = counts.MaxBy(p => p.Value);
        return best.Value == 0 ? ',' : best.Key;
    }

    // ---------------------------------------------------------------- YAML

    private static JsonNode? ReadYaml(string text)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(text));
        if (stream.Documents.Count == 0) throw new InvalidDataException("The file contains no data.");
        return stream.Documents.Count == 1
            ? FromYaml(stream.Documents[0].RootNode, 0)
            : new JsonArray(stream.Documents.Select(d => FromYaml(d.RootNode, 0)).ToArray());
    }

    private static JsonNode? FromYaml(YamlNode node, int depth)
    {
        if (depth > 100) throw new InvalidDataException("The YAML structure is nested too deeply or refers to itself.");
        switch (node)
        {
            case YamlMappingNode map:
                var obj = new JsonObject();
                foreach (var (key, value) in map.Children)
                {
                    if (key is YamlScalarNode { Value: "<<" } && value is YamlMappingNode or YamlSequenceNode)
                    {
                        var merged = value is YamlSequenceNode many ? many.Children : (IEnumerable<YamlNode>)new[] { value };
                        foreach (var source in merged.OfType<YamlMappingNode>())
                            foreach (var (k, v) in source.Children)
                                if (!map.Children.ContainsKey(k)) obj[k.ToString()] = FromYaml(v, depth + 1);
                        continue;
                    }
                    obj[key.ToString()] = FromYaml(value, depth + 1);
                }
                return obj;
            case YamlSequenceNode list:
                return new JsonArray(list.Children.Select(c => FromYaml(c, depth + 1)).ToArray());
            case YamlScalarNode scalar:
                var text = scalar.Value ?? "";
                if (scalar.Style != ScalarStyle.Plain) return JsonValue.Create(text);
                if (text is "" or "~" or "null" or "Null" or "NULL") return null;
                return DataTableSheet.InferValue(text) switch
                {
                    decimal d => JsonValue.Create(d),
                    bool b => JsonValue.Create(b),
                    _ => JsonValue.Create(text)
                };
            default:
                return null;
        }
    }

    // ---------------------------------------------------------------- XML

    private static JsonNode ReadXml(string path)
    {
        // DTDs are ignored rather than processed: they can pull in other files.
        using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        var root = XDocument.Load(reader).Root!;
        return new JsonObject { [root.Name.LocalName] = FromXml(root) };
    }

    private static JsonNode? FromXml(XElement element)
    {
        var attributes = element.Attributes().Where(a => !a.IsNamespaceDeclaration).ToList();
        var text = string.Concat(element.Nodes().OfType<XText>().Select(t => t.Value)).Trim();
        if (attributes.Count == 0 && !element.HasElements) return JsonValue.Create(text);

        var obj = new JsonObject();
        foreach (var a in attributes) obj["@" + a.Name.LocalName] = a.Value;
        foreach (var group in element.Elements().GroupBy(e => e.Name.LocalName))
        {
            obj[group.Key] = group.Count() == 1 ? FromXml(group.First()) : new JsonArray(group.Select(FromXml).ToArray());
        }
        if (text.Length > 0) obj["#text"] = text;
        return obj;
    }

    // ---------------------------------------------------------------- Excel

    private static DataBook ReadWorkbook(string path)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = ExcelReaderFactory.CreateReader(stream);

        var formats = new Dictionary<string, ExcelNumberFormat.NumberFormat>();
        var sheets = new List<DataTableSheet>();
        do
        {
            var rows = new List<List<DataCell>>();
            while (reader.Read())
            {
                var row = new List<DataCell>();
                for (int c = 0; c < reader.FieldCount; c++)
                {
                    var value = reader.GetCellError(c) is { } error ? $"#{error}" : reader.GetValue(c);
                    row.Add(new DataCell(value, Display(value, reader.GetNumberFormatString(c))));
                }
                while (row.Count > 0 && row[^1].Raw.Length == 0) row.RemoveAt(row.Count - 1);
                rows.Add(row);
            }
            while (rows.Count > 0 && rows[^1].Count == 0) rows.RemoveAt(rows.Count - 1);
            while (rows.Count > 0 && rows[0].Count == 0) rows.RemoveAt(0);
            if (rows.Count > 0) sheets.Add(new DataTableSheet { Name = reader.Name, Header = rows[0], Rows = rows.Skip(1).ToList() });
        }
        while (reader.NextResult());

        if (sheets.Count == 0) throw new InvalidDataException("The workbook contains no data.");
        return new DataBook(sheets);

        string? Display(object? value, string? format)
        {
            if (value is null or string or bool || string.IsNullOrEmpty(format) || format == "General") return value is double d ? new DataCell(d).Raw : null;
            if (!formats.TryGetValue(format, out var parsed)) formats[format] = parsed = new ExcelNumberFormat.NumberFormat(format);
            return parsed.IsValid ? parsed.Format(value, CultureInfo.InvariantCulture) : null;
        }
    }
}
