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

    [Fact]
    public void Split_limits_allow_streaming_8mib_zip_and_reject_oversized_office_or_zip()
    {
        Assert.Equal(5 * 1024 * 1024, OfficePreviewService.MaxOfficeBytes);
        Assert.Equal(20 * 1024 * 1024, OfficePreviewService.MaxZipBytes);

        // Build an ~8 MiB ZIP (stored uncompressed payload so archive size > 5 MiB Office cap and <= 20 MiB ZIP cap)
        using var zipStream = new MemoryStream();
        using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("bundle/video-demo.bin", CompressionLevel.NoCompression);
            using var s = entry.Open();
            var chunk = new byte[1024 * 1024];
            for (var i = 0; i < 8; i++)
                s.Write(chunk, 0, chunk.Length);
        }
        Assert.InRange(zipStream.Length, OfficePreviewService.MaxOfficeBytes + 1, OfficePreviewService.MaxZipBytes);

        var service = new OfficePreviewService();

        // 1. Seekable 8 MiB ZIP succeeds via streaming ZipArchive
        zipStream.Position = 0;
        var seekableResult = service.Preview("capstone-bundle.zip", zipStream, zipStream.Length);
        Assert.Equal("ZIP_TREE", seekableResult.Kind);
        var zipEntry = Assert.Single(seekableResult.ZipEntries!);
        Assert.Equal("bundle/video-demo.bin", zipEntry.Path);
        Assert.Equal(8L * 1024 * 1024, zipEntry.SizeBytes);

        // 2. Non-seekable 8 MiB ZIP succeeds via bounded buffering
        zipStream.Position = 0;
        using var nonSeekable = new NonSeekableReadStream(zipStream);
        var streamedResult = service.Preview("capstone-bundle.zip", nonSeekable);
        Assert.Equal("ZIP_TREE", streamedResult.Kind);
        Assert.Single(streamedResult.ZipEntries!);

        // 3. Declared knownLength > MaxZipBytes (20 MiB) rejects BEFORE reading a single byte
        using var neverReadZip = new ThrowOnReadStream();
        Assert.Throws<ValidationException>(() =>
            service.Preview("huge.zip", neverReadZip, OfficePreviewService.MaxZipBytes + 1));
        Assert.Equal(0, neverReadZip.ReadCalls);

        // 4. Declared knownLength > MaxOfficeBytes (5 MiB) for DOCX rejects BEFORE reading a single byte
        using var neverReadDocx = new ThrowOnReadStream();
        Assert.Throws<ValidationException>(() =>
            service.Preview("huge.docx", neverReadDocx, OfficePreviewService.MaxOfficeBytes + 1));
        Assert.Equal(0, neverReadDocx.ReadCalls);

        // 5. Non-seekable ZIP stream exceeding 20 MiB without knownLength is capped strictly at MaxZipBytes + 1 bytes
        using var endlessStream = new SyntheticByteStream(OfficePreviewService.MaxZipBytes + 5 * 1024 * 1024);
        Assert.Throws<ValidationException>(() => service.Preview("overflow.zip", endlessStream));
        Assert.Equal(OfficePreviewService.MaxZipBytes + 1, endlessStream.BytesRead);
    }

    private sealed class NonSeekableReadStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ThrowOnReadStream : Stream
    {
        public int ReadCalls { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            ReadCalls++;
            throw new InvalidOperationException("Stream should not be read when knownLength exceeds limit.");
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class SyntheticByteStream(long totalBytes) : Stream
    {
        public long BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var remaining = totalBytes - BytesRead;
            if (remaining <= 0) return 0;
            var toCopy = (int)Math.Min(count, remaining);
            Array.Fill(buffer, (byte)0x41, offset, toCopy);
            BytesRead += toCopy;
            return toCopy;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
