"""Sample resumes and context for testing the Resume & context panel on a scratch copy (never the real ai folder)."""
import os
import sys
import zipfile
from xml.sax.saxutils import escape

target = sys.argv[1]  # scratch app folder
files = os.path.join(target, "..", "testfiles")
os.makedirs(os.path.join(target, "ai"), exist_ok=True)
os.makedirs(files, exist_ok=True)
os.makedirs(os.path.join(target, "nosites"), exist_ok=True)


def docx(path, paragraphs):
    body = "".join(f'<w:p><w:r><w:t xml:space="preserve">{escape(p)}</w:t></w:r></w:p>' for p in paragraphs)
    with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as z:
        z.writestr("[Content_Types].xml",
                   '<?xml version="1.0" encoding="UTF-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
                   '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'
                   '<Default Extension="xml" ContentType="application/xml"/>'
                   '<Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>')
        z.writestr("_rels/.rels",
                   '<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
                   '<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>')
        z.writestr("word/document.xml",
                   '<?xml version="1.0" encoding="UTF-8"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">'
                   f"<w:body>{body}</w:body></w:document>")


v1 = ["Sam Sample", "IT Systems Engineer", "Experience", "Acme Labs, 2019-2025: ran lab IT and validated systems.",
      "Skills", "Windows Server, Active Directory, Veeva Vault, GxP validation", "Education", "B.S. Information Systems"]
v2 = ["Sam Sample", "Senior IT Systems Engineer", "Experience", "Acme Labs, 2019-2025: ran lab IT and validated systems.",
      "Beta Bio, 2025-now: leads computer system validation for manufacturing.",
      "Skills", "Windows Server, Active Directory, Veeva Vault, GxP validation, Azure", "Education", "B.S. Information Systems"]
docx(os.path.join(target, "ai", "resume.docx"), v1)
docx(os.path.join(files, "Sam Sample Resume 2026.docx"), v2)

pdf = (b"%PDF-1.4\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n2 0 obj<</Type/Pages/Kids[3 0 R]/Count 1>>endobj\n"
       b"3 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 612 792]>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF\n")
open(os.path.join(files, "Sam Sample Resume.pdf"), "wb").write(pdf)
open(os.path.join(files, "not-really.docx"), "wb").write(b"This is plain text pretending to be a Word document.")

open(os.path.join(target, "ai", "context.md"), "w", encoding="utf-8", newline="\n").write(
    "# What I'm looking for\n\n## Roles I want\n- Lab IT and validated systems\n\n## Location\n- Remote or Boston area\n")
print("ok")
