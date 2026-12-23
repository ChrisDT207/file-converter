using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace FileConverter.Infrastructure.Documents;

/// <summary>Writes parsed HTML as plain text, RTF and LaTeX.</summary>
public static class HtmlText
{
    private static readonly HashSet<string> Skipped = new() { "head", "script", "style", "noscript", "template", "#comment" };
    private static readonly HashSet<string> Blocks = new()
    {
        "p", "div", "section", "article", "header", "footer", "main", "aside", "nav", "figure", "figcaption", "address", "form",
        "h1", "h2", "h3", "h4", "h5", "h6", "blockquote", "pre", "ul", "ol", "dl", "dt", "dd", "hr", "table", "center"
    };

    private static string Collapse(string text) => Regex.Replace(text, @"[ \t\r\n\f]+", " ");
    private static string Decode(HtmlNode node) => HtmlEntity.DeEntitize(node.InnerText) ?? "";

    private static List<List<HtmlNode>> Rows(HtmlNode table) => table.Descendants("tr")
        .Where(tr => tr.Ancestors("table").First() == table)
        .Select(tr => tr.ChildNodes.Where(c => c.Name is "td" or "th").ToList())
        .Where(r => r.Count > 0).ToList();

    /// <summary>Cell text of every table in the document, with column and row spans filled in.</summary>
    public static List<List<List<string>>> ReadTables(HtmlDocument doc)
    {
        var tables = new List<List<List<string>>>();
        foreach (var table in doc.DocumentNode.Descendants("table"))
        {
            var grid = new List<List<string>>();
            var pending = new Dictionary<int, int>(); // column -> rows still covered by a row span
            foreach (var cells in Rows(table))
            {
                var row = new List<string>();
                void SkipCovered()
                {
                    while (pending.GetValueOrDefault(row.Count) > 0) { pending[row.Count]--; row.Add(""); }
                }
                foreach (var cell in cells)
                {
                    SkipCovered();
                    var colSpan = Math.Clamp(cell.GetAttributeValue("colspan", 1), 1, 1000);
                    var rowSpan = Math.Clamp(cell.GetAttributeValue("rowspan", 1), 1, 10000);
                    for (int i = 0; i < colSpan; i++)
                    {
                        if (rowSpan > 1) pending[row.Count] = rowSpan - 1;
                        row.Add(i == 0 ? ToPlainText(cell).Trim() : "");
                    }
                }
                SkipCovered();
                grid.Add(row);
            }
            if (grid.Count > 0) tables.Add(grid);
        }
        return tables;
    }

    // ---------------------------------------------------------------- plain text

    public static string ToPlainText(HtmlNode root)
    {
        var sb = new StringBuilder();

        void NewLines(int count)
        {
            while (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
            if (sb.Length == 0) return;
            int have = 0;
            while (have < sb.Length && sb[sb.Length - 1 - have] == '\n') have++;
            for (; have < count; have++) sb.Append('\n');
        }

        void Walk(HtmlNode node, int depth)
        {
            if (Skipped.Contains(node.Name)) return;
            switch (node.Name)
            {
                case "#text":
                    var text = Collapse(Decode(node));
                    if (sb.Length == 0 || sb[^1] is '\n' or ' ' or '\t') text = text.TrimStart(' ');
                    sb.Append(text);
                    return;
                case "br":
                    sb.Append('\n');
                    return;
                case "pre":
                    NewLines(2);
                    sb.Append(TextFile.NormalizeNewLines(Decode(node)).TrimEnd());
                    NewLines(2);
                    return;
                case "ul" or "ol":
                    NewLines(depth == 0 ? 2 : 1);
                    int number = node.GetAttributeValue("start", 1);
                    foreach (var li in node.ChildNodes.Where(c => c.Name == "li"))
                    {
                        NewLines(1);
                        sb.Append(' ', depth * 2).Append(node.Name == "ol" ? $"{number++}. " : "- ");
                        foreach (var child in li.ChildNodes)
                        {
                            if (child.Name == "p") foreach (var inner in child.ChildNodes) Walk(inner, depth + 1);
                            else Walk(child, depth + 1);
                        }
                    }
                    NewLines(depth == 0 ? 2 : 1);
                    return;
                case "table":
                    NewLines(2);
                    var rows = Rows(node).Select(r => r.Select(c => Collapse(ToPlainText(c)).Trim()).ToList()).ToList();
                    sb.Append(AlignColumns(rows));
                    NewLines(2);
                    return;
            }

            bool block = Blocks.Contains(node.Name);
            int gap = node.Name is "div" or "section" or "article" ? 1 : 2;
            if (block) NewLines(gap);
            foreach (var child in node.ChildNodes) Walk(child, depth);
            if (block) NewLines(gap);
        }

        foreach (var child in root.ChildNodes) Walk(child, 0);
        return sb.ToString().Trim('\n', ' ').Replace('\u00A0', ' ') + "\n";
    }

    public static string AlignColumns(List<List<string>> rows)
    {
        if (rows.Count == 0) return "";
        int columns = rows.Max(r => r.Count);
        var widths = Enumerable.Range(0, columns).Select(c => rows.Max(r => c < r.Count ? r[c].Length : 0)).ToArray();
        return string.Join("\n", rows.Select(r => string.Join("  ", r.Select((v, c) => v.PadRight(widths[c]))).TrimEnd()));
    }

    // ---------------------------------------------------------------- RTF

    public static string ToRtf(HtmlNode root)
    {
        var sb = new StringBuilder(@"{\rtf1\ansi\ansicpg1252\deff0\uc1{\fonttbl{\f0\fswiss Calibri;}{\f1\fmodern Consolas;}}{\colortbl ;\red5\green99\blue193;}\paperw11906\paperh16838\margl1134\margr1134\margt1134\margb1134\f0\fs22 " + "\n");
        bool atStart = true;

        void Text(string text)
        {
            foreach (var c in text)
            {
                if (c is '\\' or '{' or '}') sb.Append('\\').Append(c);
                else if (c == '\n') sb.Append(@"\line ");
                else if (c == '\t') sb.Append(@"\tab ");
                else if (c > 127) sb.Append(@"\u").Append((short)c).Append('?');
                else if (c >= 32) sb.Append(c);
            }
            if (text.Length > 0) atStart = text[^1] is ' ' or '\n';
        }

        void Inline(HtmlNode node, string? listItemPrefix = null)
        {
            if (listItemPrefix != null) sb.Append(listItemPrefix);
            foreach (var child in node.ChildNodes) Walk(child, 0, true);
        }

        void Paragraph(string format, Action content)
        {
            atStart = true;
            sb.Append(@"{\pard\sa140").Append(format).Append(' ');
            content();
            sb.Append(@"\par}").Append('\n');
            atStart = true;
        }

        void Walk(HtmlNode node, int depth, bool inline)
        {
            if (Skipped.Contains(node.Name)) return;
            switch (node.Name)
            {
                case "#text":
                    var text = Collapse(Decode(node));
                    if (atStart) text = text.TrimStart(' ');
                    if (text.Length == 0) return;
                    if (inline) Text(text); else Paragraph("", () => Text(text));
                    return;
                case "br": sb.Append(@"\line "); atStart = true; return;
                case "b" or "strong" or "th": Group(@"\b "); return;
                case "i" or "em" or "cite": Group(@"\i "); return;
                case "u" or "ins": Group(@"\ul "); return;
                case "s" or "del" or "strike": Group(@"\strike "); return;
                case "sub": Group(@"\sub "); return;
                case "sup": Group(@"\super "); return;
                case "code" or "kbd" or "samp": Group(@"\f1\fs20 "); return;
                case "a" when node.GetAttributeValue("href", "") is { Length: > 0 } href && !href.StartsWith('#'):
                    sb.Append(@"{\field{\*\fldinst{HYPERLINK """);
                    Text(HtmlEntity.DeEntitize(href).Replace("\"", "%22"));
                    sb.Append(@"""}}{\fldrslt{\ul\cf1 ");
                    atStart = false;
                    Inline(node);
                    sb.Append("}}}");
                    return;
                case "img": Picture(node); return;
                case "pre": Paragraph(@"\f1\fs19", () => Text(TextFile.NormalizeNewLines(Decode(node)).TrimEnd('\n'))); return;
                case "hr": sb.Append(@"{\pard\brdrb\brdrs\brdrw10\brsp20\par}"); return;
                case "ul" or "ol":
                    int number = node.GetAttributeValue("start", 1);
                    foreach (var li in node.ChildNodes.Where(c => c.Name == "li"))
                    {
                        var marker = node.Name == "ol" ? $"{number++}." : @"\bullet";
                        atStart = true;
                        sb.Append($@"{{\pard\sa60\li{360 * (depth + 1) + 180}\fi-360 {marker}\tab ");
                        foreach (var child in li.ChildNodes.Where(c => c.Name is not ("ul" or "ol")))
                        {
                            if (child.Name is "p" or "div") Inline(child); else Walk(child, 0, true);
                        }
                        sb.Append(@"\par}").Append('\n');
                        foreach (var nested in li.ChildNodes.Where(c => c.Name is "ul" or "ol")) Walk(nested, depth + 1, false);
                    }
                    atStart = true;
                    return;
                case "table":
                    var rows = Rows(node);
                    if (rows.Count == 0) return;
                    int columns = rows.Max(r => r.Count), width = 9600 / columns;
                    foreach (var row in rows)
                    {
                        sb.Append(@"\trowd\trgaph100");
                        for (int c = 1; c <= columns; c++)
                            sb.Append(@"\clbrdrt\brdrs\brdrw10\clbrdrl\brdrs\brdrw10\clbrdrb\brdrs\brdrw10\clbrdrr\brdrs\brdrw10\cellx").Append(c * width);
                        sb.Append('\n');
                        for (int c = 0; c < columns; c++)
                        {
                            atStart = true;
                            sb.Append(@"\pard\intbl ");
                            if (c < row.Count)
                            {
                                sb.Append(row[c].Name == "th" ? @"{\b " : "{");
                                Text(ToPlainText(row[c]).Trim());
                                sb.Append('}');
                            }
                            sb.Append(@"\cell");
                        }
                        sb.Append(@"\row").Append('\n');
                    }
                    sb.Append(@"\pard\par").Append('\n');
                    atStart = true;
                    return;
            }

            if (node.Name.Length == 2 && node.Name[0] == 'h' && char.IsDigit(node.Name[1]))
            {
                int level = node.Name[1] - '0';
                Paragraph($@"\sb200\keepn\outlinelevel{level - 1}\b\fs{new[] { 36, 30, 26, 24, 22, 22 }[Math.Min(level, 6) - 1]}", () => Inline(node));
            }
            else if (!inline && Blocks.Contains(node.Name) && !HasBlockChildren(node))
            {
                if (Decode(node).Trim().Length > 0 || node.Descendants("img").Any())
                    Paragraph(node.Name == "blockquote" ? @"\li600\i" : "", () => Inline(node));
            }
            else
            {
                foreach (var child in node.ChildNodes) Walk(child, depth, inline);
            }

            void Group(string format) { sb.Append('{').Append(format); Inline(node); sb.Append('}'); }
        }

        void Picture(HtmlNode node)
        {
            var match = Regex.Match(node.GetAttributeValue("src", ""), @"^data:image/(png|jpe?g);base64,(.+)$", RegexOptions.Singleline);
            if (!match.Success) return;
            var bytes = Convert.FromBase64String(match.Groups[2].Value);
            var info = new ImageMagick.MagickImageInfo(bytes);
            int w = (int)Math.Min(info.Width * 15, 9600), h = (int)(info.Height * (double)w / info.Width);
            sb.Append(@"{\pict").Append(match.Groups[1].Value == "png" ? @"\pngblip" : @"\jpegblip")
              .Append($@"\picw{info.Width}\pich{info.Height}\picwgoal{w}\pichgoal{h} ").Append(Convert.ToHexString(bytes)).Append('}');
            atStart = false;
        }

        foreach (var child in root.ChildNodes) Walk(child, 0, false);
        return sb.Append('}').ToString();
    }

    private static bool HasBlockChildren(HtmlNode node) => node.Descendants().Any(d => Blocks.Contains(d.Name));

    // ---------------------------------------------------------------- LaTeX

    public static string ToLatex(HtmlNode root, string title)
    {
        var sb = new StringBuilder();
        sb.Append("\\documentclass{article}\n\\usepackage{fontspec}\n\\usepackage{hyperref}\n\\usepackage[normalem]{ulem}\n\\usepackage{longtable}\n");
        sb.Append("% Compile with XeLaTeX or LuaLaTeX\n\\title{").Append(Escape(title)).Append("}\n\\begin{document}\n\n");

        static string Escape(string text)
        {
            var o = new StringBuilder();
            foreach (var c in text)
            {
                o.Append(c switch
                {
                    '\\' => @"\textbackslash{}", '~' => @"\textasciitilde{}", '^' => @"\textasciicircum{}",
                    '&' or '%' or '$' or '#' or '_' or '{' or '}' => "\\" + c,
                    '\u00A0' => "~",
                    _ => c.ToString()
                });
            }
            return o.ToString();
        }

        string Children(HtmlNode node) => string.Concat(node.ChildNodes.Select(Render));

        string Render(HtmlNode node)
        {
            if (Skipped.Contains(node.Name)) return "";
            switch (node.Name)
            {
                case "#text": return Escape(Collapse(Decode(node)));
                case "br": return "\\\\\n";
                case "b" or "strong": return $"\\textbf{{{Children(node)}}}";
                case "i" or "em": return $"\\emph{{{Children(node)}}}";
                case "u": return $"\\uline{{{Children(node)}}}";
                case "s" or "del": return $"\\sout{{{Children(node)}}}";
                case "code": return $"\\texttt{{{Children(node)}}}";
                case "sup": return $"\\textsuperscript{{{Children(node)}}}";
                case "sub": return $"\\textsubscript{{{Children(node)}}}";
                case "img": return "";
                case "a" when node.GetAttributeValue("href", "").StartsWith("http"):
                    return $"\\href{{{HtmlEntity.DeEntitize(node.GetAttributeValue("href", "")).Replace("%", "\\%").Replace("#", "\\#")}}}{{{Children(node)}}}";
                case "h1": return $"\n\\section{{{Children(node).Trim()}}}\n\n";
                case "h2": return $"\n\\subsection{{{Children(node).Trim()}}}\n\n";
                case "h3": return $"\n\\subsubsection{{{Children(node).Trim()}}}\n\n";
                case "h4" or "h5" or "h6": return $"\n\\paragraph{{{Children(node).Trim()}}}\n\n";
                case "pre": return $"\n\\begin{{verbatim}}\n{TextFile.NormalizeNewLines(Decode(node)).TrimEnd()}\n\\end{{verbatim}}\n\n";
                case "blockquote": return $"\n\\begin{{quote}}\n{Children(node).Trim()}\n\\end{{quote}}\n\n";
                case "hr": return "\n\\hrulefill\n\n";
                case "ul" or "ol":
                    var env = node.Name == "ul" ? "itemize" : "enumerate";
                    var items = node.ChildNodes.Where(c => c.Name == "li").Select(li => "\\item " + Children(li).Trim()).ToList();
                    return items.Count == 0 ? "" : $"\n\\begin{{{env}}}\n{string.Join("\n", items)}\n\\end{{{env}}}\n\n";
                case "table":
                    var rows = Rows(node);
                    if (rows.Count == 0) return "";
                    int columns = rows.Max(r => r.Count);
                    var lines = rows.Select(r => string.Join(" & ", Enumerable.Range(0, columns)
                        .Select(c => c < r.Count ? Escape(Collapse(ToPlainText(r[c])).Trim()) : "")) + " \\\\ \\hline");
                    var width = (0.92 / columns).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
                    return $"\n\\begin{{longtable}}{{|{string.Concat(Enumerable.Repeat($"p{{{width}\\linewidth}}|", columns))}}}\n\\hline\n{string.Join("\n", lines)}\n\\end{{longtable}}\n\n";
                default:
                    var inner = Children(node);
                    return Blocks.Contains(node.Name) && inner.Trim().Length > 0 ? inner.Trim() + "\n\n" : inner;
            }
        }

        var body = Regex.Replace(Children(root).Trim(), @"\n[ \n]*\n", "\n\n");
        return sb.Append(body).Append("\n\n\\end{document}\n").ToString();
    }
}
