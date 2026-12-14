using System;
using System.Collections.Generic;
using System.IO;

namespace AIPMS.Application.Features.Files.Abstractions;

public interface IOfficePdfPrewarmer
{
    void Enqueue(string fileName, string storageKey);
}

public static class OfficePdfFormats
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".doc", ".xls", ".ppt"
    };

    public static bool IsConvertibleOfficeFile(string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName) && SupportedExtensions.Contains(Path.GetExtension(fileName));
}
