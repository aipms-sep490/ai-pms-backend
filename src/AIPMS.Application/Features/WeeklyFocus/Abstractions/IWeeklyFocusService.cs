using System;
using System.Threading;
using System.Threading.Tasks;

namespace AIPMS.Application.Features.WeeklyFocus.Abstractions;

public interface IWeeklyFocusService
{
    Task<WeeklyFocusWeekDto> GetAsync(
        long projectId,
        DateOnly? weekStartDate,
        long? progressReportPeriodId,
        CancellationToken ct = default);

    Task<WeeklyFocusTaskDto> PinAsync(
        long projectId,
        PinWeeklyFocusRequest request,
        CancellationToken ct = default);

    Task UnpinAsync(
        long projectId,
        long taskId,
        DateOnly? weekStartDate,
        CancellationToken ct = default);

    Task<WeeklyFocusTaskDto?> TryPinInternalAsync(
        long projectId,
        long taskId,
        long actorId,
        string actorRole,
        DateOnly? weekStartDate,
        string? note,
        CancellationToken ct = default);
}
