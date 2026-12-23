using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.V52;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.V52;

public sealed partial class V52CouncilProposalService
{
    private sealed record SolverLecturer(
        long UserId,
        string FullName,
        long DepartmentId,
        long? MajorId,
        string? MajorCode,
        HashSet<string> AllowedRoles,
        int? MaxCouncils);

    private sealed class MutableCouncilState
    {
        public long? ExistingProposalId { get; init; }
        public string CouncilCode { get; init; } = "";
        public string Name { get; set; } = "";
        public Room Room { get; set; } = null!;
        public DateTime StartUtc { get; set; }
        public DateTime EndUtc { get; set; }
        public bool IsLocked { get; init; }
        public List<ProposedCouncilMemberInput> Members { get; } = [];
        public List<ProposedCouncilProjectInput> Projects { get; } = [];
        public HashSet<long> MemberUserIds => Members.Select(m => m.LecturerUserId).ToHashSet();
        public HashSet<long> MemberDeptIds => Members.Select(m => m.DepartmentId).ToHashSet();
        public HashSet<long> MemberMajorIds => Members.Where(m => m.MajorId.HasValue).Select(m => m.MajorId!.Value).ToHashSet();
    }

    public async Task<CouncilAutoSchedulePreviewDto> PreviewAutoScheduleAsync(
        long planId,
        CouncilAutoSchedulePreviewRequest? request = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var (actorDeptId, actorOrgId) = await RequireDepartmentStaffScopeAsync(ct);
        var plan = await LoadPlanReadOnlyAsync(planId, ct);
        await EnsureSemesterInOrgAsync(plan.AcademicSemesterId, actorOrgId, ct);
        if (plan.LeadDepartmentId != actorDeptId)
            throw new ForbiddenException("Chỉ Khoa Chủ trì mới được chạy Tự động đề xuất cho kế hoạch này.", WorkflowErrorCodes.ScopeAccessDenied);

        var maxMs = Math.Clamp(request?.MaxSearchMilliseconds ?? 1800, 200, 10000);
        var includeEarly = (request?.IncludeEarlyDraft ?? false) && plan.AllowEarlyDraft;

        var existingProposals = await db.DefenseCouncilProposals.AsNoTracking()
            .Include(p => p.Members)
            .Include(p => p.Projects)
            .Where(p => p.PlanId == plan.Id)
            .OrderBy(p => p.CouncilCode)
            .ToListAsync(ct);

        var fingerprint = ComputePlanSourceFingerprint(plan, existingProposals);
        var candidates = await LoadCandidateContextsAsync(plan, ct);
        var existingProposalIds = existingProposals.Select(p => p.Id).ToHashSet();
        var orgCtx = await LoadOrgScheduleContextAsync(plan.AcademicSemesterId, existingProposalIds, ct);

        // Load eligible rooms (plan rooms if configured, otherwise all ACTIVE rooms)
        var planRoomIds = plan.PlanRooms.Select(r => r.RoomId).ToHashSet();
        var availableRooms = orgCtx.RoomsById.Values
            .Where(r => string.Equals(r.Status, "ACTIVE", StringComparison.OrdinalIgnoreCase)
                && (planRoomIds.Count == 0 || planRoomIds.Contains(r.Id)))
            .OrderBy(r => r.Capacity)
            .ThenBy(r => r.Code, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Load eligible lecturers from ACTIVE plan nominations (fallback: active lecturers of involved departments if no nominations yet)
        var solverLecturers = await LoadSolverLecturersAsync(plan, candidates, orgCtx.MajorCodeById, ct);

        var minutesPerProject = Math.Clamp(plan.MinutesPerProject, 15, 180);
        var bufferMinutes = Math.Clamp(plan.RoomSwitchBufferMinutes, 15, 120);
        var windows = ParseWorkingWindows(plan.WorkingWindowsJson);
        if (windows.Count == 0)
            windows = BuildDefaultWorkingWindows(Now);

        var slotStarts = GenerateCandidateSlotStarts(windows, minutesPerProject);

        // Preserve locked councils exactly as they are
        var states = new List<MutableCouncilState>();
        var lockedProjectIds = new HashSet<long>();
        var lecturerLoad = new Dictionary<long, int>();

        var existingMemberIds = existingProposals.SelectMany(p => p.Members).Select(m => m.LecturerUserId).Distinct().ToArray();
        var userNames = existingMemberIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Users.AsNoTracking()
                .Where(u => existingMemberIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        var candidateByProject = candidates.ToDictionary(c => c.ProjectId);

        foreach (var ep in existingProposals.Where(p => p.IsLocked && p.ScheduledStartAt.HasValue && p.ScheduledEndAt.HasValue))
        {
            Room? room = ep.RoomId.HasValue && orgCtx.RoomsById.TryGetValue(ep.RoomId.Value, out var rById)
                ? rById
                : (!string.IsNullOrWhiteSpace(ep.RoomCode) && orgCtx.RoomsByCode.TryGetValue(ep.RoomCode.Trim().ToUpperInvariant(), out var rByCode) ? rByCode : null);
            if (room is null) continue;

            var st = new MutableCouncilState
            {
                ExistingProposalId = ep.Id,
                CouncilCode = ep.CouncilCode,
                Name = ep.Name,
                Room = room,
                StartUtc = ep.ScheduledStartAt!.Value,
                EndUtc = ep.ScheduledEndAt!.Value,
                IsLocked = true
            };
            foreach (var m in ep.Members)
            {
                st.Members.Add(new ProposedCouncilMemberInput(
                    m.LecturerUserId,
                    userNames.GetValueOrDefault(m.LecturerUserId, $"GV #{m.LecturerUserId}"),
                    m.DepartmentId,
                    m.MajorId,
                    m.MajorId.HasValue ? orgCtx.MajorCodeById.GetValueOrDefault(m.MajorId.Value) : null,
                    m.RoleCode));
                lecturerLoad[m.LecturerUserId] = lecturerLoad.GetValueOrDefault(m.LecturerUserId) + 1;
            }
            var cursor = ep.ScheduledStartAt.Value;
            var ord = 1;
            foreach (var pr in ep.Projects.OrderBy(x => x.SlotOrder))
            {
                var pStart = pr.SlotStartAt ?? cursor;
                var pEnd = pr.SlotEndAt ?? pStart.AddMinutes(minutesPerProject);
                cursor = pEnd;
                candidateByProject.TryGetValue(pr.ProjectId, out var c);
                st.Projects.Add(new ProposedCouncilProjectInput(
                    pr.ProjectId, c?.ProjectCode ?? $"PRJ-{pr.ProjectId}", c?.ProjectTitle ?? $"Đồ án #{pr.ProjectId}",
                    ord++, pStart, pEnd));
                lockedProjectIds.Add(pr.ProjectId);
            }
            states.Add(st);
        }

        // Schedulable candidates not already in locked councils
        var toSchedule = candidates
            .Where(c => (c.Bucket == "MANDATORY" || (includeEarly && c.Bucket == "EARLY_DRAFT")) && !lockedProjectIds.Contains(c.ProjectId))
            .ToList();

        // MRV pre-scoring: count eligible non-COI lecturers per project so hardest projects go first
        var orderedToSchedule = toSchedule
            .OrderBy(c => solverLecturers.Count(l => !c.HistoricalSupervisorUserIds.Contains(l.UserId) && c.DepartmentIds.Contains(l.DepartmentId)))
            .ThenByDescending(c => c.DepartmentIds.Length)
            .ThenByDescending(c => c.MajorIds.Length)
            .ThenBy(c => c.ProjectCode, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var unscheduled = new List<UnscheduledProjectReasonDto>();
        var alternativesByProject = new Dictionary<long, IReadOnlyList<ProjectAlternativeOptionDto>>();
        var timedOut = false;
        var nextCouncilSeq = 1;
        var usedCodes = states.Select(s => s.CouncilCode).ToHashSet(StringComparer.OrdinalIgnoreCase);

        string NextCouncilCode()
        {
            while (true)
            {
                var code = $"HD{nextCouncilSeq:00}";
                nextCouncilSeq++;
                if (usedCodes.Add(code)) return code;
            }
        }

        foreach (var cand in orderedToSchedule)
        {
            if (sw.ElapsedMilliseconds >= maxMs)
            {
                timedOut = true;
                unscheduled.Add(new UnscheduledProjectReasonDto(
                    cand.ProjectId, cand.ProjectCode, cand.ProjectTitle,
                    $"Hết thời gian tìm kiếm ({maxMs} ms) trước khi xếp được nhóm này."));
                continue;
            }

            var targetMemberCount = plan.DefenseRound == "SECOND_DEFENSE" && cand.SecondDefense?.FirstCouncilMemberCount is >= 3 and <= 5
                ? cand.SecondDefense.FirstCouncilMemberCount.Value
                : 3;

            var options = new List<(bool IsExisting, MutableCouncilState? TargetState, Room Room, DateTime StartUtc, DateTime EndUtc, List<ProposedCouncilMemberInput> Members, double Score, string Explanation)>();

            // 1. Try attaching to existing unlocked councils first
            foreach (var existing in states.Where(s => !s.IsLocked))
            {
                if (plan.DefenseRound == "SECOND_DEFENSE" && existing.Members.Count != targetMemberCount) continue;
                if (!CanProjectFitCouncilPanel(cand, existing.Members)) continue;

                var slotStart = existing.Projects.Count > 0 ? existing.EndUtc.AddMinutes(bufferMinutes) : existing.EndUtc;
                var slotEnd = slotStart.AddMinutes(minutesPerProject);
                if (!IsInsideWorkingWindows(slotStart, slotEnd, windows)) continue;
                if (!IsProjectDateValidForRound(plan.DefenseRound, cand, slotStart)) continue;

                var maxTeam = Math.Max(cand.StudentUserIds.Length,
                    existing.Projects.Max(p => orgCtx.StudentsByProject.GetValueOrDefault(p.ProjectId, []).Length));
                if (existing.Room.Capacity < existing.Members.Count + maxTeam) continue;

                if (!IsRoomFreeForInterval(existing.Room, slotStart, slotEnd, existing, states, orgCtx)) continue;
                if (!AreStudentsFreeForInterval(cand.StudentUserIds, slotStart, slotEnd, states, orgCtx)) continue;
                if (!AreLecturersFreeForExtension(existing.Members, existing.Room, existing.StartUtc, slotEnd, existing, states, orgCtx, bufferMinutes)) continue;

                var avgLoad = existing.Members.Average(m => lecturerLoad.GetValueOrDefault(m.LecturerUserId));
                var score = 100.0 - avgLoad * 3.0 - existing.Projects.Count * 1.5;
                options.Add((true, existing, existing.Room, slotStart, slotEnd, existing.Members.ToList(), score,
                    $"Ghép nối tiếp vào {existing.CouncilCode} ({existing.Room.Code}, {FormatVn(slotStart)}–{FormatVn(slotEnd)} UTC+7, đệm {bufferMinutes}p), không trùng D17/lịch."));
            }

            // 2. Try creating a new council only until we have up to 3 total ranked options
            var newOptionsTarget = Math.Max(0, 3 - options.Count);
            var newOptionsFound = 0;
            foreach (var slotStart in slotStarts)
            {
                if (newOptionsFound >= newOptionsTarget || sw.ElapsedMilliseconds >= maxMs) break;
                var slotEnd = slotStart.AddMinutes(minutesPerProject);
                if (!IsProjectDateValidForRound(plan.DefenseRound, cand, slotStart)) continue;
                if (!AreStudentsFreeForInterval(cand.StudentUserIds, slotStart, slotEnd, states, orgCtx)) continue;

                foreach (var room in availableRooms)
                {
                    if (newOptionsFound >= newOptionsTarget) break;
                    if (room.Capacity < targetMemberCount + cand.StudentUserIds.Length) continue;
                    if (!IsRoomFreeForInterval(room, slotStart, slotEnd, null, states, orgCtx)) continue;

                    var panel = PickBestPanel(cand, targetMemberCount, room, slotStart, slotEnd, solverLecturers, states, orgCtx, lecturerLoad, bufferMinutes);
                    if (panel is null) continue;

                    var avgLoad = panel.Average(m => lecturerLoad.GetValueOrDefault(m.LecturerUserId));
                    var score = 85.0 - avgLoad * 4.0;
                    options.Add((false, null, room, slotStart, slotEnd, panel, score,
                        $"Tạo hội đồng mới tại {room.Code} ({FormatVn(slotStart)}–{FormatVn(slotEnd)} UTC+7), đủ cơ cấu 1 Chủ tịch, 1 Thư ký, phủ ngành {cand.ProjectMode}, loại GVHD cũ (D17)."));
                    newOptionsFound++;
                }
            }

            if (options.Count == 0)
            {
                var reason = DiagnoseUnscheduledReason(cand, availableRooms, solverLecturers, windows, plan.DefenseRound);
                unscheduled.Add(new UnscheduledProjectReasonDto(cand.ProjectId, cand.ProjectCode, cand.ProjectTitle, reason));
                alternativesByProject[cand.ProjectId] = [];
                continue;
            }

            var ranked = options.OrderByDescending(o => o.Score).ToList();
            var chosen = ranked[0];

            // Record top-3 alternatives for UI explanation
            alternativesByProject[cand.ProjectId] = ranked.Take(3)
                .Select((o, idx) => new ProjectAlternativeOptionDto(
                    o.IsExisting ? o.TargetState!.CouncilCode : $"NEW-{idx + 1}",
                    o.Room.Id, o.Room.Code, o.StartUtc, o.EndUtc, o.Members, o.Explanation, Math.Round(o.Score, 2)))
                .ToArray();

            if (chosen.IsExisting && chosen.TargetState is not null)
            {
                var target = chosen.TargetState;
                target.Projects.Add(new ProposedCouncilProjectInput(
                    cand.ProjectId, cand.ProjectCode, cand.ProjectTitle,
                    target.Projects.Count + 1, chosen.StartUtc, chosen.EndUtc));
                target.EndUtc = chosen.EndUtc;
            }
            else
            {
                var code = NextCouncilCode();
                var created = new MutableCouncilState
                {
                    ExistingProposalId = null,
                    CouncilCode = code,
                    Name = $"Hội đồng bảo vệ {code}",
                    Room = chosen.Room,
                    StartUtc = chosen.StartUtc,
                    EndUtc = chosen.EndUtc,
                    IsLocked = false
                };
                created.Members.AddRange(chosen.Members);
                created.Projects.Add(new ProposedCouncilProjectInput(
                    cand.ProjectId, cand.ProjectCode, cand.ProjectTitle,
                    1, chosen.StartUtc, chosen.EndUtc));
                foreach (var m in chosen.Members)
                    lecturerLoad[m.LecturerUserId] = lecturerLoad.GetValueOrDefault(m.LecturerUserId) + 1;
                states.Add(created);
            }
        }

        // Convert to ProposedCouncilDto & compute Diff
        var proposedDtos = states
            .OrderBy(s => s.StartUtc)
            .ThenBy(s => s.CouncilCode, StringComparer.OrdinalIgnoreCase)
            .Select(s => new ProposedCouncilDto(
                s.ExistingProposalId,
                s.CouncilCode,
                s.Name,
                s.Room.Id,
                s.Room.Code,
                s.StartUtc,
                s.EndUtc,
                s.IsLocked,
                s.Members,
                s.Projects))
            .ToArray();

        var diff = proposedDtos.Select(p =>
        {
            if (p.IsLocked)
                return new AutoScheduleDiffItemDto("LOCKED_PRESERVED", p.CouncilCode, $"Giữ nguyên hội đồng cố định {p.CouncilCode} ({p.Projects.Count} nhóm).");
            if (p.ExistingProposalId.HasValue)
                return new AutoScheduleDiffItemDto("UPDATED", p.CouncilCode, $"Cập nhật {p.CouncilCode}: {p.Projects.Count} nhóm tại {p.RoomCode} ({FormatVn(p.ScheduledStartAt)}–{FormatVn(p.ScheduledEndAt)} UTC+7).");
            return new AutoScheduleDiffItemDto("CREATED", p.CouncilCode, $"Tạo mới {p.CouncilCode}: {p.Projects.Count} nhóm tại {p.RoomCode} ({FormatVn(p.ScheduledStartAt)}–{FormatVn(p.ScheduledEndAt)} UTC+7).");
        }).ToArray();

        // Run H1-H9 validation over simulated proposed councils to guarantee 0 hidden conflicts
        var simulatedEntities = proposedDtos.Select((p, idx) =>
        {
            var e = new DefenseCouncilProposal
            {
                Id = p.ExistingProposalId ?? -(idx + 1),
                PlanId = plan.Id,
                AcademicSemesterId = plan.AcademicSemesterId,
                LeadDepartmentId = plan.LeadDepartmentId,
                CouncilCode = p.CouncilCode,
                Name = p.Name,
                DefenseRound = plan.DefenseRound,
                ScheduledStartAt = p.ScheduledStartAt,
                ScheduledEndAt = p.ScheduledEndAt,
                RoomId = p.RoomId,
                RoomCode = p.RoomCode,
                IsLocked = p.IsLocked
            };
            foreach (var m in p.Members)
                e.Members.Add(new DefenseCouncilProposalMember { LecturerUserId = m.LecturerUserId, DepartmentId = m.DepartmentId, MajorId = m.MajorId, RoleCode = m.RoleCode });
            foreach (var pr in p.Projects)
                e.Projects.Add(new DefenseCouncilProposalProject { ProjectId = pr.ProjectId, SlotOrder = pr.SlotOrder, SlotStartAt = pr.SlotStartAt, SlotEndAt = pr.SlotEndAt });
            return e;
        }).ToList();

        var validation = await EvaluatePlanValidationAsync(plan, simulatedEntities, candidates, isExportCheck: false, ct);
        sw.Stop();

        var totalCandidates = toSchedule.Count + lockedProjectIds.Count;
        var scheduledCount = proposedDtos.Sum(p => p.Projects.Count);

        return new CouncilAutoSchedulePreviewDto(
            Guid.NewGuid().ToString("N"),
            plan.Id,
            fingerprint,
            Now.AddMinutes(15),
            timedOut,
            sw.ElapsedMilliseconds,
            totalCandidates,
            scheduledCount,
            proposedDtos,
            diff,
            unscheduled,
            alternativesByProject,
            validation.Conflicts);
    }

    internal static string ComputePlanSourceFingerprint(DefenseCouncilPlan plan, IReadOnlyList<DefenseCouncilProposal> proposals)
    {
        var parts = new List<string>
        {
            $"plan:{plan.Id}:v{plan.VersionNumber}:src{plan.SourceDataVersion}:{plan.ConcurrencyToken:N}"
        };
        foreach (var p in proposals.OrderBy(x => x.Id))
            parts.Add($"p:{p.Id}:{p.ConcurrencyToken:N}:{p.IsLocked}");
        return ComputeSha256Hex(string.Join('|', parts));
    }

    private async Task<List<SolverLecturer>> LoadSolverLecturersAsync(
        DefenseCouncilPlan plan,
        IReadOnlyList<CandidateContext> candidates,
        Dictionary<long, string> majorCodeById,
        CancellationToken ct)
    {
        var activeNoms = plan.Nominations.Where(n => n.Status == "ACTIVE").ToList();
        if (activeNoms.Count > 0)
        {
            var ids = activeNoms.Select(n => n.LecturerUserId).Distinct().ToArray();
            var names = await db.Users.AsNoTracking()
                .Where(u => ids.Contains(u.Id) && u.Status == "ACTIVE")
                .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

            return activeNoms
                .Where(n => names.ContainsKey(n.LecturerUserId))
                .Select(n => new SolverLecturer(
                    n.LecturerUserId,
                    names[n.LecturerUserId],
                    n.DepartmentId,
                    n.MajorId,
                    n.MajorId.HasValue ? majorCodeById.GetValueOrDefault(n.MajorId.Value) : null,
                    n.AllowedRolesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(r => r.ToUpperInvariant()).ToHashSet(),
                    n.MaxCouncils))
                .ToList();
        }

        // Fallback if Khoa hasn't explicitly nominated lecturers yet: use ACTIVE lecturers of involved departments
        var involvedDepts = candidates.SelectMany(c => c.DepartmentIds).Append(plan.LeadDepartmentId).Distinct().ToArray();
        var fallbackUsers = await db.Users.AsNoTracking()
            .Where(u => u.Status == "ACTIVE"
                && u.DepartmentId != null
                && involvedDepts.Contains(u.DepartmentId.Value)
                && u.UserRoleUsers.Any(r => r.Role.Code == AppRoles.Lecturer))
            .Select(u => new { u.Id, u.FullName, u.DepartmentId, u.MajorId })
            .ToListAsync(ct);

        return fallbackUsers.Select(u => new SolverLecturer(
            u.Id,
            u.FullName,
            u.DepartmentId!.Value,
            u.MajorId,
            u.MajorId.HasValue ? majorCodeById.GetValueOrDefault(u.MajorId.Value) : null,
            new HashSet<string>(["CHAIR", "SECRETARY", "MEMBER"]),
            null)).ToList();
    }

    private static List<WorkingWindowDto> BuildDefaultWorkingWindows(DateTime nowUtc)
    {
        var list = new List<WorkingWindowDto>();
        var vnDate = DateOnly.FromDateTime(nowUtc.AddHours(7)).AddDays(1);
        var added = 0;
        while (added < 5)
        {
            if (vnDate.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                list.Add(new WorkingWindowDto(vnDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "08:00", "17:30", "12:00", "13:30"));
                added++;
            }
            vnDate = vnDate.AddDays(1);
        }
        return list;
    }

    private static List<DateTime> GenerateCandidateSlotStarts(IReadOnlyList<WorkingWindowDto> windows, int minutesPerProject)
    {
        var slots = new List<DateTime>();
        foreach (var w in windows.OrderBy(x => x.Date).ThenBy(x => x.StartTime))
        {
            if (!DateOnly.TryParse(w.Date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) continue;
            if (!TimeOnly.TryParse(w.StartTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var ws)) continue;
            if (!TimeOnly.TryParse(w.EndTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var we)) continue;

            var cursorVn = d.ToDateTime(ws);
            var endVn = d.ToDateTime(we);
            var stepMinutes = Math.Max(15, Math.Min(minutesPerProject, 45));
            while (cursorVn.AddMinutes(minutesPerProject) <= endVn)
            {
                var startUtc = DateTime.SpecifyKind(cursorVn.AddHours(-7), DateTimeKind.Utc);
                var endUtc = startUtc.AddMinutes(minutesPerProject);
                if (IsInsideWorkingWindows(startUtc, endUtc, windows))
                    slots.Add(startUtc);
                cursorVn = cursorVn.AddMinutes(stepMinutes);
            }
        }
        return slots;
    }

    private static bool CanProjectFitCouncilPanel(CandidateContext cand, IReadOnlyList<ProposedCouncilMemberInput> members)
    {
        if (members.Any(m => cand.HistoricalSupervisorUserIds.Contains(m.LecturerUserId)))
            return false;
        var depts = members.Select(m => m.DepartmentId).ToHashSet();
        if (cand.DepartmentIds.Any(d => !depts.Contains(d)))
            return false;
        if (cand.ProjectMode == "IT_MKT")
        {
            var majors = members.Where(m => m.MajorId.HasValue).Select(m => m.MajorId!.Value).ToHashSet();
            if (majors.Count > 0 && cand.MajorIds.Any(mid => !majors.Contains(mid)))
                return false;
        }
        return true;
    }

    private static bool IsProjectDateValidForRound(string round, CandidateContext cand, DateTime slotStartUtc)
    {
        if (round != "SECOND_DEFENSE") return true;
        var reg = cand.SecondDefense;
        if (reg?.FirstDefenseActualDate is null) return false;
        var vnDate = DateOnly.FromDateTime(slotStartUtc.AddHours(7));
        var oneMonth = reg.FirstDefenseActualDate.Value.AddMonths(1);
        var deadline = reg.SchoolDeadlineDate.HasValue && reg.SchoolDeadlineDate.Value < oneMonth ? reg.SchoolDeadlineDate.Value : oneMonth;
        return vnDate > reg.FirstDefenseActualDate.Value && vnDate <= deadline;
    }

    private static bool IsRoomFreeForInterval(
        Room room,
        DateTime startUtc,
        DateTime endUtc,
        MutableCouncilState? ignoreState,
        IReadOnlyList<MutableCouncilState> states,
        OrgScheduleContext orgCtx)
    {
        var rk = $"ID:{room.Id}";
        if (orgCtx.ExternalRoomIntervals.TryGetValue(rk, out var ext) && ext.Any(x => x.Start < endUtc && x.End > startUtc))
            return false;
        return !states.Any(s => s != ignoreState && s.Room.Id == room.Id && s.StartUtc < endUtc && s.EndUtc > startUtc);
    }

    private static bool AreStudentsFreeForInterval(
        long[] studentIds,
        DateTime startUtc,
        DateTime endUtc,
        IReadOnlyList<MutableCouncilState> states,
        OrgScheduleContext orgCtx)
    {
        foreach (var sid in studentIds)
        {
            if (orgCtx.ExternalStudentIntervals.TryGetValue(sid, out var ext) && ext.Any(x => x.Start < endUtc && x.End > startUtc))
                return false;
            foreach (var s in states)
            {
                foreach (var pr in s.Projects)
                {
                    if (pr.SlotStartAt < endUtc && pr.SlotEndAt > startUtc
                        && orgCtx.StudentsByProject.GetValueOrDefault(pr.ProjectId, []).Contains(sid))
                        return false;
                }
            }
        }
        return true;
    }

    private static bool IsLecturerFreeForInterval(
        long lecturerUserId,
        Room room,
        DateTime startUtc,
        DateTime endUtc,
        MutableCouncilState? ignoreState,
        IReadOnlyList<MutableCouncilState> states,
        OrgScheduleContext orgCtx,
        int bufferMinutes)
    {
        var rk = $"ID:{room.Id}";
        if (orgCtx.BusyBlocksByLecturer.TryGetValue(lecturerUserId, out var blocks)
            && blocks.Any(b => b.StartAt < endUtc && b.EndAt > startUtc))
            return false;

        if (orgCtx.ExternalLecturerIntervals.TryGetValue(lecturerUserId, out var ext))
        {
            foreach (var e in ext)
            {
                if (e.Start < endUtc && e.End > startUtc) return false;
                if (!string.Equals(e.RoomKey, rk, StringComparison.OrdinalIgnoreCase))
                {
                    var gap = startUtc >= e.End ? (startUtc - e.End).TotalMinutes : (e.Start - endUtc).TotalMinutes;
                    if (gap < bufferMinutes) return false;
                }
            }
        }

        foreach (var s in states)
        {
            if (s == ignoreState) continue;
            if (!s.Members.Any(m => m.LecturerUserId == lecturerUserId)) continue;
            if (s.StartUtc < endUtc && s.EndUtc > startUtc) return false;
            if (s.Room.Id != room.Id)
            {
                var gap = startUtc >= s.EndUtc ? (startUtc - s.EndUtc).TotalMinutes : (s.StartUtc - endUtc).TotalMinutes;
                if (gap < bufferMinutes) return false;
            }
        }

        return true;
    }

    private static bool AreLecturersFreeForExtension(
        IReadOnlyList<ProposedCouncilMemberInput> members,
        Room room,
        DateTime newStartUtc,
        DateTime newEndUtc,
        MutableCouncilState targetState,
        IReadOnlyList<MutableCouncilState> states,
        OrgScheduleContext orgCtx,
        int bufferMinutes) =>
        members.All(m => IsLecturerFreeForInterval(m.LecturerUserId, room, newStartUtc, newEndUtc, targetState, states, orgCtx, bufferMinutes));

    private static List<ProposedCouncilMemberInput>? PickBestPanel(
        CandidateContext cand,
        int targetCount,
        Room room,
        DateTime startUtc,
        DateTime endUtc,
        List<SolverLecturer> allLecturers,
        List<MutableCouncilState> states,
        OrgScheduleContext orgCtx,
        Dictionary<long, int> lecturerLoad,
        int bufferMinutes)
    {
        var free = allLecturers
            .Where(l => !cand.HistoricalSupervisorUserIds.Contains(l.UserId)
                && (!l.MaxCouncils.HasValue || lecturerLoad.GetValueOrDefault(l.UserId) < l.MaxCouncils.Value)
                && IsLecturerFreeForInterval(l.UserId, room, startUtc, endUtc, null, states, orgCtx, bufferMinutes))
            .OrderBy(l => lecturerLoad.GetValueOrDefault(l.UserId))
            .ThenByDescending(l => cand.MajorIds.Contains(l.MajorId ?? -1))
            .ThenBy(l => l.UserId)
            .ToList();

        if (free.Count < targetCount) return null;

        var selected = new List<SolverLecturer>(targetCount);
        var usedIds = new HashSet<long>();

        // 1. Ensure at least one representative per required department (and major for IT_MKT)
        foreach (var deptId in cand.DepartmentIds)
        {
            var rep = free.FirstOrDefault(l => !usedIds.Contains(l.UserId) && l.DepartmentId == deptId && (cand.MajorIds.Length == 0 || (l.MajorId.HasValue && cand.MajorIds.Contains(l.MajorId.Value))))
                ?? free.FirstOrDefault(l => !usedIds.Contains(l.UserId) && l.DepartmentId == deptId);
            if (rep is null) return null;
            selected.Add(rep);
            usedIds.Add(rep.UserId);
        }

        // 2. Fill remaining slots up to targetCount
        foreach (var l in free)
        {
            if (selected.Count >= targetCount) break;
            if (usedIds.Add(l.UserId)) selected.Add(l);
        }

        if (selected.Count < targetCount) return null;

        // 3. Assign exact 1 CHAIR, 1 SECRETARY, remaining MEMBER respecting AllowedRoles
        var chair = selected.FirstOrDefault(l => l.AllowedRoles.Contains("CHAIR"));
        if (chair is null)
        {
            // Try swapping a non-required member with a free CHAIR-eligible lecturer
            var freeChair = free.FirstOrDefault(l => !usedIds.Contains(l.UserId) && l.AllowedRoles.Contains("CHAIR"));
            if (freeChair is null) return null;
            var replaceableIdx = selected.FindLastIndex(l => selected.Count(x => x.DepartmentId == l.DepartmentId) > 1 || !cand.DepartmentIds.Contains(l.DepartmentId));
            if (replaceableIdx < 0) return null;
            selected[replaceableIdx] = freeChair;
            chair = freeChair;
        }

        var secretary = selected.FirstOrDefault(l => l.UserId != chair.UserId && l.AllowedRoles.Contains("SECRETARY"));
        if (secretary is null)
        {
            var freeSec = free.FirstOrDefault(l => !selected.Any(s => s.UserId == l.UserId) && l.AllowedRoles.Contains("SECRETARY"));
            if (freeSec is null) return null;
            var replaceableIdx = selected.FindLastIndex(l => l.UserId != chair.UserId && (selected.Count(x => x.DepartmentId == l.DepartmentId) > 1 || !cand.DepartmentIds.Contains(l.DepartmentId)));
            if (replaceableIdx < 0) return null;
            selected[replaceableIdx] = freeSec;
            secretary = freeSec;
        }

        return selected.Select(l => new ProposedCouncilMemberInput(
            l.UserId,
            l.FullName,
            l.DepartmentId,
            l.MajorId,
            l.MajorCode,
            l.UserId == chair.UserId ? "CHAIR" : (l.UserId == secretary.UserId ? "SECRETARY" : "MEMBER"))).ToList();
    }

    private static string DiagnoseUnscheduledReason(
        CandidateContext cand,
        List<Room> rooms,
        List<SolverLecturer> lecturers,
        IReadOnlyList<WorkingWindowDto> windows,
        string round)
    {
        if (rooms.Count == 0)
            return "Không có phòng ACTIVE nào trong kế hoạch.";
        if (windows.Count == 0)
            return "Chưa cấu hình khung giờ làm việc cho kế hoạch.";
        var eligibleLects = lecturers.Where(l => !cand.HistoricalSupervisorUserIds.Contains(l.UserId)).ToList();
        if (eligibleLects.Count < 3)
            return $"Không đủ tối thiểu 3 giảng viên không vi phạm D17 (hiện chỉ có {eligibleLects.Count} GV khả dụng).";
        foreach (var d in cand.DepartmentIds)
        {
            if (!eligibleLects.Any(l => l.DepartmentId == d))
                return $"Thiếu giảng viên đại diện Khoa #{d} (không vi phạm D17) cho đồ án {cand.ProjectMode}.";
        }
        if (round == "SECOND_DEFENSE" && cand.SecondDefense?.FirstDefenseActualDate is null)
            return "Thiếu mốc bảo vệ thực tế lần đầu hoặc căn cứ đợt 2.";
        return "Không tìm thấy khung giờ/phòng và tổ hợp giảng viên (Chủ tịch, Thư ký, Ủy viên) rảnh đồng thời thỏa H1–H9.";
    }
}
