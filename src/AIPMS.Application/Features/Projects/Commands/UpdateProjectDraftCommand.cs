using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.Projects.Abstractions;
using AIPMS.Application.Features.Projects.DTOs;
using MediatR;

namespace AIPMS.Application.Features.Projects.Commands;

public sealed record UpdateProjectDraftCommand(
    long ProjectId,
    string ConcurrencyToken,
    string Title,
    string? Description,
    string? Objectives,
    string? ProblemStatement,
    string? ExpectedOutput,
    IReadOnlyList<long> RequiredMajorIds,
    string Domain,
    IReadOnlyList<string> Technologies,
    IReadOnlyList<string> Keywords,
    string? IntegrationDeliverableSummary = null,
    string? MktAttributionLimits = null) : IRequest<ProjectDto>;

public sealed class UpdateProjectDraftCommandHandler(
    IProjectRepository repository,
    ICurrentUser currentUser,
    IAuditTrail auditTrail)
    : IRequestHandler<UpdateProjectDraftCommand, ProjectDto>
{
    public Task<ProjectDto> Handle(UpdateProjectDraftCommand request, CancellationToken cancellationToken) =>
        repository.InTransactionAsync(token => HandleInTransactionAsync(request, token), cancellationToken);

    private async Task<ProjectDto> HandleInTransactionAsync(
        UpdateProjectDraftCommand request,
        CancellationToken cancellationToken)
    {
        if (!currentUser.IsAuthenticated || currentUser.UserId is null)
        {
            throw new UnauthorizedException();
        }

        var actorUserId = currentUser.UserId.Value;

        // Retrieve the project
        var project = await repository.GetByIdAsync(request.ProjectId, cancellationToken)
            ?? throw new NotFoundException("Project", request.ProjectId);

        // Verify the user is the Team Leader of this project's team
        if (!await repository.IsTeamLeaderAsync(project.TeamId, actorUserId, cancellationToken))
        {
            throw new ForbiddenException("Only the Team Leader can update the project draft.");
        }

        // Project must be editable
        if (project.Status != "DRAFT" && project.Status != "REVISION_REQUIRED")
        {
            throw new ConflictException("Project details can only be edited while in DRAFT or REVISION_REQUIRED status.");
        }

        // TK-W1-16 (Q-X-19): Lock title when proposal is created from a published department topic
        if (string.Equals(project.ProposalSource, "PUBLISHED_TOPIC", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(project.Title.Trim(), request.Title.Trim(), StringComparison.Ordinal))
        {
            throw new ConflictException(
                "Title is locked for proposals created from a published topic. Deselect the topic first to convert to a student proposal.",
                WorkflowErrorCodes.PublishedTopicTitleLocked);
        }

        // Validate majors exist
        if (request.RequiredMajorIds.Count > 0 && 
            !await repository.ValidateMajorsExistAsync(request.RequiredMajorIds, cancellationToken))
        {
            throw new NotFoundException("Major", string.Join(", ", request.RequiredMajorIds));
        }

        AIPMS.Application.Features.Topics.DTOs.TopicSimilarityResultDto? similarity = null;
        if (string.Equals(project.ProposalSource, "STUDENT_PROPOSAL", StringComparison.Ordinal))
        {
            similarity = await repository.CheckProposalSimilarityAsync(
                project.TeamId,
                request.Title,
                request.Keywords,
                request.Domain,
                project.Id,
                cancellationToken);
            if (similarity.ExactMatch is not null)
            {
                throw new AIPMS.Domain.Exceptions.DomainException(
                    "Proposal title duplicates an existing topic or approved project in the last 3 periods.",
                    "DUPLICATE_TOPIC_TITLE");
            }
        }

        // Update the project
        var updatedProject = await repository.UpdateDraftAsync(
            request.ProjectId,
            request.ConcurrencyToken,
            request.Title,
            request.Description,
            request.Objectives,
            request.ProblemStatement,
            request.ExpectedOutput,
            request.RequiredMajorIds,
            request.Domain,
            request.Technologies,
            request.Keywords,
            cancellationToken,
            request.IntegrationDeliverableSummary,
            request.MktAttributionLimits);

        // Audit the draft update
        await auditTrail.RecordAsync(
            new AuditEntry(
                actorUserId,
                "PROJECT_DRAFT_UPDATED",
                "PROJECT",
                updatedProject.Id,
                new Dictionary<string, object?>
                {
                    ["teamId"] = updatedProject.TeamId,
                    ["title"] = updatedProject.Title
                }),
            cancellationToken);

        if (similarity is { Similar.Count: > 0 })
        {
            await auditTrail.RecordAsync(
                new AuditEntry(
                    actorUserId,
                    "PROPOSAL_SIMILARITY_WARNING",
                    "PROJECT",
                    updatedProject.Id,
                    new Dictionary<string, object?>
                    {
                        ["teamId"] = updatedProject.TeamId,
                        ["similarCount"] = similarity.Similar.Count,
                        ["topMatchId"] = similarity.Similar[0].Id,
                        ["topMatchScore"] = similarity.Similar[0].Score
                    }),
                cancellationToken);
        }

        return updatedProject;
    }
}
