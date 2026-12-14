using MediatR;

namespace AIPMS.Application.Features.Tasks.Events;

public sealed record TaskStatusChangedNotification(
    long TaskId,
    long ProjectId,
    string OldStatus,
    string NewStatus) : INotification;
