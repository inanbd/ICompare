"""Makes the documents in this folder that need other programs: python-docx, LibreOffice, msoffcrypto-tool and pypdf."""
import io, pathlib, subprocess, tempfile
import msoffcrypto.format.ooxml
from docx import Document
from docx.oxml import OxmlElement, parse_xml
from docx.oxml.ns import nsdecls, qn
from pypdf import PdfReader, PdfWriter

out = pathlib.Path(__file__).resolve().parent
work = pathlib.Path(tempfile.mkdtemp())


def add_field(paragraph, code, result):
    for kind, value in (("begin", None), ("code", code), ("separate", None), ("text", result), ("end", None)):
        run = paragraph.add_run()
        if kind == "text":
            run.text = value
            continue
        element = OxmlElement("w:instrText" if kind == "code" else "w:fldChar")
        if kind == "code":
            element.text = value
        else:
            element.set(qn("w:fldCharType"), kind)
        run._r.append(element)


def convert(path, extension):
    subprocess.run(["soffice", "--headless", "--convert-to", extension, "--outdir", work, path], check=True, stdout=subprocess.DEVNULL)
    return (work / path.name).with_suffix("." + extension)


document = Document()
section = document.sections[0]
section.header.paragraphs[0].text = "Contract 2026"
footer = section.footer.paragraphs[0]
footer.add_run("Page ")
add_field(footer, " PAGE ", "1")
document.add_heading("Services agreement “final”", 1)
document.add_paragraph("First item", style="List Number")
price = document.add_paragraph("The price is ")
price._p.append(parse_xml(f'<w:del {nsdecls("w")} w:id="1" w:author="a"><w:r><w:delText>100</w:delText></w:r></w:del>'))
price._p.append(parse_xml(f'<w:ins {nsdecls("w")} w:id="2" w:author="a"><w:r><w:t>250</w:t></w:r></w:ins>'))
price.add_run(" euros per month.")
price.add_run(" secret").font.hidden = True
document.add_paragraph("Grüße aus Łódź, 東京")
table = document.add_table(rows=2, cols=3)
for i, row in enumerate(table.rows):
    for j, cell in enumerate(row.cells):
        cell.text = f"cell {i}{j}"
table.rows[1].cells[1].text = ""
document.add_paragraph("After the table.")
path = work / "old.docx"
document.save(path)
(out / "old.doc").write_bytes(convert(path, "doc").read_bytes())

simple = Document()
simple.add_paragraph("Nobody can read this.")
path = work / "locked.docx"
simple.save(path)
with open(path, "rb") as source, open(out / "locked.docx", "w+b") as target:
    msoffcrypto.format.ooxml.OOXMLFile(source).encrypt("secret", target)

writer = PdfWriter()
for page in PdfReader(convert(path, "pdf")).pages:
    writer.add_page(page)
writer.encrypt("secret")
writer.write(out / "locked.pdf")

# Sideways like many scanned pages, but with text.
writer = PdfWriter()
for page in PdfReader(convert(work / "old.docx", "pdf")).pages:
    writer.add_page(page.rotate(90))
writer.write(out / "sideways.pdf")
