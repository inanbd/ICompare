using System.IO;
using System.IO.Compression;

namespace ICompare.Core.Tests.Tables;

/// <summary>Creates Excel files for tests. The tests of the app use it too.</summary>
internal static class WorkbookWriter
{
    /// <summary>Writes the smallest file that Excel opens. Style 1 is a date, 2 a duration and 3 a time.</summary>
    public static void Write(string path, params (string Name, string Rows)[] sheets)
    {
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        const string main = "xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"";
        const string office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string package = "http://schemas.openxmlformats.org/package/2006";
        const string content = "application/vnd.openxmlformats-officedocument.spreadsheetml";
        Add("[Content_Types].xml",
            $"""<Types xmlns="{package}/content-types"><Default Extension="xml" ContentType="application/xml"/><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Override PartName="/xl/workbook.xml" ContentType="{content}.sheet.main+xml"/></Types>""");
        Add("_rels/.rels", $"""<Relationships xmlns="{package}/relationships"><Relationship Id="rId1" Type="{office}/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
        Add("xl/workbook.xml",
            $"""<workbook {main} xmlns:r="{office}"><sheets>{string.Concat(sheets.Select((sheet, i) => $"<sheet name=\"{sheet.Name}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 1}\"/>"))}</sheets></workbook>""");
        Add("xl/_rels/workbook.xml.rels",
            $"""<Relationships xmlns="{package}/relationships">{string.Concat(sheets.Select((_, i) => $"<Relationship Id=\"rId{i + 1}\" Type=\"{office}/worksheet\" Target=\"worksheets/sheet{i + 1}.xml\"/>"))}<Relationship Id="rId98" Type="{office}/styles" Target="styles.xml"/><Relationship Id="rId99" Type="{office}/sharedStrings" Target="sharedStrings.xml"/></Relationships>""");
        Add("xl/styles.xml", $"""<styleSheet {main}><cellXfs count="4"><xf numFmtId="0"/><xf numFmtId="14" applyNumberFormat="1"/><xf numFmtId="46" applyNumberFormat="1"/><xf numFmtId="21" applyNumberFormat="1"/></cellXfs></styleSheet>""");
        Add("xl/sharedStrings.xml", $"""<sst {main}><si><t>Name</t></si><si><t>Price</t></si><si><t>a	b "c"&#10;d</t></si></sst>""");
        for (int i = 0; i < sheets.Length; i++) Add($"xl/worksheets/sheet{i + 1}.xml", $"<worksheet {main}><sheetData>{sheets[i].Rows}</sheetData></worksheet>");

        void Add(string name, string text)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(text);
        }
    }
}
