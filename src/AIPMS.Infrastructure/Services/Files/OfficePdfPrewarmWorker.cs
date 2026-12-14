using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Storage;
using AIPMS.Application.Features.Files.Abstractions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AIPMS.Infrastructure.Services.Files;

internal sealed record PdfPrewarmJob(string FileName, string StorageKey);

internal sealed class OfficePdfPrewarmWorker(
    IFileStorage storage,
    IOfficePdfConverter converter,
    ILogger<OfficePdfPrewarmWorker> logger) : BackgroundService, IOfficePdfPrewarmer
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".doc", ".xls", ".ppt"
    };

    private const long MaxPrewarmBytes = 20L * 1024 * 1024;

    private readonly Channel<PdfPrewarmJob> queue = Channel.CreateBounded<PdfPrewarmJob>(
        new BoundedChannelOptions(64)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

    public static bool IsConvertibleOfficeFile(string? fileName) =>
        OfficePdfFormats.IsConvertibleOfficeFile(fileName);

    public void Enqueue(string fileName, string storageKey)
    {
        if (!converter.IsEnabled || string.IsNullOrWhiteSpace(storageKey) || !IsConvertibleOfficeFile(fileName))
            return;

        queue.Writer.TryWrite(new PdfPrewarmJob(fileName, storageKey));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var job in queue.Reader.ReadAllAsync(stoppingToken))
        {
            if (!converter.IsEnabled) continue;
            try
            {
                await using var stream = await storage.OpenReadAsync(job.StorageKey, stoppingToken);
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms, stoppingToken);
                if (ms.Length is <= 0 or > MaxPrewarmBytes) continue;
                await converter.ConvertToPdfAsync(job.FileName, ms.ToArray(), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Office PDF prewarm skipped for {FileName}", job.FileName);
            }
        }
    }
}
