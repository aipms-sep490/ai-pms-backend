using System.Threading.Tasks;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Models;
using AIPMS.Application.Features.AcademicTracking;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed partial class AcademicTrackingService
{
    private async Task<CommitteeDto[]> CommitteeDtosAsync(IReadOnlyList<DefenseCommittee> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return [];
        var userIds = rows.SelectMany(r => r.Members).Select(m => m.UserId).Distinct().ToArray();
        var majorIds = rows.SelectMany(r => r.Members).Select(m => m.MajorId).Distinct().ToArray();
        var userNames = userIds.Length == 0 ? new Dictionary<long, string>()
            : await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        var majorNames = majorIds.Length == 0 ? new Dictionary<long, string>()
            : await db.Majors.AsNoTracking().Where(m => majorIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.Name, ct);
        return rows.Select(row => new CommitteeDto(row.Id, row.ProjectId, row.Name,
            row.Members.OrderBy(m => m.MajorId).ThenBy(m => m.UserId).Select(m => new CommitteeMemberInput(
                m.UserId, m.MajorId, m.Role,
                userNames.TryGetValue(m.UserId, out var fn) ? fn : null,
                majorNames.TryGetValue(m.MajorId, out var mn) ? mn : null)).ToArray(),
            GrantsEvaluatorAuthority: row.Status == "CONFIRMED", ConcurrencyToken: row.ConcurrencyToken.ToString("N"),
            Status: row.Status, Version: row.Version)).ToArray();
    }
    private async Task<CommitteeDto> CommitteeDtoAsync(DefenseCommittee row, CancellationToken ct) =>
        (await CommitteeDtosAsync([row], ct))[0];
    private async Task<DefenseSessionDto[]> DefenseDtosAsync(IReadOnlyList<DefenseSession> rows, Access? access, CancellationToken ct)
    {
        if (rows.Count == 0) return [];
        var projectIds = rows.Select(r => r.ProjectId).Distinct().ToArray();
        var committeeIds = rows.Select(r => r.CommitteeId).Distinct().ToArray();
        var projects = await db.Projects.AsNoTracking().Where(p => projectIds.Contains(p.Id))
            .Select(p => new { p.Id, p.Code, p.Title }).ToDictionaryAsync(p => p.Id, ct);
        var committees = await db.Set<DefenseCommittee>().AsNoTracking().Where(c => committeeIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Name }).ToDictionaryAsync(c => c.Id, c => c.Name, ct);
        return rows.Select(row =>
        {
            projects.TryGetValue(row.ProjectId, out var proj);
            committees.TryGetValue(row.CommitteeId, out var committeeName);
            return new DefenseSessionDto(row.Id, row.ProjectId, row.CommitteeId,
                Utc(row.StartAt), Utc(row.EndAt), row.Room, row.Status, row.ConcurrencyToken.ToString("N"), row.CancellationReason,
                access is { Lead: true, Writable: true } && row.Status == "SCHEDULED" && row.StartAt > Now,
                proj?.Code, proj?.Title, committeeName);
        }).ToArray();
    }
    private async Task<DefenseSessionDto> DefenseDtoAsync(DefenseSession row, Access? access, CancellationToken ct) =>
        (await DefenseDtosAsync([row], access, ct))[0];
    private async Task Qualified(Access access, IReadOnlyList<CommitteeMemberInput> members, CancellationToken ct)
    {
        var majors = access.Registration.Scope.Requirements.Select(r => r.MajorId).ToArray();
        if (members.Count is < 1 or > 20 || members.Any(m => m is null || m.UserId <= 0 || !majors.Contains(m.MajorId))
            || members.Select(m => (m.UserId, m.MajorId)).Distinct().Count() != members.Count
            || members.Any(m => m.Role is not ("MEMBER" or "CHAIR" or "SECRETARY"))
            || members.Count(m => m.Role == "CHAIR") > 1 || members.Count(m => m.Role == "SECRETARY") > 1
            || members.Any(m => m.Role == "CHAIR" && members.Any(s => s.Role == "SECRETARY" && s.UserId == m.UserId)))
            throw Invalid("Committee must contain 1..20 unique scoped members and at most one chair and secretary.");
        if (majors.Except(members.Select(m => m.MajorId)).Any()) throw new ConflictException("DEFENSE_MAJOR_COVERAGE_REQUIRED", "DEFENSE_MAJOR_COVERAGE_REQUIRED");
        var users = members.Select(m => m.UserId).Distinct().ToArray();
        var conflictingSupervisors = await AcademicAssignmentGuard.GetConflictingSupervisorOrMentorUserIdsAsync(db, access.Project.Id, users, ct);
        if (conflictingSupervisors.Count > 0)
            throw new ConflictException("A current or former primary supervisor or discipline mentor cannot evaluate their own project defense (D17).",
                WorkflowErrorCodes.EvaluatorRoleConflict);
        var profiles = await db.SupervisorProfiles.AsNoTracking().Where(p => users.Contains(p.UserId) && p.IsAvailable && p.User.Status == "ACTIVE"
            && p.User.Department != null && p.User.Department.IsActive && p.User.Department.Organization.IsActive
            && p.User.UserRoleUsers.Any(r => r.Role.Code == "LECTURER"))
            .Select(p => new { p.UserId, p.User.DepartmentId, Expertise = p.SupervisorExpertises.Select(e => e.ExpertiseName).ToArray() }).ToArrayAsync(ct);
        var definitions = await db.Majors.Where(m => majors.Contains(m.Id) && m.IsActive).Select(m => new { m.Id, m.Code, m.Name }).ToArrayAsync(ct);
        foreach (var member in members)
        {
            var profile = profiles.SingleOrDefault(p => p.UserId == member.UserId);
            var major = definitions.SingleOrDefault(m => m.Id == member.MajorId);
            if (profile is null || major is null || profile.DepartmentId != access.Registration.MajorDepartmentIds![member.MajorId]
                || !profile.Expertise.Any(e => string.Equals(e.Trim(), major.Code, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(e.Trim(), major.Name, StringComparison.OrdinalIgnoreCase)))
                throw new ConflictException("A current lecturer with exact major expertise and the frozen responsible department is required.", "DEFENSE_MEMBER_NOT_QUALIFIED");
        }
    }
    private async Task ScheduleLock(CancellationToken ct)
    {
        // A transaction-owned mutex closes cross-project room/lecturer booking races.
        var result = await db.Database.SqlQueryRaw<int>("DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=N'AI_PMS_DEFENSE_SCHEDULE', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=10000; SELECT @r AS Value;").ToListAsync(ct);
        if (result.Single() < 0) throw new ConflictException("Defense schedule is busy; reload and retry.", "DEFENSE_SCHEDULE_BUSY");
    }
    public async Task<PagedResult<DefenseCommitteeCandidateDto>> CommitteeCandidates(long projectId, int page, int pageSize, CancellationToken ct)
    {
        Page(page, pageSize);
        var access = await Scope(projectId, ct);
        if (!access.Lead) throw new ForbiddenException("Only the frozen lead department can arrange the defense committee.");
        var departments = access.Registration.MajorDepartmentIds!;
        var majorIds = access.Registration.Scope.Requirements.Select(r => r.MajorId).Distinct().ToArray();
        var majors = await db.Majors.AsNoTracking().Where(m => majorIds.Contains(m.Id) && m.IsActive)
            .Select(m => new { m.Id, m.Code, m.Name }).ToArrayAsync(ct);
        var departmentIds = departments.Values.Distinct().ToArray();
        var profiles = await db.SupervisorProfiles.AsNoTracking()
            .Where(p => p.User.DepartmentId.HasValue && departmentIds.Contains(p.User.DepartmentId.Value)
                && p.User.Status == "ACTIVE" && p.User.Department != null && p.User.Department.IsActive
                && p.User.Department.Organization.IsActive
                && p.User.UserRoleUsers.Any(r => r.Role.Code == "LECTURER"))
            .Select(p => new { p.UserId, p.User.FullName, p.User.DepartmentId, p.IsAvailable,
                Expertise = p.SupervisorExpertises.Select(e => e.ExpertiseName).ToArray() }).ToArrayAsync(ct);
        var supervisors = await AcademicAssignmentGuard.GetConflictingSupervisorOrMentorUserIdsAsync(db, projectId, null, ct);
        var rows = (from major in majors
                    from profile in profiles
                    where profile.DepartmentId == departments[major.Id]
                        && profile.Expertise.Any(e => string.Equals(e.Trim(), major.Code, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(e.Trim(), major.Name, StringComparison.OrdinalIgnoreCase))
                    let reason = supervisors.Contains(profile.UserId) ? "SUPERVISOR_CONFLICT"
                        : !profile.IsAvailable ? "PROFILE_UNAVAILABLE" : null
                    select new DefenseCommitteeCandidateDto(profile.UserId, profile.FullName, major.Id, major.Name,
                        reason is null, reason))
            .OrderBy(x => x.MajorName).ThenBy(x => x.FullName).ThenBy(x => x.UserId).ToArray();
        return new PagedResult<DefenseCommitteeCandidateDto>(rows.Skip((page - 1) * pageSize).Take(pageSize).ToArray(),
            page, pageSize, rows.LongLength);
    }
    public Task<CommitteeDto> CreateCommittee(long projectId, CreateCommitteeRequest input, CancellationToken ct) => transactions.InTransactionAsync(async () =>
    {
        await transactions.LockProjectAsync(projectId, ct); var access = await Scope(projectId, ct);
        if (!access.Lead) throw new ForbiddenException("The frozen lead department manages defense committees.");
        Write(access, null);
        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 200 || input.Members is null) throw Invalid("A name and scoped committee members are required.");
        await Qualified(access, input.Members, ct);
        var version = (await db.Set<DefenseCommittee>().Where(c => c.ProjectId == projectId).MaxAsync(c => (int?)c.Version, ct) ?? 0) + 1;
        var row = new DefenseCommittee { ProjectId = projectId, Name = input.Name.Trim(), Version = version, CreatedBy = Actor, CreatedAt = Now,
            Members = input.Members.Select(m => new DefenseCommitteeMember { UserId = m.UserId, MajorId = m.MajorId, Role = m.Role }).ToArray() };
        db.Add(row); await db.SaveChangesAsync(ct); await Audit("DEFENSE_COMMITTEE_CREATED", "DEFENSE_COMMITTEE", row.Id, new { projectId, members = input.Members }, ct);
        return await CommitteeDtoAsync(row, ct);
    }, ct);
    public Task<PagedResult<CommitteeDto>> Committees(long projectId, int page, int pageSize, CancellationToken ct) => transactions.InTransactionAsync(async () =>
    {
        Page(page, pageSize); var access = await Scope(projectId, ct);
        var isParticipatingStaff = access.Actor.IsStaff && access.Project.DepartmentIds.Contains(access.Actor.DepartmentId ?? 0);
        if (!access.Lead && !access.Primary && !isParticipatingStaff) throw new ForbiddenException();
        var query = db.Set<DefenseCommittee>().AsNoTracking().Where(c => c.ProjectId == projectId);
        var count = await query.LongCountAsync(ct);
        var rows = await query.Include(c => c.Members).OrderBy(c => c.Id).Skip((page - 1) * pageSize).Take(pageSize).ToArrayAsync(ct);
        return new PagedResult<CommitteeDto>(await CommitteeDtosAsync(rows, ct), page, pageSize, count);
    }, ct);
    public Task<CommitteeDto> AssignCommitteeRoles(long id, SaveCommitteeRolesRequest input, CancellationToken ct) => transactions.InTransactionAsync(async () =>
    {
        var projectId = await db.Set<DefenseCommittee>().Where(c => c.Id == id).Select(c => (long?)c.ProjectId).SingleOrDefaultAsync(ct)
            ?? throw new NotFoundException("DefenseCommittee", id);
        await transactions.LockProjectAsync(projectId, ct);
        var access = await Scope(projectId, ct);
        if (!access.Lead) throw new ForbiddenException();
        Write(access, null);
        var row = await db.Set<DefenseCommittee>().Include(c => c.Members).SingleAsync(c => c.Id == id, ct);
        CheckToken(row.ConcurrencyToken, input.ConcurrencyToken);
        if (row.Status != "DRAFT") throw new ConflictException("Only a draft committee can change roles.", "DEFENSE_COMMITTEE_CONFIRMED");
        if (input.Members is null || input.Members.Count != row.Members.Count
            || input.Members.Select(m => (m.UserId, m.MajorId)).Distinct().Count() != input.Members.Count
            || input.Members.Any(m => m.Role is not ("MEMBER" or "CHAIR" or "SECRETARY")
                || !row.Members.Any(x => x.UserId == m.UserId && x.MajorId == m.MajorId))
            || input.Members.Count(m => m.Role == "CHAIR") > 1 || input.Members.Count(m => m.Role == "SECRETARY") > 1
            || input.Members.Any(m => m.Role == "CHAIR" && input.Members.Any(s => s.Role == "SECRETARY" && s.UserId == m.UserId)))
            throw Invalid("Roles must match the existing committee with at most one chair and one secretary.");
        foreach (var member in row.Members)
            member.Role = input.Members.Single(m => m.UserId == member.UserId && m.MajorId == member.MajorId).Role;
        row.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        await Audit("DEFENSE_COMMITTEE_ROLES_UPDATED", "DEFENSE_COMMITTEE", id,
            new { projectId, members = input.Members }, ct);
        return await CommitteeDtoAsync(row, ct);
    }, ct);
    public Task<CommitteeDto> ConfirmCommittee(long id, ConfirmCommitteeRequest input, CancellationToken ct) => transactions.InTransactionAsync(async () =>
    {
        var projectId = await db.Set<DefenseCommittee>().Where(c => c.Id == id).Select(c => (long?)c.ProjectId).SingleOrDefaultAsync(ct)
            ?? throw new NotFoundException("DefenseCommittee", id);
        await transactions.LockProjectAsync(projectId, ct);
        var access = await Scope(projectId, ct);
        if (!access.Lead) throw new ForbiddenException();
        Write(access, null);
        var row = await db.Set<DefenseCommittee>().Include(c => c.Members).SingleAsync(c => c.Id == id, ct);
        CheckToken(row.ConcurrencyToken, input.ConcurrencyToken);
        if (row.Status != "DRAFT") throw new ConflictException("Only a draft committee can be confirmed.", "DEFENSE_COMMITTEE_NOT_DRAFT");
        if (!await db.Set<FinalSubmission>().AnyAsync(s => s.ProjectId == projectId, ct))
            throw new ConflictException("Lock the final package before confirming a defense committee.", "FINAL_PACKAGE_REQUIRED");
        await Qualified(access, row.Members.Select(m => new CommitteeMemberInput(m.UserId, m.MajorId, m.Role)).ToArray(), ct);
        var current = await db.Set<DefenseCommittee>().SingleOrDefaultAsync(c => c.ProjectId == projectId && c.Status == "CONFIRMED", ct);
        if (current is not null)
        {
            if (await db.Set<EvaluationAssignment>().AnyAsync(a => a.ProjectId == projectId && a.Stage == "COLD" && a.Status == "ACTIVE", ct)
                || await db.Set<DefenseSession>().AnyAsync(s => s.ProjectId == projectId && s.Status == "SCHEDULED", ct))
                throw new ConflictException("Resolve active COLD assignments and defense sessions before replacing this committee.", "DEFENSE_COMMITTEE_IN_USE");
            current.Status = "SUPERSEDED";
            current.ConcurrencyToken = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
        }
        row.Status = "CONFIRMED";
        row.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        await Audit("DEFENSE_COMMITTEE_CONFIRMED", "DEFENSE_COMMITTEE", id, new { projectId, row.Version, members = row.Members.Select(m => new { m.UserId, m.MajorId }) }, ct);
        return await CommitteeDtoAsync(row, ct);
    }, ct);
    public Task<DefenseSessionDto> ScheduleDefense(long projectId, ScheduleDefenseRequest input, CancellationToken ct) => transactions.InTransactionAsync(async () =>
    {
        await ScheduleLock(ct); await transactions.LockProjectAsync(projectId, ct); var access = await Scope(projectId, ct);
        if (!access.Lead) throw new ForbiddenException(); Write(access, null);
        if (input.StartAt <= clock.GetUtcNow() || input.EndAt <= input.StartAt || input.EndAt - input.StartAt > TimeSpan.FromHours(8)
            || input.StartAt.Ticks % TimeSpan.TicksPerSecond != 0 || input.EndAt.Ticks % TimeSpan.TicksPerSecond != 0
            || input.StartAt.Year > 2200 || string.IsNullOrWhiteSpace(input.Room) || input.Room.Trim().Length > 50) throw Invalid("A future 1-second to 8-hour session at whole-second precision and explicit room code are required.");
        var committee = await db.Set<DefenseCommittee>().Include(c => c.Members).SingleOrDefaultAsync(c => c.Id == input.CommitteeId && c.ProjectId == projectId, ct)
            ?? throw new NotFoundException("DefenseCommittee", input.CommitteeId);
        if (committee.Status != "CONFIRMED") throw new ConflictException("Confirm the effective committee before scheduling defense.", "DEFENSE_COMMITTEE_REQUIRED");
        await OfflineGateEligibility.RequirePreviousGateAndWindow(db, projectId, 4, input.StartAt, input.EndAt, ct);
        var coldProgress = await cold.ProgressCore(projectId, ct, system: true);
        if (!coldProgress.Ready) throw new ConflictException("COLD is not ready: " + string.Join(", ", coldProgress.Blockers), "COLD_NOT_READY");
        await Qualified(access, committee.Members.Select(m => new CommitteeMemberInput(m.UserId, m.MajorId, m.Role)).ToArray(), ct);
        var users = committee.Members.Select(m => m.UserId).Distinct().ToArray();
        var room = input.Room.Trim().ToUpperInvariant(); var start = input.StartAt.UtcDateTime; var end = input.EndAt.UtcDateTime;
        var roomRecord = await db.Set<Room>().SingleOrDefaultAsync(r => r.Code == room, ct);
        if (roomRecord is null)
        {
            // The legacy API accepts room text. Create a catalog record so old clients keep working.
            roomRecord = new Room { Code = room, Building = "Chưa xác định", Floor = 0, Capacity = 40,
                CreatedAt = Now, UpdatedAt = Now };
            db.Add(roomRecord); await db.SaveChangesAsync(ct);
        }
        if (roomRecord.Status != "ACTIVE") throw new ConflictException("The room is unavailable for defense scheduling.", "DEFENSE_ROOM_UNAVAILABLE");
        if (await db.Set<DefenseSession>().AnyAsync(s => s.ProjectId == projectId && s.Status == "SCHEDULED", ct))
            throw new ConflictException("This project already has a scheduled defense; cancel it explicitly before rescheduling.", "DEFENSE_ALREADY_SCHEDULED");
        if (await db.Set<DefenseSession>().AnyAsync(s => s.Status == "SCHEDULED" && s.StartAt < end && s.EndAt > start
            && (s.ProjectId == projectId || s.RoomId == roomRecord.Id || s.Room == room || db.Set<DefenseCommitteeMember>().Any(m => m.CommitteeId == s.CommitteeId && users.Contains(m.UserId))), ct))
            throw new ConflictException("The project, room or lecturer has an overlapping defense.", "DEFENSE_SCHEDULE_CONFLICT");
        if (await db.Set<GateSessionScript>().AnyAsync(s => s.Mode == "OFFLINE" && s.RoomId == roomRecord.Id
            && s.ScheduledStartAt < input.EndAt && s.ScheduledEndAt > input.StartAt, ct))
            throw new ConflictException("The room is occupied by an offline review gate.", "DEFENSE_SCHEDULE_CONFLICT");
        if (await db.Set<GateSessionScript>().AnyAsync(s => s.Mode == "OFFLINE"
            && s.ScheduledStartAt < input.EndAt && s.ScheduledEndAt > input.StartAt
            && (db.ProjectGateInstances.Any(g => g.Id == s.ProjectGateInstanceId && g.ProjectId == projectId)
                || db.GateReviewerAssignments.Any(a => a.GateInstanceId == s.ProjectGateInstanceId
                    && a.Status != "REVOKED" && users.Contains(a.ReviewerId))), ct))
            throw new ConflictException("The group or committee member has an overlapping offline review.",
                "DEFENSE_SCHEDULE_CONFLICT");
        var row = new DefenseSession { ProjectId = projectId, CommitteeId = committee.Id, StartAt = start, EndAt = end,
            Room = room, RoomId = roomRecord.Id, CreatedBy = Actor, CreatedAt = Now };
        db.Add(row); await db.SaveChangesAsync(ct); await Audit("DEFENSE_SCHEDULED", "DEFENSE_SESSION", row.Id,
            new { projectId, committeeId = committee.Id, start, end, room }, ct);
        await QueueDefenseNotification(row, access, ct);
        return await DefenseDtoAsync(row, access, ct);
    }, ct);
    public Task<DefenseSessionDto> CancelDefense(long id, CancelDefenseRequest input, CancellationToken ct) => transactions.InTransactionAsync(async () =>
    {
        await ScheduleLock(ct);
        var projectId = await db.Set<DefenseSession>().Where(s => s.Id == id).Select(s => (long?)s.ProjectId).SingleOrDefaultAsync(ct)
            ?? throw new NotFoundException("DefenseSession", id);
        await transactions.LockProjectAsync(projectId, ct); var access = await Scope(projectId, ct);
        if (!access.Lead) throw new ForbiddenException(); Write(access, null);
        var row = await db.Set<DefenseSession>().SingleAsync(s => s.Id == id, ct); CheckToken(row.ConcurrencyToken, input.ConcurrencyToken);
        if (row.Status != "SCHEDULED") throw new ConflictException("The session has already been cancelled.");
        if (row.StartAt <= Now) throw new ConflictException("A started defense cannot be cancelled to create another attempt.");
        if (string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Length > 2000) throw Invalid("Cancellation requires a reason.");
        row.Status = "CANCELLED"; row.CancellationReason = input.Reason.Trim(); row.CancelledBy = Actor; row.CancelledAt = Now; row.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct); await Audit("DEFENSE_CANCELLED", "DEFENSE_SESSION", id, new { projectId, row.ConcurrencyToken }, ct);
        await QueueDefenseNotification(row, access, ct);
        return await DefenseDtoAsync(row, access, ct);
    }, ct);
    public Task<PagedResult<DefenseSessionDto>> DefenseSessions(long projectId, int page, int pageSize, CancellationToken ct) => transactions.InTransactionAsync(async () =>
    {
        Page(page, pageSize); var access = await Scope(projectId, ct);
        var query = db.Set<DefenseSession>().AsNoTracking().Where(s => s.ProjectId == projectId);
        var count = await query.LongCountAsync(ct);
        var rows = await query.OrderBy(s => s.StartAt).ThenBy(s => s.Id).Skip((page - 1) * pageSize).Take(pageSize).ToArrayAsync(ct);
        return new PagedResult<DefenseSessionDto>(await DefenseDtosAsync(rows, access, ct), page, pageSize, count);
    }, ct);
    public Task<DefenseSessionDto> DefenseSession(long id, CancellationToken ct) => transactions.InTransactionAsync(async () =>
    {
        var row = await db.Set<DefenseSession>().AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, ct) ?? throw new NotFoundException("DefenseSession", id);
        var actor = await transactions.GetActorAsync(Actor, ct) ?? throw new ForbiddenException();
        var project = await transactions.GetProjectAsync(row.ProjectId, ct);
        if (project is not { ActiveScope: true }) throw new ForbiddenException();
        // Committee membership permits only this schedule; it grants no project or evaluator access.
        if (actor.IsLecturer && await db.Set<DefenseCommitteeMember>().AnyAsync(m => m.CommitteeId == row.CommitteeId && m.UserId == Actor, ct))
            return await DefenseDtoAsync(row, actor.IsStaff && actor.DepartmentId == project.LeadDepartmentId ? await Scope(row.ProjectId, ct) : null, ct);
        return await DefenseDtoAsync(row, await Scope(row.ProjectId, ct), ct);
    }, ct);
    private async Task QueueDefenseNotification(DefenseSession row, Access access, CancellationToken ct)
    {
        var students = access.Registration.Members.Select(m => m.UserId).ToArray();
        var recipients = await db.Users.Where(u => u.Status == "ACTIVE" && u.Id != Actor && (
            u.UserRoleUsers.Any(r => r.Role.Code == "LECTURER") && db.Set<DefenseCommitteeMember>().Any(m => m.CommitteeId == row.CommitteeId && m.UserId == u.Id)
            || students.Contains(u.Id) && u.UserRoleUsers.Any(r => r.Role.Code == "STUDENT") && u.TeamMembers.Any(m => m.LeftAt == null && m.Team.Project != null && m.Team.Project.Id == row.ProjectId)))
            .Select(u => u.Id).Distinct().ToArrayAsync(ct);
        if (recipients.Length == 0) return;
        var projectInfo = await db.Projects.AsNoTracking().Where(p => p.Id == row.ProjectId)
            .Select(p => new { p.Code, p.Title }).FirstOrDefaultAsync(ct);
        var projectCode = projectInfo?.Code;
        var projectFull = NotificationDetailFormatter.FormatProject(projectInfo?.Code, projectInfo?.Title);
        var rawTitle = row.Status == "SCHEDULED"
            ? (projectCode is null ? "Lịch bảo vệ đã được công bố" : $"Lịch bảo vệ đồ án {projectCode} đã được công bố")
            : (projectCode is null ? "Lịch bảo vệ đã bị hủy" : $"Lịch bảo vệ đồ án {projectCode} đã bị hủy");
        var title = NotificationDetailFormatter.Truncate(rawTitle);
        var details = await NotificationDetailFormatter.LoadDefenseDetailsAsync(db, row.ProjectId, row.CommitteeId, row.Id, ct);
        if (row.Status != "SCHEDULED")
        {
            details.Add(("Trạng thái phiên", "Đã hủy"));
            if (!string.IsNullOrWhiteSpace(row.CancellationReason))
                details.Add(("Lý do hủy", row.CancellationReason));
        }
        var lead = row.Status == "SCHEDULED"
            ? $"Phiên bảo vệ của đồ án {projectFull} đã được xếp lịch. Vui lòng kiểm tra thông tin chi tiết bên dưới và có mặt đúng giờ."
            : $"Phiên bảo vệ của đồ án {projectFull} đã bị hủy. Vui lòng theo dõi thông báo tiếp theo từ Khoa/Bộ môn về lịch bảo vệ thay thế.";
        var content = NotificationDetailFormatter.BuildBody(lead, details);
        var notification = new Persistence.Generated.Models.Notification { CreatedBy = Actor, NotificationType = "DEFENSE_" + row.Status,
            Title = title, Content = content, RelatedEntityType = "DEFENSE_SESSION", RelatedEntityId = row.Id,
            CreatedAt = Now, UpdatedAt = Now, NotificationRecipients = recipients.Select(id => new Persistence.Generated.Models.NotificationRecipient {
                UserId = id, CreatedAt = Now, UpdatedAt = Now, DeliveredAt = Now }).ToArray() };
        db.Add(notification); await db.SaveChangesAsync(ct);
        // Delivery workers see the queue only after the schedule and audit transaction commits.
        db.AddRange(notification.NotificationRecipients.Select(r => new NotificationEmailDelivery { NotificationRecipientId = r.Id, NextAttemptAt = Now }));
        await db.SaveChangesAsync(ct);
    }
}
