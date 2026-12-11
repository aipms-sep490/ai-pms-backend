using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Features.Calendar.Abstractions;
using AIPMS.Application.Features.Calendar.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace AIPMS.Api.Controllers;

[ApiController, Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ProducesResponseType<ProblemDetails>(400)]
[ProducesResponseType<ProblemDetails>(401)]
[ProducesResponseType<ProblemDetails>(403)]
public sealed class CalendarController(ICalendarService service) : ControllerBase
{
    [HttpGet("api/v1/calendar")]
    [ProducesResponseType<CalendarResponseDto>(StatusCodes.Status200OK)]
    public Task<CalendarResponseDto> Get([FromQuery] DateTimeOffset from, [FromQuery] DateTimeOffset to,
        [FromQuery] string? cursor, [FromQuery] int pageSize = 50, [FromQuery] string? sourceType = null, CancellationToken ct = default)
        => service.GetAsync(from, to, cursor, pageSize, sourceType, ct);

    [HttpGet("api/v1/calendar/export.ics")]
    [Produces("text/calendar")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    public async Task<IActionResult> ExportIcs(
        [FromQuery] DateTimeOffset? from = null,
        [FromQuery] DateTimeOffset? to = null,
        [FromQuery] string? sourceType = null,
        CancellationToken ct = default)
    {
        var effectiveFrom = from ?? DateTimeOffset.UtcNow.AddDays(-30);
        var effectiveTo = to ?? DateTimeOffset.UtcNow.AddDays(90);
        if (effectiveTo <= effectiveFrom)
            effectiveTo = effectiveFrom.AddDays(90);

        var allItems = new List<CalendarItemDto>();
        string? cursor = null;
        for (var page = 0; page < 10; page++)
        {
            var data = await service.GetAsync(effectiveFrom, effectiveTo, cursor, 100, sourceType, ct);
            allItems.AddRange(data.Items);
            if (!data.HasMore || string.IsNullOrWhiteSpace(data.NextCursor)) break;
            cursor = data.NextCursor;
        }
        var ics = BuildIcs(new CalendarResponseDto(allItems, null, false, true));
        var bytes = Encoding.UTF8.GetBytes(ics);
        return File(bytes, "text/calendar; charset=utf-8", "ai-pms-calendar.ics");
    }

    internal static string BuildIcs(CalendarResponseDto data)
    {
        var sb = new StringBuilder();
        sb.Append("BEGIN:VCALENDAR\r\n");
        sb.Append("VERSION:2.0\r\n");
        sb.Append("PRODID:-//FPTU//AI-PMS V5.2//VI\r\n");
        sb.Append("CALSCALE:GREGORIAN\r\n");
        sb.Append("METHOD:PUBLISH\r\n");

        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'");
        foreach (var item in data.Items)
        {
            var start = (item.StartAt ?? item.DueAt).ToUniversalTime();
            var end = (item.EndAt ?? start.AddHours(1)).ToUniversalTime();
            if (end <= start) end = start.AddHours(1);

            sb.Append("BEGIN:VEVENT\r\n");
            sb.Append($"UID:{item.SourceType.ToLowerInvariant()}-{item.SourceId}@aipms.fptu.edu.vn\r\n");
            sb.Append($"DTSTAMP:{stamp}\r\n");
            sb.Append($"DTSTART:{start:yyyyMMdd'T'HHmmss'Z'}\r\n");
            sb.Append($"DTEND:{end:yyyyMMdd'T'HHmmss'Z'}\r\n");
            sb.Append($"SUMMARY:{EscapeIcs($"[{item.ProjectCode}] {item.Title}")}\r\n");
            sb.Append($"DESCRIPTION:{EscapeIcs($"Đồ án: {item.ProjectTitle} | Loại: {item.SourceType} | Trạng thái: {item.Status}")}\r\n");
            sb.Append("END:VEVENT\r\n");
        }

        sb.Append("END:VCALENDAR\r\n");
        return sb.ToString();
    }

    private static string EscapeIcs(string value) =>
        (value ?? string.Empty)
            .Replace("\\", "\\\\")
            .Replace(";", "\\;")
            .Replace(",", "\\,")
            .Replace("\r\n", "\\n")
            .Replace("\r", "\\n")
            .Replace("\n", "\\n");
}
