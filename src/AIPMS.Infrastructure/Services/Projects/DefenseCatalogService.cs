using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.AcademicTracking;
using AIPMS.Application.Features.AcademicTracking.Abstractions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.Projects;

internal sealed class DefenseCatalogService(AipmsDbContext db, ICurrentUser current, IAuditTrail audit,
    TimeProvider clock) : IDefenseCatalogService
{
    private long Actor => current.IsAuthenticated && current.UserId.HasValue ? current.UserId.Value : throw new UnauthorizedException();
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);
    private static readonly HashSet<string> ValidClusterTypes = new(StringComparer.OrdinalIgnoreCase) { "IT", "MKT", "INTERDISCIPLINARY", "GENERAL" };
    internal static IReadOnlyList<string> ParseEquipmentTags(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        try
        {
            var parsed = System.Text.Json.JsonSerializer.Deserialize<string[]>(raw);
            return parsed is null ? [] : parsed.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToArray();
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }
    private static RoomDto Dto(Room room) => new(room.Id, room.Code, room.Building, room.Floor, room.Capacity,
        room.Status, room.ConcurrencyToken.ToString("N"), room.RoomClusterType, room.EquipmentTagsJson,
        ParseEquipmentTags(room.EquipmentTagsJson));
    private static DateTimeOffset Local(DateTime value) => new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)).ToOffset(VietnamOffset);

    private async Task<(bool Admin, bool Staff, long? OrganizationId, long? DepartmentId)> User(CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == Actor && u.Status == "ACTIVE")
            .Select(u => new { u.DepartmentId,
                OrganizationId = u.Department == null ? (long?)null : u.Department.OrganizationId,
                ActiveDepartment = u.Department != null && u.Department.IsActive && u.Department.Organization.IsActive,
                Admin = u.UserRoleUsers.Any(r => r.Role.Code == "ADMIN"),
                Staff = u.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF") })
            .SingleOrDefaultAsync(ct) ?? throw new ForbiddenException();
        if (!user.Admin && !user.ActiveDepartment) throw new ForbiddenException();
        return (user.Admin, user.Staff, user.OrganizationId, user.DepartmentId);
    }
    private async Task Staff(CancellationToken ct)
    {
        var user = await User(ct);
        if (!user.Admin && !user.Staff) throw new ForbiddenException("Room management requires staff authority.");
    }
    private async Task<(bool Admin, bool Staff, long? DepartmentId)> PeriodStaff(long periodId, CancellationToken ct)
    {
        var organizationId = await db.ProjectPeriods.AsNoTracking().Where(p => p.Id == periodId)
            .Select(p => (long?)p.AcademicSemester.OrganizationId).SingleOrDefaultAsync(ct)
            ?? throw new NotFoundException("ProjectPeriod", periodId);
        var user = await User(ct);
        if (!user.Staff)
        {
            throw new ForbiddenException(
                user.Admin
                    ? "Platform administrators without DEPARTMENT_STAFF authority cannot access academic defense scheduling."
                    : "The project period is outside the actor's staff scope.",
                user.Admin ? WorkflowErrorCodes.AdminNotAcademicAuthority : WorkflowErrorCodes.ScopeAccessDenied);
        }
        if (user.OrganizationId != organizationId)
            throw new ForbiddenException("The project period is outside the actor's staff scope.", WorkflowErrorCodes.ScopeAccessDenied);
        return (user.Admin, user.Staff, user.DepartmentId);
    }
    private static void Validate(SaveRoomRequest input)
    {
        if (string.IsNullOrWhiteSpace(input.Code) || input.Code.Trim().Length > 50
            || string.IsNullOrWhiteSpace(input.Building) || input.Building.Trim().Length > 50
            || input.Floor is < 0 or > 100 || input.Capacity is < 1 or > 10000
            || input.Status is not ("ACTIVE" or "MAINTENANCE" or "INACTIVE"))
            throw new ValidationException(new Dictionary<string, string[]> { ["room"] = ["A valid code, building, floor, capacity and status are required."] });
        if (!string.IsNullOrWhiteSpace(input.RoomClusterType) && !ValidClusterTypes.Contains(input.RoomClusterType.Trim()))
            throw new ValidationException(new Dictionary<string, string[]> { ["roomClusterType"] = ["RoomClusterType must be IT, MKT, INTERDISCIPLINARY, or GENERAL."] });
        if (input.EquipmentTags is not null)
        {
            if (input.EquipmentTags.Any(t => string.IsNullOrWhiteSpace(t)))
                throw new ValidationException(new Dictionary<string, string[]> { ["equipmentTags"] = ["EquipmentTags must contain only non-empty strings."] });
            var serialized = System.Text.Json.JsonSerializer.Serialize(input.EquipmentTags.Select(t => t.Trim()).ToArray());
            if (serialized.Length > 1000)
                throw new ValidationException(new Dictionary<string, string[]> { ["equipmentTags"] = ["Serialized EquipmentTags must not exceed 1000 characters."] });
        }
        if (!string.IsNullOrWhiteSpace(input.EquipmentTagsJson))
        {
            var raw = input.EquipmentTagsJson.Trim();
            if (raw.Length > 1000)
                throw new ValidationException(new Dictionary<string, string[]> { ["equipmentTagsJson"] = ["EquipmentTagsJson must not exceed 1000 characters."] });
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array
                    || doc.RootElement.EnumerateArray().Any(e => e.ValueKind != System.Text.Json.JsonValueKind.String))
                    throw new ValidationException(new Dictionary<string, string[]> { ["equipmentTagsJson"] = ["EquipmentTagsJson must be a JSON array of strings."] });
            }
            catch (System.Text.Json.JsonException)
            {
                throw new ValidationException(new Dictionary<string, string[]> { ["equipmentTagsJson"] = ["EquipmentTagsJson must be valid JSON."] });
            }
        }
    }

    private static string? NormalizeClusterType(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? null : raw.Trim().ToUpperInvariant();

    private static string? ResolveEquipmentTagsJson(SaveRoomRequest input)
    {
        if (input.EquipmentTags is not null)
            return System.Text.Json.JsonSerializer.Serialize(input.EquipmentTags.Select(t => t.Trim()).ToArray());
        return string.IsNullOrWhiteSpace(input.EquipmentTagsJson) ? null : input.EquipmentTagsJson.Trim();
    }
    private static void Token(Guid actual, string? input)
    {
        if (!Guid.TryParse(input, out var value) || value != actual)
            throw new ConflictException("The room changed; reload before retrying.", "ROOM_STALE");
    }
    private async Task ScheduleLock(CancellationToken ct)
    {
        var result = await db.Database.SqlQueryRaw<int>("DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=N'AI_PMS_DEFENSE_SCHEDULE', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=10000; SELECT @r AS Value;").ToListAsync(ct);
        if (result.Single() < 0) throw new ConflictException("The room catalog is busy; retry.", "ROOM_CATALOG_BUSY");
    }
    public async Task<IReadOnlyList<RoomDto>> Rooms(string? building, string? status, int? minCapacity, CancellationToken ct)
    {
        await User(ct);
        if (minCapacity is < 1 || status is not null and not ("ACTIVE" or "MAINTENANCE" or "INACTIVE"))
            throw new ValidationException(new Dictionary<string, string[]> { ["room"] = ["Invalid room filter."] });
        var query = db.Set<Room>().AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(building)) query = query.Where(r => r.Building == building.Trim());
        if (status is not null) query = query.Where(r => r.Status == status);
        if (minCapacity.HasValue) query = query.Where(r => r.Capacity >= minCapacity);
        return (await query.OrderBy(r => r.Building).ThenBy(r => r.Floor).ThenBy(r => r.Code).ToArrayAsync(ct)).Select(Dto).ToArray();
    }
    public async Task<RoomDto> CreateRoom(SaveRoomRequest input, CancellationToken ct)
    {
        await Staff(ct); Validate(input);
        await using var tx = await db.Database.BeginTransactionAsync(ct); await ScheduleLock(ct);
        var code = input.Code.Trim().ToUpperInvariant();
        if (await db.Set<Room>().AnyAsync(r => r.Code == code, ct)) throw new ConflictException("Room code already exists.", "ROOM_CODE_EXISTS");
        var row = new Room
        {
            Code = code,
            Building = input.Building.Trim(),
            Floor = input.Floor,
            Capacity = input.Capacity,
            Status = input.Status,
            RoomClusterType = NormalizeClusterType(input.RoomClusterType),
            EquipmentTagsJson = ResolveEquipmentTagsJson(input),
            CreatedAt = Now,
            UpdatedAt = Now
        };
        db.Add(row); await db.SaveChangesAsync(ct);
        await audit.RecordAsync(new(Actor, "ROOM_CREATED", "ROOM", row.Id,
            new Dictionary<string, object?> { ["code"] = code }), ct);
        await tx.CommitAsync(ct);
        return Dto(row);
    }
    public async Task<RoomDto> UpdateRoom(long id, SaveRoomRequest input, CancellationToken ct)
    {
        await Staff(ct); Validate(input);
        await using var tx = await db.Database.BeginTransactionAsync(ct); await ScheduleLock(ct);
        var row = await db.Set<Room>().SingleOrDefaultAsync(r => r.Id == id, ct) ?? throw new NotFoundException("Room", id);
        Token(row.ConcurrencyToken, input.ConcurrencyToken);
        var code = input.Code.Trim().ToUpperInvariant();
        if (await db.Set<Room>().AnyAsync(r => r.Code == code && r.Id != id, ct)) throw new ConflictException("Room code already exists.", "ROOM_CODE_EXISTS");
        if (code != row.Code && await db.Set<DefenseSession>().AnyAsync(s => s.RoomId == id, ct))
            throw new ConflictException("A room with defense history cannot be renamed.", "ROOM_HAS_HISTORY");
        if (input.Status != "ACTIVE" && await db.Set<DefenseSession>().AnyAsync(s => s.RoomId == id && s.Status == "SCHEDULED" && s.EndAt > Now, ct))
            throw new ConflictException("Future defenses must be moved before deactivating this room.", "ROOM_HAS_FUTURE_SESSIONS");
        row.Code = code; row.Building = input.Building.Trim(); row.Floor = input.Floor;
        row.Capacity = input.Capacity; row.Status = input.Status;
        row.RoomClusterType = NormalizeClusterType(input.RoomClusterType);
        row.EquipmentTagsJson = ResolveEquipmentTagsJson(input);
        row.UpdatedAt = Now; row.ConcurrencyToken = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        await audit.RecordAsync(new(Actor, "ROOM_UPDATED", "ROOM", id,
            new Dictionary<string, object?> { ["status"] = row.Status, ["code"] = code }), ct);
        await tx.CommitAsync(ct);
        return Dto(row);
    }
    public async Task<RoomDto> DeactivateRoom(long id, string concurrencyToken, CancellationToken ct)
    {
        await Staff(ct);
        var row = await db.Set<Room>().AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct) ?? throw new NotFoundException("Room", id);
        return await UpdateRoom(id, new(row.Code, row.Building, row.Floor, row.Capacity, "INACTIVE", concurrencyToken, row.RoomClusterType, row.EquipmentTagsJson), ct);
    }
    public async Task<IReadOnlyList<PeriodDefenseSessionDto>> PeriodSessions(long periodId, DateOnly? date, CancellationToken ct)
    {
        var actor = await PeriodStaff(periodId, ct);
        var snapshotProjectIds = await db.Set<ProjectRegistrationSnapshot>().AsNoTracking()
            .Where(s => s.ProjectPeriodId == periodId)
            .Select(s => s.ProjectId)
            .Distinct()
            .ToArrayAsync(ct);
        // E2E-42: EVALUATION periods do not own registration snapshots; fall back to all projects in the period's semester.
        if (snapshotProjectIds.Length == 0)
        {
            var semesterId = await db.ProjectPeriods.AsNoTracking()
                .Where(p => p.Id == periodId)
                .Select(p => (long?)p.AcademicSemesterId)
                .SingleOrDefaultAsync(ct);
            if (semesterId.HasValue)
            {
                snapshotProjectIds = await db.Projects.AsNoTracking()
                    .Where(p => p.Team.AcademicSemesterId == semesterId.Value)
                    .Select(p => p.Id)
                    .Distinct()
                    .ToArrayAsync(ct);
            }
        }
        var query = db.Set<DefenseSession>().AsNoTracking().Where(s => snapshotProjectIds.Contains(s.ProjectId));
        if (date.HasValue)
        {
            var start = new DateTimeOffset(date.Value.ToDateTime(TimeOnly.MinValue), VietnamOffset).UtcDateTime;
            var end = start.AddDays(1);
            query = query.Where(s => s.StartAt < end && s.EndAt > start);
        }
        var rows = await query.OrderBy(s => s.StartAt).ThenBy(s => s.Id).ToArrayAsync(ct);
        var ids = rows.Select(r => r.ProjectId).Distinct().ToArray();
        var projectDetails = await db.Projects.AsNoTracking().Where(p => ids.Contains(p.Id))
            .Select(p => new { p.Id, p.Code, p.Title, p.TrackCode, MajorCount = p.ProjectMajors.Count }).ToDictionaryAsync(p => p.Id, ct);
        var committeeIds = rows.Select(r => r.CommitteeId).Distinct().ToArray();
        var committees = await db.Set<DefenseCommittee>().AsNoTracking().Where(c => committeeIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Name }).ToDictionaryAsync(c => c.Id, ct);
        var committeeMembers = await (
            from m in db.Set<DefenseCommitteeMember>().AsNoTracking()
            join u in db.Users.AsNoTracking() on m.UserId equals u.Id
            where committeeIds.Contains(m.CommitteeId)
            orderby m.Role, u.FullName
            select new { m.CommitteeId, m.UserId, u.FullName, m.Role }
        ).ToArrayAsync(ct);
        var evaluatorsByCommittee = committeeMembers
            .GroupBy(m => m.CommitteeId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<PeriodDefenseEvaluatorDto>)g
                    .Select(x => new PeriodDefenseEvaluatorDto(x.UserId, x.FullName, x.Role))
                    .ToArray());
        var roomIds = rows.Where(r => r.RoomId.HasValue).Select(r => r.RoomId!.Value).Distinct().ToArray();
        var rooms = await db.Set<Room>().AsNoTracking().Where(r => roomIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        var scopes = await db.Set<ProjectRegistrationSnapshot>().AsNoTracking().Where(s => ids.Contains(s.ProjectId))
            .Select(s => new { s.ProjectId, s.LeadDepartmentId, s.Id }).ToArrayAsync(ct);
        var leads = scopes.GroupBy(s => s.ProjectId).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.Id).First().LeadDepartmentId);
        return rows.Select(s => {
            var local = Local(s.StartAt);
            var localEnd = Local(s.EndAt);
            var day = DateOnly.FromDateTime(local.Date);
            var proj = projectDetails[s.ProjectId];
            var isInterdisciplinary = string.Equals(proj.TrackCode, "IT_MKT", StringComparison.OrdinalIgnoreCase) || proj.MajorCount > 1;
            var matchedV4 = DefenseSchedulingRules.AllSlotsV4(day, isInterdisciplinary)
                .FirstOrDefault(sl => sl.Start == local && sl.End == localEnd);
            int? slotNumber = matchedV4.SlotNumber > 0 ? matchedV4.SlotNumber : null;
            if (!slotNumber.HasValue)
            {
                var legacyIdx = new[] { new TimeOnly(8, 0), new TimeOnly(9, 30), new TimeOnly(11, 0),
                    new TimeOnly(13, 30), new TimeOnly(15, 0), new TimeOnly(16, 30) }.ToList().IndexOf(TimeOnly.FromDateTime(local.DateTime));
                if (legacyIdx >= 0) slotNumber = legacyIdx + 1;
            }
            return new PeriodDefenseSessionDto(s.Id, s.ProjectId, proj.Code,
                proj.Title, s.CommitteeId, committees[s.CommitteeId].Name,
                s.RoomId, s.RoomId.HasValue && rooms.TryGetValue(s.RoomId.Value, out var room) ? room.Code : s.Room,
                slotNumber, local, localEnd, s.Status, s.ConcurrencyToken.ToString("N"),
                actor.Staff && actor.DepartmentId == leads.GetValueOrDefault(s.ProjectId)
                    && s.Status == "SCHEDULED" && s.StartAt > Now,
                Evaluators: evaluatorsByCommittee.GetValueOrDefault(s.CommitteeId) ?? []);
        }).ToArray();
    }
    public async Task<IReadOnlyList<RoomDto>> AvailableRooms(long periodId, DateOnly date, TimeOnly startAt, TimeOnly endAt, CancellationToken ct)
    {
        await PeriodStaff(periodId, ct);
        if (endAt <= startAt) throw new ValidationException(new Dictionary<string, string[]> { ["time"] = ["End time must follow start time."] });
        var start = new DateTimeOffset(date.ToDateTime(startAt), VietnamOffset).UtcDateTime;
        var end = new DateTimeOffset(date.ToDateTime(endAt), VietnamOffset).UtcDateTime;
        var occupied = db.Set<DefenseSession>().AsNoTracking().Where(s => s.Status == "SCHEDULED" && s.StartAt < end && s.EndAt > start);
        var gateOccupied = db.Set<GateSessionScript>().AsNoTracking().Where(s => s.Mode == "OFFLINE"
            && s.ScheduledStartAt < new DateTimeOffset(end, TimeSpan.Zero)
            && s.ScheduledEndAt > new DateTimeOffset(start, TimeSpan.Zero));
        var rooms = await db.Set<Room>().AsNoTracking().Where(r => r.Status == "ACTIVE"
            && !occupied.Any(s => s.RoomId == r.Id || s.RoomId == null && s.Room == r.Code)
            && !gateOccupied.Any(s => s.RoomId == r.Id))
            .OrderBy(r => r.Building).ThenBy(r => r.Code).ToArrayAsync(ct);
        return rooms.Select(Dto).ToArray();
    }
}
