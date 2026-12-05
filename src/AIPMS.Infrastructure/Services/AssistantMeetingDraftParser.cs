using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIPMS.Application.Features.AcademicKnowledge;

namespace AIPMS.Infrastructure.Services;

internal static class AssistantMeetingDraftParser
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    public static AssistantMeetingDraftDto? Parse(JsonElement draft)
    {
        if (!draft.TryGetProperty("meeting", out var meeting) || meeting.ValueKind != JsonValueKind.Object) return null;
        return ParseObject(meeting, flexibleDates: false);
    }

    /// <summary>
    /// Resilient parser used by the live AI assistant pipeline: reads nested <c>draft.meeting</c>,
    /// falls back to flattened meeting properties on <c>draft</c> if the model forgot nesting,
    /// accepts Vietnam-local ISO timestamps without explicit offset, and safely fills missing
    /// fields explicitly stated in the user's Vietnamese/English query.
    /// </summary>
    public static AssistantMeetingDraftDto ParseForAssistant(JsonElement draft, string query, DateTimeOffset localNow)
    {
        AssistantMeetingDraftDto? parsed = null;
        if (draft.TryGetProperty("meeting", out var meeting) && meeting.ValueKind == JsonValueKind.Object)
        {
            parsed = ParseObject(meeting, flexibleDates: true);
        }
        else if (HasAnyFlatMeetingProperty(draft))
        {
            parsed = ParseObject(draft, flexibleDates: true);
        }

        return EnrichFromQuery(parsed, query, localNow);
    }

    public static AssistantMeetingDraftDto EnrichFromQuery(AssistantMeetingDraftDto? existing, string query, DateTimeOffset localNow)
    {
        var startAt = existing?.StartAt;
        var endAt = existing?.EndAt;
        var mode = existing?.MeetingDeliveryMode;
        var channel = existing?.VideoChannel;
        var location = existing?.Location;
        var onlineUrl = existing?.OnlineUrl;
        var inviteAll = existing?.InviteAll ?? false;

        var trimmed = query?.Trim() ?? string.Empty;
        if (trimmed.Length > 0)
        {
            var lower = trimmed.ToLowerInvariant();

            if (!inviteAll && Regex.IsMatch(lower,
                @"(mời\s+(tất\s+cả|toàn\s+bộ|cả\s+nhóm|mọi\s+người|hết)|invite\s+(all|everyone|whole\s+team))",
                RegexOptions.CultureInvariant))
            {
                inviteAll = true;
            }

            if (onlineUrl is null)
            {
                var urlMatch = Regex.Match(trimmed, @"https://[^\s""'<>)\]]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (urlMatch.Success && Uri.TryCreate(urlMatch.Value.TrimEnd('.', ',', ';'), UriKind.Absolute, out var uri)
                    && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0)
                {
                    onlineUrl = uri.ToString();
                }
            }

            if (mode is null)
            {
                if (Regex.IsMatch(lower, @"\b(hybrid|kết\s+hợp)\b", RegexOptions.CultureInvariant))
                    mode = "HYBRID";
                else if (onlineUrl is not null || Regex.IsMatch(lower, @"(online|\bonl\b|trực\s+tuyến|từ\s+xa|video\s*call|họp\s*video|google\s*meet|\bzoom\b|ms\s*teams|microsoft\s*teams)", RegexOptions.CultureInvariant))
                    mode = "REMOTE";
                else if (Regex.IsMatch(lower, @"(trực\s+tiếp|\boffline\b|tại\s+chỗ|tại\s+phòng|gặp\s+mặt)", RegexOptions.CultureInvariant))
                    mode = "ONSITE";
            }

            if (mode == "ONSITE")
            {
                channel = "NONE";
                onlineUrl = null;
            }
            else if (mode is "REMOTE" or "HYBRID" && channel is null)
            {
                if (onlineUrl is not null || Regex.IsMatch(lower, @"(google\s*meet|\bgg\s*meet\b|\bzoom\b|ms\s*teams|microsoft\s*teams)", RegexOptions.CultureInvariant))
                    channel = "EXTERNAL_LINK";
                else
                    channel = "IN_APP_VIDEO";
            }

            if (mode == "REMOTE") location = null;
            if (channel != "EXTERNAL_LINK") onlineUrl = null;

            if (startAt is null || endAt is null)
            {
                var (extractedStart, extractedEnd) = TryExtractDateTimeRange(lower, localNow);
                startAt ??= extractedStart;
                if (endAt is null && extractedEnd.HasValue && startAt.HasValue && extractedEnd.Value >= startAt.Value)
                    endAt = extractedEnd;
            }
        }

        if (startAt is null || (endAt.HasValue && endAt.Value < startAt.Value))
            endAt = null;

        return new AssistantMeetingDraftDto(startAt, endAt, mode, channel, location, onlineUrl, inviteAll);
    }

    private static bool HasAnyFlatMeetingProperty(JsonElement obj) =>
        obj.ValueKind == JsonValueKind.Object && (
            obj.TryGetProperty("startAt", out _) ||
            obj.TryGetProperty("endAt", out _) ||
            obj.TryGetProperty("meetingDeliveryMode", out _) ||
            obj.TryGetProperty("videoChannel", out _) ||
            obj.TryGetProperty("location", out _) ||
            obj.TryGetProperty("onlineUrl", out _) ||
            obj.TryGetProperty("inviteAll", out _));

    private static AssistantMeetingDraftDto ParseObject(JsonElement meeting, bool flexibleDates)
    {
        string? Text(string key, int max = 255) => meeting.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() is { Length: > 0 } text && text.Length <= max ? text : null;

        DateTimeOffset? Date(string key)
        {
            var text = Text(key, 64);
            if (text is null) return null;
            if (Regex.IsMatch(text, @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?(?:Z|[+-]\d{2}:\d{2})$")
                && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                return date.ToUniversalTime();
            if (flexibleDates)
            {
                var normalized = text.Replace(' ', 'T');
                if (Regex.IsMatch(normalized, @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(?::\d{2})?$")
                    && DateTimeOffset.TryParse(normalized + "+07:00", CultureInfo.InvariantCulture, DateTimeStyles.None, out var localDate))
                    return localDate.ToUniversalTime();
            }
            return null;
        }

        var start = Date("startAt");
        var end = Date("endAt");
        if (start is null || end < start) end = null;
        var rawMode = flexibleDates ? Text("meetingDeliveryMode")?.ToUpperInvariant() : Text("meetingDeliveryMode");
        var mode = rawMode is "ONSITE" or "REMOTE" or "HYBRID" ? rawMode : null;
        var rawChannel = flexibleDates ? Text("videoChannel")?.ToUpperInvariant() : Text("videoChannel");
        var channel = rawChannel is "NONE" or "IN_APP_VIDEO" or "EXTERNAL_LINK" ? rawChannel : null;
        if (mode == "ONSITE") channel = "NONE";
        if (mode is "REMOTE" or "HYBRID" && channel == "NONE") channel = null;
        var url = Text("onlineUrl", 2048);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0) url = null;
        return new(start, end, mode, channel, mode == "REMOTE" ? null : Text("location"),
            channel == "EXTERNAL_LINK" ? url : null,
            meeting.TryGetProperty("inviteAll", out var all) && all.ValueKind == JsonValueKind.True);
    }

    private static (DateTimeOffset? StartAt, DateTimeOffset? EndAt) TryExtractDateTimeRange(string lower, DateTimeOffset localNow)
    {
        var vnNow = localNow.ToOffset(VietnamOffset);
        DateOnly? date = null;

        var dmy = Regex.Match(lower, @"(?:ngày\s+)?(\d{1,2})[/\-](\d{1,2})(?:[/\-](\d{2,4}))?(?!\s*[:h])", RegexOptions.CultureInvariant);
        if (dmy.Success
            && int.TryParse(dmy.Groups[1].Value, out var day)
            && int.TryParse(dmy.Groups[2].Value, out var month))
        {
            var year = vnNow.Year;
            if (dmy.Groups[3].Success && int.TryParse(dmy.Groups[3].Value, out var parsedYear))
                year = parsedYear < 100 ? 2000 + parsedYear : parsedYear;
            if (month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month))
                date = new DateOnly(year, month, day);
        }

        if (date is null)
        {
            if (Regex.IsMatch(lower, @"(hôm\s+nay|tối\s+nay|chiều\s+nay|sáng\s+nay|trưa\s+nay|\btoday\b|\btonight\b)", RegexOptions.CultureInvariant))
                date = DateOnly.FromDateTime(vnNow.DateTime);
            else if (Regex.IsMatch(lower, @"(ngày\s+mai|sáng\s+mai|chiều\s+mai|tối\s+mai|trưa\s+mai|\bmai\b|\btomorrow\b)", RegexOptions.CultureInvariant))
                date = DateOnly.FromDateTime(vnNow.DateTime).AddDays(1);
            else if (Regex.IsMatch(lower, @"(ngày\s+mốt|ngày\s+kia)", RegexOptions.CultureInvariant))
                date = DateOnly.FromDateTime(vnNow.DateTime).AddDays(2);
        }

        var timeMatches = Regex.Matches(lower,
            @"(?<!\d)(\d{1,2})\s*(?:(?::|h|giờ)\s*(\d{1,2})?|\s*(am|pm))(?:\s*(sáng|trưa|chiều|tối|đêm|am|pm))?",
            RegexOptions.CultureInvariant);

        var times = new List<(int Hour, int Minute)>();
        var contextEvening = Regex.IsMatch(lower, @"(tối\s+nay|tối\s+mai|\btonight\b|buổi\s+tối)", RegexOptions.CultureInvariant);
        var contextAfternoon = Regex.IsMatch(lower, @"(chiều\s+nay|chiều\s+mai|buổi\s+chiều)", RegexOptions.CultureInvariant);

        foreach (Match m in timeMatches)
        {
            // Ignore bare numbers that didn't actually match a time separator or am/pm
            if (!m.Value.Contains(':') && !m.Value.Contains('h') && !m.Value.Contains("giờ")
                && !m.Groups[3].Success && !m.Groups[4].Success)
                continue;
            if (!int.TryParse(m.Groups[1].Value, out var hour) || hour is < 0 or > 23) continue;
            var minute = m.Groups[2].Success && int.TryParse(m.Groups[2].Value, out var parsedMin) ? parsedMin : 0;
            if (minute is < 0 or > 59) continue;

            var suffix = (m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Value).Trim();
            if (suffix is "tối" or "chiều" or "đêm" or "pm")
            {
                if (hour is >= 1 and <= 11) hour += 12;
            }
            else if (suffix is "trưa")
            {
                if (hour is >= 1 and <= 3) hour += 12;
            }
            else if (suffix is "sáng" or "am")
            {
                if (hour == 12) hour = 0;
            }
            else if (hour is >= 1 and <= 11)
            {
                if (contextEvening && hour is >= 6 and <= 11) hour += 12;
                else if (contextAfternoon && hour is >= 1 and <= 6) hour += 12;
            }

            times.Add((hour, minute));
            if (times.Count == 2) break;
        }

        if (times.Count == 0) return (null, null);

        var targetDate = date ?? DateOnly.FromDateTime(vnNow.DateTime);
        var startLocal = new DateTimeOffset(targetDate.Year, targetDate.Month, targetDate.Day, times[0].Hour, times[0].Minute, 0, VietnamOffset);
        if (date is null && startLocal <= vnNow)
            startLocal = startLocal.AddDays(1);

        DateTimeOffset? endUtc = null;
        if (times.Count >= 2 && Regex.IsMatch(lower, @"(đến|tới|\-|–|to)", RegexOptions.CultureInvariant))
        {
            var endLocal = new DateTimeOffset(startLocal.Year, startLocal.Month, startLocal.Day, times[1].Hour, times[1].Minute, 0, VietnamOffset);
            if (endLocal > startLocal)
                endUtc = endLocal.ToUniversalTime();
        }

        return (startLocal.ToUniversalTime(), endUtc);
    }
}
