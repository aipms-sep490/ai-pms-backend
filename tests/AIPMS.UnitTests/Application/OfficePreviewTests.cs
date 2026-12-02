using System.IO.Compression;
using System.Text;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Infrastructure.Services.Projects;
using ClosedXML.Excel;

namespace AIPMS.UnitTests.Application;

public sealed class OfficePreviewTests
{
    [Fact]
    public void Docx_returns_plain_text_without_executing_markup()
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
        {
            using (var content = zip.CreateEntry("[Content_Types].xml").Open())
                content.Write(Encoding.UTF8.GetBytes("<Types/>"));
            using (var document = zip.CreateEntry("word/document.xml").Open())
                document.Write(Encoding.UTF8.GetBytes("""
                    <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>Xin chào &amp; hướng dẫn</w:t></w:r></w:p></w:body></w:document>
                    """));
        }
        var result = new OfficePreviewService().Preview("template.docx", bytes.ToArray());
        Assert.Equal("DOCX_TEXT", result.Kind);
        Assert.Equal("Xin chào & hướng dẫn", Assert.Single(result.Paragraphs));
    }

    [Fact]
    public void Xlsx_returns_bounded_readonly_grid()
    {
        using var book = new XLWorkbook();
        var sheet = book.Worksheets.Add("Tiêu chí");
        sheet.Cell("A1").Value = "Gate 1";
        sheet.Cell("B1").Value = 50;
        using var bytes = new MemoryStream();
        book.SaveAs(bytes);
        var result = new OfficePreviewService().Preview("rubric.xlsx", bytes.ToArray());
        Assert.Equal("XLSX_GRID", result.Kind);
        Assert.Equal("Tiêu chí", Assert.Single(result.Sheets).Name);
        Assert.Equal(["Gate 1", "50"], result.Sheets[0].Rows[0]);
    }

    [Fact]
    public void Rejects_oversized_and_unsupported_files()
    {
        var service = new OfficePreviewService();
        Assert.Throws<ValidationException>(() => service.Preview("a.docx", new byte[OfficePreviewService.MaxBytes + 1]));
        Assert.Throws<ValidationException>(() => service.Preview("a.xls", [1, 2, 3]));
    }

    [Fact]
    public void Rejects_docx_dtd_and_xlsx_external_links()
    {
        static byte[] Package(string entryName, string body)
        {
            using var bytes = new MemoryStream();
            using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
            {
                using (var type = zip.CreateEntry("[Content_Types].xml").Open()) type.Write(Encoding.UTF8.GetBytes("<Types/>"));
                using (var entry = zip.CreateEntry(entryName).Open()) entry.Write(Encoding.UTF8.GetBytes(body));
            }
            return bytes.ToArray();
        }
        var service = new OfficePreviewService();
        Assert.Throws<ValidationException>(() => service.Preview("unsafe.docx",
            Package("word/document.xml", "<!DOCTYPE root [<!ENTITY x SYSTEM 'file:///secret'>]><root>&x;</root>")));
        Assert.Throws<ValidationException>(() => service.Preview("unsafe.xlsx",
            Package("xl/externalLinks/externalLink1.xml", "<link/>")));
    }

    [Fact]
    public void Pptx_orders_slides_numerically_so_slide10_follows_slide9()
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
        {
            using (var content = zip.CreateEntry("[Content_Types].xml").Open())
                content.Write(Encoding.UTF8.GetBytes("<Types/>"));
            foreach (var (slideNumber, title) in new[] { (1, "Intro"), (2, "Scope"), (10, "Conclusion"), (9, "Demo") })
            {
                using var slide = zip.CreateEntry($"ppt/slides/slide{slideNumber}.xml").Open();
                slide.Write(Encoding.UTF8.GetBytes($"""
                    <p:sld xmlns:p="http://schemas.openxmlformats.org/presentationml/2006/main" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main">
                      <p:cSld><p:spTree><p:sp><p:txBody><a:p><a:r><a:t>{title}</a:t></a:r></a:p></p:txBody></p:sp></p:spTree></p:cSld>
                    </p:sld>
                    """));
            }
        }

        var result = new OfficePreviewService().Preview("defense.pptx", bytes.ToArray());

        Assert.Equal("PPTX_SLIDES", result.Kind);
        Assert.Equal(
            ["Slide 1: Intro", "Slide 2: Scope", "Slide 3: Demo", "Slide 4: Conclusion"],
            result.Paragraphs);
    }

    [Fact]
    public void Zip_returns_tree_listing_and_rejects_path_traversal()
    {
        using var safeBytes = new MemoryStream();
        using (var zip = new ZipArchive(safeBytes, ZipArchiveMode.Create, true))
        {
            using (var readme = zip.CreateEntry("docs/README.md").Open())
                readme.Write(Encoding.UTF8.GetBytes("# Capstone"));
        }

        var result = new OfficePreviewService().Preview("artifact.zip", safeBytes.ToArray());
        Assert.Equal("ZIP_TREE", result.Kind);
        var entry = Assert.Single(result.ZipEntries!);
        Assert.Equal("docs/README.md", entry.Path);

        using var unsafeBytes = new MemoryStream();
        using (var zip = new ZipArchive(unsafeBytes, ZipArchiveMode.Create, true))
        {
            using (var evil = zip.CreateEntry("../secret.txt").Open())
                evil.Write(Encoding.UTF8.GetBytes("nope"));
        }

        Assert.Throws<ValidationException>(() => new OfficePreviewService().Preview("bad.zip", unsafeBytes.ToArray()));
    }
}
