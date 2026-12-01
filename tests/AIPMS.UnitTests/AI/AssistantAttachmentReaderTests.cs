using System.IO.Compression;
using System.Text;
using AIPMS.Application.Features.AcademicKnowledge;
using AIPMS.Application.Features.Files.Abstractions;
using AIPMS.Infrastructure.Services;
using ClosedXML.Excel;
using Xunit;

namespace AIPMS.UnitTests.AI;

public sealed class AssistantAttachmentReaderTests
{
    [Fact]
    public void ReadsUtf8TextAndSanitizesPath()
    {
        var file = Assert.Single(AssistantAttachmentReader.Read([new("../../note.txt", Encoding.UTF8.GetBytes("Xin chào"))], default));
        Assert.Equal("note.txt", file.Name);
        Assert.Equal("Xin chào", file.Text);
        Assert.Null(file.Image);
        Assert.Equal(64, file.Checksum.Length);
    }

    [Theory]
    [InlineData("fake.png", "plain text")]
    [InlineData("fake.pdf", "plain text")]
    [InlineData("fake.docx", "plain text")]
    [InlineData("run.exe", "binary")]
    [InlineData("bad.txt", "\0")]
    public void RejectsSpoofedAndUnsupportedFiles(string name, string content) =>
        Assert.Throws<ArgumentException>(() => AssistantAttachmentReader.Read([new(name, Encoding.UTF8.GetBytes(content))], default));

    [Fact]
    public void RejectsOversizedAndTooManyAttachments()
    {
        Assert.Throws<ArgumentException>(() => AssistantAttachmentReader.Read([new("large.txt", new byte[AssistantAttachmentReader.MaxFileBytes + 1])], default));
        Assert.Throws<ArgumentException>(() => AssistantAttachmentReader.Read(Enumerable.Range(0, 5).Select(i => new AssistantUpload($"{i}.txt", [65])).ToArray(), default));
        Assert.Throws<ArgumentException>(() => AssistantAttachmentReader.Read([new("long.txt", Encoding.UTF8.GetBytes(new string('a', 20001)))], default));
    }

    [Fact]
    public void AcceptsConfiguredFileAndRequestBoundaries()
    {
        static byte[] Png(int length)
        {
            var bytes = new byte[length];
            new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }.CopyTo(bytes, 0);
            return bytes;
        }

        var files = new[]
        {
            new AssistantUpload("first.png", Png(AssistantAttachmentReader.MaxFileBytes)),
            new AssistantUpload("second.png", Png(AssistantAttachmentReader.MaxFileBytes))
        };

        var result = AssistantAttachmentReader.Read(files, default);
        Assert.Equal(2, result.Count);
        Assert.All(result, attachment => Assert.Equal("image/png", attachment.MediaType));
    }

    [Fact]
    public void ExtractsDocxParagraphsWithoutFollowingExternalEntities()
    {
        byte[] Docx(string xml)
        {
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            using (var writer = new StreamWriter(zip.CreateEntry("word/document.xml").Open())) writer.Write(xml);
            return stream.ToArray();
        }
        var bytes = Docx("""<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>Project memo</w:t></w:r></w:p></w:body></w:document>""");
        Assert.Equal("Project memo", Assert.Single(AssistantAttachmentReader.Read([new("memo.docx", bytes)], default)).Text);
        var hostile = Docx("""<!DOCTYPE x [<!ENTITY secret SYSTEM "file:///private">]><x>&secret;</x>""");
        Assert.Throws<ArgumentException>(() => AssistantAttachmentReader.Read([new("bad.docx", hostile)], default));
    }

    [Fact]
    public void ExtractsXlsxSheetsSafelyAndRejectsMacrosOrCorruptPackages()
    {
        byte[] BuildValidXlsx()
        {
            using var book = new XLWorkbook();
            var sheet = book.Worksheets.Add("Tiêu chí");
            sheet.Cell("A1").Value = "Tên tiêu chí";
            sheet.Cell("B1").Value = "Trọng số";
            sheet.Cell("A2").Value = "Kiến trúc hệ thống";
            sheet.Cell("B2").Value = 40;
            using var ms = new MemoryStream();
            book.SaveAs(ms);
            return ms.ToArray();
        }

        var valid = Assert.Single(AssistantAttachmentReader.Read([new("rubric.xlsx", BuildValidXlsx())], default));
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", valid.MediaType);
        Assert.Contains("[Sheet: Tiêu chí]", valid.Text);
        Assert.Contains("Kiến trúc hệ thống | 40", valid.Text);

        // Reject spoofed/non-zip xlsx
        Assert.Throws<ArgumentException>(() => AssistantAttachmentReader.Read([new("fake.xlsx", Encoding.UTF8.GetBytes("not a zip"))], default));

        // Reject xlsx containing vbaProject macro payload
        using var macroStream = new MemoryStream();
        using (var zip = new ZipArchive(macroStream, ZipArchiveMode.Create, true))
        {
            using (var w = new StreamWriter(zip.CreateEntry("xl/workbook.xml").Open())) w.Write("<workbook/>");
            using (var w = new StreamWriter(zip.CreateEntry("xl/vbaProject.bin").Open())) w.Write("macro");
        }
        Assert.Throws<ArgumentException>(() => AssistantAttachmentReader.Read([new("macro.xlsx", macroStream.ToArray())], default));
    }

    [Fact]
    public void ReadsLargeDocxForKnowledgeIngestionAndTruncatesCleanly()
    {
        byte[] BuildDocx(string bodyText)
        {
            using var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            using (var writer = new StreamWriter(zip.CreateEntry("word/document.xml").Open()))
            {
                writer.Write($"""<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>{bodyText}</w:t></w:r></w:p></w:body></w:document>""");
            }
            return stream.ToArray();
        }

        var mediumDocx = BuildDocx(new string('A', 30000));
        // Interactive chat attachment reader keeps strict 20k char limit
        Assert.Throws<ArgumentException>(() => AssistantAttachmentReader.Read([new("rds.docx", mediumDocx)], default));

        // Knowledge base ingestion reader accepts full real-world templates up to 98k chars
        var extracted = AssistantAttachmentReader.ReadForKnowledgeIngestion(new("rds.docx", mediumDocx), default, out var truncatedMedium);
        Assert.False(truncatedMedium);
        Assert.Equal(30000, extracted.Text!.Length);

        // Huge documents truncate gracefully instead of throwing 400
        var hugeDocx = BuildDocx(new string('B', 110000));
        var truncatedExtract = AssistantAttachmentReader.ReadForKnowledgeIngestion(new("huge.docx", hugeDocx), default, out var truncatedHuge);
        Assert.True(truncatedHuge);
        Assert.Equal(AssistantAttachmentReader.MaxKnowledgeTextLength, truncatedExtract.Text!.Length);

        // Hostile XXE still rejected
        using var xxeStream = new MemoryStream();
        using (var zip = new ZipArchive(xxeStream, ZipArchiveMode.Create, true))
        using (var writer = new StreamWriter(zip.CreateEntry("word/document.xml").Open()))
            writer.Write("""<!DOCTYPE x [<!ENTITY secret SYSTEM "file:///private">]><x>&secret;</x>""");
        Assert.Throws<ArgumentException>(() => AssistantAttachmentReader.ReadForKnowledgeIngestion(new("bad.docx", xxeStream.ToArray()), default, out _));
    }

    [Fact]
    public void FallsBackToOpenXmlWhenClosedXmlFailsOnInvalidPictureNameInXlsx()
    {
        // Reproduce real ClosedXML crash: embedded drawing picture whose name contains :\/?*[]
        byte[] BuildXlsxWithBrokenPictureName()
        {
            using var book = new XLWorkbook();
            var sheet = book.Worksheets.Add("Checklist");
            sheet.Cell("A1").Value = "Mã mục";
            sheet.Cell("B1").Value = "Nội dung kiểm tra";
            sheet.Cell("A2").Value = "CHK-01";
            sheet.Cell("B2").Value = "Đủ tài liệu SDS và ERD";
            using var baseStream = new MemoryStream();
            book.SaveAs(baseStream);

            using var output = new MemoryStream();
            using (var inputZip = new ZipArchive(new MemoryStream(baseStream.ToArray()), ZipArchiveMode.Read))
            using (var outZip = new ZipArchive(output, ZipArchiveMode.Create, true))
            {
                foreach (var entry in inputZip.Entries)
                {
                    if (entry.FullName.Equals("xl/worksheets/sheet1.xml", StringComparison.OrdinalIgnoreCase))
                    {
                        using var reader = new StreamReader(entry.Open());
                        var xml = reader.ReadToEnd();
                        xml = xml.Replace("</worksheet>", """<drawing r:id="rId99" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"/></worksheet>""");
                        using var w = new StreamWriter(outZip.CreateEntry(entry.FullName).Open());
                        w.Write(xml);
                    }
                    else
                    {
                        using var src = entry.Open();
                        using var dst = outZip.CreateEntry(entry.FullName).Open();
                        src.CopyTo(dst);
                    }
                }

                using (var w = new StreamWriter(outZip.CreateEntry("xl/worksheets/_rels/sheet1.xml.rels").Open()))
                    w.Write("""<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId99" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/drawing" Target="../drawings/drawing1.xml"/></Relationships>""");
                using (var w = new StreamWriter(outZip.CreateEntry("xl/drawings/drawing1.xml").Open()))
                    w.Write("""<?xml version="1.0" encoding="UTF-8"?><xdr:wsDr xmlns:xdr="http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><xdr:twoCellAnchor><xdr:from><xdr:col>0</xdr:col><xdr:colOff>0</xdr:colOff><xdr:row>0</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:from><xdr:to><xdr:col>1</xdr:col><xdr:colOff>0</xdr:colOff><xdr:row>1</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:to><xdr:pic><xdr:nvPicPr><xdr:cNvPr id="2" name="Picture:1/FPT[Logo]"/><xdr:cNvPicPr/></xdr:nvPicPr><xdr:blipFill><a:blip r:embed="rId1"/></xdr:blipFill><xdr:spPr/></xdr:pic><xdr:clientData/></xdr:twoCellAnchor></xdr:wsDr>""");
                using (var w = new StreamWriter(outZip.CreateEntry("xl/drawings/_rels/drawing1.xml.rels").Open()))
                    w.Write("""<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/image" Target="../media/image1.png"/></Relationships>""");
                using (var dst = outZip.CreateEntry("xl/media/image1.png").Open())
                    dst.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13 });
            }
            return output.ToArray();
        }

        var bytes = BuildXlsxWithBrokenPictureName();
        // Confirm ClosedXML itself rejects this file so the fallback is genuinely exercised
        Assert.ThrowsAny<Exception>(() => { using var wb = new XLWorkbook(new MemoryStream(bytes, false)); });

        var knowledge = AssistantAttachmentReader.ReadForKnowledgeIngestion(new("checklist.xlsx", bytes), default, out var truncated);
        Assert.False(truncated);
        Assert.Contains("[Sheet: Checklist]", knowledge.Text);
        Assert.Contains("CHK-01 | Đủ tài liệu SDS và ERD", knowledge.Text);

        var chat = Assert.Single(AssistantAttachmentReader.Read([new("checklist.xlsx", bytes)], default));
        Assert.Contains("CHK-01 | Đủ tài liệu SDS và ERD", chat.Text);
    }

    [Fact]
    public void AcceptsManyEntryXlsxForKnowledgeIngestionAndStillBlocksExternalLinks()
    {
        using var okStream = new MemoryStream();
        using (var zip = new ZipArchive(okStream, ZipArchiveMode.Create, true))
        {
            using (var w = new StreamWriter(zip.CreateEntry("xl/workbook.xml").Open()))
                w.Write("""<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Plan" sheetId="1" r:id="rId1"/></sheets></workbook>""");
            using (var w = new StreamWriter(zip.CreateEntry("xl/_rels/workbook.xml.rels").Open()))
                w.Write("""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Target="worksheets/sheet1.xml"/></Relationships>""");
            using (var w = new StreamWriter(zip.CreateEntry("xl/worksheets/sheet1.xml").Open()))
                w.Write("""<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData><row r="1"><c r="A1" t="inlineStr"><is><t>G1</t></is></c><c r="B1" t="inlineStr"><is><t>20%</t></is></c></row></sheetData></worksheet>""");
            for (var i = 0; i < 220; i++)
            {
                using var w = new StreamWriter(zip.CreateEntry($"custom/meta{i}.xml").Open());
                w.Write("<m/>");
            }
        }

        var extracted = AssistantAttachmentReader.ReadForKnowledgeIngestion(new("big-entries.xlsx", okStream.ToArray()), default, out _);
        Assert.Contains("[Sheet: Plan]", extracted.Text);
        Assert.Contains("G1 | 20%", extracted.Text);

        using var extLinkStream = new MemoryStream();
        using (var zip = new ZipArchive(extLinkStream, ZipArchiveMode.Create, true))
        {
            using (var w = new StreamWriter(zip.CreateEntry("xl/workbook.xml").Open())) w.Write("<workbook/>");
            using (var w = new StreamWriter(zip.CreateEntry("xl/externalLinks/externalLink1.xml").Open())) w.Write("<externalLink/>");
        }
        Assert.Throws<ArgumentException>(() => AssistantAttachmentReader.ReadForKnowledgeIngestion(new("ext.xlsx", extLinkStream.ToArray()), default, out _));
    }

    [Fact]
    public void FormatsDocxTablesIncludesHeadersAndAvoidsFallbackTextBoxDuplication()
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            using (var w = new StreamWriter(zip.CreateEntry("word/document.xml").Open()))
                w.Write("""
                    <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"
                                xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006">
                      <w:body>
                        <w:p><w:r><w:t>I. Overview</w:t></w:r></w:p>
                        <w:tbl>
                          <w:tr>
                            <w:tc><w:p><w:r><w:t>No</w:t></w:r></w:p></w:tc>
                            <w:tc><w:p><w:r><w:t>Package</w:t></w:r></w:p></w:tc>
                          </w:tr>
                          <w:tr>
                            <w:tc><w:p><w:r><w:t>01</w:t></w:r></w:p></w:tc>
                            <w:tc><w:p><w:r><w:t>core-api</w:t></w:r></w:p></w:tc>
                          </w:tr>
                        </w:tbl>
                        <w:p>
                          <mc:AlternateContent>
                            <mc:Choice Requires="wps"><w:txbxContent><w:p><w:r><w:t>Unique Callout</w:t></w:r></w:p></w:txbxContent></mc:Choice>
                            <mc:Fallback><w:txbxContent><w:p><w:r><w:t>Unique Callout</w:t></w:r></w:p></w:txbxContent></mc:Fallback>
                          </mc:AlternateContent>
                        </w:p>
                      </w:body>
                    </w:document>
                    """);
            using (var w = new StreamWriter(zip.CreateEntry("word/header1.xml").Open()))
                w.Write("""<w:hdr xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:p><w:r><w:t>SEP490-DOC-v2</w:t></w:r></w:p></w:hdr>""");
        }

        var extracted = AssistantAttachmentReader.ReadForKnowledgeIngestion(new("sds.docx", stream.ToArray()), default, out _);
        Assert.Contains("No | Package", extracted.Text);
        Assert.Contains("01 | core-api", extracted.Text);
        Assert.Contains("SEP490-DOC-v2", extracted.Text);
        Assert.Equal(1, extracted.Text!.Split("Unique Callout").Length - 1);
    }

    [Fact]
    public void DecodesUtf16AndAnsiCsvSafelyWhileRejectingNullBytes()
    {
        var utf16Bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("Title,Owner\nTask 1,An")).ToArray();
        var utf16 = AssistantAttachmentReader.ReadForKnowledgeIngestion(new("utf16.csv", utf16Bytes), default, out _);
        Assert.Contains("Title,Owner", utf16.Text);

        var ansiBytes = new byte[] { (byte)'A', (byte)',', 0xE9, (byte)'\n', (byte)'1', (byte)',', (byte)'2' };
        var ansi = AssistantAttachmentReader.ReadForKnowledgeIngestion(new("ansi.csv", ansiBytes), default, out _);
        Assert.Contains("A,é", ansi.Text);

        var binaryBytes = new byte[] { 0xFF, 0x00, 0x41, 0x42 };
        Assert.Throws<ArgumentException>(() => AssistantAttachmentReader.ReadForKnowledgeIngestion(new("bin.csv", binaryBytes), default, out _));
    }

    [Fact]
    public async Task ConvertsLegacyAndMisnamedOleOfficeDocumentsWhenConverterEnabled()
    {
        var oleHeader = new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0x01, 0x02 };
        var fakePdf = Encoding.ASCII.GetBytes("%PDF-1.4 dummy");
        var converter = new StubOfficePdfConverter(isEnabled: true, result: fakePdf);

        var convertedDoc = await AssistantAttachmentReader.ConvertLegacyOfficeIfNeededAsync(new("old-spec.doc", oleHeader), converter, default);
        Assert.Equal("old-spec.pdf", convertedDoc.FileName);
        Assert.Equal("old-spec.doc", converter.LastFileName);

        // Legacy .doc file renamed to .docx is automatically detected by OLE2 magic bytes
        var convertedMisnamed = await AssistantAttachmentReader.ConvertLegacyOfficeIfNeededAsync(new("renamed.docx", oleHeader), converter, default);
        Assert.Equal("renamed.pdf", convertedMisnamed.FileName);
        Assert.Equal("renamed.doc", converter.LastFileName);

        // Disabled converter gives actionable Vietnamese error
        var disabledConverter = new StubOfficePdfConverter(isEnabled: false, result: fakePdf);
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            AssistantAttachmentReader.ConvertLegacyOfficeIfNeededAsync(new("old.xls", oleHeader), disabledConverter, default));
        Assert.Contains(".XLS", ex.Message);
    }

    private sealed class StubOfficePdfConverter(bool isEnabled, byte[] result) : IOfficePdfConverter
    {
        public bool IsEnabled => isEnabled;
        public string? LastFileName { get; private set; }

        public Task<byte[]> ConvertToPdfAsync(string fileName, byte[] bytes, CancellationToken ct = default)
        {
            LastFileName = fileName;
            return Task.FromResult(result);
        }
    }
}
