using System.Text.RegularExpressions;

namespace AIPMS.Infrastructure.Services;

internal readonly record struct InferredAssistantIntent(string? DraftKind, string? ToolMode)
{
    public bool HasIntent => DraftKind is not null || ToolMode is not null;
}

/// <summary>
/// Detects when a user writes a natural-language action request (or manually types a leading
/// slash command such as <c>/task</c>, <c>/lichhop</c>, <c>/setup</c>, <c>/baocao</c>,
/// <c>/bienban</c>, <c>/kehoach</c>, <c>/tiendo</c>, <c>/rubric</c>) without clicking a quick
/// command button, while guarding strictly against how-to/policy questions, troubleshooting,
/// deletions, list/status queries, and unauthorized roles/scopes.
/// </summary>
internal static class AssistantImplicitIntentDetector
{
    private static readonly Regex LeadingSlashCommandRegex = new(
        @"^/(lichhop|task|baocao|bienban|kehoach|setup|tiendo|rubric)(?:\s+|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex QuestionOrPolicyGuardRegex = new(
        @"(?:\b(?:cach)\s+(?:tao|dat|len|soan|viet|lap|them|mo|hen|setup|thiet\s+lap|giao|phan\s+cong)\b|" +
        @"\b(?:lam\s+sao|lam\s+the\s+nao|nhu\s+the\s+nao|huong\s+dan|quy\s+dinh|quy\s+trinh|tai\s+sao|vi\s+sao|sao\s+lai|sao\s+(?:khong|ko|k))\b|" +
        @"\b(?:khong|ko|k|chua)\s+(?:tao|dat|len|mo|gui|luu|setup|thiet\s+lap|soan)\s+(?:duoc|dc)\b|" +
        @"\b(?:ai\s+co\s+quyen|ai\s+duoc|co\s+quyen|co\s+duoc\s+phep|co\s+bat\s+buoc|vao\s+dau|o\s+dau|bi\s+loi)\b|" +
        @"\b(?:co\s+(?:tu\s+|tu\s+dong\s+)?(?:gui|thong\s+bao|luu)|khong\s+gui|chua\s+gui|chua\s+thay\s+gui)\b|" +
        @"\b(?:how\s+to|how\s+do\s+i|how\s+can\s+i|who\s+can|where\s+(?:to|do\s+i)|why\s+(?:is|are|does|did|doesn't|isn't|can't|cannot))\b|" +
        @"\bdoes\b.{0,40}\b(?:send|notify|email|work|save|create)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex DeleteViewOrDiagnosticGuardRegex = new(
        @"(?:^(?:(?:hay|vui\s+long|ban|tro\s+ly)\s+)?(?:giup\s+(?:toi|minh|em)\s+)?(?:huy|xoa|bo|xem|kiem\s+tra|liet\s+ke|tra\s+cuu|nhan\s+xet|ra\s+soat|cham\s+diem|danh\s+gia|tom\s+tat|cancel|delete|remove|list|show|check|review)\b|" +
        @"\b(?:huy|xoa|cancel|delete|remove)\s+(?:giup\s+|gium\s+)?(?:lich|cuoc|buoi|phong|meeting|task|cong\s+viec|bao\s+cao|bien\s+ban|ke\s+hoach|rubric|moc|milestone)\b|" +
        @"\b(?:task\s+nao|cong\s+viec\s+nao|tai\s+lieu\s+nao|moc\s+nao|den\s+dau\s+roi|bi\s+gi\s+o\s+dau|dang\s+qua\s+han|dang\s+bi\s+chan|gom\s+nhung\s+tieu\s+chi\s+nao|can\s+chuan\s+bi\s+gi|toi\s+can\s+lam\s+gi)\b|" +
        @"\b(?:khi\s+nao\s+hop|may\s+gio\s+hop|hop\s+luc\s+may\s+gio|co\s+cuoc\s+hop\s+nao|co\s+lich\s+hop\s+nao|lich\s+hop\s+sap\s+toi|upcoming\s+meetings|what\s+meetings|when\s+is\s+the\s+meeting)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex CapabilityQuestionRegex = new(
        @"\b(?:co\s+duoc|co\s+the|can\s+i|may\s+i)\s+(?:tao|dat|len|mo|hen|soan|viet|lap|them|setup|thiet\s+lap|giao|schedule|create|book|add|draft|write)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PoliteRequestCueRegex = new(
        @"(?:\b(?:ban\s+co\s+the|tro\s+ly\s+co\s+the|giup|gium|nhe|nha)\b|" +
        @"\bcho\s+(?:toi|minh|em|nhom|ca\s+nhom|team)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // 1. MEETING_MINUTES
    private static readonly Regex MeetingMinutesIntentRegex = new(
        @"\b(?:soan|viet|tao|lap|tong\s+hop|chuyen|draft|write|generate|prepare)\b" +
        @"(?:\s+(?:giup|gium|cho|ngay|nhanh|mot|1|cai|ban|nhap|ban\s+nhap|moi|toi|minh|em|nhom|ca\s+nhom|team|ghi\s+chu|noi\s+dung|thanh)){0,6}" +
        @"\s+(?:bien\s+ban(?:\s+(?:cuoc|buoi))?\s+hop|bien\s+ban\s+hoi\s+dong|bien\s+ban|meeting\s+minutes)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // 2. WEEKLY_REPORT (student only)
    private static readonly Regex WeeklyReportIntentRegex = new(
        @"\b(?:soan|viet|tao|lap|tong\s+hop|draft|write|generate|prepare)\b" +
        @"(?:\s+(?:giup|gium|cho|ngay|nhanh|mot|1|cai|ban|nhap|ban\s+nhap|moi|toi|minh|em|nhom|ca\s+nhom|team|tu\s+dong)){0,6}" +
        @"\s+(?:bao\s+cao\s+(?:tien\s+do(?:\s+tuan)?|tuan|hang\s+tuan)|weekly\s+(?:progress\s+)?report|progress\s+report)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // 3. PROJECT_SETUP (project scope required)
    private static readonly Regex ProjectSetupIntentRegex = new(
        @"(?:\b(?:tu\s+dong\s+)?(?:setup|set\s*up|thiet\s+lap|khoi\s+tao)\b" +
        @"(?:\s+(?:giup|gium|cho|ngay|nhanh|tu\s+dong|toi|minh|em|nhom|ca\s+nhom|team|cac|bo|khung|toan\s+bo)){0,6}" +
        @"\s+(?:do\s+an|du\s+an|project|moc(?:\s+tien\s+do)?|milestone|hang\s+muc)\b|" +
        @"\b(?:de\s+xuat|tao|lap|sinh|xay\s+dung)\b" +
        @"(?:\s+(?:giup|gium|cho|ngay|nhanh|tu\s+dong|toi|minh|em|nhom|ca\s+nhom|team|cac|bo|danh\s+sach)){0,5}" +
        @"\s+(?:(?:moc(?:\s+tien\s+do)?|milestone).{0,80}(?:task|cong\s+viec|hang\s+muc|tai\s+lieu|tieu\s+chi)|(?:hang\s+muc|tai\s+lieu).{0,60}(?:task|cong\s+viec)))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex MilestoneTemplateExclusionRegex = new(
        @"\b(?:mau\s+moc|milestone\s+template)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // 4. RUBRIC_SETUP (department staff only)
    private static readonly Regex RubricSetupIntentRegex = new(
        @"\b(?:tao|soan|thiet\s+lap|lap|setup|set\s*up|de\s+xuat|sinh|xay\s+dung|draft|create)\b" +
        @"(?:\s+(?:giup|gium|cho|ngay|nhanh|mot|1|bo|khung|ban\s+nhap|nhap|moi|toi|minh|em|khoa|bo\s+mon)){0,6}" +
        @"\s+(?:rubric|bo\s+tieu\s+chi|tieu\s+chi\s+(?:cham|danh\s+gia)|thang\s+diem)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // 6. WORK_PLAN (multi-task / work plan — checked before single TASK)
    private static readonly Regex WorkPlanIntentRegex = new(
        @"(?:\b(?:lap|soan|tao|viet|len|xay\s+dung|de\s+xuat|chia(?:\s+nho)?|tach|phan\s+ra|plan|draft|create|break\s*down|generate)\b" +
        @"(?:\s+(?:giup|gium|cho|ngay|nhanh|mot|1|cai|ban\s+nhap|nhap|moi|toi|minh|em|nhom|ca\s+nhom|team|thanh|ra)){0,6}" +
        @"\s+(?:ke\s+hoach(?:\s+(?:cong\s+viec|lam\s+viec|thuc\s+hien|tuan|sprint|nhom|du\s+an|do\s+an))|work\s+plan|danh\s+sach\s+(?:task|cong\s+viec|dau\s+viec)|(?:cac|nhieu|[2-9]|\d{2,})\s+(?:task|cong\s+viec|dau\s+viec))\b|" +
        @"\b(?:chia(?:\s+nho)?|tach|phan\s+ra|break\s*down)\b.{1,80}\b(?:thanh|ra|into)\s+(?:(?:cac|nhieu|[2-9]|\d{2,}|danh\s+sach)\s+)?(?:task|cong\s+viec|dau\s+viec|subtask)s?\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // 7. TASK (single task creation)
    private static readonly Regex TaskIntentRegex = new(
        @"\b(?:tao|them|soan|lap|giao|phan\s+cong|mo|khoi\s+tao|len|viet|create|add|draft|assign|make)\b" +
        @"(?:\s+(?:giup|gium|cho|ngay|nhanh|mot|1|cai|ban\s+nhap|nhap|moi|them|toi|minh|em|nhom|ca\s+nhom|team|a|an|new)){0,6}" +
        @"\s+(?:task|cong\s+viec|dau\s+viec|nhiem\s+vu|tac\s+vu)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static InferredAssistantIntent Detect(
        string? query,
        bool hasProject,
        string scope,
        bool hasFiles,
        bool isStudent,
        bool isDepartmentStaff)
    {
        var trimmed = query?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Length < 4)
            return default;

        // 0. Explicit leading slash command typed manually without clicking the autocomplete popover
        var slash = LeadingSlashCommandRegex.Match(trimmed);
        if (slash.Success)
        {
            var cmd = slash.Groups[1].Value.ToLowerInvariant();
            return cmd switch
            {
                "lichhop" => new("MEETING", null),
                "task" => new("TASK", null),
                "baocao" => isStudent ? new(null, "WEEKLY_REPORT") : default,
                "bienban" => new(null, "MEETING_MINUTES"),
                "kehoach" => new(null, "WORK_PLAN"),
                "setup" => hasProject && !string.Equals(scope, "ACADEMIC", StringComparison.OrdinalIgnoreCase)
                    ? new(null, "PROJECT_SETUP") : default,
                "tiendo" => hasProject && !string.Equals(scope, "ACADEMIC", StringComparison.OrdinalIgnoreCase) && !hasFiles
                    ? new(null, "PROGRESS") : default,
                "rubric" => isDepartmentStaff ? new(null, "RUBRIC_SETUP") : default,
                _ => default
            };
        }

        var normalized = Regex.Replace(trimmed.ToLowerInvariant(), @"\s+", " ");
        var folded = AssistantMeetingDraftParser.FoldVietnamese(normalized);

        if (QuestionOrPolicyGuardRegex.IsMatch(folded))
            return default;

        if (DeleteViewOrDiagnosticGuardRegex.IsMatch(folded))
            return default;

        // 1. Meeting minutes (must run before MEETING so "soạn biên bản cuộc họp" doesn't collide)
        if (MeetingMinutesIntentRegex.IsMatch(folded))
        {
            if (CapabilityQuestionRegex.IsMatch(folded) && !PoliteRequestCueRegex.IsMatch(folded))
                return default;
            return new(null, "MEETING_MINUTES");
        }

        // 2. Check MEETING before WEEKLY_REPORT when the user explicitly schedules a meeting about a weekly report
        // (e.g. "Tạo lịch họp báo cáo tiến độ tuần tối nay 20h" -> MEETING, not WEEKLY_REPORT).
        var isExplicitMeeting = AssistantMeetingDraftParser.InferImplicitDraftKind(trimmed) == "MEETING";
        if (isExplicitMeeting)
            return new("MEETING", null);

        // If query is a capability question without polite request cue, reject remaining natural intents
        if (CapabilityQuestionRegex.IsMatch(folded) && !PoliteRequestCueRegex.IsMatch(folded))
            return default;

        // 3. Weekly progress report (only when actor has STUDENT role so Lecturer/Staff never get 403)
        if (isStudent && WeeklyReportIntentRegex.IsMatch(folded))
            return new(null, "WEEKLY_REPORT");

        // 4. Project setup plan (only when inside a project context so academic-only queries never get 400)
        if (hasProject
            && !string.Equals(scope, "ACADEMIC", StringComparison.OrdinalIgnoreCase)
            && !MilestoneTemplateExclusionRegex.IsMatch(folded)
            && ProjectSetupIntentRegex.IsMatch(folded))
        {
            return new(null, "PROJECT_SETUP");
        }

        // 5. Rubric setup (only when actor has DEPARTMENT_STAFF role)
        if (isDepartmentStaff && RubricSetupIntentRegex.IsMatch(folded))
            return new(null, "RUBRIC_SETUP");

        // 6. Work plan (multi-task breakdown / plan — checked before single TASK)
        if (WorkPlanIntentRegex.IsMatch(folded))
            return new(null, "WORK_PLAN");

        // 7. Single task creation
        if (TaskIntentRegex.IsMatch(folded))
            return new("TASK", null);

        return default;
    }

    public static string StripLeadingSlashCommand(string? query)
    {
        var trimmed = query?.Trim() ?? string.Empty;
        return LeadingSlashCommandRegex.Replace(trimmed, string.Empty).Trim();
    }

    public static string DeriveLocalTaskTitle(string? query)
    {
        var cleaned = StripLeadingSlashCommand(query);
        if (string.IsNullOrWhiteSpace(cleaned))
            return "Nháp công việc";

        var stripped = Regex.Replace(
            cleaned,
            @"^(?:(?:bạn|trợ\s+lý)\s+)?(?:có\s+thể\s+)?(?:tạo|thêm|soạn|lập|giao|phân\s+công|mở|khởi\s+tạo|create|add|draft|assign|make)\s+(?:(?:giúp|giùm|cho|ngay|nhanh|một|1|cái|bản\s+nháp|nháp|mới|thêm|tôi|mình|em|nhóm|cả\s+nhóm|team|a|an|new)\s+){0,6}(?:task|công\s+việc|đầu\s+việc|nhiệm\s+vụ|tác\s+vụ)\s*[:\-]?\s*",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Trim();

        var candidate = stripped.Length >= 3 ? stripped : cleaned;
        var firstSentence = Regex.Split(candidate, @"[\r\n.!?]+")[0].Trim().TrimEnd(',', ';');
        if (firstSentence.Length < 3) return "Nháp công việc";
        if (firstSentence.Length > 120) firstSentence = firstSentence[..120].TrimEnd();
        return char.ToUpper(firstSentence[0]) + firstSentence[1..];
    }
}
