using System.Threading;
using System.Threading.Tasks;

namespace AIPMS.Application.Features.CampusMap.Abstractions;

public interface ICampusMapService
{
    Task<CampusOverviewDto> GetOverviewAsync(CancellationToken ct);
    Task<IReadOnlyList<CampusBuildingDto>> GetBuildingsAsync(long? semesterId, long? periodId, DateOnly? date, CancellationToken ct);
    Task<IReadOnlyList<CampusFloorDto>> GetFloorsAsync(string buildingId, long? semesterId, long? periodId, DateOnly? date, CancellationToken ct);
    Task<IReadOnlyList<CampusRoomSummaryDto>> GetFloorRoomsAsync(string floorId, long? semesterId, long? periodId, DateOnly? date, CancellationToken ct);
    Task<CampusRoomDetailDto> GetRoomDetailAsync(string roomIdOrCode, long? semesterId, long? periodId, DateOnly? date, CancellationToken ct);
    Task<IReadOnlyList<CampusSearchRoomHitDto>> SearchRoomsAsync(string? query, string? buildingCode, long? semesterId, long? periodId, DateOnly? date, CancellationToken ct);
    Task<CampusMyAssignmentsDto> GetMyAssignmentsAsync(long? semesterId, long? periodId, CancellationToken ct);
    Task<IReadOnlyList<CampusConflictItemDto>> GetConflictsAsync(DateOnly? date, long? periodId, CancellationToken ct);
    Task<CampusNavigationResponseDto> GetNavigationAsync(
        string? startNodeId,
        string? startRoomIdOrCode,
        string? startQr,
        double? startX,
        double? startZ,
        string? targetRoomIdOrCode,
        string? routeProfile,
        string? algorithm,
        CancellationToken ct);

    Task<CampusAttendanceRosterDto> GetSessionAttendanceAsync(string sessionKind, long sessionId, CancellationToken ct);
    Task<CampusAttendanceRosterDto> MarkSessionAttendanceAsync(string sessionKind, long sessionId, MarkCampusAttendanceRequest request, CancellationToken ct);

    Task<CampusEquipmentItemDto> AddRoomEquipmentAsync(string roomIdOrCode, SaveCampusEquipmentRequest request, CancellationToken ct);
    Task<CampusEquipmentItemDto> UpdateRoomEquipmentAsync(string roomIdOrCode, long equipmentId, UpdateCampusEquipmentRequest request, CancellationToken ct);
    Task DeleteRoomEquipmentAsync(string roomIdOrCode, long equipmentId, CancellationToken ct);

    Task<string> ResolveConflictAsync(ResolveCampusConflictRequest request, CancellationToken ct);

    Task<CampusRoomSummaryDto> AdminSaveRoomSpatialAsync(string roomIdOrCode, SaveCampusRoomSpatialRequest request, CancellationToken ct);
    Task<CampusRoomImageDto> AdminAddRoomImageAsync(string roomIdOrCode, AddCampusRoomImageRequest request, CancellationToken ct);
    Task AdminDeleteRoomImageAsync(string roomIdOrCode, long imageId, CancellationToken ct);
}
