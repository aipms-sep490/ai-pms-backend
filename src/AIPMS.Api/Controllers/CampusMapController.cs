using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Features.CampusMap;
using AIPMS.Application.Features.CampusMap.Abstractions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AIPMS.Api.Controllers;

[AIPMS.Api.Filters.V5Decommissioned]
[ApiController, Authorize]
[Route("api/v1/campus-map")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[ProducesResponseType<ProblemDetails>(400)]
[ProducesResponseType<ProblemDetails>(401)]
[ProducesResponseType<ProblemDetails>(403)]
[ProducesResponseType<ProblemDetails>(404)]
[ProducesResponseType<ProblemDetails>(409)]
public sealed class CampusMapController(ICampusMapService service) : ControllerBase
{
    [HttpGet("overview")]
    public Task<CampusOverviewDto> GetOverview(CancellationToken ct) =>
        service.GetOverviewAsync(ct);

    [HttpGet("buildings")]
    public Task<IReadOnlyList<CampusBuildingDto>> GetBuildings(
        [FromQuery] long? semesterId,
        [FromQuery] long? periodId,
        [FromQuery] DateOnly? date,
        CancellationToken ct) =>
        service.GetBuildingsAsync(semesterId, periodId, date, ct);

    [HttpGet("buildings/{buildingId}/floors")]
    public Task<IReadOnlyList<CampusFloorDto>> GetFloors(
        string buildingId,
        [FromQuery] long? semesterId,
        [FromQuery] long? periodId,
        [FromQuery] DateOnly? date,
        CancellationToken ct) =>
        service.GetFloorsAsync(buildingId, semesterId, periodId, date, ct);

    [HttpGet("floors/{floorId}/rooms")]
    public Task<IReadOnlyList<CampusRoomSummaryDto>> GetFloorRooms(
        string floorId,
        [FromQuery] long? semesterId,
        [FromQuery] long? periodId,
        [FromQuery] DateOnly? date,
        CancellationToken ct) =>
        service.GetFloorRoomsAsync(floorId, semesterId, periodId, date, ct);

    [HttpGet("rooms/search")]
    public Task<IReadOnlyList<CampusSearchRoomHitDto>> SearchRooms(
        [FromQuery] string? q,
        [FromQuery] string? building,
        [FromQuery] long? semesterId,
        [FromQuery] long? periodId,
        [FromQuery] DateOnly? date,
        CancellationToken ct) =>
        service.SearchRoomsAsync(q, building, semesterId, periodId, date, ct);

    [HttpGet("rooms/{roomIdOrCode}")]
    public Task<CampusRoomDetailDto> GetRoomDetail(
        string roomIdOrCode,
        [FromQuery] long? semesterId,
        [FromQuery] long? periodId,
        [FromQuery] DateOnly? date,
        CancellationToken ct) =>
        service.GetRoomDetailAsync(roomIdOrCode, semesterId, periodId, date, ct);

    [HttpGet("my-assignments")]
    public Task<CampusMyAssignmentsDto> GetMyAssignments(
        [FromQuery] long? semesterId,
        [FromQuery] long? periodId,
        CancellationToken ct) =>
        service.GetMyAssignmentsAsync(semesterId, periodId, ct);

    [HttpGet("conflicts")]
    public Task<IReadOnlyList<CampusConflictItemDto>> GetConflicts(
        [FromQuery] DateOnly? date,
        [FromQuery] long? periodId,
        CancellationToken ct) =>
        service.GetConflictsAsync(date, periodId, ct);

    [HttpPost("conflicts/resolve")]
    public async Task<ActionResult<object>> ResolveConflict(ResolveCampusConflictRequest request, CancellationToken ct) =>
        Ok(new { message = await service.ResolveConflictAsync(request, ct) });

    [HttpGet("navigation")]
    public Task<CampusNavigationResponseDto> GetNavigation(
        [FromQuery] string? startNodeId,
        [FromQuery] string? startRoomId,
        [FromQuery] string? startQr,
        [FromQuery] double? startX,
        [FromQuery] double? startZ,
        [FromQuery] string? targetRoomId,
        [FromQuery] string? routeProfile,
        [FromQuery] string? algorithm,
        CancellationToken ct) =>
        service.GetNavigationAsync(startNodeId, startRoomId, startQr, startX, startZ, targetRoomId, routeProfile, algorithm, ct);

    [HttpGet("sessions/{sessionKind}/{sessionId:long}/attendance")]
    public Task<CampusAttendanceRosterDto> GetSessionAttendance(string sessionKind, long sessionId, CancellationToken ct) =>
        service.GetSessionAttendanceAsync(sessionKind, sessionId, ct);

    [HttpPut("sessions/{sessionKind}/{sessionId:long}/attendance")]
    public Task<CampusAttendanceRosterDto> MarkSessionAttendance(
        string sessionKind,
        long sessionId,
        MarkCampusAttendanceRequest request,
        CancellationToken ct) =>
        service.MarkSessionAttendanceAsync(sessionKind, sessionId, request, ct);

    [HttpPost("rooms/{roomIdOrCode}/equipment")]
    public async Task<ActionResult<CampusEquipmentItemDto>> AddRoomEquipment(
        string roomIdOrCode,
        SaveCampusEquipmentRequest request,
        CancellationToken ct) =>
        StatusCode(201, await service.AddRoomEquipmentAsync(roomIdOrCode, request, ct));

    [HttpPatch("rooms/{roomIdOrCode}/equipment/{equipmentId:long}")]
    public Task<CampusEquipmentItemDto> UpdateRoomEquipment(
        string roomIdOrCode,
        long equipmentId,
        UpdateCampusEquipmentRequest request,
        CancellationToken ct) =>
        service.UpdateRoomEquipmentAsync(roomIdOrCode, equipmentId, request, ct);

    [HttpDelete("rooms/{roomIdOrCode}/equipment/{equipmentId:long}")]
    public async Task<IActionResult> DeleteRoomEquipment(string roomIdOrCode, long equipmentId, CancellationToken ct)
    {
        await service.DeleteRoomEquipmentAsync(roomIdOrCode, equipmentId, ct);
        return NoContent();
    }

    [HttpPut("admin/rooms/{roomIdOrCode}/spatial")]
    public Task<CampusRoomSummaryDto> AdminSaveRoomSpatial(
        string roomIdOrCode,
        SaveCampusRoomSpatialRequest request,
        CancellationToken ct) =>
        service.AdminSaveRoomSpatialAsync(roomIdOrCode, request, ct);

    [HttpPost("admin/rooms/{roomIdOrCode}/images")]
    public async Task<ActionResult<CampusRoomImageDto>> AdminAddRoomImage(
        string roomIdOrCode,
        AddCampusRoomImageRequest request,
        CancellationToken ct) =>
        StatusCode(201, await service.AdminAddRoomImageAsync(roomIdOrCode, request, ct));

    [HttpDelete("admin/rooms/{roomIdOrCode}/images/{imageId:long}")]
    public async Task<IActionResult> AdminDeleteRoomImage(string roomIdOrCode, long imageId, CancellationToken ct)
    {
        await service.AdminDeleteRoomImageAsync(roomIdOrCode, imageId, ct);
        return NoContent();
    }
}
