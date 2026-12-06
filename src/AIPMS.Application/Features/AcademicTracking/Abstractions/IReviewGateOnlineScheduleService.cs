using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AIPMS.Application.Features.AcademicTracking.Abstractions;

public interface IReviewGateOnlineScheduleService
{
    Task<ReviewGateOnlinePreviewDto> PreviewAsync(long periodId, ReviewGateOnlinePreviewRequest input, CancellationToken ct = default);
    Task<IReadOnlyList<ReviewGateOnlineScheduleDto>> ApplyAsync(long periodId, ReviewGateOnlineApplyRequest input, CancellationToken ct = default);
    Task<IReadOnlyList<ReviewGateOnlineScheduleDto>> ListAsync(long periodId, int? gateSequence = null, CancellationToken ct = default);
    Task<ReviewGateOnlineScheduleDto> ChangeAsync(long periodId, long gateInstanceId, ReviewGateOnlineChangeRequest input, CancellationToken ct = default);
    Task CancelAsync(long periodId, long gateInstanceId, ReviewGateOnlineCancelRequest input, CancellationToken ct = default);
}
