using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Milestones.Abstractions;
using AIPMS.Application.Features.Milestones.Commands;
using AIPMS.Application.Features.Projects.Abstractions;
using AIPMS.Application.Features.Tasks.Abstractions;
using AIPMS.Application.Features.WorkflowContext.Abstractions;
using AIPMS.Application.Features.WorkflowContext.DTOs;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Persistence.Repositories;
using AIPMS.Infrastructure.Services.ExecutionCapabilities;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.EntityFrameworkCore;
using Xunit;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.UnitTests.Services;

public sealed class MilestoneLeaderLockTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly DateTime Now = new(2026, 12, 3, 6, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task ProjectExecutionAuthority_DeniesStudentLeaderOnMilestones_WhileKeepingTaskAuthorityAndAllowingSupervisorAndLeadStaff()
    {
        await using var db = SeedDb();

        // Student Leader (31): manager for tasks, but CANNOT manage milestones
        Assert.True(await ProjectExecutionAuthority.IsManagerAsync(db, 500, 31, Ct));
        Assert.False(await ProjectExecutionAuthority.CanManageMilestonesAsync(db, 500, 31, Ct));

        // Regular Student Member (32): CANNOT manage milestones
        Assert.False(await ProjectExecutionAuthority.CanManageMilestonesAsync(db, 500, 32, Ct));

        // Discipline Mentor (22): CANNOT manage milestones
        Assert.False(await ProjectExecutionAuthority.CanManageMilestonesAsync(db, 500, 22, Ct));

        // Primary Supervisor (21): CAN manage milestones
        Assert.True(await ProjectExecutionAuthority.CanManageMilestonesAsync(db, 500, 21, Ct));

        // Lead Department Staff (11): CAN manage milestones
        Assert.True(await ProjectExecutionAuthority.CanManageMilestonesAsync(db, 500, 11, Ct));
    }

    [Fact]
    public async Task ExecutionCapabilities_DeniesMilestoneWritesForStudentLeader_WhileAllowingCreateTask_AndAllowsSupervisor()
    {
        await using var db = SeedDb();
        var taskRepo = new TaskRepository(db);

        var leaderCaps = new ExecutionCapabilityService(
            db, new FixedUser(31, [AppRoles.Student]), new AllowProjectAccess(), new EmptyWorkflowReader(), taskRepo);
        var leaderProject = await leaderCaps.GetProjectAsync(500, Ct);
        var leaderMilestone = await leaderCaps.GetMilestoneAsync(901, Ct);

        Assert.True(leaderProject.Actions.Single(a => a.Code == "create_task").Allowed);
        Assert.False(leaderProject.Actions.Single(a => a.Code == "create_milestone").Allowed);
        Assert.Contains("MILESTONE_MANAGEMENT_RESTRICTED", leaderProject.Actions.Single(a => a.Code == "create_milestone").Reasons);
        Assert.False(leaderProject.Actions.Single(a => a.Code == "reorder_milestones").Allowed);
        Assert.False(leaderMilestone.Actions.Single(a => a.Code == "update_milestone").Allowed);
        Assert.Contains("MILESTONE_MANAGEMENT_RESTRICTED", leaderMilestone.Actions.Single(a => a.Code == "update_milestone").Reasons);
        Assert.False(leaderMilestone.Actions.Single(a => a.Code == "delete_milestone").Allowed);

        var supervisorCaps = new ExecutionCapabilityService(
            db, new FixedUser(21, [AppRoles.Lecturer]), new AllowProjectAccess(), new EmptyWorkflowReader(), taskRepo);
        var supervisorProject = await supervisorCaps.GetProjectAsync(500, Ct);
        var supervisorMilestone = await supervisorCaps.GetMilestoneAsync(901, Ct);

        Assert.True(supervisorProject.Actions.Single(a => a.Code == "create_milestone").Allowed);
        Assert.True(supervisorProject.Actions.Single(a => a.Code == "reorder_milestones").Allowed);
        Assert.True(supervisorMilestone.Actions.Single(a => a.Code == "update_milestone").Allowed);
        Assert.True(supervisorMilestone.Actions.Single(a => a.Code == "delete_milestone").Allowed);
    }

    [Fact]
    public async Task MilestoneCommandHandlers_BlockStudentLeaderOnAllMutations_AndAllowPrimarySupervisor()
    {
        await using var db = SeedDb();
        var repo = new MilestoneRepository(db);
        var guard = new AlwaysActiveGuard();
        var audit = new RecordingAudit();
        var leader = new FixedUser(31, [AppRoles.Student]);
        var supervisor = new FixedUser(21, [AppRoles.Lecturer]);

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            new CreateMilestoneCommandHandler(repo, guard, leader, audit)
                .Handle(new CreateMilestoneCommand(500, "SV tự tạo mốc", null, null, null, 3), Ct));

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            new UpdateMilestoneCommandHandler(repo, guard, leader, audit)
                .Handle(new UpdateMilestoneCommand(901, "G1", null, new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 30), "COMPLETED", 1), Ct));

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            new DeleteMilestoneCommandHandler(repo, guard, leader, audit)
                .Handle(new DeleteMilestoneCommand(901), Ct));

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            new ReorderMilestonesCommandHandler(repo, guard, leader, audit)
                .Handle(new ReorderMilestonesCommand(500, [new MilestoneReorderItem(902, 0), new MilestoneReorderItem(901, 1)]), Ct));

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            new AddMilestoneDependencyCommandHandler(repo, guard, leader, audit)
                .Handle(new AddMilestoneDependencyCommand(902, 901), Ct));

        await Assert.ThrowsAsync<ForbiddenException>(() =>
            new RemoveMilestoneDependencyCommandHandler(repo, guard, leader, audit)
                .Handle(new RemoveMilestoneDependencyCommand(902, 901), Ct));

        // Primary Supervisor can still update milestone dates & status
        var updated = await new UpdateMilestoneCommandHandler(repo, guard, supervisor, audit)
            .Handle(new UpdateMilestoneCommand(901, "G1 Updated", "Adjusted by GVHD", new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 25), "IN_PROGRESS", 1), Ct);
        Assert.Equal("IN_PROGRESS", updated.Status);
        Assert.Equal(new DateOnly(2026, 10, 25), updated.DueDate);
    }

    private static AipmsDbContext SeedDb()
    {
        var db = new AipmsDbContext(new DbContextOptionsBuilder<AipmsDbContext>()
            .UseInMemoryDatabase("MilestoneLeaderLock_" + Guid.NewGuid().ToString("N"))
            .Options);

        db.Organizations.Add(new M.Organization { Id = 1, Code = "FPT", Name = "FPT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Departments.Add(new M.Department { Id = 10, OrganizationId = 1, Code = "IT", Name = "CNTT", IsActive = true, CreatedAt = Now, UpdatedAt = Now });
        db.Majors.Add(new M.Major { Id = 101, DepartmentId = 10, Code = "SE", Name = "SE", IsActive = true, CreatedAt = Now, UpdatedAt = Now });

        db.Roles.AddRange(
            new M.Role { Id = 1, Code = AppRoles.DepartmentStaff, Name = "Staff", CreatedAt = Now },
            new M.Role { Id = 2, Code = AppRoles.Lecturer, Name = "Lecturer", CreatedAt = Now },
            new M.Role { Id = 3, Code = AppRoles.Student, Name = "Student", CreatedAt = Now });

        db.Users.AddRange(
            new M.User { Id = 11, Email = "staff@fpt.edu.vn", FullName = "Staff IT", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = 21, Email = "sup@fpt.edu.vn", FullName = "GVHD Chinh", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = 22, Email = "mentor@fpt.edu.vn", FullName = "Mentor", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = 31, Email = "leader@fpt.edu.vn", FullName = "Leader SV", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 101, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now },
            new M.User { Id = 32, Email = "member@fpt.edu.vn", FullName = "Member SV", PasswordHash = "x", Status = "ACTIVE", DepartmentId = 10, MajorId = 101, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now });

        db.UserRoles.AddRange(
            new M.UserRole { UserId = 11, RoleId = 1, AssignedAt = Now },
            new M.UserRole { UserId = 21, RoleId = 2, AssignedAt = Now },
            new M.UserRole { UserId = 22, RoleId = 2, AssignedAt = Now },
            new M.UserRole { UserId = 31, RoleId = 3, AssignedAt = Now },
            new M.UserRole { UserId = 32, RoleId = 3, AssignedAt = Now });

        db.AcademicSemesters.Add(new M.AcademicSemester { Id = 1, OrganizationId = 1, Code = "FA26", Name = "Fall 2026", StartDate = new DateOnly(2026, 9, 1), EndDate = new DateOnly(2026, 12, 31), Status = "ACTIVE", CreatedAt = Now, UpdatedAt = Now });
        db.Teams.Add(new M.Team { Id = 400, AcademicSemesterId = 1, Code = "T1", Name = "Team 1", Status = "LOCKED", CreatedBy = 31, CreatedAt = Now, UpdatedAt = Now });
        db.TeamMembers.AddRange(
            new M.TeamMember { Id = 401, TeamId = 400, UserId = 31, AcademicSemesterId = 1, IsLeader = true, JoinedAt = Now, CreatedAt = Now, UpdatedAt = Now },
            new M.TeamMember { Id = 402, TeamId = 400, UserId = 32, AcademicSemesterId = 1, IsLeader = false, JoinedAt = Now, CreatedAt = Now, UpdatedAt = Now });

        db.Projects.Add(new M.Project
        {
            Id = 500, TeamId = 400, Code = "PRJ-500", Title = "Demo Project", Description = "Desc",
            Status = "ACTIVE", CreatedBy = 31, RowVersion = [1], CreatedAt = Now, UpdatedAt = Now
        });

        db.Set<ProjectRegistrationSnapshot>().Add(new ProjectRegistrationSnapshot
        {
            Id = 510, ProjectId = 500, ProjectPeriodId = 50, LeadDepartmentId = 10, SubmittedBy = 31, SubmittedAt = Now,
            SnapshotJson = """{"Scope":{"ProjectMode":"SINGLE_MAJOR","LeadDepartmentId":10,"Requirements":[{"MajorId":101,"MinMembers":1,"MaxMembers":5,"Responsibility":"SE"}]},"DepartmentIds":[10],"MajorDepartmentIds":{"101":10}}"""
        });

        db.SupervisorProfiles.AddRange(
            new M.SupervisorProfile { Id = 601, UserId = 21, CreatedAt = Now, UpdatedAt = Now },
            new M.SupervisorProfile { Id = 602, UserId = 22, CreatedAt = Now, UpdatedAt = Now });

        db.SupervisorAssignments.AddRange(
            new M.SupervisorAssignment { Id = 701, ProjectId = 500, SupervisorProfileId = 601, IsPrimary = true, AssignmentType = "PRIMARY", AssignedAt = Now },
            new M.SupervisorAssignment { Id = 702, ProjectId = 500, SupervisorProfileId = 602, IsPrimary = false, AssignmentType = "DISCIPLINE_MENTOR", MajorId = 101, AssignedAt = Now });

        db.Milestones.AddRange(
            new M.Milestone { Id = 901, ProjectId = 500, Title = "G1", Status = "PLANNED", StartDate = new DateOnly(2026, 9, 10), DueDate = new DateOnly(2026, 10, 10), SortOrder = 1, CreatedBy = 11, CreatedAt = Now, UpdatedAt = Now, ConcurrencyToken = Guid.NewGuid() },
            new M.Milestone { Id = 902, ProjectId = 500, Title = "G2", Status = "PLANNED", StartDate = new DateOnly(2026, 10, 11), DueDate = new DateOnly(2026, 11, 10), SortOrder = 2, CreatedBy = 11, CreatedAt = Now, UpdatedAt = Now, ConcurrencyToken = Guid.NewGuid() });

        db.SaveChanges();
        return db;
    }

    private sealed class FixedUser(long id, IReadOnlyCollection<string> roles) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public long? UserId => id;
        public string? Email => $"u{id}@fpt.edu.vn";
        public string? FullName => $"User {id}";
        public IReadOnlyCollection<string> Roles => roles;
    }

    private sealed class AllowProjectAccess : IProjectAccessService
    {
        public Task<bool> CanAccessAsync(long userId, long projectId, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> CanAccessDeliverableAsync(long userId, long deliverableId, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> CanAccessMilestoneAsync(long userId, long milestoneId, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> CanAccessTaskAsync(long userId, long taskId, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class EmptyWorkflowReader : IWorkflowContextReader
    {
        public Task<UserWorkflowContextDto> GetCurrentAsync(long userId, IReadOnlyCollection<string> tokenRoles, long? semesterId, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<TeamWorkflowActionsDto> GetTeamActionsAsync(long userId, IReadOnlyCollection<string> tokenRoles, long teamId, CancellationToken ct) =>
            throw new NotImplementedException();
        public Task<ProjectWorkflowActionsDto> GetProjectActionsAsync(long userId, IReadOnlyCollection<string> tokenRoles, long projectId, CancellationToken ct) =>
            Task.FromResult(new ProjectWorkflowActionsDto(Now, projectId, "ACTIVE", "tok", null, null, []));
    }

    private sealed class AlwaysActiveGuard : IProjectExecutionGuard
    {
        public Task MustBeActiveAsync(long projectId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MustBeActiveForMilestoneAsync(long milestoneId, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task MustBeActiveForTaskAsync(long taskId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RecordingAudit : IAuditTrail
    {
        public List<AuditEntry> Entries { get; } = [];
        public Task RecordAsync(AuditEntry entry, CancellationToken cancellationToken = default) { Entries.Add(entry); return Task.CompletedTask; }
    }
}
