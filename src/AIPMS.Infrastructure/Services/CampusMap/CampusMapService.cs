using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.CampusMap;
using AIPMS.Application.Features.CampusMap.Abstractions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.CampusMap;

internal sealed class CampusMapService(
    AipmsDbContext db,
    ICurrentUser current,
    IAuditTrail audit,
    TimeProvider clock) : ICampusMapService
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    private long ActorId =>
        current.IsAuthenticated && current.UserId.HasValue
            ? current.UserId.Value
            : throw new UnauthorizedException();

    private DateTime UtcNow => clock.GetUtcNow().UtcDateTime;

    private DateOnly TodayVietnam => DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(VietnamOffset).DateTime);

    private static DateTimeOffset ToVietnam(DateTime utc) =>
        new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToOffset(VietnamOffset);

    private static DateTimeOffset ToVietnam(DateTimeOffset dto) => dto.ToOffset(VietnamOffset);

    private sealed record ActorContext(
        long UserId,
        string FullName,
        string Email,
        long? DepartmentId,
        long? OrganizationId,
        IReadOnlyList<string> Roles,
        bool IsAdmin,
        bool IsDepartmentStaff,
        bool IsLecturer,
        bool IsStudent);

    private async Task<ActorContext> GetActorAsync(CancellationToken ct)
    {
        var uid = ActorId;
        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == uid && u.Status == "ACTIVE")
            .Select(u => new
            {
                u.Id,
                u.FullName,
                u.Email,
                u.DepartmentId,
                OrganizationId = u.Department == null ? (long?)null : u.Department.OrganizationId,
                Roles = u.UserRoleUsers.Select(r => r.Role.Code).Distinct().ToList(),
            })
            .SingleOrDefaultAsync(ct)
            ?? throw new ForbiddenException();

        var roles = user.Roles;
        return new ActorContext(
            user.Id,
            user.FullName,
            user.Email,
            user.DepartmentId,
            user.OrganizationId,
            roles,
            roles.Contains(AppRoles.Admin, StringComparer.OrdinalIgnoreCase),
            roles.Contains(AppRoles.DepartmentStaff, StringComparer.OrdinalIgnoreCase),
            roles.Contains(AppRoles.Lecturer, StringComparer.OrdinalIgnoreCase),
            roles.Contains(AppRoles.Student, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Safely reads optional campus_* tables; returns fallback when the optional migration script
    /// has not been applied yet on a developer's existing SQL Server database (non-blocking).
    /// </summary>
    private static async Task<T> SafeOptionalTableAsync<T>(Func<Task<T>> query, T fallback)
    {
        try
        {
            return await query();
        }
        catch (SqlException ex) when (ex.Number == 208) // Invalid object name
        {
            return fallback;
        }
    }

    /// <summary>
    /// Ensures optional additive campus_* tables exist on first write so users can immediately
    /// use attendance, equipment tracking, and 3D Studio without manual migration friction.
    /// </summary>
    private async Task EnsureOptionalTablesExistAsync(CancellationToken ct)
    {
        const string ddl = """
            IF OBJECT_ID(N'dbo.campus_room_spatials', N'U') IS NULL
            CREATE TABLE dbo.campus_room_spatials (
                id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
                room_id bigint NULL REFERENCES dbo.rooms(id),
                room_code nvarchar(50) NOT NULL UNIQUE,
                building_code varchar(30) NOT NULL,
                floor_number int NOT NULL,
                room_type varchar(30) NOT NULL DEFAULT 'classroom',
                pos_x float NOT NULL DEFAULT 0, pos_y float NOT NULL DEFAULT 0, pos_z float NOT NULL DEFAULT 0,
                width float NOT NULL DEFAULT 5.4, depth float NOT NULL DEFAULT 5.8, height float NOT NULL DEFAULT 3.1,
                rotation_y float NOT NULL DEFAULT 0, door_x float NOT NULL DEFAULT 0, door_z float NOT NULL DEFAULT 0,
                model_asset_code varchar(50) NULL,
                verification_status varchar(30) NOT NULL DEFAULT 'demo',
                source_reference nvarchar(300) NOT NULL DEFAULT N'FPT Da Nang 3D Campus',
                draft_json nvarchar(max) NULL,
                version int NOT NULL DEFAULT 1,
                updated_by bigint NULL REFERENCES dbo.users(id),
                updated_at datetime2(0) NOT NULL DEFAULT SYSUTCDATETIME()
            );
            IF OBJECT_ID(N'dbo.campus_room_equipments', N'U') IS NULL
            CREATE TABLE dbo.campus_room_equipments (
                id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
                room_code nvarchar(50) NOT NULL,
                room_id bigint NULL REFERENCES dbo.rooms(id),
                name nvarchar(200) NOT NULL,
                category varchar(40) NOT NULL DEFAULT 'GENERAL',
                quantity int NOT NULL DEFAULT 1,
                status varchar(20) NOT NULL DEFAULT 'WORKING',
                notes nvarchar(1000) NOT NULL DEFAULT N'',
                reported_by bigint NULL REFERENCES dbo.users(id),
                last_checked_at datetime2(0) NULL,
                updated_at datetime2(0) NOT NULL DEFAULT SYSUTCDATETIME()
            );
            IF OBJECT_ID(N'dbo.campus_room_images', N'U') IS NULL
            CREATE TABLE dbo.campus_room_images (
                id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
                room_code nvarchar(50) NOT NULL,
                room_id bigint NULL REFERENCES dbo.rooms(id),
                url nvarchar(500) NOT NULL,
                caption nvarchar(300) NOT NULL DEFAULT N'',
                camera_angle varchar(40) NOT NULL DEFAULT 'front',
                source_reference nvarchar(300) NOT NULL DEFAULT N'Campus Survey',
                verification_status varchar(30) NOT NULL DEFAULT 'demo',
                is_360_equirectangular bit NOT NULL DEFAULT 0,
                uploaded_by bigint NULL REFERENCES dbo.users(id),
                created_at datetime2(0) NOT NULL DEFAULT SYSUTCDATETIME()
            );
            IF OBJECT_ID(N'dbo.campus_session_attendances', N'U') IS NULL
            CREATE TABLE dbo.campus_session_attendances (
                id bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
                session_kind varchar(20) NOT NULL,
                session_id bigint NOT NULL,
                room_code nvarchar(50) NOT NULL,
                user_id bigint NOT NULL REFERENCES dbo.users(id),
                attendee_type varchar(30) NOT NULL,
                status varchar(20) NOT NULL DEFAULT 'PENDING',
                note nvarchar(500) NOT NULL DEFAULT N'',
                checked_in_at datetime2(0) NULL,
                checked_in_by bigint NULL REFERENCES dbo.users(id),
                updated_at datetime2(0) NOT NULL DEFAULT SYSUTCDATETIME(),
                CONSTRAINT uq_campus_att_session_user UNIQUE (session_kind, session_id, user_id)
            );
            """;
        await db.Database.ExecuteSqlRawAsync(ddl, ct);
    }

    private sealed record LiveSessionRecord(
        string SessionKey,
        string SessionKind,
        long SessionId,
        long ProjectId,
        string ProjectCode,
        string ProjectTitle,
        string? ProjectDescription,
        string? TeamCode,
        string? TeamName,
        string? SupervisorName,
        long? CommitteeId,
        string? CommitteeName,
        long? RoomId,
        string RoomCode,
        string GateCode,
        string GateLabel,
        DateTimeOffset StartVn,
        DateTimeOffset EndVn,
        string Status,
        string ConcurrencyToken,
        IReadOnlyList<CampusGroupMemberDto> GroupMembers,
        IReadOnlyList<CampusEvaluatorMemberDto> Evaluators,
        IReadOnlyList<long> SupervisorUserIds,
        IReadOnlyList<long> DepartmentIds);

    private async Task<IReadOnlyList<ResolvedCampusRoom>> LoadResolvedRoomsAsync(CancellationToken ct)
    {
        var dbRooms = await db.Set<Room>().AsNoTracking()
            .OrderBy(r => r.Building).ThenBy(r => r.Floor).ThenBy(r => r.Code)
            .ToArrayAsync(ct);

        var spatials = await SafeOptionalTableAsync(
            () => db.Set<CampusRoomSpatial>().AsNoTracking().ToArrayAsync(ct),
            Array.Empty<CampusRoomSpatial>());

        return CampusArchitectureCatalog.MergeRooms(dbRooms, spatials);
    }

    private async Task<IReadOnlyList<LiveSessionRecord>> LoadLiveSessionsAsync(
        long? semesterId,
        long? periodId,
        DateOnly? date,
        CancellationToken ct)
    {
        // Resolve optional project filter by semester / period without blocking when empty
        HashSet<long>? allowedProjectIds = null;
        if (periodId.HasValue)
        {
            var snapIds = await db.Set<ProjectRegistrationSnapshot>().AsNoTracking()
                .Where(s => s.ProjectPeriodId == periodId.Value)
                .Select(s => s.ProjectId)
                .Distinct()
                .ToArrayAsync(ct);
            if (snapIds.Length > 0)
            {
                allowedProjectIds = snapIds.ToHashSet();
            }
            else
            {
                var pSemId = await db.ProjectPeriods.AsNoTracking()
                    .Where(p => p.Id == periodId.Value)
                    .Select(p => (long?)p.AcademicSemesterId)
                    .SingleOrDefaultAsync(ct);
                if (pSemId.HasValue)
                    semesterId = pSemId.Value;
            }
        }

        if (allowedProjectIds is null && semesterId.HasValue)
        {
            var semProjIds = await db.Projects.AsNoTracking()
                .Where(p => p.Team.AcademicSemesterId == semesterId.Value)
                .Select(p => p.Id)
                .ToArrayAsync(ct);
            allowedProjectIds = semProjIds.ToHashSet();
        }

        // 1. Load Defense Sessions (Gate 4) from dbo.defense_sessions
        var defQuery = db.Set<DefenseSession>().AsNoTracking().Where(s => s.Status == "SCHEDULED");
        if (allowedProjectIds is not null)
        {
            if (allowedProjectIds.Count == 0) return [];
            defQuery = defQuery.Where(s => allowedProjectIds.Contains(s.ProjectId));
        }
        if (date.HasValue)
        {
            var startUtc = new DateTimeOffset(date.Value.ToDateTime(TimeOnly.MinValue), VietnamOffset).UtcDateTime;
            var endUtc = startUtc.AddDays(1);
            defQuery = defQuery.Where(s => s.StartAt < endUtc && s.EndAt > startUtc);
        }
        var defRows = await defQuery.OrderBy(s => s.StartAt).ToArrayAsync(ct);

        // 2. Load Review Gate 3 Offline Sessions from dbo.gate_session_scripts
        var gateQuery =
            from gs in db.Set<GateSessionScript>().AsNoTracking()
            join gi in db.ProjectGateInstances.AsNoTracking() on gs.ProjectGateInstanceId equals gi.Id
            where gs.Mode == "OFFLINE" && gs.RoomId != null
            select new { gs, gi };

        if (allowedProjectIds is not null)
            gateQuery = gateQuery.Where(x => allowedProjectIds.Contains(x.gi.ProjectId));
        if (date.HasValue)
        {
            var startOff = new DateTimeOffset(date.Value.ToDateTime(TimeOnly.MinValue), VietnamOffset);
            var endOff = startOff.AddDays(1);
            gateQuery = gateQuery.Where(x => x.gs.ScheduledStartAt < endOff && x.gs.ScheduledEndAt > startOff);
        }
        var gateRows = await gateQuery.OrderBy(x => x.gs.ScheduledStartAt).ToArrayAsync(ct);

        if (defRows.Length == 0 && gateRows.Length == 0) return [];

        var projectIds = defRows.Select(r => r.ProjectId)
            .Concat(gateRows.Select(r => r.gi.ProjectId))
            .Distinct()
            .ToArray();

        var projects = await db.Projects.AsNoTracking()
            .Where(p => projectIds.Contains(p.Id))
            .Select(p => new
            {
                p.Id,
                p.Code,
                p.Title,
                p.Description,
                p.TeamId,
                TeamCode = p.Team.Code,
                TeamName = p.Team.Name,
                DeptIds = p.ProjectMajors.Select(pm => pm.Major.DepartmentId).Distinct().ToList(),
            })
            .ToDictionaryAsync(p => p.Id, ct);

        var teamIds = projects.Values.Select(p => p.TeamId).Distinct().ToArray();
        var teamMembersRaw = await db.TeamMembers.AsNoTracking()
            .Where(tm => teamIds.Contains(tm.TeamId) && tm.LeftAt == null)
            .Select(tm => new { tm.TeamId, tm.UserId, tm.User.FullName, tm.User.StudentCode, tm.IsLeader })
            .OrderByDescending(tm => tm.IsLeader).ThenBy(tm => tm.FullName)
            .ToArrayAsync(ct);
        var membersByTeam = teamMembersRaw
            .GroupBy(x => x.TeamId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<CampusGroupMemberDto>)g
                    .Select(x => new CampusGroupMemberDto(x.UserId, x.FullName, x.StudentCode, x.IsLeader))
                    .ToArray());

        var supervisorsRaw = await db.SupervisorAssignments.AsNoTracking()
            .Where(sa => projectIds.Contains(sa.ProjectId) && sa.EndedAt == null)
            .Select(sa => new { sa.ProjectId, sa.IsPrimary, UserId = sa.SupervisorProfile.UserId, FullName = sa.SupervisorProfile.User.FullName })
            .ToArrayAsync(ct);
        var supsByProject = supervisorsRaw
            .GroupBy(x => x.ProjectId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.IsPrimary).ToArray());

        // Defense committees & members
        var committeeIds = defRows.Select(r => r.CommitteeId).Distinct().ToArray();
        var committees = committeeIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Set<DefenseCommittee>().AsNoTracking()
                .Where(c => committeeIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, c => c.Name, ct);

        var committeeMembersRaw = committeeIds.Length == 0
            ? []
            : await (
                from m in db.Set<DefenseCommitteeMember>().AsNoTracking()
                join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                where committeeIds.Contains(m.CommitteeId)
                orderby m.Role, u.FullName
                select new { m.CommitteeId, m.UserId, u.FullName, m.Role }
            ).ToArrayAsync(ct);
        var evalsByCommittee = committeeMembersRaw
            .GroupBy(m => m.CommitteeId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<CampusEvaluatorMemberDto>)g
                    .Select(x => new CampusEvaluatorMemberDto(x.UserId, x.FullName, x.Role))
                    .ToArray());

        // Gate 3 reviewers
        var gateInstanceIds = gateRows.Select(r => r.gi.Id).Distinct().ToArray();
        var gateReviewersRaw = gateInstanceIds.Length == 0
            ? []
            : await (
                from a in db.GateReviewerAssignments.AsNoTracking()
                join u in db.Users.AsNoTracking() on a.ReviewerId equals u.Id
                where gateInstanceIds.Contains(a.GateInstanceId) && a.Status != "REVOKED"
                orderby a.SessionRole, u.FullName
                select new { a.GateInstanceId, UserId = a.ReviewerId, u.FullName, Role = a.SessionRole }
            ).ToArrayAsync(ct);
        var evalsByGate = gateReviewersRaw
            .GroupBy(x => x.GateInstanceId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<CampusEvaluatorMemberDto>)g
                    .Select(x => new CampusEvaluatorMemberDto(x.UserId, x.FullName, x.Role))
                    .ToArray());

        var allRoomIds = defRows.Where(r => r.RoomId.HasValue).Select(r => r.RoomId!.Value)
            .Concat(gateRows.Where(r => r.gs.RoomId.HasValue).Select(r => r.gs.RoomId!.Value))
            .Distinct()
            .ToArray();
        var roomCodeMap = allRoomIds.Length == 0
            ? new Dictionary<long, string>()
            : await db.Set<Room>().AsNoTracking()
                .Where(r => allRoomIds.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id, r => r.Code, ct);

        var sessions = new List<LiveSessionRecord>(defRows.Length + gateRows.Length);

        foreach (var d in defRows)
        {
            if (!projects.TryGetValue(d.ProjectId, out var proj)) continue;
            var rCode = d.RoomId.HasValue && roomCodeMap.TryGetValue(d.RoomId.Value, out var rc) ? rc : d.Room;
            var sups = supsByProject.GetValueOrDefault(d.ProjectId) ?? [];
            sessions.Add(new LiveSessionRecord(
                SessionKey: $"DEFENSE-{d.Id}",
                SessionKind: "DEFENSE",
                SessionId: d.Id,
                ProjectId: d.ProjectId,
                ProjectCode: proj.Code,
                ProjectTitle: proj.Title,
                ProjectDescription: proj.Description,
                TeamCode: proj.TeamCode,
                TeamName: proj.TeamName,
                SupervisorName: sups.FirstOrDefault()?.FullName,
                CommitteeId: d.CommitteeId,
                CommitteeName: committees.GetValueOrDefault(d.CommitteeId, $"Hội đồng #{d.CommitteeId}"),
                RoomId: d.RoomId,
                RoomCode: (rCode ?? "").Trim().ToUpperInvariant(),
                GateCode: "DEFENSE",
                GateLabel: "Bảo vệ Đồ án (Gate 4)",
                StartVn: ToVietnam(d.StartAt),
                EndVn: ToVietnam(d.EndAt),
                Status: d.Status,
                ConcurrencyToken: d.ConcurrencyToken.ToString("N"),
                GroupMembers: membersByTeam.GetValueOrDefault(proj.TeamId) ?? [],
                Evaluators: evalsByCommittee.GetValueOrDefault(d.CommitteeId) ?? [],
                SupervisorUserIds: sups.Select(s => s.UserId).Distinct().ToArray(),
                DepartmentIds: proj.DeptIds));
        }

        foreach (var g in gateRows)
        {
            if (!projects.TryGetValue(g.gi.ProjectId, out var proj)) continue;
            if (!g.gs.RoomId.HasValue || !roomCodeMap.TryGetValue(g.gs.RoomId.Value, out var rCode)) continue;
            var sups = supsByProject.GetValueOrDefault(g.gi.ProjectId) ?? [];
            sessions.Add(new LiveSessionRecord(
                SessionKey: $"GATE3-{g.gs.Id}",
                SessionKind: "GATE3",
                SessionId: g.gs.Id,
                ProjectId: g.gi.ProjectId,
                ProjectCode: proj.Code,
                ProjectTitle: proj.Title,
                ProjectDescription: proj.Description,
                TeamCode: proj.TeamCode,
                TeamName: proj.TeamName,
                SupervisorName: sups.FirstOrDefault()?.FullName,
                CommitteeId: null,
                CommitteeName: $"Hội đồng Review {g.gi.Code}",
                RoomId: g.gs.RoomId,
                RoomCode: rCode.Trim().ToUpperInvariant(),
                GateCode: g.gi.Code,
                GateLabel: $"Review {g.gi.Code} (Offline)",
                StartVn: ToVietnam(g.gs.ScheduledStartAt),
                EndVn: ToVietnam(g.gs.ScheduledEndAt),
                Status: "SCHEDULED",
                ConcurrencyToken: g.gs.ConcurrencyToken.ToString("N"),
                GroupMembers: membersByTeam.GetValueOrDefault(proj.TeamId) ?? [],
                Evaluators: evalsByGate.GetValueOrDefault(g.gi.Id) ?? [],
                SupervisorUserIds: sups.Select(s => s.UserId).Distinct().ToArray(),
                DepartmentIds: proj.DeptIds));
        }

        return sessions;
    }

    private static IReadOnlyList<string> RolesForActorInSession(ActorContext actor, LiveSessionRecord s)
    {
        var roles = new List<string>();
        if (s.GroupMembers.Any(m => m.UserId == actor.UserId))
            roles.Add("STUDENT");
        var eval = s.Evaluators.FirstOrDefault(e => e.UserId == actor.UserId);
        if (eval is not null)
            roles.Add(s.SessionKind == "DEFENSE" ? "COUNCIL_MEMBER" : "REVIEWER");
        if (s.SupervisorUserIds.Contains(actor.UserId))
            roles.Add("SUPERVISOR");
        return roles;
    }

    private static bool IsStaffInScope(ActorContext actor, LiveSessionRecord s) =>
        actor.IsDepartmentStaff
        && (!actor.DepartmentId.HasValue || s.DepartmentIds.Count == 0 || s.DepartmentIds.Contains(actor.DepartmentId.Value));

    private static bool IsSafeImageUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return false;
        var trimmed = rawUrl.Trim();
        if (trimmed.StartsWith("/", StringComparison.Ordinal))
            return !trimmed.StartsWith("//", StringComparison.Ordinal)
                && !trimmed.Contains("..", StringComparison.Ordinal)
                && !trimmed.Contains('\\');
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
    }

    private static bool RoomMatchesSession(ResolvedCampusRoom room, LiveSessionRecord s) =>
        (room.DbRoomId.HasValue && s.RoomId.HasValue && room.DbRoomId.Value == s.RoomId.Value)
        || string.Equals(room.Code, s.RoomCode, StringComparison.OrdinalIgnoreCase);

    private CampusRoomStatusDto ComputeStatus(
        ActorContext actor,
        ResolvedCampusRoom room,
        IReadOnlyList<LiveSessionRecord> roomSessions)
    {
        var opState = room.OperationalStatus.ToUpperInvariant() switch
        {
            "MAINTENANCE" => "MAINTENANCE",
            "INACTIVE" => "INACTIVE",
            _ => "ACTIVE",
        };

        var nowVn = clock.GetUtcNow().ToOffset(VietnamOffset);
        var activeSessions = roomSessions.Where(s => s.Status == "SCHEDULED").ToArray();

        // Detect overlapping sessions on this room (only surfaced to DEPARTMENT_STAFF)
        var conflictPairs = 0;
        for (var i = 0; i < activeSessions.Length; i++)
        {
            for (var j = i + 1; j < activeSessions.Length; j++)
            {
                if (activeSessions[i].StartVn < activeSessions[j].EndVn && activeSessions[i].EndVn > activeSessions[j].StartVn)
                    conflictPairs++;
            }
        }

        var userRolesInRoom = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in activeSessions)
        {
            foreach (var r in RolesForActorInSession(actor, s))
                userRolesInRoom.Add(r);
        }

        var scheduleState = "FREE";
        if (activeSessions.Any(s => s.StartVn <= nowVn && s.EndVn >= nowVn))
            scheduleState = "IN_USE_SCHEDULED";
        else if (activeSessions.Any(s => s.StartVn > nowVn))
            scheduleState = "UPCOMING";
        else if (activeSessions.Length > 0)
            scheduleState = "COMPLETED";

        var assignmentState = userRolesInRoom.Count > 0
            ? "ASSIGNED_TO_ME"
            : activeSessions.Length > 0
                ? "ASSIGNED_TO_OTHER"
                : "NONE";

        return new CampusRoomStatusDto(
            opState,
            scheduleState,
            assignmentState,
            HasConflict: actor.IsDepartmentStaff && conflictPairs > 0,
            ConflictCount: actor.IsDepartmentStaff ? conflictPairs : 0,
            UserRolesInRoom: userRolesInRoom.ToArray(),
            ActiveScheduleCount: activeSessions.Length);
    }

    private static CampusRoomSummaryDto ToRoomSummary(
        ResolvedCampusRoom r,
        CampusRoomStatusDto status,
        int imageCount) => new(
        r.Id, r.DbRoomId, r.FloorId, r.BuildingId, r.BuildingCode, r.FloorNumber,
        r.Code, r.Name, r.RoomType, r.Capacity, r.OperationalStatus, r.RoomClusterType,
        [r.PosX, r.PosY, r.PosZ],
        [r.Width, r.Height, r.Depth],
        r.RotationY,
        [r.DoorX, r.DoorZ],
        r.ModelNodeId,
        r.ModelAssetCode,
        r.ModelAssetUrl,
        r.VerificationStatus,
        r.SourceReference,
        imageCount,
        r.Version,
        status);

    private static ResolvedCampusRoom? FindRoom(IReadOnlyList<ResolvedCampusRoom> rooms, string roomIdOrCode)
    {
        var key = roomIdOrCode.Trim();
        return rooms.FirstOrDefault(r =>
            string.Equals(r.Id, key, StringComparison.OrdinalIgnoreCase)
            || string.Equals(r.Code, key, StringComparison.OrdinalIgnoreCase)
            || (long.TryParse(key, out var num) && r.DbRoomId == num));
    }

    public async Task<CampusOverviewDto> GetOverviewAsync(CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);

        var semesters = await db.AcademicSemesters.AsNoTracking()
            .OrderByDescending(s => s.StartDate)
            .Take(8)
            .Select(s => new CampusSemesterOptionDto(s.Id, s.Code, s.Name, s.Status == "ACTIVE"))
            .ToArrayAsync(ct);

        var periods = await db.ProjectPeriods.AsNoTracking()
            .OrderByDescending(p => p.StartAt)
            .Take(16)
            .Select(p => new CampusPeriodOptionDto(p.Id, p.AcademicSemesterId, p.Code, p.Name, p.PeriodType, p.EnableDefenseRoomScheduling))
            .ToArrayAsync(ct);

        var departments = await db.Departments.AsNoTracking()
            .Where(d => d.IsActive)
            .OrderBy(d => d.Code)
            .Select(d => new CampusDepartmentOptionDto(d.Id, d.Code, d.Name))
            .ToArrayAsync(ct);

        var schedulingEnabled = periods.Any(p => p.EnableDefenseRoomScheduling);

        return new CampusOverviewDto(
            CampusArchitectureCatalog.CampusId,
            CampusArchitectureCatalog.CampusCode,
            CampusArchitectureCatalog.CampusName,
            CampusArchitectureCatalog.CampusAddress,
            "Asia/Ho_Chi_Minh",
            TodayVietnam.ToString("yyyy-MM-dd"),
            schedulingEnabled,
            actor.Roles,
            actor.FullName,
            actor.Email,
            actor.DepartmentId,
            semesters,
            periods,
            departments,
            CampusArchitectureCatalog.ReferencePhotos,
            CampusArchitectureCatalog.DataDisclaimer);
    }

    public async Task<IReadOnlyList<CampusBuildingDto>> GetBuildingsAsync(long? semesterId, long? periodId, DateOnly? date, CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        var rooms = await LoadResolvedRoomsAsync(ct);
        var sessions = await LoadLiveSessionsAsync(semesterId, periodId, date, ct);

        return CampusArchitectureCatalog.Buildings.Select(b =>
        {
            var bRooms = rooms.Where(r => r.BuildingId == b.Id).ToArray();
            var myCount = 0;
            var conflictCount = 0;
            var scheduledCount = 0;
            foreach (var r in bRooms)
            {
                var rs = sessions.Where(s => RoomMatchesSession(r, s)).ToArray();
                var st = ComputeStatus(actor, r, rs);
                if (st.AssignmentState == "ASSIGNED_TO_ME") myCount++;
                if (st.HasConflict) conflictCount++;
                if (st.ActiveScheduleCount > 0) scheduledCount++;
            }

            return new CampusBuildingDto(
                b.Id, b.Code, b.Name, b.Description, b.DesignFloorCount,
                [b.PosX, b.PosY, b.PosZ], b.RotationY, [b.FootprintW, b.FootprintD],
                b.Height, b.ModelNodeId, b.VerificationStatus,
                bRooms.Length,
                bRooms.Count(r => r.OperationalStatus == "ACTIVE"),
                myCount,
                conflictCount,
                scheduledCount);
        }).ToArray();
    }

    public async Task<IReadOnlyList<CampusFloorDto>> GetFloorsAsync(string buildingId, long? semesterId, long? periodId, DateOnly? date, CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        var bldg = CampusArchitectureCatalog.Buildings.FirstOrDefault(b =>
            string.Equals(b.Id, buildingId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(b.Code, buildingId, StringComparison.OrdinalIgnoreCase))
            ?? throw new NotFoundException("Building", buildingId);

        var rooms = await LoadResolvedRoomsAsync(ct);
        var sessions = await LoadLiveSessionsAsync(semesterId, periodId, date, ct);

        return CampusArchitectureCatalog.Floors
            .Where(f => f.BuildingId == bldg.Id)
            .OrderBy(f => f.FloorNumber)
            .Select(f =>
            {
                var fRooms = rooms.Where(r => r.FloorId == f.Id).ToArray();
                var myCount = 0;
                var conflictCount = 0;
                var scheduledCount = 0;
                foreach (var r in fRooms)
                {
                    var rs = sessions.Where(s => RoomMatchesSession(r, s)).ToArray();
                    var st = ComputeStatus(actor, r, rs);
                    if (st.AssignmentState == "ASSIGNED_TO_ME") myCount++;
                    if (st.HasConflict) conflictCount++;
                    if (st.ActiveScheduleCount > 0) scheduledCount++;
                }

                return new CampusFloorDto(
                    f.Id, f.BuildingId, f.BuildingCode, f.FloorNumber, f.Code, f.Name,
                    f.ElevationM, f.FloorHeightM, f.SlabOffsetX, f.SlabOffsetZ, f.SlabW, f.SlabD,
                    f.HasAtrium, f.IsGreenTerrace, f.FacadeStyle, f.ModelNodeId, f.VerificationStatus,
                    f.Corridors, f.Landmarks, fRooms.Length, myCount, conflictCount, scheduledCount);
            }).ToArray();
    }

    public async Task<IReadOnlyList<CampusRoomSummaryDto>> GetFloorRoomsAsync(string floorId, long? semesterId, long? periodId, DateOnly? date, CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        var rooms = await LoadResolvedRoomsAsync(ct);
        var fRooms = rooms.Where(r => string.Equals(r.FloorId, floorId, StringComparison.OrdinalIgnoreCase)).ToArray();
        var sessions = await LoadLiveSessionsAsync(semesterId, periodId, date, ct);

        var codes = fRooms.Select(r => r.Code).ToArray();
        var imgCounts = await SafeOptionalTableAsync(
            async () => (await db.Set<CampusRoomImage>().AsNoTracking()
                .Where(i => codes.Contains(i.RoomCode))
                .GroupBy(i => i.RoomCode)
                .Select(g => new { Code = g.Key, Count = g.Count() })
                .ToArrayAsync(ct))
                .ToDictionary(x => x.Code, x => x.Count, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));

        return fRooms.OrderBy(r => r.Code).Select(r =>
        {
            var rs = sessions.Where(s => RoomMatchesSession(r, s)).ToArray();
            var st = ComputeStatus(actor, r, rs);
            return ToRoomSummary(r, st, imgCounts.GetValueOrDefault(r.Code, 0));
        }).ToArray();
    }

    public async Task<CampusRoomDetailDto> GetRoomDetailAsync(string roomIdOrCode, long? semesterId, long? periodId, DateOnly? date, CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        var rooms = await LoadResolvedRoomsAsync(ct);
        var room = FindRoom(rooms, roomIdOrCode) ?? throw new NotFoundException("Room", roomIdOrCode);
        var bldg = CampusArchitectureCatalog.Buildings.First(b => b.Id == room.BuildingId);
        var floor = CampusArchitectureCatalog.Floors.First(f => f.Id == room.FloorId);

        var allSessions = await LoadLiveSessionsAsync(semesterId, periodId, date, ct);
        var roomSessions = allSessions.Where(s => RoomMatchesSession(room, s)).ToArray();
        var status = ComputeStatus(actor, room, roomSessions);

        // Enforce N6 / RBAC privacy on room session cards:
        // - STUDENT only sees full dossier for their own team's session; other sessions show minimal time-occupied notice
        // - LECTURER sees sessions they participate in + general room schedule
        // - DEPARTMENT_STAFF sees all sessions in their scope
        // - ADMIN sees basic schedule availability without academic dossier mutation
        var sessionCards = new List<CampusSessionCardDto>(roomSessions.Length);
        foreach (var s in roomSessions)
        {
            var myRoles = RolesForActorInSession(actor, s);
            var isMine = myRoles.Count > 0;
            var staffInScope = IsStaffInScope(actor, s);
            var canSeeFullDossier = isMine || staffInScope;
            var isPureAdmin = actor.IsAdmin && !actor.IsDepartmentStaff && !actor.IsLecturer && !actor.IsStudent;

            if ((actor.IsStudent || isPureAdmin) && !isMine)
            {
                // Non-own session for Student or isolated Platform Admin: show occupied slot only (zero academic dossier leak)
                sessionCards.Add(new CampusSessionCardDto(
                    s.SessionKey, s.SessionKind, s.SessionId, 0, "ĐÃ ĐẶT LỊCH",
                    "Phòng đã có lịch bảo vệ / chấm đồ án", null, null, null, null, null,
                    s.GateCode, s.GateLabel, s.StartVn.ToString("yyyy-MM-dd"),
                    s.StartVn.ToString("HH:mm"), s.EndVn.ToString("HH:mm"),
                    s.StartVn.ToString("O"), s.EndVn.ToString("O"), s.Status, "",
                    false, [], [], []));
                continue;
            }

            sessionCards.Add(new CampusSessionCardDto(
                s.SessionKey, s.SessionKind, s.SessionId, s.ProjectId, s.ProjectCode, s.ProjectTitle,
                canSeeFullDossier ? s.ProjectDescription : null,
                canSeeFullDossier ? s.TeamCode : null,
                canSeeFullDossier ? s.TeamName : null,
                canSeeFullDossier ? s.SupervisorName : null,
                canSeeFullDossier ? s.CommitteeName : null,
                s.GateCode, s.GateLabel,
                s.StartVn.ToString("yyyy-MM-dd"),
                s.StartVn.ToString("HH:mm"),
                s.EndVn.ToString("HH:mm"),
                s.StartVn.ToString("O"),
                s.EndVn.ToString("O"),
                s.Status,
                staffInScope ? s.ConcurrencyToken : "",
                isMine,
                myRoles,
                canSeeFullDossier ? s.GroupMembers : [],
                canSeeFullDossier ? s.Evaluators : []));
        }

        var dbEquip = await SafeOptionalTableAsync(
            () => db.Set<CampusRoomEquipment>().AsNoTracking()
                .Where(e => e.RoomCode == room.Code || (room.DbRoomId.HasValue && e.RoomId == room.DbRoomId.Value))
                .OrderBy(e => e.Category).ThenBy(e => e.Name)
                .Select(e => new CampusEquipmentItemDto(
                    e.Id, e.RoomCode, e.Name, e.Category, e.Quantity, e.Status, e.Notes,
                    e.LastCheckedAt.HasValue ? ToVietnam(e.LastCheckedAt.Value).ToString("dd/MM/yyyy HH:mm") : null))
                .ToArrayAsync(ct),
            Array.Empty<CampusEquipmentItemDto>());

        var equipment = dbEquip.Length > 0 ? dbEquip : CampusArchitectureCatalog.DefaultEquipmentForRoom(room);

        // Also surface latest AI-PMS DefenseTechCheck warning if FAILED
        var issues = equipment
            .Where(e => e.Status != "WORKING")
            .Select(e => $"{e.Name} ({(e.Status == "BROKEN" ? "Hỏng" : "Bảo trì")})")
            .ToList();

        if (room.DbRoomId.HasValue)
        {
            var latestFailedCheck = await db.Set<DefenseTechCheck>().AsNoTracking()
                .Where(t => t.RoomId == room.DbRoomId.Value && t.Status == "FAILED")
                .OrderByDescending(t => t.CheckedAt)
                .FirstOrDefaultAsync(ct);
            if (latestFailedCheck is not null)
            {
                issues.Add($"Kiểm tra kỹ thuật gần nhất chưa đạt: {latestFailedCheck.Notes ?? "Cần kiểm tra lại"}");
            }
        }

        var readiness = new CampusEquipmentReadinessDto(
            Ready: issues.Count == 0 && room.OperationalStatus == "ACTIVE",
            WorkingCount: equipment.Count(e => e.Status == "WORKING"),
            MaintenanceCount: equipment.Count(e => e.Status == "MAINTENANCE"),
            BrokenCount: equipment.Count(e => e.Status == "BROKEN"),
            Issues: issues);

        var images = await SafeOptionalTableAsync(
            () => db.Set<CampusRoomImage>().AsNoTracking()
                .Where(i => i.RoomCode == room.Code || (room.DbRoomId.HasValue && i.RoomId == room.DbRoomId.Value))
                .OrderByDescending(i => i.CreatedAt)
                .Select(i => new CampusRoomImageDto(
                    i.Id, i.RoomCode, i.Url, i.Caption, i.CameraAngle, i.SourceReference,
                    i.VerificationStatus, i.Is360Equirectangular, i.CreatedAt.ToString("O")))
                .ToArrayAsync(ct),
            Array.Empty<CampusRoomImageDto>());

        return new CampusRoomDetailDto(
            Summary: ToRoomSummary(room, status, images.Length),
            BuildingName: bldg.Name,
            FloorName: floor.Name,
            Sessions: sessionCards,
            Equipment: equipment,
            EquipmentReadiness: readiness,
            Images: images,
            CanManageSchedule: actor.IsDepartmentStaff,
            CanReportEquipment: actor.IsLecturer || actor.IsDepartmentStaff || actor.IsAdmin,
            CanManageEquipment: actor.IsDepartmentStaff || actor.IsAdmin,
            CanEditSpatial: actor.IsAdmin);
    }

    public async Task<IReadOnlyList<CampusSearchRoomHitDto>> SearchRoomsAsync(
        string? query,
        string? buildingCode,
        long? semesterId,
        long? periodId,
        DateOnly? date,
        CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        var rooms = await LoadResolvedRoomsAsync(ct);
        var sessions = await LoadLiveSessionsAsync(semesterId, periodId, date, ct);
        var bldgNames = CampusArchitectureCatalog.Buildings.ToDictionary(b => b.Id, b => b.Name);

        var filtered = rooms.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(buildingCode))
            filtered = filtered.Where(r => string.Equals(r.BuildingCode, buildingCode.Trim(), StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(query))
        {
            var q = query.Trim();
            filtered = filtered.Where(r =>
                r.Code.Contains(q, StringComparison.OrdinalIgnoreCase)
                || r.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || r.BuildingCode.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        return filtered.Take(25).Select(r =>
        {
            var rs = sessions.Where(s => RoomMatchesSession(r, s)).ToArray();
            var st = ComputeStatus(actor, r, rs);
            return new CampusSearchRoomHitDto(
                r.Id, r.DbRoomId, r.Code, r.Name, r.RoomType, r.Capacity, r.OperationalStatus,
                r.FloorId, r.FloorNumber, r.BuildingId, r.BuildingCode, bldgNames[r.BuildingId],
                !string.IsNullOrWhiteSpace(r.ModelAssetUrl), st);
        }).ToArray();
    }

    public async Task<CampusMyAssignmentsDto> GetMyAssignmentsAsync(long? semesterId, long? periodId, CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        var rooms = await LoadResolvedRoomsAsync(ct);
        var sessions = await LoadLiveSessionsAsync(semesterId, periodId, null, ct);
        var bldgNames = CampusArchitectureCatalog.Buildings.ToDictionary(b => b.Id, b => b.Name);

        var schedulingEnabled = await db.ProjectPeriods.AsNoTracking()
            .AnyAsync(p => (!periodId.HasValue || p.Id == periodId.Value) && p.EnableDefenseRoomScheduling, ct);

        // Fetch student's own active team/project context even when NO room has been scheduled yet!
        string? teamCode = null, teamName = null, projectCode = null, projectTitle = null, supervisorName = null;
        if (actor.IsStudent)
        {
            var myTeam = await db.TeamMembers.AsNoTracking()
                .Where(tm => tm.UserId == actor.UserId && tm.LeftAt == null)
                .OrderByDescending(tm => tm.JoinedAt)
                .Select(tm => new
                {
                    tm.Team.Code,
                    tm.Team.Name,
                    ProjectId = tm.Team.Project == null ? (long?)null : tm.Team.Project.Id,
                    ProjectCode = tm.Team.Project == null ? null : tm.Team.Project.Code,
                    ProjectTitle = tm.Team.Project == null ? null : tm.Team.Project.Title,
                })
                .FirstOrDefaultAsync(ct);

            if (myTeam is not null)
            {
                teamCode = myTeam.Code;
                teamName = myTeam.Name;
                projectCode = myTeam.ProjectCode;
                projectTitle = myTeam.ProjectTitle;
                if (myTeam.ProjectId.HasValue)
                {
                    supervisorName = await db.SupervisorAssignments.AsNoTracking()
                        .Where(sa => sa.ProjectId == myTeam.ProjectId.Value && sa.EndedAt == null)
                        .OrderByDescending(sa => sa.IsPrimary)
                        .Select(sa => sa.SupervisorProfile.User.FullName)
                        .FirstOrDefaultAsync(ct);
                }
            }
        }

        var items = new List<CampusMyAssignmentItemDto>();
        foreach (var s in sessions)
        {
            var myRoles = RolesForActorInSession(actor, s);
            if (myRoles.Count == 0) continue;

            var matchedRoom = rooms.FirstOrDefault(r => RoomMatchesSession(r, s));
            if (matchedRoom is null) continue;

            items.Add(new CampusMyAssignmentItemDto(
                s.SessionKey, s.SessionKind, s.SessionId,
                matchedRoom.Id, matchedRoom.Code, matchedRoom.Name,
                matchedRoom.BuildingId, matchedRoom.BuildingCode, bldgNames[matchedRoom.BuildingId],
                matchedRoom.FloorId, matchedRoom.FloorNumber,
                s.ProjectId, s.ProjectCode, s.ProjectTitle,
                s.TeamCode, s.CommitteeName, s.SupervisorName, s.GateLabel,
                s.StartVn.ToString("yyyy-MM-dd"),
                s.StartVn.ToString("HH:mm"),
                s.EndVn.ToString("HH:mm"),
                s.Status,
                myRoles,
                s.GroupMembers));
        }

        var nowVn = clock.GetUtcNow().ToOffset(VietnamOffset);
        var primary = items.FirstOrDefault(i => i.Date == TodayVietnam.ToString("yyyy-MM-dd"))
            ?? items.FirstOrDefault(i => string.CompareOrdinal(i.Date, nowVn.ToString("yyyy-MM-dd")) >= 0)
            ?? items.FirstOrDefault();

        var userState = items.Count > 0
            ? "HAS_ASSIGNMENTS"
            : actor.IsStudent
                ? (teamCode is null ? "NO_GROUP" : "NO_ASSIGNED_ROOM")
                : "NO_ASSIGNMENTS";

        return new CampusMyAssignmentsDto(
            userState,
            schedulingEnabled,
            teamCode,
            teamName,
            projectCode,
            projectTitle,
            supervisorName,
            items,
            primary);
    }

    public async Task<IReadOnlyList<CampusConflictItemDto>> GetConflictsAsync(DateOnly? date, long? periodId, CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        if (!actor.IsDepartmentStaff) return [];

        var rooms = await LoadResolvedRoomsAsync(ct);
        var sessions = await LoadLiveSessionsAsync(null, periodId, date, ct);
        var active = sessions.Where(s => s.Status == "SCHEDULED").ToArray();

        var conflicts = new List<CampusConflictItemDto>();
        foreach (var room in rooms)
        {
            var rSessions = active.Where(s => RoomMatchesSession(room, s)).OrderBy(s => s.StartVn).ToArray();
            if (rSessions.Length < 2) continue;

            for (var i = 0; i < rSessions.Length; i++)
            {
                for (var j = i + 1; j < rSessions.Length; j++)
                {
                    var a = rSessions[i];
                    var b = rSessions[j];
                    if (a.StartVn < b.EndVn && a.EndVn > b.StartVn
                        && (IsStaffInScope(actor, a) || IsStaffInScope(actor, b)))
                    {
                        // Suggest free ACTIVE db rooms for Session B's window
                        var suggested = rooms
                            .Where(cand => cand.DbRoomId.HasValue
                                && cand.OperationalStatus == "ACTIVE"
                                && cand.Id != room.Id
                                && !active.Any(s => RoomMatchesSession(cand, s) && s.StartVn < b.EndVn && s.EndVn > b.StartVn))
                            .OrderBy(cand => cand.BuildingCode != room.BuildingCode)
                            .ThenBy(cand => Math.Abs(cand.FloorNumber - room.FloorNumber))
                            .ThenBy(cand => cand.Code)
                            .Take(8)
                            .Select(cand => new CampusSuggestedFreeRoomDto(
                                cand.Id, cand.DbRoomId!.Value, cand.Code, cand.Name,
                                cand.Capacity, cand.BuildingCode, cand.FloorNumber))
                            .ToArray();

                        conflicts.Add(new CampusConflictItemDto(
                            $"{a.SessionKey}__{b.SessionKey}",
                            room.Id,
                            room.DbRoomId,
                            room.Code,
                            room.Name,
                            room.BuildingId,
                            room.BuildingCode,
                            room.FloorId,
                            room.FloorNumber,
                            a.StartVn.ToString("yyyy-MM-dd"),
                            new CampusConflictSessionRefDto(a.SessionKey, a.SessionKind, a.SessionId, a.ProjectTitle, a.ProjectCode, a.StartVn.ToString("HH:mm"), a.EndVn.ToString("HH:mm"), a.ConcurrencyToken),
                            new CampusConflictSessionRefDto(b.SessionKey, b.SessionKind, b.SessionId, b.ProjectTitle, b.ProjectCode, b.StartVn.ToString("HH:mm"), b.EndVn.ToString("HH:mm"), b.ConcurrencyToken),
                            suggested));
                    }
                }
            }
        }

        return conflicts;
    }

    public async Task<string> ResolveConflictAsync(ResolveCampusConflictRequest request, CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        if (!actor.IsDepartmentStaff)
            throw new ForbiddenException("Chỉ Cán bộ Bộ môn (DEPARTMENT_STAFF) mới có quyền xử lý xung đột lịch phòng.");

        var action = request.Action?.Trim().ToLowerInvariant() ?? "";
        var kind = request.SessionKind?.Trim().ToUpperInvariant() ?? "";

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var lockRes = await db.Database
            .SqlQueryRaw<int>("DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=N'AI_PMS_DEFENSE_SCHEDULE', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=10000; SELECT @r AS Value;")
            .ToListAsync(ct);
        if (lockRes.Single() < 0)
            throw new ConflictException("Lịch phòng đang được xử lý bởi phiên khác; vui lòng thử lại.", "DEFENSE_SCHEDULE_BUSY");

        if (kind == "DEFENSE")
        {
            var session = await db.Set<DefenseSession>().SingleOrDefaultAsync(s => s.Id == request.SessionId, ct)
                ?? throw new NotFoundException("DefenseSession", request.SessionId);

            if (actor.DepartmentId.HasValue)
            {
                var projDeptIds = await db.ProjectMajors.AsNoTracking()
                    .Where(pm => pm.ProjectId == session.ProjectId)
                    .Select(pm => pm.Major.DepartmentId)
                    .Distinct()
                    .ToArrayAsync(ct);
                if (projDeptIds.Length > 0 && !projDeptIds.Contains(actor.DepartmentId.Value))
                    throw new ForbiddenException("Phiên bảo vệ này thuộc phạm vi bộ môn khác.", WorkflowErrorCodes.ScopeAccessDenied);
            }

            if (!string.IsNullOrWhiteSpace(request.ConcurrencyToken)
                && Guid.TryParse(request.ConcurrencyToken, out var token)
                && token != session.ConcurrencyToken)
                throw new ConflictException("Lịch bảo vệ đã thay đổi; vui lòng tải lại.", "STALE_CONCURRENCY_TOKEN");

            if (action == "cancel")
            {
                session.Status = "CANCELLED";
                session.CancellationReason = string.IsNullOrWhiteSpace(request.Reason) ? "Hủy lịch trùng phòng từ Bản đồ 3D" : request.Reason.Trim();
                session.CancelledBy = actor.UserId;
                session.CancelledAt = UtcNow;
                session.ConcurrencyToken = Guid.NewGuid();
                await db.SaveChangesAsync(ct);
                await audit.RecordAsync(new(actor.UserId, "CAMPUS3D_DEFENSE_CANCELLED", "DEFENSE_SESSION", session.Id, new Dictionary<string, object?> { ["room"] = session.Room }), ct);
                await tx.CommitAsync(ct);
                return $"Đã hủy phiên bảo vệ trùng tại phòng {session.Room}.";
            }

            if (action == "move_room" && request.TargetDbRoomId.HasValue)
            {
                var targetRoom = await db.Set<Room>().AsNoTracking().SingleOrDefaultAsync(r => r.Id == request.TargetDbRoomId.Value && r.Status == "ACTIVE", ct)
                    ?? throw new NotFoundException("Room", request.TargetDbRoomId.Value);

                var startOff = new DateTimeOffset(DateTime.SpecifyKind(session.StartAt, DateTimeKind.Utc));
                var endOff = new DateTimeOffset(DateTime.SpecifyKind(session.EndAt, DateTimeKind.Utc));

                var busyDefense = await db.Set<DefenseSession>().AsNoTracking()
                    .AnyAsync(s => s.Id != session.Id && s.Status == "SCHEDULED" && s.RoomId == targetRoom.Id
                        && s.StartAt < session.EndAt && s.EndAt > session.StartAt, ct);
                var busyGate3 = await db.Set<GateSessionScript>().AsNoTracking()
                    .AnyAsync(g => g.Mode == "OFFLINE" && g.RoomId == targetRoom.Id
                        && g.ScheduledStartAt < endOff && g.ScheduledEndAt > startOff, ct);
                if (busyDefense || busyGate3)
                    throw new ConflictException($"Phòng {targetRoom.Code} đã có lịch bảo vệ hoặc thẩm định trong khung giờ này.", "DEFENSE_SCHEDULE_CONFLICT");

                var oldRoom = session.Room;
                session.RoomId = targetRoom.Id;
                session.Room = targetRoom.Code;
                session.ConcurrencyToken = Guid.NewGuid();
                await db.SaveChangesAsync(ct);
                await audit.RecordAsync(new(actor.UserId, "CAMPUS3D_DEFENSE_MOVED_ROOM", "DEFENSE_SESSION", session.Id, new Dictionary<string, object?> { ["fromRoom"] = oldRoom, ["toRoom"] = targetRoom.Code }), ct);
                await tx.CommitAsync(ct);
                return $"Đã chuyển lịch bảo vệ từ phòng {oldRoom} sang phòng trống {targetRoom.Code}.";
            }
        }
        else if (kind == "GATE3" && action == "move_room" && request.TargetDbRoomId.HasValue)
        {
            var script = await db.Set<GateSessionScript>().SingleOrDefaultAsync(s => s.Id == request.SessionId, ct)
                ?? throw new NotFoundException("GateSessionScript", request.SessionId);

            if (actor.DepartmentId.HasValue)
            {
                var projId = await db.ProjectGateInstances.AsNoTracking()
                    .Where(gi => gi.Id == script.ProjectGateInstanceId)
                    .Select(gi => gi.ProjectId)
                    .SingleOrDefaultAsync(ct);
                var projDeptIds = await db.ProjectMajors.AsNoTracking()
                    .Where(pm => pm.ProjectId == projId)
                    .Select(pm => pm.Major.DepartmentId)
                    .Distinct()
                    .ToArrayAsync(ct);
                if (projDeptIds.Length > 0 && !projDeptIds.Contains(actor.DepartmentId.Value))
                    throw new ForbiddenException("Phiên thẩm định Gate 3 này thuộc phạm vi bộ môn khác.", WorkflowErrorCodes.ScopeAccessDenied);
            }

            if (!string.IsNullOrWhiteSpace(request.ConcurrencyToken)
                && Guid.TryParse(request.ConcurrencyToken, out var token)
                && token != script.ConcurrencyToken)
                throw new ConflictException("Lịch Review Gate 3 đã thay đổi; vui lòng tải lại.", "STALE_CONCURRENCY_TOKEN");

            var targetRoom = await db.Set<Room>().AsNoTracking().SingleOrDefaultAsync(r => r.Id == request.TargetDbRoomId.Value && r.Status == "ACTIVE", ct)
                ?? throw new NotFoundException("Room", request.TargetDbRoomId.Value);

            var startUtc = script.ScheduledStartAt.UtcDateTime;
            var endUtc = script.ScheduledEndAt.UtcDateTime;

            var busyGate3 = await db.Set<GateSessionScript>().AsNoTracking()
                .AnyAsync(g => g.Id != script.Id && g.Mode == "OFFLINE" && g.RoomId == targetRoom.Id
                    && g.ScheduledStartAt < script.ScheduledEndAt && g.ScheduledEndAt > script.ScheduledStartAt, ct);
            var busyDefense = await db.Set<DefenseSession>().AsNoTracking()
                .AnyAsync(s => s.Status == "SCHEDULED" && s.RoomId == targetRoom.Id
                    && s.StartAt < endUtc && s.EndAt > startUtc, ct);
            if (busyGate3 || busyDefense)
                throw new ConflictException($"Phòng {targetRoom.Code} đã có lịch trong khung giờ này.", "DEFENSE_SCHEDULE_CONFLICT");

            script.RoomId = targetRoom.Id;
            script.UpdatedAt = clock.GetUtcNow();
            script.ConcurrencyToken = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
            await audit.RecordAsync(new(actor.UserId, "CAMPUS3D_GATE3_MOVED_ROOM", "GATE_SESSION_SCRIPT", script.Id, new Dictionary<string, object?> { ["toRoom"] = targetRoom.Code }), ct);
            await tx.CommitAsync(ct);
            return $"Đã chuyển lịch Review Gate 3 sang phòng trống {targetRoom.Code}.";
        }

        throw new ValidationException(new Dictionary<string, string[]> { ["action"] = ["Phương án xử lý xung đột không hợp lệ."] });
    }

    public async Task<CampusNavigationResponseDto> GetNavigationAsync(
        string? startNodeId,
        string? startRoomIdOrCode,
        string? startQr,
        double? startX,
        double? startZ,
        string? targetRoomIdOrCode,
        string? routeProfile,
        string? algorithm,
        CancellationToken ct)
    {
        await GetActorAsync(ct);
        var rooms = await LoadResolvedRoomsAsync(ct);
        var (nodes, edges) = CampusNavigationEngine.BuildOrthogonalGraph(rooms);

        var startPoints = nodes
            .Where(n => !n.IsBlocked && (n.NodeType is "GATE" or "ENTRANCE" or "SKYBRIDGE" or "DOOR" || n.QrCode is not null))
            .Select(n => new CampusNavStartPointDto(
                n.Id, n.Code, n.Label, n.NodeType, n.BuildingId, n.FloorId, n.RoomId, n.RoomCode, n.QrCode,
                [n.PosX, n.PosY, n.PosZ], n.IsAccessible))
            .ToArray();

        CampusRouteResultDto? route = null;
        if (!string.IsNullOrWhiteSpace(targetRoomIdOrCode)
            && (!string.IsNullOrWhiteSpace(startNodeId)
                || !string.IsNullOrWhiteSpace(startRoomIdOrCode)
                || !string.IsNullOrWhiteSpace(startQr)
                || (startX.HasValue && startZ.HasValue)))
        {
            route = CampusNavigationEngine.FindRoute(
                nodes, edges, startNodeId, startRoomIdOrCode, startQr, startX, startZ, targetRoomIdOrCode, routeProfile, algorithm);
        }

        return new CampusNavigationResponseDto(startPoints, route);
    }

    public async Task<CampusAttendanceRosterDto> GetSessionAttendanceAsync(string sessionKind, long sessionId, CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        var kind = sessionKind.Trim().ToUpperInvariant();
        var sessions = await LoadLiveSessionsAsync(null, null, null, ct);
        var session = sessions.FirstOrDefault(s => s.SessionKind == kind && s.SessionId == sessionId)
            ?? throw new NotFoundException("Session", sessionId);

        var myRoles = RolesForActorInSession(actor, session);
        var staffInScope = IsStaffInScope(actor, session);
        var isMemberOrStaff = myRoles.Count > 0 || staffInScope;
        if (!isMemberOrStaff)
            throw new ForbiddenException("Bạn không có quyền xem bảng điểm danh của phiên này.");

        var canMark = staffInScope
            || myRoles.Contains("COUNCIL_MEMBER")
            || myRoles.Contains("REVIEWER");

        var saved = await SafeOptionalTableAsync(
            () => db.Set<CampusSessionAttendance>().AsNoTracking()
                .Where(a => a.SessionKind == kind && a.SessionId == sessionId)
                .ToDictionaryAsync(a => a.UserId, ct),
            new Dictionary<long, CampusSessionAttendance>());

        // Sync official core AI-PMS defense absences (dbo.student_defense_absences) for DEFENSE sessions
        var coreAbsences = kind == "DEFENSE"
            ? await db.Set<StudentDefenseAbsence>().AsNoTracking()
                .Where(a => a.ProjectId == session.ProjectId && a.RevokedAt == null)
                .ToDictionaryAsync(a => a.StudentId, ct)
            : new Dictionary<long, StudentDefenseAbsence>();

        var councilRows = session.Evaluators.Select(ev =>
        {
            saved.TryGetValue(ev.UserId, out var rec);
            return new CampusAttendeeRowDto(
                ev.UserId, ev.FullName, null, false, ev.Role,
                kind == "DEFENSE" ? "COUNCIL_MEMBER" : "REVIEWER",
                rec?.Status ?? "PENDING",
                rec?.CheckedInAt is DateTime dt ? ToVietnam(dt).ToString("HH:mm") : null,
                rec?.Note ?? "");
        }).ToArray();

        var studentRows = session.GroupMembers.Select(st =>
        {
            saved.TryGetValue(st.UserId, out var rec);
            coreAbsences.TryGetValue(st.UserId, out var coreAbs);

            var effectiveStatus = coreAbs is not null
                ? "ABSENT"
                : rec?.Status ?? "PENDING";
            var effectiveTime = coreAbs is not null
                ? ToVietnam(coreAbs.RecordedAt).ToString("HH:mm")
                : rec?.CheckedInAt is DateTime dt ? ToVietnam(dt).ToString("HH:mm") : null;
            var effectiveNote = coreAbs is not null
                ? $"Vắng bảo vệ (AI-PMS): {coreAbs.Reason}"
                : rec?.Note ?? "";

            return new CampusAttendeeRowDto(
                st.UserId, st.FullName, st.StudentCode, st.IsLeader, null,
                "STUDENT",
                effectiveStatus,
                effectiveTime,
                effectiveNote);
        }).ToArray();

        var presentCouncil = councilRows.Count(c => c.Status is "PRESENT" or "LATE");
        var quorumReq = Math.Max(1, (int)Math.Ceiling(councilRows.Length * 2.0 / 3.0));
        var summary = new CampusAttendanceSummaryDto(
            TotalStudents: studentRows.Length,
            PresentStudents: studentRows.Count(s => s.Status == "PRESENT"),
            LateStudents: studentRows.Count(s => s.Status == "LATE"),
            AbsentStudents: studentRows.Count(s => s.Status == "ABSENT"),
            TotalCouncil: councilRows.Length,
            PresentCouncil: presentCouncil,
            QuorumRequired: quorumReq,
            QuorumMet: councilRows.Length > 0 && presentCouncil >= quorumReq);

        return new CampusAttendanceRosterDto(kind, sessionId, session.RoomCode, canMark, summary, councilRows, studentRows);
    }

    public async Task<CampusAttendanceRosterDto> MarkSessionAttendanceAsync(
        string sessionKind,
        long sessionId,
        MarkCampusAttendanceRequest request,
        CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        var kind = sessionKind.Trim().ToUpperInvariant();
        var currentRoster = await GetSessionAttendanceAsync(kind, sessionId, ct);
        if (!currentRoster.CanMarkAttendance)
            throw new ForbiddenException("Chỉ thành viên Hội đồng hoặc Cán bộ Bộ môn mới được điểm danh tại phòng.");

        await EnsureOptionalTablesExistAsync(ct);

        var validStatuses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PENDING", "PRESENT", "LATE", "ABSENT", "EXCUSED" };
        var allowedUserIds = currentRoster.CouncilAttendees.Select(c => c.UserId)
            .Concat(currentRoster.StudentAttendees.Select(s => s.UserId))
            .ToHashSet();

        foreach (var entry in request.Entries)
        {
            if (!allowedUserIds.Contains(entry.UserId))
                throw new ValidationException(new Dictionary<string, string[]> { ["userId"] = ["Người dùng không thuộc danh sách hội đồng hoặc nhóm sinh viên của phiên này."] });

            var st = (entry.Status ?? "PENDING").Trim().ToUpperInvariant();
            if (!validStatuses.Contains(st))
                throw new ValidationException(new Dictionary<string, string[]> { ["status"] = ["Trạng thái điểm danh không hợp lệ."] });

            var existing = await db.Set<CampusSessionAttendance>()
                .SingleOrDefaultAsync(a => a.SessionKind == kind && a.SessionId == sessionId && a.UserId == entry.UserId, ct);

            if (existing is null)
            {
                db.Add(new CampusSessionAttendance
                {
                    SessionKind = kind,
                    SessionId = sessionId,
                    RoomCode = currentRoster.RoomCode,
                    UserId = entry.UserId,
                    AttendeeType = entry.AttendeeType.Trim().ToUpperInvariant(),
                    Status = st,
                    Note = entry.Note?.Trim() ?? "",
                    CheckedInAt = st == "PENDING" ? null : UtcNow,
                    CheckedInBy = actor.UserId,
                    UpdatedAt = UtcNow,
                });
            }
            else
            {
                existing.Status = st;
                existing.Note = entry.Note?.Trim() ?? existing.Note;
                existing.CheckedInAt = st == "PENDING" ? null : UtcNow;
                existing.CheckedInBy = actor.UserId;
                existing.UpdatedAt = UtcNow;
            }
        }

        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(new(actor.UserId, "CAMPUS3D_ATTENDANCE_MARKED", kind, sessionId, new Dictionary<string, object?> { ["entriesCount"] = request.Entries.Count }), ct);
        return await GetSessionAttendanceAsync(kind, sessionId, ct);
    }

    public async Task<CampusEquipmentItemDto> AddRoomEquipmentAsync(string roomIdOrCode, SaveCampusEquipmentRequest request, CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        if (!actor.IsDepartmentStaff && !actor.IsAdmin)
            throw new ForbiddenException("Chỉ Cán bộ Bộ môn hoặc Quản trị viên mới được thêm thiết bị phòng.");

        var rooms = await LoadResolvedRoomsAsync(ct);
        var room = FindRoom(rooms, roomIdOrCode) ?? throw new NotFoundException("Room", roomIdOrCode);
        if (string.IsNullOrWhiteSpace(request.Name) || request.Quantity < 1)
            throw new ValidationException(new Dictionary<string, string[]> { ["equipment"] = ["Tên thiết bị và số lượng hợp lệ là bắt buộc."] });

        await EnsureOptionalTablesExistAsync(ct);
        var row = new CampusRoomEquipment
        {
            RoomCode = room.Code,
            RoomId = room.DbRoomId,
            Name = request.Name.Trim(),
            Category = string.IsNullOrWhiteSpace(request.Category) ? "GENERAL" : request.Category.Trim().ToUpperInvariant(),
            Quantity = request.Quantity,
            Status = request.Status is "WORKING" or "MAINTENANCE" or "BROKEN" ? request.Status : "WORKING",
            Notes = request.Notes?.Trim() ?? "",
            ReportedBy = actor.UserId,
            LastCheckedAt = UtcNow,
            UpdatedAt = UtcNow,
        };
        db.Add(row);
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(new(actor.UserId, "CAMPUS3D_EQUIPMENT_ADDED", "ROOM", room.DbRoomId ?? 0, new Dictionary<string, object?> { ["roomCode"] = room.Code, ["name"] = row.Name }), ct);
        return new CampusEquipmentItemDto(row.Id, row.RoomCode, row.Name, row.Category, row.Quantity, row.Status, row.Notes, ToVietnam(UtcNow).ToString("dd/MM/yyyy HH:mm"));
    }

    public async Task<CampusEquipmentItemDto> UpdateRoomEquipmentAsync(string roomIdOrCode, long equipmentId, UpdateCampusEquipmentRequest request, CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        if (!actor.IsLecturer && !actor.IsDepartmentStaff && !actor.IsAdmin)
            throw new ForbiddenException("Sinh viên không có quyền cập nhật trạng thái thiết bị phòng.");

        var rooms = await LoadResolvedRoomsAsync(ct);
        var room = FindRoom(rooms, roomIdOrCode) ?? throw new NotFoundException("Room", roomIdOrCode);
        await EnsureOptionalTablesExistAsync(ct);

        CampusRoomEquipment? row;
        if (equipmentId < 0)
        {
            // Materialize default template equipment into DB when lecturer reports an issue on a default item
            var tpl = CampusArchitectureCatalog.DefaultEquipmentForRoom(room).FirstOrDefault(e => e.Id == equipmentId)
                ?? throw new NotFoundException("Equipment", equipmentId);
            row = new CampusRoomEquipment
            {
                RoomCode = room.Code,
                RoomId = room.DbRoomId,
                Name = request.Name?.Trim() ?? tpl.Name,
                Category = request.Category?.Trim().ToUpperInvariant() ?? tpl.Category,
                Quantity = request.Quantity ?? tpl.Quantity,
                Status = request.Status ?? tpl.Status,
                Notes = request.Notes?.Trim() ?? "",
                ReportedBy = actor.UserId,
                LastCheckedAt = UtcNow,
                UpdatedAt = UtcNow,
            };
            db.Add(row);
        }
        else
        {
            row = await db.Set<CampusRoomEquipment>().SingleOrDefaultAsync(
                e => e.Id == equipmentId && e.RoomCode == room.Code, ct)
                ?? throw new NotFoundException("Equipment", equipmentId);
            if (!string.IsNullOrWhiteSpace(request.Name)) row.Name = request.Name.Trim();
            if (!string.IsNullOrWhiteSpace(request.Category)) row.Category = request.Category.Trim().ToUpperInvariant();
            if (request.Quantity is > 0) row.Quantity = request.Quantity.Value;
            if (request.Status is "WORKING" or "MAINTENANCE" or "BROKEN") row.Status = request.Status;
            if (request.Notes is not null) row.Notes = request.Notes.Trim();
            row.ReportedBy = actor.UserId;
            row.LastCheckedAt = UtcNow;
            row.UpdatedAt = UtcNow;
        }

        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(new(actor.UserId, "CAMPUS3D_EQUIPMENT_UPDATED", "ROOM_EQUIPMENT", row.Id, new Dictionary<string, object?> { ["roomCode"] = room.Code, ["status"] = row.Status }), ct);
        return new CampusEquipmentItemDto(row.Id, row.RoomCode, row.Name, row.Category, row.Quantity, row.Status, row.Notes, ToVietnam(UtcNow).ToString("dd/MM/yyyy HH:mm"));
    }

    public async Task DeleteRoomEquipmentAsync(string roomIdOrCode, long equipmentId, CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        if (!actor.IsDepartmentStaff && !actor.IsAdmin)
            throw new ForbiddenException("Chỉ Cán bộ Bộ môn hoặc Quản trị viên mới được xóa thiết bị.");

        var rooms = await LoadResolvedRoomsAsync(ct);
        var room = FindRoom(rooms, roomIdOrCode) ?? throw new NotFoundException("Room", roomIdOrCode);
        await EnsureOptionalTablesExistAsync(ct);
        var row = await db.Set<CampusRoomEquipment>().SingleOrDefaultAsync(
            e => e.Id == equipmentId && e.RoomCode == room.Code, ct)
            ?? throw new NotFoundException("Equipment", equipmentId);
        db.Remove(row);
        await db.SaveChangesAsync(ct);
    }

    public async Task<CampusRoomSummaryDto> AdminSaveRoomSpatialAsync(string roomIdOrCode, SaveCampusRoomSpatialRequest request, CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        if (!actor.IsAdmin)
            throw new ForbiddenException("Chỉ Quản trị viên (ADMIN) mới có quyền hiệu chỉnh không gian 3D của phòng.");

        if ((request.Width.HasValue && (request.Width.Value < 1.5 || request.Width.Value > 40))
            || (request.Depth.HasValue && (request.Depth.Value < 1.5 || request.Depth.Value > 40)))
            throw new ValidationException(new Dictionary<string, string[]> { ["dimensions"] = ["Chiều rộng và chiều sâu phòng phải nằm trong khoảng 1.5m đến 40m."] });

        string? normalizedAsset = null;
        if (request.ModelAssetCode is not null)
        {
            if (string.IsNullOrWhiteSpace(request.ModelAssetCode))
            {
                normalizedAsset = "";
            }
            else
            {
                normalizedAsset = CampusArchitectureCatalog.NormalizeAssetCode(request.ModelAssetCode)
                    ?? throw new ValidationException(new Dictionary<string, string[]> { ["modelAssetCode"] = [$"Mã mô hình nội thất GLB không hợp lệ: {request.ModelAssetCode}"] });
            }
        }

        var rooms = await LoadResolvedRoomsAsync(ct);
        var room = FindRoom(rooms, roomIdOrCode) ?? throw new NotFoundException("Room", roomIdOrCode);
        await EnsureOptionalTablesExistAsync(ct);

        var row = await db.Set<CampusRoomSpatial>().SingleOrDefaultAsync(s => s.RoomCode == room.Code, ct);
        if (row is null)
        {
            row = new CampusRoomSpatial
            {
                RoomId = room.DbRoomId,
                RoomCode = room.Code,
                BuildingCode = room.BuildingCode,
                FloorNumber = room.FloorNumber,
                RoomType = request.RoomType ?? room.RoomType,
                PosX = request.PosX ?? room.PosX,
                PosY = room.PosY,
                PosZ = request.PosZ ?? room.PosZ,
                Width = request.Width ?? room.Width,
                Depth = request.Depth ?? room.Depth,
                Height = room.Height,
                RotationY = room.RotationY,
                DoorX = request.DoorX ?? room.DoorX,
                DoorZ = request.DoorZ ?? room.DoorZ,
                ModelAssetCode = normalizedAsset ?? room.ModelAssetCode,
                VerificationStatus = request.VerificationStatus ?? "verified",
                SourceReference = request.SourceReference ?? room.SourceReference,
                Version = 1,
                UpdatedBy = actor.UserId,
                UpdatedAt = UtcNow,
            };
            db.Add(row);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(request.RoomType)) row.RoomType = request.RoomType.Trim();
            if (request.PosX.HasValue) row.PosX = request.PosX.Value;
            if (request.PosZ.HasValue) row.PosZ = request.PosZ.Value;
            if (request.Width is >= 1.5 and <= 40) row.Width = request.Width.Value;
            if (request.Depth is >= 1.5 and <= 40) row.Depth = request.Depth.Value;
            if (request.DoorX.HasValue) row.DoorX = request.DoorX.Value;
            if (request.DoorZ.HasValue) row.DoorZ = request.DoorZ.Value;
            if (normalizedAsset is not null) row.ModelAssetCode = normalizedAsset;
            if (request.VerificationStatus is "verified" or "design_reference" or "demo" or "missing")
                row.VerificationStatus = request.VerificationStatus;
            if (!string.IsNullOrWhiteSpace(request.SourceReference)) row.SourceReference = request.SourceReference.Trim();
            row.Version++;
            row.UpdatedBy = actor.UserId;
            row.UpdatedAt = UtcNow;
        }

        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(new(actor.UserId, "CAMPUS3D_SPATIAL_UPDATED", "ROOM_SPATIAL", row.Id, new Dictionary<string, object?> { ["roomCode"] = room.Code, ["version"] = row.Version }), ct);

        var detail = await GetRoomDetailAsync(room.Code, null, null, null, ct);
        return detail.Summary;
    }

    public async Task<CampusRoomImageDto> AdminAddRoomImageAsync(string roomIdOrCode, AddCampusRoomImageRequest request, CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        if (!actor.IsAdmin)
            throw new ForbiddenException("Chỉ Quản trị viên (ADMIN) mới được thêm ảnh thực tế phòng.");
        if (!IsSafeImageUrl(request.Url))
            throw new ValidationException(new Dictionary<string, string[]> { ["url"] = ["Đường dẫn ảnh không hợp lệ (chỉ chấp nhận đường dẫn tương đối /assets/... hoặc https:// / http://)."] });

        var rooms = await LoadResolvedRoomsAsync(ct);
        var room = FindRoom(rooms, roomIdOrCode) ?? throw new NotFoundException("Room", roomIdOrCode);
        await EnsureOptionalTablesExistAsync(ct);

        var row = new CampusRoomImage
        {
            RoomCode = room.Code,
            RoomId = room.DbRoomId,
            Url = request.Url.Trim(),
            Caption = request.Caption?.Trim() ?? "",
            CameraAngle = string.IsNullOrWhiteSpace(request.CameraAngle) ? "front" : request.CameraAngle.Trim(),
            SourceReference = string.IsNullOrWhiteSpace(request.SourceReference) ? "Campus Survey" : request.SourceReference.Trim(),
            VerificationStatus = request.VerificationStatus is "verified" or "design_reference" or "demo" or "missing" ? request.VerificationStatus : "verified",
            Is360Equirectangular = request.Is360Equirectangular,
            UploadedBy = actor.UserId,
            CreatedAt = UtcNow,
        };
        db.Add(row);
        await db.SaveChangesAsync(ct);
        return new CampusRoomImageDto(row.Id, row.RoomCode, row.Url, row.Caption, row.CameraAngle, row.SourceReference, row.VerificationStatus, row.Is360Equirectangular, row.CreatedAt.ToString("O"));
    }

    public async Task AdminDeleteRoomImageAsync(string roomIdOrCode, long imageId, CancellationToken ct)
    {
        var actor = await GetActorAsync(ct);
        if (!actor.IsAdmin)
            throw new ForbiddenException("Chỉ Quản trị viên (ADMIN) mới được xóa ảnh phòng.");

        var rooms = await LoadResolvedRoomsAsync(ct);
        var room = FindRoom(rooms, roomIdOrCode) ?? throw new NotFoundException("Room", roomIdOrCode);
        await EnsureOptionalTablesExistAsync(ct);
        var row = await db.Set<CampusRoomImage>().SingleOrDefaultAsync(
            i => i.Id == imageId && i.RoomCode == room.Code, ct)
            ?? throw new NotFoundException("RoomImage", imageId);
        db.Remove(row);
        await db.SaveChangesAsync(ct);
    }
}
