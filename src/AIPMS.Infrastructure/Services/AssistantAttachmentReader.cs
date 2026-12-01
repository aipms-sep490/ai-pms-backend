using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using AIPMS.Application.Features.AcademicKnowledge;
using AIPMS.Application.Features.AiAssistant.Abstractions;
using AIPMS.Application.Features.Files;
using AIPMS.Application.Features.Files.Abstractions;
using ClosedXML.Excel;
using UglyToad.PdfPig;

namespace AIPMS.Infrastructure.Services;

internal sealed record AssistantAttachment(string Name, string MediaType, string Checksum, string? Text, AiImageInput? Image);

internal static class AssistantAttachmentReader
{
    internal const int MaxFiles = UploadPolicies.AcademicAssistantMaxFiles;
    internal const int MaxFileBytes = (int)UploadPolicies.AcademicAssistantFileLimit;
    internal const int MaxTotalBytes = (int)UploadPolicies.AcademicAssistantTotalLimit;
    private const int MaxTextLength = 20000;
    private const int MaxChatDocxEntries = 1000;
    private const long MaxChatDocxExpandedBytes = 16L * 1024 * 1024;
    private const long MaxChatDocxXmlBytes = 2L * 1024 * 1024;
    private const int MaxXlsxSheets = 5;
    private const int MaxXlsxRowsPerSheet = 300;
    private const int MaxXlsxColsPerRow = 30;
    private const int MaxChatXlsxEntries = 1000;
    private const long MaxXlsxExpandedBytes = 16L * 1024 * 1024;

    private static readonly byte[] OleMagic = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];
    private static readonly HashSet<string> ConvertibleOfficeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".xls", ".ppt", ".pptx", ".odt", ".ods", ".odp"
    };

    /// <summary>
    /// Converts legacy/presentation Office documents (.doc, .xls, .ppt, .pptx, .odt, .ods, .odp)
    /// — or legacy OLE2 .doc/.xls files misnamed with .docx/.xlsx extensions — into PDF via Gotenberg
    /// so downstream PdfPig extraction can read their text safely.
    /// </summary>
    public static async Task<AssistantUpload> ConvertLegacyOfficeIfNeededAsync(
        AssistantUpload upload,
        IOfficePdfConverter? officePdfConverter,
        CancellationToken ct)
    {
        if (upload.Content.Length is 0 or > MaxFileBytes)
            return upload;

        var name = Path.GetFileName(upload.FileName.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(name))
            return upload;

        var ext = Path.GetExtension(name).ToLowerInvariant();
        var isOleMagic = upload.Content.Length >= OleMagic.Length
            && upload.Content.AsSpan(0, OleMagic.Length).SequenceEqual(OleMagic);

        string? convertFileName = null;
        string? displayExt = null;
        if (ConvertibleOfficeExtensions.Contains(ext))
        {
            convertFileName = name;
            displayExt = ext;
        }
        else if (isOleMagic && ext is ".docx" or ".xlsx")
        {
            var legacyExt = ext == ".docx" ? ".doc" : ".xls";
            convertFileName = Path.ChangeExtension(name, legacyExt);
            displayExt = legacyExt;
        }

        if (convertFileName is null)
            return upload;

        if (officePdfConverter is not { IsEnabled: true })
            throw new ArgumentException($"Định dạng {displayExt!.ToUpperInvariant()} cần dịch vụ chuyển đổi tài liệu (Gotenberg) đang bật, hoặc hãy lưu lại sang DOCX/XLSX/PDF rồi tải lên.");

        try
        {
            var pdfBytes = await officePdfConverter.ConvertToPdfAsync(convertFileName, upload.Content, ct);
            if (pdfBytes.Length == 0 || !pdfBytes.AsSpan().StartsWith("%PDF-"u8))
                throw new InvalidDataException("Converted PDF output is invalid.");

            var pdfName = Path.ChangeExtension(name, ".pdf");
            return new AssistantUpload(pdfName, pdfBytes);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new ArgumentException($"Không chuyển đổi được tệp {displayExt!.ToUpperInvariant()}. Kiểm tra tệp có bị hỏng hoặc đặt mật khẩu bảo vệ không, hoặc lưu sang DOCX/XLSX/PDF.");
        }
    }

    public static IReadOnlyList<AssistantAttachment> Read(IReadOnlyList<AssistantUpload> files, CancellationToken ct)
    {
        if (files.Count > MaxFiles || files.Sum(f => (long)f.Content.Length) > MaxTotalBytes)
            throw new ArgumentException("Tối đa 4 tệp, mỗi tệp tối đa 10 MB và tổng dung lượng tối đa 20 MB.");
        var result = new List<AssistantAttachment>();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (file.Content.Length is 0 or > MaxFileBytes) throw new ArgumentException("Mỗi tệp phải có nội dung và không vượt quá 10 MB.");
            var name = Path.GetFileName(file.FileName.Replace('\\', '/'));
            if (string.IsNullOrWhiteSpace(name) || name.Length > 200 || name.Any(char.IsControl)) throw new ArgumentException("Tên tệp không hợp lệ.");
            var extension = Path.GetExtension(name).ToLowerInvariant();
            string? text = null;
            AiImageInput? image = null;
            string mediaType;
            try
            {
                switch (extension)
                {
                    case ".png":
                        if (!file.Content.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) throw new InvalidDataException();
                        mediaType = "image/png"; image = new(mediaType, file.Content); break;
                    case ".jpg": case ".jpeg":
                        if (!file.Content.AsSpan().StartsWith(new byte[] { 255, 216, 255 })) throw new InvalidDataException();
                        mediaType = "image/jpeg"; image = new(mediaType, file.Content); break;
                    case ".webp":
                        if (file.Content.Length < 12 || Encoding.ASCII.GetString(file.Content, 0, 4) != "RIFF" || Encoding.ASCII.GetString(file.Content, 8, 4) != "WEBP") throw new InvalidDataException();
                        mediaType = "image/webp"; image = new(mediaType, file.Content); break;
                    case ".pdf":
                        if (!file.Content.AsSpan().StartsWith("%PDF-"u8)) throw new InvalidDataException();
                        mediaType = "application/pdf";
                        using (var pdf = PdfDocument.Open(file.Content))
                        {
                            if (pdf.NumberOfPages > 60) throw new ArgumentException("PDF tối đa 60 trang.");
                            var content = new StringBuilder();
                            foreach (var page in pdf.GetPages())
                            {
                                ct.ThrowIfCancellationRequested();
                                content.AppendLine($"[Trang {page.Number}] {page.Text}");
                                if (content.Length > MaxTextLength) throw new ArgumentException("Tài liệu quá dài; hãy gửi phần cần hỏi (tối đa 20.000 ký tự mỗi tệp).");
                            }
                            text = content.ToString();
                            if (!pdf.GetPages().Any(p => !string.IsNullOrWhiteSpace(p.Text)))
                                throw new ArgumentException("PDF chưa có lớp văn bản. Hãy gửi ảnh trang cần đọc; hiện chưa hỗ trợ OCR toàn bộ PDF scan.");
                        }
                        break;
                    case ".docx":
                        mediaType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
                        text = ExtractDocx(
                            file.Content,
                            ct,
                            MaxChatDocxEntries,
                            MaxChatDocxExpandedBytes,
                            MaxChatDocxXmlBytes,
                            MaxTextLength + 1,
                            truncateOnLimit: false,
                            includeHeadersAndFootnotes: false,
                            out _);
                        break;
                    case ".xlsx":
                        mediaType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
                        text = ExtractXlsx(file.Content, ct);
                        break;
                    case ".txt": case ".md": case ".csv": case ".json":
                        mediaType = "text/plain";
                        text = DecodeTextSafely(file.Content);
                        break;
                    default: throw new ArgumentException("Hỗ trợ PNG, JPG, WebP, PDF, DOCX, XLSX, TXT, Markdown, CSV và JSON.");
                }
            }
            catch (Exception ex) when (ex is not (ArgumentException or OperationCanceledException))
            { throw new ArgumentException("Không đọc được tệp. Kiểm tra định dạng, mã hóa UTF-8 hoặc mật khẩu bảo vệ."); }
            if (text is not null && (string.IsNullOrWhiteSpace(text) || text.Length > MaxTextLength))
                throw new ArgumentException("Tệp phải có văn bản và không vượt quá 20.000 ký tự. Hãy gửi phần cần hỏi.");
            result.Add(new(name, mediaType, Convert.ToHexString(SHA256.HashData(file.Content)), text, image));
        }
        if (result.Sum(r => r.Text?.Length ?? 0) > 40000) throw new ArgumentException("Tổng nội dung tài liệu tối đa 40.000 ký tự.");
        return result;
    }

    internal const int MaxKnowledgeTextLength = 98000;
    private const int MaxKnowledgePdfPages = 200;
    private const int MaxKnowledgeDocxEntries = 2500;
    private const long MaxKnowledgeDocxExpandedBytes = 64L * 1024 * 1024;
    private const long MaxKnowledgeDocxXmlBytes = 8L * 1024 * 1024;
    private const int MaxKnowledgeXlsxEntries = 2500;
    private const long MaxKnowledgeXlsxExpandedBytes = 64L * 1024 * 1024;
    private const int MaxKnowledgeXlsxSheets = 10;
    private const int MaxKnowledgeXlsxRowsPerSheet = 500;

    /// <summary>
    /// Reads a full academic document for Knowledge Base ingestion/chunking (higher text &amp; Office ceiling
    /// than interactive chat attachments, truncating gracefully at 98,000 chars instead of rejecting large templates).
    /// </summary>
    public static AssistantAttachment ReadForKnowledgeIngestion(AssistantUpload file, CancellationToken ct, out bool wasTruncated)
    {
        ct.ThrowIfCancellationRequested();
        wasTruncated = false;
        if (file.Content.Length is 0 or > MaxFileBytes)
            throw new ArgumentException("Tệp trích xuất phải có nội dung và không vượt quá 10 MB.");
        var name = Path.GetFileName(file.FileName.Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200 || name.Any(char.IsControl))
            throw new ArgumentException("Tên tệp không hợp lệ.");
        var extension = Path.GetExtension(name).ToLowerInvariant();
        string? text;
        string mediaType;
        try
        {
            switch (extension)
            {
                case ".pdf":
                    if (!file.Content.AsSpan().StartsWith("%PDF-"u8)) throw new InvalidDataException();
                    mediaType = "application/pdf";
                    using (var pdf = PdfDocument.Open(file.Content))
                    {
                        var content = new StringBuilder();
                        var pageCount = 0;
                        var hasAnyText = false;
                        foreach (var page in pdf.GetPages())
                        {
                            ct.ThrowIfCancellationRequested();
                            pageCount++;
                            if (pageCount > MaxKnowledgePdfPages) { wasTruncated = true; break; }
                            if (!string.IsNullOrWhiteSpace(page.Text)) hasAnyText = true;
                            var line = $"[Trang {page.Number}] {page.Text}";
                            if (content.Length + line.Length + 2 > MaxKnowledgeTextLength)
                            {
                                var remaining = MaxKnowledgeTextLength - content.Length;
                                if (remaining > 0) content.Append(line.AsSpan(0, Math.Min(remaining, line.Length)));
                                wasTruncated = true;
                                break;
                            }
                            content.AppendLine(line);
                        }
                        if (!hasAnyText)
                            throw new ArgumentException("PDF chưa có lớp văn bản (PDF scan ảnh). Hãy chuyển sang PDF có lớp chữ hoặc DOCX/TXT.");
                        text = content.ToString();
                    }
                    break;
                case ".docx":
                    mediaType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
                    text = ExtractDocx(
                        file.Content,
                        ct,
                        MaxKnowledgeDocxEntries,
                        MaxKnowledgeDocxExpandedBytes,
                        MaxKnowledgeDocxXmlBytes,
                        MaxKnowledgeTextLength,
                        truncateOnLimit: true,
                        includeHeadersAndFootnotes: true,
                        out wasTruncated);
                    break;
                case ".xlsx":
                    mediaType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
                    text = ExtractXlsx(
                        file.Content,
                        ct,
                        MaxKnowledgeTextLength,
                        MaxKnowledgeXlsxSheets,
                        MaxKnowledgeXlsxRowsPerSheet,
                        MaxKnowledgeXlsxEntries,
                        MaxKnowledgeXlsxExpandedBytes,
                        out wasTruncated);
                    break;
                case ".txt": case ".md": case ".csv": case ".json":
                    mediaType = "text/plain";
                    var decoded = DecodeTextSafely(file.Content);
                    if (decoded.Length > MaxKnowledgeTextLength)
                    {
                        decoded = decoded[..MaxKnowledgeTextLength];
                        wasTruncated = true;
                    }
                    text = decoded;
                    break;
                default:
                    throw new ArgumentException("Trích xuất kho tri thức hỗ trợ PDF có lớp chữ, DOC/DOCX, XLS/XLSX, PPT/PPTX, TXT, Markdown, CSV và JSON.");
            }
        }
        catch (Exception ex) when (ex is not (ArgumentException or OperationCanceledException))
        {
            throw new ArgumentException("Không đọc được tệp tài liệu. Kiểm tra định dạng, mã hóa UTF-8 hoặc mật khẩu bảo vệ.");
        }

        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("Không tìm thấy nội dung văn bản trong tệp này.");

        return new(name, mediaType, Convert.ToHexString(SHA256.HashData(file.Content)), text, null);
    }

    internal static string ExtractXlsx(byte[] content, CancellationToken ct) =>
        ExtractXlsx(content, ct, MaxTextLength, MaxXlsxSheets, MaxXlsxRowsPerSheet, MaxChatXlsxEntries, MaxXlsxExpandedBytes, out _);

    private static string ExtractXlsx(
        byte[] content,
        CancellationToken ct,
        int maxTextLength,
        int maxSheets,
        int maxRowsPerSheet,
        int maxEntries,
        long maxExpandedBytes,
        out bool wasTruncated)
    {
        wasTruncated = false;
        if (!IsSafeXlsxPackage(content, maxEntries, maxExpandedBytes))
            throw new ArgumentException("Tệp XLSX không hợp lệ hoặc chứa macro/liên kết ngoài không được hỗ trợ.");

        try
        {
            using var stream = new MemoryStream(content, writable: false);
            using var workbook = new XLWorkbook(stream);
            var builder = new StringBuilder();
            var sheetsRead = 0;

            foreach (var sheet in workbook.Worksheets)
            {
                ct.ThrowIfCancellationRequested();
                if (sheetsRead >= maxSheets) { wasTruncated = true; break; }
                var used = sheet.RangeUsed();
                if (used is null) continue;
                sheetsRead++;

                if (builder.Length > 0) builder.AppendLine();
                builder.AppendLine($"[Sheet: {sheet.Name}]");

                var firstRow = used.FirstRow().RowNumber();
                var lastRow = Math.Min(used.LastRow().RowNumber(), firstRow + maxRowsPerSheet - 1);
                if (used.LastRow().RowNumber() > lastRow) wasTruncated = true;
                var firstCol = used.FirstColumn().ColumnNumber();
                var lastCol = Math.Min(used.LastColumn().ColumnNumber(), firstCol + MaxXlsxColsPerRow - 1);

                for (var r = firstRow; r <= lastRow; r++)
                {
                    ct.ThrowIfCancellationRequested();
                    var cells = new List<string>(lastCol - firstCol + 1);
                    var hasValue = false;
                    for (var c = firstCol; c <= lastCol; c++)
                    {
                        var cell = sheet.Cell(r, c);
                        var raw = cell.HasFormula ? cell.CachedValue.ToString() : cell.GetFormattedString();
                        var cleaned = SanitizeCell(raw);
                        if (!string.IsNullOrEmpty(cleaned)) hasValue = true;
                        cells.Add(cleaned);
                    }
                    if (!hasValue) continue;
                    while (cells.Count > 0 && string.IsNullOrEmpty(cells[^1])) cells.RemoveAt(cells.Count - 1);
                    var line = string.Join(" | ", cells);
                    if (builder.Length + line.Length + 60 > maxTextLength)
                    {
                        wasTruncated = true;
                        builder.AppendLine($"...[Nội dung bảng Excel được rút gọn theo giới hạn {maxTextLength:N0} ký tự]");
                        return builder.ToString().Trim();
                    }
                    builder.AppendLine(line);
                }
            }

            return builder.ToString().Trim();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // ClosedXML can throw ArgumentException/FormatException on valid XLSX files containing
            // embedded pictures/drawings with special characters (e.g. :\/?*[]) or unsupported styles.
            // Fall back to direct XXE-safe OpenXML worksheet/sharedStrings extraction.
            return ExtractXlsxOpenXmlFallback(content, ct, maxTextLength, maxSheets, maxRowsPerSheet, out wasTruncated);
        }
    }

    private static string ExtractXlsxOpenXmlFallback(
        byte[] content,
        CancellationToken ct,
        int maxTextLength,
        int maxSheets,
        int maxRowsPerSheet,
        out bool wasTruncated)
    {
        wasTruncated = false;
        using var stream = new MemoryStream(content, writable: false);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);

        var sharedStrings = ReadXlsxSharedStrings(archive, ct);
        var sheets = ResolveXlsxSheets(archive, ct);
        var builder = new StringBuilder();
        var sheetsRead = 0;

        foreach (var (sheetName, entryPath) in sheets)
        {
            ct.ThrowIfCancellationRequested();
            if (sheetsRead >= maxSheets) { wasTruncated = true; break; }
            var sheetEntry = FindZipEntryIgnoreCase(archive, entryPath);
            if (sheetEntry is null || sheetEntry.Length > MaxKnowledgeXlsxExpandedBytes) continue;

            var sheetDoc = LoadSafeXml(sheetEntry, MaxKnowledgeXlsxExpandedBytes);
            var sheetData = sheetDoc.Descendants().FirstOrDefault(e => e.Name.LocalName == "sheetData");
            if (sheetData is null) continue;

            var rowEntries = new List<List<(int Col, string Text)>>();
            var minCol = int.MaxValue;
            var hitRowCap = false;

            foreach (var rowEl in sheetData.Elements().Where(e => e.Name.LocalName == "row"))
            {
                ct.ThrowIfCancellationRequested();
                var rowCells = new List<(int Col, string Text)>();
                var nextCol = 0;

                foreach (var cellEl in rowEl.Elements().Where(e => e.Name.LocalName == "c"))
                {
                    var cellRef = cellEl.Attribute("r")?.Value;
                    var col = TryParseColumnIndex(cellRef, out var parsedCol) ? parsedCol : nextCol;
                    nextCol = col + 1;

                    var raw = ReadOpenXmlCellValue(cellEl, sharedStrings);
                    var cleaned = SanitizeCell(raw);
                    if (string.IsNullOrEmpty(cleaned)) continue;

                    rowCells.Add((col, cleaned));
                    if (col < minCol) minCol = col;
                }

                if (rowCells.Count == 0) continue;
                if (rowEntries.Count >= maxRowsPerSheet)
                {
                    hitRowCap = true;
                    break;
                }
                rowEntries.Add(rowCells);
            }

            if (rowEntries.Count == 0) continue;
            sheetsRead++;
            if (hitRowCap) wasTruncated = true;

            if (builder.Length > 0) builder.AppendLine();
            builder.AppendLine($"[Sheet: {sheetName}]");

            foreach (var rowCells in rowEntries)
            {
                ct.ThrowIfCancellationRequested();
                var maxRelativeCol = 0;
                var bounded = new List<(int RelCol, string Text)>();
                foreach (var (col, val) in rowCells)
                {
                    var rel = col - minCol;
                    if (rel < 0 || rel >= MaxXlsxColsPerRow) continue;
                    bounded.Add((rel, val));
                    if (rel > maxRelativeCol) maxRelativeCol = rel;
                }
                if (bounded.Count == 0) continue;

                var dense = new string[maxRelativeCol + 1];
                Array.Fill(dense, string.Empty);
                foreach (var (rel, val) in bounded)
                    dense[rel] = val;

                var line = string.Join(" | ", dense);
                if (builder.Length + line.Length + 60 > maxTextLength)
                {
                    wasTruncated = true;
                    builder.AppendLine($"...[Nội dung bảng Excel được rút gọn theo giới hạn {maxTextLength:N0} ký tự]");
                    return builder.ToString().Trim();
                }
                builder.AppendLine(line);
            }
        }

        return builder.ToString().Trim();
    }

    private static List<string> ReadXlsxSharedStrings(ZipArchive archive, CancellationToken ct)
    {
        var list = new List<string>();
        var entry = FindZipEntryIgnoreCase(archive, "xl/sharedStrings.xml");
        if (entry is null || entry.Length > MaxKnowledgeXlsxExpandedBytes) return list;

        var doc = LoadSafeXml(entry, MaxKnowledgeXlsxExpandedBytes);
        foreach (var si in doc.Descendants().Where(e => e.Name.LocalName == "si"))
        {
            ct.ThrowIfCancellationRequested();
            var sb = new StringBuilder();
            foreach (var child in si.Elements())
            {
                if (child.Name.LocalName == "t")
                    sb.Append(child.Value);
                else if (child.Name.LocalName == "r")
                {
                    foreach (var t in child.Elements().Where(e => e.Name.LocalName == "t"))
                        sb.Append(t.Value);
                }
            }
            list.Add(sb.ToString());
        }
        return list;
    }

    private static List<(string Name, string EntryPath)> ResolveXlsxSheets(ZipArchive archive, CancellationToken ct)
    {
        var result = new List<(string Name, string EntryPath)>();
        var workbookEntry = FindZipEntryIgnoreCase(archive, "xl/workbook.xml");
        if (workbookEntry is null) return result;

        var rels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var relsEntry = FindZipEntryIgnoreCase(archive, "xl/_rels/workbook.xml.rels");
        if (relsEntry is not null && relsEntry.Length <= MaxKnowledgeDocxXmlBytes)
        {
            var relsDoc = LoadSafeXml(relsEntry, MaxKnowledgeDocxXmlBytes);
            foreach (var rel in relsDoc.Descendants().Where(e => e.Name.LocalName == "Relationship"))
            {
                var id = rel.Attribute("Id")?.Value;
                var target = rel.Attribute("Target")?.Value;
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(target)) continue;
                var normalized = target.Replace('\\', '/').TrimStart('/');
                if (!normalized.StartsWith("xl/", StringComparison.OrdinalIgnoreCase))
                    normalized = "xl/" + normalized.TrimStart('/');
                rels[id] = normalized;
            }
        }

        var wbDoc = LoadSafeXml(workbookEntry, MaxKnowledgeDocxXmlBytes);
        var index = 0;
        foreach (var sheet in wbDoc.Descendants().Where(e => e.Name.LocalName == "sheet"))
        {
            ct.ThrowIfCancellationRequested();
            index++;
            var name = sheet.Attribute("name")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(name)) name = $"Sheet{index}";
            var relId = sheet.Attributes().FirstOrDefault(a => a.Name.LocalName == "id")?.Value;
            if (!string.IsNullOrWhiteSpace(relId) && rels.TryGetValue(relId, out var path))
            {
                result.Add((name, path));
            }
            else
            {
                result.Add((name, $"xl/worksheets/sheet{index}.xml"));
            }
        }

        if (result.Count == 0)
        {
            foreach (var entry in archive.Entries
                .Where(e => e.FullName.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase)
                    && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase))
            {
                result.Add((Path.GetFileNameWithoutExtension(entry.Name), entry.FullName));
            }
        }

        return result;
    }

    private static string ReadOpenXmlCellValue(XElement cellEl, IReadOnlyList<string> sharedStrings)
    {
        var type = cellEl.Attribute("t")?.Value;
        if (string.Equals(type, "inlineStr", StringComparison.OrdinalIgnoreCase))
        {
            var inline = cellEl.Elements().FirstOrDefault(e => e.Name.LocalName == "is");
            return inline is null
                ? string.Empty
                : string.Concat(inline.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value));
        }

        var v = cellEl.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value;
        if (string.IsNullOrEmpty(v)) return string.Empty;

        if (string.Equals(type, "s", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(v, out var idx) && idx >= 0 && idx < sharedStrings.Count ? sharedStrings[idx] : string.Empty;

        if (string.Equals(type, "b", StringComparison.OrdinalIgnoreCase))
            return v == "1" ? "TRUE" : "FALSE";

        return v;
    }

    private static bool TryParseColumnIndex(string? cellReference, out int columnIndex)
    {
        columnIndex = 0;
        if (string.IsNullOrWhiteSpace(cellReference)) return false;
        var seenLetter = false;
        foreach (var ch in cellReference)
        {
            if (ch is >= 'A' and <= 'Z')
            {
                columnIndex = columnIndex * 26 + (ch - 'A' + 1);
                seenLetter = true;
            }
            else if (ch is >= 'a' and <= 'z')
            {
                columnIndex = columnIndex * 26 + (ch - 'a' + 1);
                seenLetter = true;
            }
            else break;
        }
        if (!seenLetter) return false;
        columnIndex--;
        return columnIndex >= 0;
    }

    private static string ExtractDocx(
        byte[] content,
        CancellationToken ct,
        int maxEntries,
        long maxExpandedBytes,
        long maxXmlBytes,
        int maxTextLength,
        bool truncateOnLimit,
        bool includeHeadersAndFootnotes,
        out bool wasTruncated)
    {
        wasTruncated = false;
        using var stream = new MemoryStream(content, writable: false);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        if (zip.Entries.Count > maxEntries || zip.Entries.Sum(e => e.Length) > maxExpandedBytes)
            throw new InvalidDataException();

        var document = FindZipEntryIgnoreCase(zip, "word/document.xml") ?? throw new InvalidDataException();
        if (document.Length > maxXmlBytes)
            throw new InvalidDataException();

        var xml = LoadSafeXml(document, maxXmlBytes);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        var sb = new StringBuilder();
        var body = xml.Root?.Element(w + "body") ?? xml.Root;
        if (body is not null)
            AppendDocxContainer(body, w, sb, maxTextLength, truncateOnLimit, ref wasTruncated, ct);

        if (includeHeadersAndFootnotes && !wasTruncated && sb.Length < maxTextLength)
        {
            var bodySnapshot = sb.ToString();
            var extraEntries = zip.Entries
                .Where(e =>
                    (e.FullName.StartsWith("word/header", StringComparison.OrdinalIgnoreCase)
                        || e.FullName.Equals("word/footnotes.xml", StringComparison.OrdinalIgnoreCase)
                        || e.FullName.Equals("word/endnotes.xml", StringComparison.OrdinalIgnoreCase))
                    && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                    && e.Length is > 0 and <= 1024 * 1024)
                .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase);

            foreach (var extra in extraEntries)
            {
                ct.ThrowIfCancellationRequested();
                if (wasTruncated || sb.Length >= maxTextLength) break;
                try
                {
                    var extraDoc = LoadSafeXml(extra, 1024 * 1024);
                    var extraSb = new StringBuilder();
                    var extraRoot = extraDoc.Root;
                    if (extraRoot is not null)
                    {
                        var dummyTrunc = false;
                        AppendDocxContainer(extraRoot, w, extraSb, 4000, truncateOnLimit: true, ref dummyTrunc, ct);
                    }
                    foreach (var line in extraSb.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (line.Length < 4 || bodySnapshot.Contains(line, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!AppendDocxLine(sb, line, maxTextLength, truncateOnLimit, ref wasTruncated)) break;
                    }
                }
                catch
                {
                    // Skip malformed auxiliary header/footnote parts when main document body is readable.
                }
            }
        }

        return sb.ToString();
    }

    private static void AppendDocxContainer(
        XElement container,
        XNamespace w,
        StringBuilder sb,
        int maxTextLength,
        bool truncateOnLimit,
        ref bool wasTruncated,
        CancellationToken ct)
    {
        foreach (var el in container.Elements())
        {
            ct.ThrowIfCancellationRequested();
            if (wasTruncated || (!truncateOnLimit && sb.Length >= maxTextLength)) return;

            if (el.Name == w + "p")
            {
                var para = ExtractDocxParagraphText(el, w);
                if (!string.IsNullOrEmpty(para))
                {
                    if (!AppendDocxLine(sb, para, maxTextLength, truncateOnLimit, ref wasTruncated)) return;
                }
                foreach (var txbx in FindDocxTextBoxes(el, w))
                {
                    AppendDocxContainer(txbx, w, sb, maxTextLength, truncateOnLimit, ref wasTruncated, ct);
                    if (wasTruncated || (!truncateOnLimit && sb.Length >= maxTextLength)) return;
                }
            }
            else if (el.Name == w + "tbl")
            {
                foreach (var tr in el.Elements(w + "tr"))
                {
                    ct.ThrowIfCancellationRequested();
                    var cells = new List<string>();
                    foreach (var tc in tr.Elements(w + "tc"))
                    {
                        var cellSb = new StringBuilder();
                        var dummyTrunc = false;
                        AppendDocxContainer(tc, w, cellSb, 4000, truncateOnLimit: true, ref dummyTrunc, ct);
                        var cellText = SanitizeCell(cellSb.ToString());
                        cells.Add(cellText);
                    }
                    while (cells.Count > 0 && string.IsNullOrEmpty(cells[^1])) cells.RemoveAt(cells.Count - 1);
                    if (cells.Count == 0 || cells.All(string.IsNullOrEmpty)) continue;
                    var rowLine = string.Join(" | ", cells);
                    if (!AppendDocxLine(sb, rowLine, maxTextLength, truncateOnLimit, ref wasTruncated)) return;
                }
            }
            else if (el.Name == w + "sdt")
            {
                var sdtContent = el.Element(w + "sdtContent");
                if (sdtContent is not null)
                    AppendDocxContainer(sdtContent, w, sb, maxTextLength, truncateOnLimit, ref wasTruncated, ct);
            }
            else if (el.Name.LocalName is "footnote" or "endnote")
            {
                var type = el.Attribute(w + "type")?.Value;
                if (type is "separator" or "continuationSeparator") continue;
                AppendDocxContainer(el, w, sb, maxTextLength, truncateOnLimit, ref wasTruncated, ct);
            }
            else if (el.HasElements && el.Name.LocalName is not ("Fallback" or "pPr" or "tblPr" or "tblGrid" or "sectPr"))
            {
                AppendDocxContainer(el, w, sb, maxTextLength, truncateOnLimit, ref wasTruncated, ct);
            }
        }
    }

    private static string ExtractDocxParagraphText(XElement paragraph, XNamespace w)
    {
        var sb = new StringBuilder();
        CollectInlineText(paragraph, w, sb);
        return sb.ToString().Trim();
    }

    private static void CollectInlineText(XElement element, XNamespace w, StringBuilder sb)
    {
        foreach (var child in element.Elements())
        {
            if (child.Name == w + "t" || child.Name == w + "delText")
            {
                if (child.Name == w + "t") sb.Append(child.Value);
            }
            else if (child.Name == w + "tab")
            {
                sb.Append(' ');
            }
            else if (child.Name == w + "br" || child.Name == w + "cr")
            {
                sb.Append(' ');
            }
            else if (child.Name == w + "txbxContent"
                || child.Name == w + "tbl"
                || child.Name == w + "p"
                || child.Name == w + "pPr"
                || child.Name == w + "rPr"
                || child.Name.LocalName == "Fallback")
            {
                continue;
            }
            else if (child.HasElements)
            {
                CollectInlineText(child, w, sb);
            }
        }
    }

    private static IEnumerable<XElement> FindDocxTextBoxes(XElement element, XNamespace w)
    {
        foreach (var child in element.Elements())
        {
            if (child.Name == w + "txbxContent")
            {
                yield return child;
            }
            else if (child.Name.LocalName == "Fallback")
            {
                // Avoid duplicating AlternateContent drawing textboxes (Choice already parsed).
                continue;
            }
            else if (child.HasElements)
            {
                foreach (var nested in FindDocxTextBoxes(child, w))
                    yield return nested;
            }
        }
    }

    private static bool AppendDocxLine(StringBuilder sb, string line, int maxTextLength, bool truncateOnLimit, ref bool wasTruncated)
    {
        if (sb.Length > 0)
        {
            if (sb.Length + 1 >= maxTextLength)
            {
                if (truncateOnLimit) wasTruncated = true;
                else sb.Append('\n');
                return false;
            }
            sb.Append('\n');
        }

        if (sb.Length + line.Length > maxTextLength)
        {
            var remaining = maxTextLength - sb.Length;
            if (remaining > 0) sb.Append(line.AsSpan(0, remaining));
            if (truncateOnLimit) wasTruncated = true;
            return false;
        }

        sb.Append(line);
        return true;
    }

    private static XDocument LoadSafeXml(ZipArchiveEntry entry, long maxChars)
    {
        using var input = entry.Open();
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = maxChars
        });
        return XDocument.Load(reader);
    }

    private static ZipArchiveEntry? FindZipEntryIgnoreCase(ZipArchive archive, string fullName) =>
        archive.GetEntry(fullName)
        ?? archive.Entries.FirstOrDefault(e => string.Equals(e.FullName, fullName, StringComparison.OrdinalIgnoreCase));

    private static string DecodeTextSafely(byte[] bytes)
    {
        string decoded;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            decoded = new UTF8Encoding(false, true).GetString(bytes, 3, bytes.Length - 3);
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            decoded = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true).GetString(bytes, 2, bytes.Length - 2);
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            decoded = new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true).GetString(bytes, 2, bytes.Length - 2);
        }
        else
        {
            try
            {
                decoded = new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                // Allow ANSI/Windows CSV/TXT exports (no NUL/binary bytes) via Latin1 fallback instead of failing.
                if (Array.IndexOf(bytes, (byte)0) >= 0) throw new InvalidDataException();
                decoded = Encoding.Latin1.GetString(bytes);
            }
        }

        decoded = decoded.TrimStart('\uFEFF');
        if (decoded.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            throw new InvalidDataException();
        return decoded;
    }

    private static bool IsSafeXlsxPackage(byte[] bytes, int maxEntries, long maxExpandedBytes)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
            if (archive.Entries.Count < 2 || archive.Entries.Count > maxEntries
                || FindZipEntryIgnoreCase(archive, "xl/workbook.xml") is null)
                return false;
            long expanded = 0;
            foreach (var entry in archive.Entries)
            {
                expanded += entry.Length;
                if (expanded > maxExpandedBytes
                    || entry.FullName.Contains("vbaProject", StringComparison.OrdinalIgnoreCase)
                    || entry.FullName.StartsWith("xl/externalLinks/", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static string SanitizeCell(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        return value.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
    }
}
