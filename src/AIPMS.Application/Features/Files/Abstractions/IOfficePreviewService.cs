using System.IO;

namespace AIPMS.Application.Features.Files.Abstractions;

public interface IOfficePreviewService
{
    OfficePreviewDto Preview(string fileName, byte[] bytes);
    OfficePreviewDto Preview(string fileName, Stream stream, long? knownLength = null);
}
