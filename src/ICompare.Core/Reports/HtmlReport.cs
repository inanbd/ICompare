using System.Net;
using System.Text;

namespace ICompare.Core.Reports;

/// <summary>Writes a report as a web page. It is a single file that needs nothing from the internet.</summary>
public static class HtmlReport
{
    private const int RowsPerStep = 500;

    // Works in the light and the dark theme of a browser. Paper is always light.
    private const string Styles = """
        :root{color-scheme:light dark;--back:#fff;--text:#1b1b1b;--quiet:#6e6e6e;--line:#e0e0e0;--gap:#eee;--changed:#fff5d6;--changed-mark:#ffd566;--left:#fde4e4;--left-mark:#f6aeae;--right:#ddf4df;--right-mark:#9cdba5;--pale:#e1eefb;--pale-mark:#bcdaf5;--note:#f5f5f5;--accent:#005fb8}
        @media screen and (prefers-color-scheme:dark){:root{--back:#1e1e1e;--text:#e6e6e6;--quiet:#9a9a9a;--line:#3a3a3a;--gap:#2d2d2d;--changed:#3d351c;--changed-mark:#7a5f0c;--left:#4a2527;--left-mark:#8a3c40;--right:#1f4028;--right-mark:#2f7640;--pale:#1f2f40;--pale-mark:#2f4f6e;--note:#272727;--accent:#60cdff}}
        *{box-sizing:border-box}
        body{margin:0;padding:24px;background:var(--back);color:var(--text);font:14px/1.45 "Segoe UI",system-ui,sans-serif}
        h1{margin:0 0 2px;font-size:22px;font-weight:600;overflow-wrap:anywhere}
        .summary{margin:0 0 16px;font-size:16px;color:var(--accent);font-weight:600}
        .kind{margin:0;color:var(--quiet)}
        .sides{display:grid;grid-template-columns:1fr 1fr;gap:16px;margin:0 0 12px}
        .sides section{border:1px solid var(--line);border-radius:6px;padding:10px 14px;min-width:0;overflow-wrap:anywhere}
        h2{margin:0;font-size:12px;font-weight:400;color:var(--quiet)}
        .path{margin:0 0 4px;font-weight:600}
        .sides p{margin:0}
        .notes{margin:0 0 12px;padding:0 0 0 18px}
        .legend{margin:0 0 8px;color:var(--quiet);white-space:pre-wrap}
        .scroll{overflow-x:auto;width:fit-content;max-width:100%;margin:0 0 20px;border:1px solid var(--line)}
        .scroll:has(.fixed){width:auto}
        table{border-collapse:collapse}
        table.fixed{table-layout:fixed;width:100%}
        td,th{padding:1px 8px;text-align:left;vertical-align:top;white-space:pre-wrap;overflow-wrap:anywhere}
        table:not(.fixed) td,table:not(.fixed) th{white-space:pre;overflow-wrap:normal}
        th{padding:5px 8px;font-weight:600;border-bottom:1px solid var(--line);background:var(--note)}
        .code td{font:12px/1.5 "Cascadia Mono",Consolas,"DejaVu Sans Mono",monospace;tab-size:4}
        .n{text-align:right;padding-right:6px}
        .b{border-left:1px solid var(--line)}
        .q{color:var(--quiet)}
        .g{background:var(--gap)}
        .c{background:var(--changed)}.l{background:var(--left)}.r{background:var(--right)}.u{background:var(--pale)}
        mark{color:inherit;background:var(--changed-mark);border-radius:2px}
        mark.l{background:var(--left-mark)}mark.r{background:var(--right-mark)}mark.u{background:var(--pale-mark)}
        .w td{padding:3px 8px;text-align:center;color:var(--quiet);background:var(--note)}
        .s{font-weight:600}
        figure{margin:0 0 20px}
        figcaption{margin:0 0 6px;font-weight:600}
        img{display:block;max-width:100%;height:auto;border:1px solid var(--line);background:repeating-conic-gradient(#d8d8d8 0 25%,#fff 0 50%) 0 0/16px 16px}
        footer{color:var(--quiet)}
        @media (max-width:700px){.sides{grid-template-columns:1fr}}
        @media print{body{padding:0;font-size:10pt}*{print-color-adjust:exact;-webkit-print-color-adjust:exact}tr,figure{break-inside:avoid}.scroll{overflow:visible}.code td{font-size:7.5pt}}
        """;

    /// <summary>Writes the page into a file.</summary>
    public static void Save(Report report, string path, IProgress<double>? progress = null, CancellationToken cancellationToken = default) => ReportFile.Write(path, file =>
    {
        using var writer = new StreamWriter(file, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 64 * 1024, leaveOpen: true);
        Write(report, writer, progress, cancellationToken);
    });

    public static void Write(Report report, TextWriter writer, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        // Nothing in a report may run or load anything, whatever is in the files.
        writer.Write(
            "<!DOCTYPE html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n"
            + "<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'; img-src data:\">\n<title>");
        writer.Write($"{Encode(report.Title)}</title>\n<style>\n{Styles}\n</style>\n</head>\n<body>\n<header>\n<p class=\"kind\">{Encode(report.Kind)}</p>\n");
        writer.Write($"<h1>{Encode(report.Title)}</h1>\n<p class=\"summary\">{Encode(report.Summary)}</p>\n<div class=\"sides\">\n");
        WriteSource(writer, "Left", report.Left);
        WriteSource(writer, "Right", report.Right);
        writer.Write("</div>\n");
        if (report.Notes.Count > 0) writer.Write($"<ul class=\"notes\">\n{string.Concat(report.Notes.Select(note => $"<li>{Encode(note)}</li>\n"))}</ul>\n");
        writer.Write("</header>\n<main>\n");
        for (int i = 0; i < report.Parts.Count; i++)
        {
            int part = i;
            var ownProgress = progress is null ? null : new PartProgress(value => progress.Report((part + value) / report.Parts.Count));
            if (report.Parts[i] is ReportTable table) WriteTable(writer, table, ownProgress, cancellationToken);
            else if (report.Parts[i] is ReportPicture picture) WritePicture(writer, picture);
        }

        writer.Write($"</main>\n<footer>{Encode(report.Origin)}</footer>\n</body>\n</html>\n");
    }

    private static void WriteSource(TextWriter writer, string side, ReportSource source)
    {
        writer.Write($"<section>\n<h2>{side}</h2>\n<p class=\"path\">{Encode(source.Path)}</p>\n");
        foreach (string detail in source.Details) writer.Write($"<p>{Encode(detail)}</p>\n");
        writer.Write("</section>\n");
    }

    private static void WritePicture(TextWriter writer, ReportPicture picture)
    {
        writer.Write($"<figure>\n<figcaption>{Encode(picture.Caption)}</figcaption>\n<img alt=\"{Encode(picture.Caption)}\" width=\"{picture.Width}\" height=\"{picture.Height}\" src=\"data:{picture.MediaType};base64,");
        writer.Write(Convert.ToBase64String(picture.Data));
        writer.Write("\">\n</figure>\n");
    }

    private static void WriteTable(TextWriter writer, ReportTable table, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        // Columns that share the rest are only equally wide if the browser does not look at what is in them.
        bool isFixed = table.Columns.Any(column => column.Length is null);
        if (table.Legend.Length > 0) writer.Write($"<p class=\"legend\">{Encode(table.Legend)}</p>\n");
        writer.Write($"<div class=\"scroll\">\n<table class=\"{(isFixed ? "fixed" : "")}{(table.IsCode ? " code" : "")}\">\n");
        if (isFixed)
        {
            writer.Write("<colgroup>");
            foreach (var column in table.Columns) writer.Write(column.Length is { } length ? $"<col style=\"width:calc({length}ch + 18px)\">" : "<col>");
            writer.Write("</colgroup>\n");
        }

        if (table.HasNames)
        {
            writer.Write("<thead><tr>");
            foreach (var column in table.Columns) writer.Write($"<th{GetClasses(column, null)}>{Encode(column.Name)}</th>");
            writer.Write("</tr></thead>\n");
        }

        writer.Write("<tbody>\n");
        for (int i = 0; i < table.Rows.Count; i++)
        {
            if (i % RowsPerStep == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report((double)i / table.Rows.Count);
            }

            var row = table.Rows[i];
            if (row.IsWide)
            {
                writer.Write($"<tr class=\"w\"><td colspan=\"{table.Columns.Count}\">{Encode(row.Cells[0].Text)}</td></tr>\n");
                continue;
            }

            writer.Write("<tr>");
            for (int column = 0; column < row.Cells.Count; column++) WriteCell(writer, table.Columns[column], row.Cells[column]);
            writer.Write("</tr>\n");
        }

        writer.Write("</tbody>\n</table>\n</div>\n");
    }

    private static void WriteCell(TextWriter writer, ReportColumn column, ReportCell cell)
    {
        writer.Write($"<td{GetClasses(column, cell)}");
        if (cell.Depth > 0) writer.Write($" style=\"padding-left:{8 + cell.Depth * 18}px\"");
        writer.Write('>');
        if (cell.Marks.Count == 0) writer.Write(Encode(cell.Text));
        else
        {
            foreach (var (text, tone) in cell.Split())
            {
                writer.Write(tone switch
                {
                    ReportTone.None => Encode(text),
                    ReportTone.LeftOnly or ReportTone.RightOnly or ReportTone.Unimportant => $"<mark class=\"{GetClass(tone)}\">{Encode(text)}</mark>",
                    _ => $"<mark>{Encode(text)}</mark>",
                });
            }
        }

        writer.Write("</td>");
    }

    private static string GetClasses(ReportColumn column, ReportCell? cell)
    {
        string classes = string.Join(' ', new[]
        {
            column.IsRight ? "n" : "", column.StartsSide ? "b" : "", cell is null ? "" : GetClass(cell.Tone), cell?.IsBold == true ? "s" : "",
        }.Where(name => name.Length > 0));
        return classes.Length == 0 ? "" : $" class=\"{classes}\"";
    }

    private static string GetClass(ReportTone tone) => tone switch
    {
        ReportTone.Quiet or ReportTone.Note => "q",
        ReportTone.Gap => "g",
        ReportTone.Changed => "c",
        ReportTone.LeftOnly => "l",
        ReportTone.RightOnly => "r",
        ReportTone.Unimportant => "u",
        _ => "",
    };

    private static string Encode(string text) => WebUtility.HtmlEncode(text);

    /// <summary>Unlike <see cref="Progress{T}"/>, this reports at once and on the same thread.</summary>
    private sealed class PartProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
