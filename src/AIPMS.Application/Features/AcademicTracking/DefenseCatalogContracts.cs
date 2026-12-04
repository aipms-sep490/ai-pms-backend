namespace AIPMS.Application.Features.AcademicTracking;

public sealed record RoomDto(long Id, string Code, string Building, int Floor, int Capacity, string Status, string ConcurrencyToken,
    string? RoomClusterType = null, string? EquipmentTagsJson = null, IReadOnlyList<string>? EquipmentTags = null);
public sealed record SaveRoomRequest(string Code, string Building, int Floor, int Capacity, string Status, string? ConcurrencyToken = null,
    string? RoomClusterType = null, string? EquipmentTagsJson = null, IReadOnlyList<string>? EquipmentTags = null);
public sealed record PeriodDefenseEvaluatorDto(long UserId, string FullName, string Role);
public sealed record PeriodDefenseSessionDto(long Id, long ProjectId, string ProjectCode, string ProjectTitle,
    long CommitteeId, string CommitteeName, long? RoomId, string RoomCode, int? SlotNumber,
    DateTimeOffset StartAt, DateTimeOffset EndAt, string Status, string ConcurrencyToken, bool CanCancel,
    string EvaluatorRole = "EVALUATOR", string ProcessStage = "DEFENSE_GATE_4", string RubricStandard = "OFFICIAL_DEFENSE_RUBRIC",
    IReadOnlyList<PeriodDefenseEvaluatorDto>? Evaluators = null);
