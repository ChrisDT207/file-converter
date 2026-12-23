using System.Net;

namespace FileConverter.Infrastructure.Documents;

public static class HtmlTemplate
{
    private const string Style =
        "body{font-family:'Segoe UI',Arial,sans-serif;font-size:11pt;line-height:1.5;color:#1f2937;max-width:900px;margin:32px auto;padding:0 20px}" +
        "h1,h2,h3,h4{line-height:1.25;margin:1.2em 0 .5em}img{max-width:100%}" +
        "table{border-collapse:collapse;margin:1em 0}th,td{border:1px solid #cbd5e1;padding:5px 9px;text-align:left;vertical-align:top}th{background:#f1f5f9}" +
        "pre{white-space:pre-wrap;overflow-wrap:anywhere;font-family:Consolas,monospace;font-size:10pt}code{font-family:Consolas,monospace}" +
        "blockquote{border-left:3px solid #94a3b8;margin:1em 0;padding-left:1em;color:#475569}" +
        "@page{size:A4;margin:18mm}@media print{body{max-width:none;margin:0;padding:0}tr,img{break-inside:avoid}thead{display:table-header-group}}";

    public static string Page(string title, string body, string extraStyle = "") =>
        $"<!DOCTYPE html>\n<html>\n<head>\n<meta charset=\"utf-8\">\n<title>{WebUtility.HtmlEncode(title)}</title>\n<style>{Style}{extraStyle}</style>\n</head>\n<body>\n{body}\n</body>\n</html>\n";
}
