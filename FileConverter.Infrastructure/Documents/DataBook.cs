using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FileConverter.Infrastructure.Documents;

/// <summary>A cell: the value itself, and how the source displayed it.</summary>
public readonly record struct DataCell(object? Value, string? Display = null)
{
    /// <summary>Locale-independent text that other programs can read back.</summary>
    public string Raw => Value switch
    {
        null => "",
        string s => s,
        bool b => b ? "true" : "false",
        DateTime d => d.TimeOfDay == TimeSpan.Zero ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : d.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => Value.ToString() ?? ""
    };

    public string Shown => Display ?? Raw;
}

public class DataTableSheet
{
    public string Name { get; init; } = "Data";
    public List<DataCell> Header { get; init; } = new();
    public List<List<DataCell>> Rows { get; init; } = new();
    public int ColumnCount => Math.Max(Header.Count, Rows.Count == 0 ? 0 : Rows.Max(r => r.Count));

    /// <summary>Unique, non-empty column names, for formats where every value needs a name.</summary>
    public List<string> GetKeys()
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var keys = new List<string>();
        for (int i = 0; i < ColumnCount; i++)
        {
            var name = i < Header.Count ? Header[i].Shown.Trim() : "";
            if (name.Length == 0) name = $"Column {i + 1}";
            var key = name;
            for (int n = 2; !used.Add(key); n++) key = $"{name} ({n})";
            keys.Add(key);
        }
        return keys;
    }

    public static DataTableSheet FromRows(string name, List<List<string>> rows) => new()
    {
        Name = name,
        Header = rows.Count > 0 ? rows[0].Select(v => new DataCell(v)).ToList() : new(),
        Rows = rows.Skip(1).Select(r => r.Select(v => new DataCell(InferValue(v), v)).ToList()).ToList()
    };

    /// <summary>
    /// Turns text into a number or boolean only when nothing is lost. "007", "+27 82..." and 20-digit ids stay text.
    /// </summary>
    public static object InferValue(string text)
    {
        if (text.Length <= 28 && Regex.IsMatch(text, @"^-?(0|[1-9]\d{0,14})(\.\d+)?$", RegexOptions.ECMAScript) && text != "-0"
            && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)) return number;
        if (text.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        if (text.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
        return text;
    }
}

/// <summary>Either a set of tables or (for JSON, YAML and XML) a tree; each can be viewed as the other.</summary>
public class DataBook
{
    private List<DataTableSheet>? _sheets;
    private JsonNode? _tree;

    public DataBook(List<DataTableSheet> sheets) => _sheets = sheets;
    public DataBook(JsonNode? tree) => _tree = tree;

    public List<DataTableSheet> Sheets => _sheets ??= DataTree.ToSheets(_tree);
    public JsonNode? Tree => _sheets != null && _tree == null ? _tree = DataTree.FromSheets(_sheets) : _tree;
}

public static class DataTree
{
    public static JsonNode FromSheets(List<DataTableSheet> sheets)
    {
        static JsonArray Rows(DataTableSheet sheet)
        {
            var keys = sheet.GetKeys();
            var array = new JsonArray();
            foreach (var row in sheet.Rows)
            {
                var item = new JsonObject();
                for (int c = 0; c < keys.Count; c++)
                {
                    item[keys[c]] = c >= row.Count ? null : row[c].Value switch
                    {
                        null => null,
                        bool b => JsonValue.Create(b),
                        decimal d => JsonValue.Create(d),
                        double d => JsonValue.Create(d),
                        int n => JsonValue.Create(n),
                        _ => JsonValue.Create(row[c].Raw)
                    };
                }
                array.Add(item);
            }
            return array;
        }

        if (sheets.Count == 1) return Rows(sheets[0]);
        var book = new JsonObject();
        foreach (var sheet in sheets) book[sheet.Name] = Rows(sheet);
        return book;
    }

    public static List<DataTableSheet> ToSheets(JsonNode? tree)
    {
        var name = "Data";
        // Step into wrappers such as {"response": {...}}.
        while (tree is JsonObject { Count: 1 } wrapper && wrapper.First().Value is JsonObject or JsonArray)
        {
            name = wrapper.First().Key;
            tree = wrapper.First().Value;
        }

        if (tree is JsonArray array) return new() { FromArray(name, array) };
        if (tree is not JsonObject obj)
        {
            return new() { new DataTableSheet { Name = name, Header = { new DataCell("Value") }, Rows = { new() { ToCell(tree) } } } };
        }

        var sheets = new List<DataTableSheet>();
        var properties = new List<List<DataCell>>();
        foreach (var (key, value) in obj)
        {
            if (value is JsonArray { Count: > 0 } list && list.All(i => i is JsonObject)) sheets.Add(FromArray(key, list));
            else foreach (var (path, cell) in Flatten(key, value)) properties.Add(new() { new DataCell(path), cell });
        }
        if (properties.Count > 0 || sheets.Count == 0)
        {
            sheets.Insert(0, new DataTableSheet { Name = "Properties", Header = { new DataCell("Property"), new DataCell("Value") }, Rows = properties });
        }
        return sheets;
    }

    private static DataTableSheet FromArray(string name, JsonArray array)
    {
        if (array.Count > 0 && array.All(i => i is JsonArray))
        {
            var rows = array.Select(r => ((JsonArray)r!).Select(ToCell).ToList()).ToList();
            return new DataTableSheet { Name = name, Header = rows[0], Rows = rows.Skip(1).ToList() };
        }

        var columns = new Dictionary<string, int>();
        var records = new List<Dictionary<int, DataCell>>();
        foreach (var item in array)
        {
            var record = new Dictionary<int, DataCell>();
            foreach (var (path, cell) in item is JsonObject o ? o.SelectMany(p => Flatten(p.Key, p.Value)) : new[] { ("Value", ToCell(item)) })
            {
                if (!columns.TryGetValue(path, out var index)) columns[path] = index = columns.Count;
                record[index] = cell;
            }
            records.Add(record);
        }

        return new DataTableSheet
        {
            Name = name,
            Header = columns.Keys.Select(k => new DataCell(k)).ToList(),
            Rows = records.Select(r => Enumerable.Range(0, columns.Count).Select(c => r.GetValueOrDefault(c)).ToList()).ToList()
        };
    }

    private static IEnumerable<(string Path, DataCell Cell)> Flatten(string path, JsonNode? value)
    {
        if (value is JsonObject { Count: > 0 } obj) return obj.SelectMany(p => Flatten($"{path}.{p.Key}", p.Value));
        if (value is JsonArray list && list.All(i => i is null or JsonValue))
            return new[] { (path, new DataCell(string.Join("; ", list.Select(i => ToCell(i).Raw)))) };
        return new[] { (path, ToCell(value)) };
    }

    private static DataCell ToCell(JsonNode? node)
    {
        if (node is not JsonValue value) return new DataCell(node?.ToJsonString(DataWriters.CompactJson));
        return value.GetValueKind() switch
        {
            JsonValueKind.True => new DataCell(true),
            JsonValueKind.False => new DataCell(false),
            JsonValueKind.Null => new DataCell(null),
            JsonValueKind.Number => decimal.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && value.ToJsonString().Length <= 16
                ? new DataCell(d) : new DataCell(value.ToJsonString()),
            _ => new DataCell(value.ToString())
        };
    }
}
