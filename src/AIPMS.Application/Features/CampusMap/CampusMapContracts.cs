namespace AIPMS.Application.Features.CampusMap;

public sealed record CampusReferencePhotoDto(
    string Id,
    string Url,
    string Title,
    string Source,
    string Status,
    string Note);

public sealed record CampusSemesterOptionDto(
    long Id,
    string Code,
    string Name,
    bool IsActive);

public sealed record CampusPeriodOptionDto(
    long Id,
    long SemesterId,
    string Code,
    string Name,
    string PeriodType,
    bool EnableDefenseRoomScheduling);

public sealed record CampusDepartmentOptionDto(
    long Id,
    string Code,
    string Name);

public sealed record CampusOverviewDto(
    string CampusId,
    string Code,
    string Name,
    string Address,
    string Timezone,
    string TodayHoChiMinh,
    bool RoomSchedulingEnabledInActivePeriod,
    IReadOnlyList<string> ActorRoles,
    string ActorFullName,
    string? ActorEmail,
    long? ActorDepartmentId,
    IReadOnlyList<CampusSemesterOptionDto> Semesters,
    IReadOnlyList<CampusPeriodOptionDto> Periods,
    IReadOnlyList<CampusDepartmentOptionDto> Departments,
    IReadOnlyList<CampusReferencePhotoDto> ReferencePhotos,
    string DataDisclaimer);

public sealed record CampusBuildingDto(
    string Id,
    string Code,
    string Name,
    string Description,
    int DesignFloorCount,
    double[] Position,
    double RotationY,
    double[] Footprint,
    double Height,
    string ModelNodeId,
    string VerificationStatus,
    int TotalRooms,
    int ActiveRooms,
    int MyAssignedRoomCount,
    int ConflictRoomCount,
    int ScheduledRoomCount);

public sealed record CampusCorridorDto(
    string Id,
    double X,
    double Z,
    double Width,
    double Depth,
    string Label);

public sealed record CampusLandmarkDto(
    string Id,
    string Type,
    string Label,
    double X,
    double Z,
    double Width,
    double Depth);

public sealed record CampusFloorDto(
    string Id,
    string BuildingId,
    string BuildingCode,
    int FloorNumber,
    string Code,
    string Name,
    double ElevationM,
    double FloorHeightM,
    double SlabOffsetX,
    double SlabOffsetZ,
    double SlabW,
    double SlabD,
    bool HasAtrium,
    bool IsGreenTerrace,
    string FacadeStyle,
    string ModelNodeId,
    string VerificationStatus,
    IReadOnlyList<CampusCorridorDto> Corridors,
    IReadOnlyList<CampusLandmarkDto> Landmarks,
    int RoomCount,
    int MyAssignedCount,
    int ConflictCount,
    int ScheduledCount);

public sealed record CampusRoomStatusDto(
    string OperationalState,
    string ScheduleState,
    string AssignmentState,
    bool HasConflict,
    int ConflictCount,
    IReadOnlyList<string> UserRolesInRoom,
    int ActiveScheduleCount);

public sealed record CampusRoomSummaryDto(
    string Id,
    long? DbRoomId,
    string FloorId,
    string BuildingId,
    string BuildingCode,
    int FloorNumber,
    string Code,
    string Name,
    string RoomType,
    int Capacity,
    string OperationalStatus,
    string? RoomClusterType,
    double[] Position,
    double[] Dimensions,
    double RotationY,
    double[] DoorOffset,
    string ModelNodeId,
    string? ModelAssetCode,
    string? ModelAssetUrl,
    string VerificationStatus,
    string SourceReference,
    int ImageCount,
    int Version,
    CampusRoomStatusDto Status);

public sealed record CampusGroupMemberDto(
    long UserId,
    string FullName,
    string? StudentCode,
    bool IsLeader);

public sealed record CampusEvaluatorMemberDto(
    long UserId,
    string FullName,
    string Role);

public sealed record CampusSessionCardDto(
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
    string? CommitteeName,
    string GateCode,
    string GateLabel,
    string Date,
    string StartTime,
    string EndTime,
    string StartAtIso,
    string EndAtIso,
    string Status,
    string ConcurrencyToken,
    bool IsAssignedToCurrentUser,
    IReadOnlyList<string> CurrentUserRoles,
    IReadOnlyList<CampusGroupMemberDto> GroupMembers,
    IReadOnlyList<CampusEvaluatorMemberDto> Evaluators);

public sealed record CampusEquipmentItemDto(
    long Id,
    string RoomCode,
    string Name,
    string Category,
    int Quantity,
    string Status,
    string Notes,
    string? LastCheckedAt);

public sealed record CampusEquipmentReadinessDto(
    bool Ready,
    int WorkingCount,
    int MaintenanceCount,
    int BrokenCount,
    IReadOnlyList<string> Issues);

public sealed record CampusRoomImageDto(
    long Id,
    string RoomCode,
    string Url,
    string Caption,
    string CameraAngle,
    string SourceReference,
    string VerificationStatus,
    bool Is360Equirectangular,
    string CreatedAt);

public sealed record CampusRoomDetailDto(
    CampusRoomSummaryDto Summary,
    string BuildingName,
    string FloorName,
    IReadOnlyList<CampusSessionCardDto> Sessions,
    IReadOnlyList<CampusEquipmentItemDto> Equipment,
    CampusEquipmentReadinessDto EquipmentReadiness,
    IReadOnlyList<CampusRoomImageDto> Images,
    bool CanManageSchedule,
    bool CanReportEquipment,
    bool CanManageEquipment,
    bool CanEditSpatial);

public sealed record CampusSearchRoomHitDto(
    string Id,
    long? DbRoomId,
    string Code,
    string Name,
    string RoomType,
    int Capacity,
    string OperationalStatus,
    string FloorId,
    int FloorNumber,
    string BuildingId,
    string BuildingCode,
    string BuildingName,
    bool Has3DInterior,
    CampusRoomStatusDto Status);

public sealed record CampusMyAssignmentItemDto(
    string SessionKey,
    string SessionKind,
    long SessionId,
    string RoomId,
    string RoomCode,
    string RoomName,
    string BuildingId,
    string BuildingCode,
    string BuildingName,
    string FloorId,
    int FloorNumber,
    long ProjectId,
    string ProjectCode,
    string ProjectTitle,
    string? TeamCode,
    string? CommitteeName,
    string? SupervisorName,
    string GateLabel,
    string Date,
    string StartTime,
    string EndTime,
    string Status,
    IReadOnlyList<string> MyRoles,
    IReadOnlyList<CampusGroupMemberDto> GroupMembers);

public sealed record CampusMyAssignmentsDto(
    string UserState,
    bool RoomSchedulingEnabled,
    string? TeamCode,
    string? TeamName,
    string? ProjectCode,
    string? ProjectTitle,
    string? SupervisorName,
    IReadOnlyList<CampusMyAssignmentItemDto> Assignments,
    CampusMyAssignmentItemDto? PrimaryAssignment);

public sealed record CampusConflictSessionRefDto(
    string SessionKey,
    string SessionKind,
    long SessionId,
    string Title,
    string ProjectCode,
    string StartTime,
    string EndTime,
    string ConcurrencyToken);

public sealed record CampusSuggestedFreeRoomDto(
    string Id,
    long DbRoomId,
    string Code,
    string Name,
    int Capacity,
    string BuildingCode,
    int FloorNumber);

public sealed record CampusConflictItemDto(
    string Id,
    string RoomId,
    long? DbRoomId,
    string RoomCode,
    string RoomName,
    string BuildingId,
    string BuildingCode,
    string FloorId,
    int FloorNumber,
    string Date,
    CampusConflictSessionRefDto SessionA,
    CampusConflictSessionRefDto SessionB,
    IReadOnlyList<CampusSuggestedFreeRoomDto> SuggestedFreeRooms);

public sealed record CampusNavStartPointDto(
    string Id,
    string Code,
    string Label,
    string NodeType,
    string? BuildingId,
    string? FloorId,
    string? RoomId,
    string? RoomCode,
    string? QrCode,
    double[] Position,
    bool IsAccessible);

public sealed record CampusNavStepDto(
    int StepNumber,
    string NodeId,
    string Label,
    string NodeType,
    string? BuildingId,
    string? FloorId,
    string? EdgeTypeFromPrev,
    string Maneuver,
    double DistanceFromPrevM,
    string Instruction,
    double[] Position);

public sealed record CampusNavAlternativeDto(
    string Profile,
    string Label,
    string Badge,
    double TotalDistanceM,
    int EstimatedMinutes,
    int EstimatedSeconds,
    bool UsedElevator,
    bool UsedSkybridge);

public sealed record CampusRouteResultDto(
    bool Found,
    string Algorithm,
    string RouteProfile,
    double TotalDistanceM,
    int EstimatedMinutes,
    int EstimatedSeconds,
    int FloorTransitions,
    bool UsedElevator,
    bool UsedSkybridge,
    string? StartNodeLabel,
    string? TargetNodeLabel,
    IReadOnlyList<CampusNavStepDto> Steps,
    IReadOnlyList<CampusNavStepDto> PathPoints,
    IReadOnlyList<CampusNavAlternativeDto> Alternatives,
    string? Reason = null);

public sealed record CampusNavigationResponseDto(
    IReadOnlyList<CampusNavStartPointDto> StartPoints,
    CampusRouteResultDto? Route);

public sealed record CampusAttendeeRowDto(
    long UserId,
    string FullName,
    string? StudentCode,
    bool IsLeader,
    string? CouncilRole,
    string AttendeeType,
    string Status,
    string? CheckedInAt,
    string Note);

public sealed record CampusAttendanceSummaryDto(
    int TotalStudents,
    int PresentStudents,
    int LateStudents,
    int AbsentStudents,
    int TotalCouncil,
    int PresentCouncil,
    int QuorumRequired,
    bool QuorumMet);

public sealed record CampusAttendanceRosterDto(
    string SessionKind,
    long SessionId,
    string RoomCode,
    bool CanMarkAttendance,
    CampusAttendanceSummaryDto Summary,
    IReadOnlyList<CampusAttendeeRowDto> CouncilAttendees,
    IReadOnlyList<CampusAttendeeRowDto> StudentAttendees);

public sealed record MarkCampusAttendanceEntryRequest(
    long UserId,
    string AttendeeType,
    string Status,
    string? Note = null);

public sealed record MarkCampusAttendanceRequest(
    IReadOnlyList<MarkCampusAttendanceEntryRequest> Entries);

public sealed record SaveCampusEquipmentRequest(
    string Name,
    string Category,
    int Quantity,
    string Status = "WORKING",
    string? Notes = null);

public sealed record UpdateCampusEquipmentRequest(
    string? Name = null,
    string? Category = null,
    int? Quantity = null,
    string? Status = null,
    string? Notes = null);

public sealed record ResolveCampusConflictRequest(
    string SessionKind,
    long SessionId,
    string Action,
    long? TargetDbRoomId = null,
    string? ConcurrencyToken = null,
    string? Reason = null);

public sealed record SaveCampusRoomSpatialRequest(
    string? RoomType = null,
    double? PosX = null,
    double? PosZ = null,
    double? Width = null,
    double? Depth = null,
    double? DoorX = null,
    double? DoorZ = null,
    string? ModelAssetCode = null,
    string? VerificationStatus = null,
    string? SourceReference = null);

public sealed record AddCampusRoomImageRequest(
    string Url,
    string Caption,
    string CameraAngle = "front",
    string SourceReference = "Campus Survey",
    string VerificationStatus = "verified",
    bool Is360Equirectangular = false);
