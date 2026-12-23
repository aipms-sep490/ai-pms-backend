using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIPMS.Application.Features.AcademicKnowledge;

namespace AIPMS.Infrastructure.Services;

internal static class AssistantMeetingDraftParser
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    private static readonly Regex LeadingMeetingSlashRegex = new(
        @"^/lichhop(?:\s+|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ExplicitNonMeetingIntentRegex = new(
        @"(?:\b(?:biên\s+bản|bien\s+ban|tóm\s+tắt|tom\s+tat|meeting\s+minutes|summarize|summary\s+of)\b|" +
        @"\b(?:hủy|huỷ|huy|xóa|xoá|xoa|bỏ|bo|cancel|delete|remove)\s+(?:giúp\s+|giùm\s+|gium\s+)?(?:lịch|lich|cuộc|cuoc|buổi|buoi|phòng|phong|meeting)\b|" +
        @"\b(?:xem|kiểm\s+tra|kiem\s+tra|danh\s+sách|danh\s+sach|liệt\s+kê|liet\s+ke|tra\s+cứu|tra\s+cuu)\s+(?:lại\s+|lai\s+)?(?:các\s+|cac\s+)?(?:lịch|lich|cuộc|cuoc|buổi|buoi)\b|" +
        @"\b(?:lịch|lich)\s+(?:bảo\s+vệ|bao\s+ve|báo\s+cáo|bao\s+cao|review|gate|cổng|cong|chấm|cham|nộp|nop|thi|học|hoc|trình|trinh|thực\s+hiện|thuc\s+hien|làm\s+việc|lam\s+viec|công\s+tác|cong\s+tac|sprint|gantt|sử|su|biểu|bieu)\b|" +
        @"\b(?:biểu\s+đồ\s+gantt|bieu\s+do\s+gantt|defense\s+schedule)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex MeetingQuestionOrPolicyRegex = new(
        @"(?:\b(?:cách|cach)\s+(?:tạo|tao|đặt|dat|lên|len|soạn|soan|mở|mo|hẹn|hen)\b|" +
        @"\b(?:làm\s+sao|lam\s+sao|làm\s+thế\s+nào|lam\s+the\s+nao|như\s+thế\s+nào|nhu\s+the\s+nao|hướng\s+dẫn|huong\s+dan|quy\s+định|quy\s+dinh|quy\s+trình|quy\s+trinh|tại\s+sao|tai\s+sao|vì\s+sao|vi\s+sao|sao\s+lại|sao\s+lai|sao\s+(?:không|khong|ko|k))\b|" +
        @"\b(?:không|khong|ko|k|chưa|chua)\s+(?:tạo|tao|đặt|dat|lên|len|mở|mo)\s+(?:được|duoc|đc|dc)\b|" +
        @"\b(?:ai\s+có\s+quyền|ai\s+co\s+quyen|ai\s+được|ai\s+duoc|có\s+quyền|co\s+quyen|có\s+được\s+phép|co\s+duoc\s+phep|có\s+bắt\s+buộc|co\s+bat\s+buoc|vào\s+đâu|vao\s+dau|ở\s+đâu|o\s+dau)\b|" +
        @"\b(?:có\s+(?:tự\s+|tự\s+động\s+)?(?:gửi|thông\s+báo|lưu)|co\s+(?:tu\s+|tu\s+dong\s+)?(?:gui|thong\s+bao|luu)|không\s+gửi|khong\s+gui|chưa\s+gửi|chua\s+gui|chưa\s+thấy\s+gửi|chua\s+thay\s+gui|bị\s+lỗi|bi\s+loi)\b|" +
        @"\b(?:khi\s+nào\s+họp|khi\s+nao\s+hop|mấy\s+giờ\s+họp|may\s+gio\s+hop|họp\s+lúc\s+mấy\s+giờ|hop\s+luc\s+may\s+gio|có\s+cuộc\s+họp\s+nào|co\s+cuoc\s+hop\s+nao|có\s+lịch\s+họp\s+nào|co\s+lich\s+hop\s+nao|lịch\s+họp\s+sắp\s+tới|lich\s+hop\s+sap\s+toi)\b|" +
        @"\b(?:how\s+to|how\s+do\s+i|how\s+can\s+i|who\s+can|where\s+(?:to|do\s+i)|why\s+(?:is|are|does|did|doesn't|isn't|can't|cannot)|what\s+meetings|upcoming\s+meetings|list\s+meetings|when\s+is\s+the\s+meeting)\b|" +
        @"\bdoes\b.{0,40}\b(?:send|notify|email|work)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex CapabilityQuestionRegex = new(
        @"\b(?:có\s+được|co\s+duoc|có\s+thể|co\s+the|can\s+i|may\s+i)\s+(?:tạo|tao|đặt|dat|lên|len|mở|mo|hẹn|hen|schedule|create|book)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PoliteAssistantActionCueRegex = new(
        @"(?:\b(?:bạn\s+có\s+thể|ban\s+co\s+the|trợ\s+lý\s+có\s+thể|tro\s+ly\s+co\s+the|giúp|giup|giùm|gium|nhé|nhe|nha)\b|" +
        @"\bcho\s+(?:tôi|toi|mình|minh|em|nhóm|nhom|cả\s+nhóm|ca\s+nhom)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ExplicitMeetingNounRegex = new(
        @"\b(?:lịch\s+họp|lich\s+hop|cuộc\s+họp|cuoc\s+hop|buổi\s+họp|buoi\s+hop|phòng\s+họp|phong\s+hop|meeting)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex OtherArtifactCreateRegex = new(
        @"\b(?:tạo|tao|soạn|soan|viết|viet|lập|lap)\s+(?:giúp\s+|giup\s+|giùm\s+|gium\s+|cho\s+|một\s+|mot\s+|1\s+)?(?:task|công\s+việc|cong\s+viec|báo\s+cáo|bao\s+cao|rubric|kế\s+hoạch|ke\s+hoach|mốc|moc|milestone|đề\s+tài|de\s+tai)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex AccentedExplicitMeetingCreateRegex = new(
        @"\b(?:tạo|đặt|lên|hẹn|soạn|lập|sắp\s*xếp|sắp|xếp|tổ\s*chức|mở|khởi\s*tạo|book)\b" +
        @"(?:\s+(?:giúp|giùm|cho|lại|ngay|nhanh|một|1|cái|nháp|bản\s+nháp|mới|thêm|tôi|mình|em|nhóm|cả\s+nhóm|team|chúng\s+tôi|chúng\s+mình|đồ\s+án|dự\s+án|online|onl|trực\s+tuyến|trực\s+tiếp|offline|hybrid|với|gvhd|giảng\s+viên|mentor)){0,6}" +
        @"\s+(?:lịch\s+họp|cuộc\s+họp|buổi\s+họp|phòng\s+họp|lịch\s+meeting|meeting\b|họp\s+(?:nhóm|team|online|onl|trực\s+tuyến|trực\s+tiếp|offline|hybrid|với|cùng|tuần|sprint|review|bàn|báo\s+cáo|đồ\s+án|dự\s+án))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex FoldedExplicitMeetingCreateRegex = new(
        @"\b(?:tao|dat|len|hen|soan|lap|sap\s*xep|to\s*chuc|mo|khoi\s*tao|book)\b" +
        @"(?:\s+(?:giup|gium|cho|lai|ngay|nhanh|mot|1|cai|nhap|ban\s+nhap|moi|them|toi|minh|em|nhom|ca\s+nhom|team|do\s+an|du\s+an|online|onl|truc\s+tuyen|truc\s+tiep|offline|hybrid|voi|gvhd|giang\s+vien|mentor)){0,6}" +
        @"\s+(?:lich\s+hop|cuoc\s+hop|buoi\s+hop|phong\s+hop|lich\s+meeting|meeting\b|hop\s+(?:nhom|team|online|onl|truc\s+tuyen|truc\s+tiep|offline|hybrid|voi|cung|tuan|sprint|review|ban|bao\s+cao|do\s+an|du\s+an))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex InviteToMeetCreateRegex = new(
        @"\b(?:mời|moi)\s+(?:tất\s+cả|tat\s+ca|toàn\s+bộ|toan\s+bo|cả\s+nhóm|ca\s+nhom|mọi\s+người|moi\s+nguoi|nhóm|nhom|team|gvhd|giảng\s+viên|giang\s+vien|mentor)(?:\s+(?:và|va|cùng|cung|thành\s+viên|thanh\s+vien|gvhd|giảng\s+viên|giang\s+vien|mentor)){0,3}\s+(?:họp|hop|meeting)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex LeadingDirectMeetingStartRegex = new(
        @"^(?:họp|hop)\s+(?:nhóm|nhom|team|online|onl|trực\s+tuyến|truc\s+tuyen|trực\s+tiếp|truc\s+tiep|với|voi|cùng|cung|gvhd|mentor)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ExplicitClockTimeCueRegex = new(
        @"(?<!\d)\d{1,2}\s*(?::\d{2}|h(?=\d|\b)|giờ\b|gio\b|rưỡi\b|ruoi\b|(?:am|pm)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PastOrQuestionWordsRegex = new(
        @"(?:\?|\b(?:hom\s+qua|vua\s+roi|da\s+chot|da\s+ban|ban\s+gi|chot\s+gi|cai\s+gi|nhung\s+ai|co\s+ai|o\s+dau|khi\s+nao|may\s+gio|nhu\s+the\s+nao)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex EnglishMeetingCreateRegex = new(
        @"\b(?:create|schedule|book|set\s*up|setup|arrange|plan|draft|make)\s+" +
        @"(?:a\s+|an\s+|new\s+|the\s+|our\s+|team\s+|quick\s+|online\s+|project\s+){0,3}meeting\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex BareScheduleCreateRegex = new(
        @"\b(?:tạo|tao|đặt|dat|lên|len|hẹn|hen|soạn|soan)\b" +
        @"(?:\s+(?:giúp|giup|giùm|gium|cho|ngay|nhanh|một|mot|1|cái|cai|mới|moi|thêm|them|tôi|toi|mình|minh|em|nhóm|nhom|cả\s+nhóm|ca\s+nhom|team)){0,4}" +
        @"\s+(?:lịch|lich)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex MeetingContextCueRegex = new(
        @"(?:hôm\s+nay|hom\s+nay|tối\s+nay|toi\s+nay|chiều\s+nay|chieu\s+nay|sáng\s+nay|sang\s+nay|trưa\s+nay|trua\s+nay|" +
        @"ngày\s+mai|ngay\s+mai|sáng\s+mai|sang\s+mai|chiều\s+mai|chieu\s+mai|tối\s+mai|toi\s+mai|trưa\s+mai|trua\s+mai|" +
        @"ngày\s+mốt|ngay\s+mot|ngày\s+kia|ngay\s+kia|\btomorrow\b|\btonight\b|\btoday\b|" +
        @"(?:thứ|thu)\s*(?:[2-7]|hai|ba|tư|tu|bốn|bon|năm|nam|sáu|sau|bảy|bẩy|bay)\b|chủ\s+nhật|chu\s+nhat|\bt[2-7]\b|\bcn\b|" +
        @"(?<!\d)\d{1,2}\s*(?::\d{2}|h(?=\d|\b)|giờ\b|gio\b|rưỡi\b|ruoi\b|(?:am|pm)\b)|" +
        @"(?<!\d)\d{1,2}[/\-]\d{1,2}|" +
        @"\b(?:mời|moi|online|onl|trực\s+tuyến|truc\s+tuyen|trực\s+tiếp|truc\s+tiep|offline|hybrid|google\s*meet|gg\s*meet|zoom|ms\s*teams|microsoft\s*teams|gvhd|giảng\s+viên|giang\s+vien|mentor|thành\s+viên|thanh\s+vien|cả\s+nhóm|ca\s+nhom|nhóm|nhom|gặp|gap|trao\s+đổi|trao\s+doi|bàn\s+về|ban\s+ve)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Detects when a user writes a natural-language request (or types <c>/lichhop ...</c> directly)
    /// asking the assistant to draft/schedule a meeting without manually selecting the slash command.
    /// Guarded strictly against how-to/policy questions, cancellations, minutes, and non-meeting schedules.
    /// </summary>
    public static string? InferImplicitDraftKind(string? query)
    {
        var trimmed = query?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Length < 4) return null;

        if (LeadingMeetingSlashRegex.IsMatch(trimmed))
            return "MEETING";

        var normalized = Regex.Replace(trimmed.ToLowerInvariant(), @"\s+", " ");
        var folded = FoldVietnamese(normalized);

        if (ExplicitNonMeetingIntentRegex.IsMatch(normalized) || ExplicitNonMeetingIntentRegex.IsMatch(folded))
            return null;

        if (MeetingQuestionOrPolicyRegex.IsMatch(normalized) || MeetingQuestionOrPolicyRegex.IsMatch(folded))
            return null;

        if (CapabilityQuestionRegex.IsMatch(normalized) || CapabilityQuestionRegex.IsMatch(folded))
        {
            var hasActionOrDetails = PoliteAssistantActionCueRegex.IsMatch(normalized)
                || PoliteAssistantActionCueRegex.IsMatch(folded)
                || MeetingContextCueRegex.IsMatch(normalized)
                || MeetingContextCueRegex.IsMatch(folded);
            if (!hasActionOrDetails)
                return null;
        }

        var hasExplicitMeetingNoun = ExplicitMeetingNounRegex.IsMatch(normalized)
            || ExplicitMeetingNounRegex.IsMatch(folded);
        if (!hasExplicitMeetingNoun && (OtherArtifactCreateRegex.IsMatch(normalized) || OtherArtifactCreateRegex.IsMatch(folded)))
            return null;

        if (AccentedExplicitMeetingCreateRegex.IsMatch(normalized)
            || FoldedExplicitMeetingCreateRegex.IsMatch(folded)
            || EnglishMeetingCreateRegex.IsMatch(folded))
        {
            return "MEETING";
        }

        if ((InviteToMeetCreateRegex.IsMatch(normalized) || InviteToMeetCreateRegex.IsMatch(folded))
            && (MeetingContextCueRegex.IsMatch(normalized) || MeetingContextCueRegex.IsMatch(folded)))
        {
            return "MEETING";
        }

        if ((LeadingDirectMeetingStartRegex.IsMatch(normalized) || LeadingDirectMeetingStartRegex.IsMatch(folded))
            && ExplicitClockTimeCueRegex.IsMatch(normalized)
            && !PastOrQuestionWordsRegex.IsMatch(folded))
        {
            return "MEETING";
        }

        if ((BareScheduleCreateRegex.IsMatch(normalized) || BareScheduleCreateRegex.IsMatch(folded))
            && (MeetingContextCueRegex.IsMatch(normalized) || MeetingContextCueRegex.IsMatch(folded)))
        {
            return "MEETING";
        }

        return null;
    }

    public static string StripLeadingMeetingCommand(string? query)
    {
        var trimmed = query?.Trim() ?? string.Empty;
        return LeadingMeetingSlashRegex.Replace(trimmed, string.Empty).Trim();
    }

    public static AssistantMeetingDraftDto? Parse(JsonElement draft)
    {
        if (!draft.TryGetProperty("meeting", out var meeting) || meeting.ValueKind != JsonValueKind.Object) return null;
        return ParseObject(meeting, flexibleDates: false);
    }

    /// <summary>
    /// Recovers a MEETING draft when the model returned a JSON object with minor schema drift
    /// (for example lowercase <c>kind: "meeting"</c> or an omitted <c>description</c>), while still
    /// rejecting drafts explicitly marked as a different kind.
    /// </summary>
    public static AssistantDraftDto? TryRecoverDraft(JsonElement draft, string query, DateTimeOffset localNow)
    {
        if (draft.ValueKind != JsonValueKind.Object) return null;

        if (draft.TryGetProperty("kind", out var kindProp) && kindProp.ValueKind == JsonValueKind.String)
        {
            var rawKind = kindProp.GetString()?.Trim();
            if (!string.IsNullOrEmpty(rawKind) && !string.Equals(rawKind, "MEETING", StringComparison.OrdinalIgnoreCase))
                return null;
        }

        var meeting = ParseForAssistant(draft, query, localNow);
        var (fallbackTitle, fallbackDescription) = BuildLocalDraftContent(query, meeting);

        var title = draft.TryGetProperty("title", out var titleProp) && titleProp.ValueKind == JsonValueKind.String
            ? titleProp.GetString()?.Trim()
            : null;
        if (string.IsNullOrWhiteSpace(title)) title = fallbackTitle;
        if (title.Length > 255) title = title[..255];

        var description = draft.TryGetProperty("description", out var descProp) && descProp.ValueKind == JsonValueKind.String
            ? descProp.GetString()?.Trim()
            : null;
        if (description is null) description = fallbackDescription;
        if (description.Length > 4000) description = description[..4000];

        return new AssistantDraftDto("MEETING", title, description, Meeting: meeting);
    }

    public static (string Title, string Description) BuildLocalDraftContent(string query, AssistantMeetingDraftDto meeting)
    {
        var cleaned = StripLeadingMeetingCommand(query);
        var title = DeriveLocalMeetingTitle(cleaned);

        var details = new List<string>();
        if (meeting.StartAt.HasValue)
        {
            var startVn = meeting.StartAt.Value.ToOffset(VietnamOffset);
            var timeLine = meeting.EndAt.HasValue
                ? $"Thời gian dự kiến: {startVn:dd/MM/yyyy HH:mm} – {meeting.EndAt.Value.ToOffset(VietnamOffset):HH:mm} (giờ Việt Nam)"
                : $"Thời gian dự kiến: {startVn:dd/MM/yyyy HH:mm} (giờ Việt Nam)";
            details.Add(timeLine);
        }
        if (!string.IsNullOrWhiteSpace(meeting.MeetingDeliveryMode))
        {
            var modeLabel = meeting.MeetingDeliveryMode switch
            {
                "ONSITE" => "Trực tiếp (Tại chỗ)",
                "REMOTE" => meeting.VideoChannel == "EXTERNAL_LINK" ? "Trực tuyến (Liên kết ngoài)" : "Trực tuyến (Đề xuất Video trong PMS)",
                "HYBRID" => "Kết hợp trực tiếp & trực tuyến",
                _ => meeting.MeetingDeliveryMode
            };
            details.Add($"Hình thức: {modeLabel}");
        }
        if (!string.IsNullOrWhiteSpace(meeting.OnlineUrl))
            details.Add($"Liên kết họp: {meeting.OnlineUrl}");
        if (meeting.InviteAll)
            details.Add("Thành phần mời: Chọn sẵn tất cả thành viên và giảng viên được phép mời của đồ án.");
        else if (meeting.InviteeNames is { Count: > 0 })
            details.Add($"Thành phần mời: Chọn sẵn {string.Join(", ", meeting.InviteeNames)}.");

        var description = cleaned.Length > 0
            ? (details.Count > 0
                ? $"Yêu cầu cuộc họp: {cleaned}\n\n{string.Join("\n", details)}\n\nKiểm tra lại thông tin và mở biểu mẫu để lưu lịch họp."
                : $"Yêu cầu cuộc họp: {cleaned}\n\nKiểm tra lại thông tin còn thiếu và mở biểu mẫu để lưu lịch họp.")
            : "Nội dung: [Cần bổ sung]";

        if (description.Length > 4000) description = description[..4000];
        return (title, description);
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
        var inviteeNames = existing?.InviteeNames;
        var inviteeUserIds = existing?.InviteeUserIds;

        var trimmed = StripLeadingMeetingCommand(query);
        if (trimmed.Length > 0)
        {
            var lower = trimmed.ToLowerInvariant();
            var folded = FoldVietnamese(lower);

            if (!inviteAll && (Regex.IsMatch(lower,
                @"(mời\s+(tất\s+cả|toàn\s+bộ|cả\s+nhóm|mọi\s+người|hết)|invite\s+(all|everyone|whole\s+team))",
                RegexOptions.CultureInvariant)
                || Regex.IsMatch(folded,
                @"\b(moi\s+(tat\s+ca|toan\s+bo|ca\s+nhom|moi\s+nguoi|het))\b",
                RegexOptions.CultureInvariant)))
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
                if (Regex.IsMatch(lower, @"\b(hybrid|kết\s+hợp)\b", RegexOptions.CultureInvariant)
                    || Regex.IsMatch(folded, @"\b(ket\s+hop)\b", RegexOptions.CultureInvariant))
                    mode = "HYBRID";
                else if (onlineUrl is not null
                    || Regex.IsMatch(lower, @"(online|\bonl\b|trực\s+tuyến|từ\s+xa|video\s*call|họp\s*video|google\s*meet|\bgg\s*meet\b|\bzoom\b|ms\s*teams|microsoft\s*teams)", RegexOptions.CultureInvariant)
                    || Regex.IsMatch(folded, @"\b(truc\s+tuyen|tu\s+xa|hop\s*video)\b", RegexOptions.CultureInvariant))
                    mode = "REMOTE";
                else if (Regex.IsMatch(lower, @"(trực\s+tiếp|\boffline\b|tại\s+chỗ|tại\s+phòng|gặp\s+mặt)", RegexOptions.CultureInvariant)
                    || Regex.IsMatch(folded, @"\b(truc\s+tiep|tai\s+cho|tai\s+phong|gap\s+mat)\b", RegexOptions.CultureInvariant))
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
                var (extractedStart, extractedEnd) = TryExtractDateTimeRange(lower, folded, localNow);
                startAt ??= extractedStart;
                if (endAt is null && extractedEnd.HasValue && startAt.HasValue && extractedEnd.Value >= startAt.Value)
                    endAt = extractedEnd;
            }
        }

        if (startAt is null || (endAt.HasValue && endAt.Value < startAt.Value))
            endAt = null;

        return new AssistantMeetingDraftDto(startAt, endAt, mode, channel, location, onlineUrl, inviteAll, inviteeUserIds, inviteeNames);
    }

    internal sealed record MeetingCandidateInfo(
        long UserId,
        string FullName,
        string RoleGroup,
        string? MajorCode,
        string? MajorName,
        string? DeptCode);

    public static AssistantMeetingDraftDto ResolveInvitees(
        AssistantMeetingDraftDto meeting,
        string query,
        IReadOnlyList<MeetingCandidateInfo> candidates)
    {
        if (meeting.InviteAll || candidates.Count == 0)
            return meeting;

        var matched = new List<MeetingCandidateInfo>();
        var seen = new HashSet<long>();
        void Add(MeetingCandidateInfo c)
        {
            if (seen.Add(c.UserId)) matched.Add(c);
        }

        // 1. Match explicit inviteeNames proposed by AI.
        if (meeting.InviteeNames is { Count: > 0 })
        {
            foreach (var rawName in meeting.InviteeNames)
            {
                var foldedName = FoldVietnamese(rawName.Trim().ToLowerInvariant());
                if (foldedName.Length < 2) continue;
                foreach (var c in candidates)
                {
                    var foldedFull = FoldVietnamese(c.FullName.Trim().ToLowerInvariant());
                    if (foldedFull == foldedName || foldedFull.Contains(foldedName, StringComparison.Ordinal) || foldedName.Contains(foldedFull, StringComparison.Ordinal))
                        Add(c);
                }
            }
        }

        // 2. Match explicit names or major/role group filters from the user's Vietnamese/English query.
        var trimmed = StripLeadingMeetingCommand(query);
        if (trimmed.Length > 0)
        {
            var foldedQuery = FoldVietnamese(trimmed.ToLowerInvariant());

            // 2a. Direct candidate full-name or last-2-word name match in query.
            foreach (var c in candidates)
            {
                var foldedFull = FoldVietnamese(c.FullName.Trim().ToLowerInvariant());
                if (foldedFull.Length >= 3 && foldedQuery.Contains(foldedFull, StringComparison.Ordinal))
                {
                    Add(c);
                    continue;
                }
                var words = foldedFull.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words.Length >= 2)
                {
                    var shortName = $"{words[^2]} {words[^1]}";
                    if (shortName.Length >= 5 && Regex.IsMatch(foldedQuery, $@"\b{Regex.Escape(shortName)}\b", RegexOptions.CultureInvariant))
                        Add(c);
                }
            }

            // 2b. Role + Major filter intent (e.g. "chỉ mời sinh viên IT", "mời nhóm MKT", "mời GVHD và Mentor").
            var wantsIt = Regex.IsMatch(foldedQuery, @"\b(it|se|cntt|cong nghe thong tin|ky thuat phan mem|phan mem|software|dev|lap trinh|backend|frontend)\b", RegexOptions.CultureInvariant);
            var wantsMkt = Regex.IsMatch(foldedQuery, @"\b(mkt|marketing|digital|truyen thong|kinh doanh)\b", RegexOptions.CultureInvariant);

            var wantsStudent = Regex.IsMatch(foldedQuery, @"\b(sinh vien|sv|thanh vien|member|nhom|team|ban)\b", RegexOptions.CultureInvariant);
            var wantsSupervisor = Regex.IsMatch(foldedQuery, @"\b(gvhd|giang vien huong dan|giang vien|gv|supervisor|thay|co)\b", RegexOptions.CultureInvariant);
            var wantsMentor = Regex.IsMatch(foldedQuery, @"\b(mentor|co van)\b", RegexOptions.CultureInvariant);
            var wantsReviewer = Regex.IsMatch(foldedQuery, @"\b(reviewer|tham dinh|phan bien)\b", RegexOptions.CultureInvariant);
            var hasExplicitRole = wantsStudent || wantsSupervisor || wantsMentor || wantsReviewer;
            var hasExplicitMajor = wantsIt || wantsMkt;

            static bool IsItCandidate(MeetingCandidateInfo c)
            {
                var blob = FoldVietnamese($"{c.MajorCode} {c.MajorName} {c.DeptCode}".ToLowerInvariant());
                return Regex.IsMatch(blob, @"\b(it|se|is|ai|ia|cs|cntt|software|cong nghe thong tin|ky thuat phan mem)\b", RegexOptions.CultureInvariant);
            }

            static bool IsMktCandidate(MeetingCandidateInfo c)
            {
                var blob = FoldVietnamese($"{c.MajorCode} {c.MajorName} {c.DeptCode}".ToLowerInvariant());
                return Regex.IsMatch(blob, @"\b(mkt|mc|dm|ib|marketing|digital|truyen thong|kinh doanh)\b", RegexOptions.CultureInvariant);
            }

            bool MatchesRole(MeetingCandidateInfo c) =>
                (wantsStudent && c.RoleGroup == "STUDENT")
                || (wantsSupervisor && c.RoleGroup is "SUPERVISOR" or "MENTOR")
                || (wantsMentor && c.RoleGroup == "MENTOR")
                || (wantsReviewer && c.RoleGroup == "REVIEWER");

            bool MatchesMajor(MeetingCandidateInfo c) =>
                (wantsIt && IsItCandidate(c)) || (wantsMkt && IsMktCandidate(c));

            if (hasExplicitMajor && hasExplicitRole)
            {
                foreach (var c in candidates.Where(c => MatchesRole(c) && MatchesMajor(c)))
                    Add(c);
            }
            else if (hasExplicitMajor)
            {
                // When user says "mời bên IT" / "họp IT" without specifying role, include matching students (and supervisors if none).
                var majorStudents = candidates.Where(c => c.RoleGroup == "STUDENT" && MatchesMajor(c)).ToArray();
                if (majorStudents.Length > 0)
                {
                    foreach (var c in majorStudents) Add(c);
                }
                else
                {
                    foreach (var c in candidates.Where(MatchesMajor)) Add(c);
                }
            }
            else if (hasExplicitRole && matched.Count == 0)
            {
                foreach (var c in candidates.Where(MatchesRole))
                    Add(c);
            }
        }

        if (matched.Count == 0)
            return meeting;

        return meeting with
        {
            InviteeUserIds = matched.Select(c => c.UserId).ToArray(),
            InviteeNames = matched.Select(c => c.FullName).ToArray()
        };
    }

    private static string DeriveLocalMeetingTitle(string cleanedQuery)
    {
        if (string.IsNullOrWhiteSpace(cleanedQuery))
            return "Nháp cuộc họp";

        var topicMatch = Regex.Match(
            cleanedQuery,
            @"(?:bàn\s+về|về\s+nội\s+dung|chủ\s+đề|nội\s+dung)\s*[:\-]?\s*([^.\n]{3,80})",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (topicMatch.Success)
        {
            var topic = topicMatch.Groups[1].Value.Trim().TrimEnd(',', ';', '.');
            if (topic.Length >= 3)
                return $"Họp: {char.ToUpper(topic[0], CultureInfo.InvariantCulture)}{topic[1..]}";
        }

        var lower = cleanedQuery.ToLowerInvariant();
        if (Regex.IsMatch(lower, @"(gvhd|giảng\s+viên|supervisor)", RegexOptions.CultureInvariant))
            return "Họp trao đổi với giảng viên hướng dẫn";
        if (Regex.IsMatch(lower, @"\bmentor\b", RegexOptions.CultureInvariant))
            return "Họp trao đổi với mentor";
        return "Họp nhóm dự án";
    }

    internal static string FoldVietnamese(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var decomposed = text.Replace('đ', 'd').Replace('Đ', 'D').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                sb.Append(ch);
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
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
        IReadOnlyList<string>? inviteeNames = null;
        if (meeting.TryGetProperty("inviteeNames", out var namesProp) && namesProp.ValueKind == JsonValueKind.Array)
        {
            var parsedNames = namesProp.EnumerateArray()
                .Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => x.GetString()?.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(30)
                .ToArray();
            if (parsedNames.Length > 0) inviteeNames = parsedNames;
        }
        return new(start, end, mode, channel, mode == "REMOTE" ? null : Text("location"),
            channel == "EXTERNAL_LINK" ? url : null,
            meeting.TryGetProperty("inviteAll", out var all) && all.ValueKind == JsonValueKind.True,
            null,
            inviteeNames);
    }

    private static (DateTimeOffset? StartAt, DateTimeOffset? EndAt) TryExtractDateTimeRange(string lower, string folded, DateTimeOffset localNow)
    {
        var vnNow = localNow.ToOffset(VietnamOffset);
        var today = DateOnly.FromDateTime(vnNow.DateTime);
        DateOnly? date = null;
        var dateFromBareWeekday = false;

        var dmy = Regex.Match(lower, @"(?:ngày\s+|ngay\s+)?(\d{1,2})[/\-](\d{1,2})(?:[/\-](\d{2,4}))?(?!\s*[:h])", RegexOptions.CultureInvariant);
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
            if (Regex.IsMatch(folded, @"\b(hom\s+nay|toi\s+nay|chieu\s+nay|sang\s+nay|trua\s+nay|today|tonight)\b", RegexOptions.CultureInvariant))
                date = today;
            else if (Regex.IsMatch(folded, @"\b(ngay\s+mai|sang\s+mai|chieu\s+mai|toi\s+mai|trua\s+mai|mai|tomorrow)\b", RegexOptions.CultureInvariant))
                date = today.AddDays(1);
            else if (Regex.IsMatch(folded, @"\b(ngay\s+mot|ngay\s+kia)\b", RegexOptions.CultureInvariant))
                date = today.AddDays(2);
            else if (TryExtractWeekdayDate(folded, today, out var weekdayDate, out var isNextWeek))
            {
                date = weekdayDate;
                dateFromBareWeekday = !isNextWeek;
            }
        }

        var timeMatches = Regex.Matches(
            folded,
            @"(?<!\d)(\d{1,2})\s*(?::(\d{2})|(?:(?:h(?=\d|\b)|gio\b)\s*(?:(ruoi)\b|(\d{1,2})(?!\s*[/\-]))?)|(ruoi)\b|(am|pm)\b)(?:\s*(sang|trua|chieu|toi|dem|am|pm)\b)?",
            RegexOptions.CultureInvariant);

        var times = new List<(int Hour, int Minute, string Suffix)>();
        var contextEvening = Regex.IsMatch(folded, @"\b(toi\s+nay|toi\s+mai|toi\s+thu|toi\s+chu|tonight|buoi\s+toi)\b", RegexOptions.CultureInvariant);
        var contextAfternoon = Regex.IsMatch(folded, @"\b(chieu\s+nay|chieu\s+mai|chieu\s+thu|chieu\s+chu|buoi\s+chieu)\b", RegexOptions.CultureInvariant);

        foreach (Match m in timeMatches)
        {
            if (!int.TryParse(m.Groups[1].Value, out var hour) || hour is < 0 or > 23) continue;

            var minute = 0;
            if (m.Groups[2].Success && int.TryParse(m.Groups[2].Value, out var colonMin))
                minute = colonMin;
            else if (m.Groups[3].Success || m.Groups[5].Success)
                minute = 30;
            else if (m.Groups[4].Success && int.TryParse(m.Groups[4].Value, out var hMin))
                minute = hMin;
            if (minute is < 0 or > 59) continue;

            var suffix = (m.Groups[6].Success ? m.Groups[6].Value : m.Groups[7].Value).Trim();
            if (suffix is "toi" or "chieu" or "dem" or "pm")
            {
                if (hour is >= 1 and <= 11) hour += 12;
            }
            else if (suffix is "trua")
            {
                if (hour is >= 1 and <= 3) hour += 12;
            }
            else if (suffix is "sang" or "am")
            {
                if (hour == 12) hour = 0;
            }
            else if (hour is >= 1 and <= 11)
            {
                if (contextEvening && hour is >= 6 and <= 11) hour += 12;
                else if (contextAfternoon && hour is >= 1 and <= 6) hour += 12;
            }

            times.Add((hour, minute, suffix));
            if (times.Count == 2) break;
        }

        if (times.Count == 0) return (null, null);

        // Handle ranges like "từ 2h đến 4h chiều" where only the end time carries the PM/afternoon period.
        if (times.Count == 2
            && string.IsNullOrEmpty(times[0].Suffix)
            && times[1].Suffix is "chieu" or "toi" or "pm"
            && times[0].Hour is >= 1 and <= 11
            && times[0].Hour + 12 < times[1].Hour)
        {
            times[0] = (times[0].Hour + 12, times[0].Minute, times[1].Suffix);
        }

        var targetDate = date ?? today;
        var startLocal = new DateTimeOffset(targetDate.Year, targetDate.Month, targetDate.Day, times[0].Hour, times[0].Minute, 0, VietnamOffset);
        if (date is null && startLocal <= vnNow)
            startLocal = startLocal.AddDays(1);
        else if (dateFromBareWeekday && startLocal <= vnNow)
            startLocal = startLocal.AddDays(7);

        DateTimeOffset? endUtc = null;
        if (times.Count >= 2 && Regex.IsMatch(lower, @"(đến|\bden\b|tới|\-|–|\bto\b)", RegexOptions.CultureInvariant))
        {
            var endLocal = new DateTimeOffset(startLocal.Year, startLocal.Month, startLocal.Day, times[1].Hour, times[1].Minute, 0, VietnamOffset);
            if (endLocal > startLocal)
                endUtc = endLocal.ToUniversalTime();
        }

        return (startLocal.ToUniversalTime(), endUtc);
    }

    private static bool TryExtractWeekdayDate(string folded, DateOnly today, out DateOnly result, out bool isNextWeek)
    {
        result = default;
        isNextWeek = Regex.IsMatch(folded, @"\b(tuan\s+sau|tuan\s+toi|next\s+week)\b", RegexOptions.CultureInvariant);

        DayOfWeek? target = null;
        if (Regex.IsMatch(folded, @"\b(chu\s+nhat|cn|sunday)\b", RegexOptions.CultureInvariant))
            target = DayOfWeek.Sunday;
        else if (Regex.IsMatch(folded, @"\b(thu\s*(?:2|hai)|t2|monday)\b", RegexOptions.CultureInvariant))
            target = DayOfWeek.Monday;
        else if (Regex.IsMatch(folded, @"\b(thu\s*(?:3|ba)|t3|tuesday)\b", RegexOptions.CultureInvariant))
            target = DayOfWeek.Tuesday;
        else if (Regex.IsMatch(folded, @"\b(thu\s*(?:4|tu|bon)|t4|wednesday)\b", RegexOptions.CultureInvariant))
            target = DayOfWeek.Wednesday;
        else if (Regex.IsMatch(folded, @"\b(thu\s*(?:5|nam)|t5|thursday)\b", RegexOptions.CultureInvariant))
            target = DayOfWeek.Thursday;
        else if (Regex.IsMatch(folded, @"\b(thu\s*(?:6|sau)|t6|friday)\b", RegexOptions.CultureInvariant))
            target = DayOfWeek.Friday;
        else if (Regex.IsMatch(folded, @"\b(thu\s*(?:7|bay)|t7|saturday)\b", RegexOptions.CultureInvariant))
            target = DayOfWeek.Saturday;

        if (!target.HasValue) return false;

        if (isNextWeek)
        {
            var currentIsoDow = ((int)today.DayOfWeek + 6) % 7;
            var targetIsoDow = ((int)target.Value + 6) % 7;
            var nextMonday = today.AddDays(7 - currentIsoDow);
            result = nextMonday.AddDays(targetIsoDow);
            return true;
        }

        var delta = ((int)target.Value - (int)today.DayOfWeek + 7) % 7;
        result = today.AddDays(delta);
        return true;
    }
}
