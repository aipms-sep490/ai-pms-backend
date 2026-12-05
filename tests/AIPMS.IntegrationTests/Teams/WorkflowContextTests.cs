using System.Net;
using System.Net.Http.Json;
using AIPMS.Application.Features.Projects.DTOs;
using AIPMS.Application.Features.Teams.DTOs;
using AIPMS.Application.Features.WorkflowContext.DTOs;
using AIPMS.Infrastructure.Persistence.Generated.Models;
using Microsoft.EntityFrameworkCore;
using Task = System.Threading.Tasks.Task;

namespace AIPMS.IntegrationTests.Teams;

public sealed class WorkflowContextTests(TeamDatabaseFixture database) : IClassFixture<TeamDatabaseFixture>
{
    private const string ContextUrl = "/api/v1/auth/me/context";

    private static async System.Threading.Tasks.Task<T> Body<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private static void Allowed(IReadOnlyList<WorkflowActionDto> actions, string code, bool expected, string? reason = null)
    {
        var action = Assert.Single(actions, a => a.Code == code);
        Assert.Equal(expected, action.Allowed);
        if (expected) Assert.Empty(action.Reasons);
        if (reason is not null) Assert.Contains(reason, action.Reasons);
    }

    private async Task AddRole(long userId, string code)
    {
        await using var db = database.CreateContext();
        var role = await db.Roles.SingleOrDefaultAsync(r => r.Code == code)
            ?? new Role { Code = code, Name = code, IsSystemRole = true };
        db.UserRoles.Add(new UserRole { UserId = userId, Role = role });
        await db.SaveChangesAsync();
    }

    private static async System.Threading.Tasks.Task<TeamDto> CreateTeam(HttpClient client, TeamScenario s) =>
        await Body<TeamDto>(await client.PostAsJsonAsync("/api/v1/teams", new { academicSemesterId = s.SemesterId, code = "CTX", name = "Context team" }));

    private static async Task Join(HttpClient leader, HttpClient member, long teamId, long userId)
    {
        var invite = await Body<TeamInvitationDto>(await leader.PostAsJsonAsync($"/api/v1/teams/{teamId}/invitations", new { invitedUserId = userId }));
        await Body<TeamDto>(await member.PostAsync($"/api/v1/teams/invitations/{invite.Id}/accept", null));
    }

    [Fact]
    public async Task Current_context_reads_persisted_identity_and_grants_without_security_fields_or_caching()
    {
        var s = await database.SeedAsync();
        await using (var db = database.CreateContext())
        {
            var role = await db.Roles.SingleAsync(r => r.Code == "STUDENT");
            db.RolePermissions.Add(new RolePermission { RoleId = role.Id,
                Permission = new Permission { Code = "CONTEXT_TEST", Name = "Context test", IsSystemPermission = false } });
            await db.SaveChangesAsync();
        }
        using var app = new TeamTestFactory(database, s);
        using var client = app.CreateAuthenticatedClient(s.Students[0], fullName: "Old JWT name");
        var response = await client.GetAsync(ContextUrl);
        var result = await Body<UserWorkflowContextDto>(response);
        Assert.Equal("Student 0", result.User.FullName);
        Assert.Contains("CONTEXT_TEST", result.User.GrantedPermissions);
        Assert.False(result.User.RequiresTokenRefresh);
        Assert.Equal(["STUDENT"], result.User.EffectiveRoles);
        Assert.Equal(s.SeMajorId, result.Academic.Major!.Id);
        Assert.True(result.Academic.HasEligibleStudentProfile);
        Assert.Equal(s.SemesterId, result.SelectedSemester!.Id);
        Assert.True(Assert.Single(result.Periods).IsOpen);
        Assert.Equal(new DateTimeOffset(TeamDatabaseFixture.Now), result.AsOfUtc);
        Allowed(result.Actions, "create_team", true);
        Allowed(result.Actions, "manage_accounts", false, "ADMIN_REQUIRED");
        Assert.True(response.Headers.CacheControl?.NoStore);
        var json = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("passwordHash", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("securityStamp", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("refreshToken", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Revoked_and_new_roles_require_refresh_and_never_unlock_claim_only_privileges()
    {
        var s = await database.SeedAsync();
        using var app = new TeamTestFactory(database, s);
        using var staleAdmin = app.CreateAuthenticatedClient(s.Students[0], roles: ["ADMIN"]);
        var context = await Body<UserWorkflowContextDto>(await staleAdmin.GetAsync(ContextUrl));
        Assert.True(context.User.RequiresTokenRefresh);
        Assert.Empty(context.User.EffectiveRoles);
        Allowed(context.Actions, "manage_accounts", false);
        Allowed(context.Actions, "create_team", false);
        await AddRole(s.Students[0], "ADMIN");
        using var staleStudent = app.CreateAuthenticatedClient(s.Students[0]);
        context = await Body<UserWorkflowContextDto>(await staleStudent.GetAsync(ContextUrl));
        Assert.True(context.User.RequiresTokenRefresh);
        Allowed(context.Actions, "manage_accounts", false);
        using var refreshed = app.CreateAuthenticatedClient(s.Students[0], roles: ["STUDENT", "ADMIN"]);
        context = await Body<UserWorkflowContextDto>(await refreshed.GetAsync(ContextUrl));
        Assert.False(context.User.RequiresTokenRefresh);
        Allowed(context.Actions, "manage_accounts", true);
    }

    [Theory]
    [InlineData("DEPARTMENT_STAFF", "view_review_queue")]
    [InlineData("LECTURER", "view_supervisor_inbox")]
    public async Task Role_navigation_requires_active_academic_scope(string role, string menu)
    {
        var s = await database.SeedAsync(); await AddRole(s.Students[0], role);
        using var app = new TeamTestFactory(database, s);
        using var client = app.CreateAuthenticatedClient(s.Students[0], roles: ["STUDENT", role]);
        Allowed((await Body<UserWorkflowContextDto>(await client.GetAsync(ContextUrl))).Actions, menu, true);
        await using (var db = database.CreateContext())
        {
            var user = await db.Users.Include(u => u.Department).SingleAsync(u => u.Id == s.Students[0]);
            user.Department!.IsActive = false;
            await db.SaveChangesAsync();
        }
        var context = await Body<UserWorkflowContextDto>(await client.GetAsync(ContextUrl));
        Assert.Contains("ACADEMIC_SCOPE_INACTIVE", context.Academic.Issues);
        Allowed(context.Actions, menu, false);
        Allowed(context.Actions, "create_team", false, "STUDENT_PROFILE_INELIGIBLE");
    }

    [Fact]
    public async Task Missing_academic_profile_still_returns_own_identity_but_blocks_team_creation()
    {
        var s = await database.SeedAsync();
        await using (var db = database.CreateContext())
        {
            var user = (await db.Users.FindAsync(s.Students[0]))!;
            user.MajorId = null; user.DepartmentId = null; await db.SaveChangesAsync();
        }
        using var app = new TeamTestFactory(database, s); using var client = app.CreateAuthenticatedClient(s.Students[0]);
        var result = await Body<UserWorkflowContextDto>(await client.GetAsync(ContextUrl));
        Assert.Null(result.Academic.Organization);
        Assert.Empty(result.CurrentSemesters);
        Assert.Contains("DEPARTMENT_SCOPE_MISSING", result.Academic.Issues);
        Allowed(result.Actions, "create_team", false, "STUDENT_PROFILE_INELIGIBLE");
    }

    [Fact]
    public async Task Ambiguous_semesters_need_selection_and_foreign_semesters_are_hidden()
    {
        var s = await database.SeedAsync(); var foreign = await database.SeedAsync();
        await using (var db = database.CreateContext())
        {
            var original = (await db.AcademicSemesters.FindAsync(s.SemesterId))!;
            db.AcademicSemesters.Add(new AcademicSemester { OrganizationId = original.OrganizationId, Code = "SECOND",
                Name = "Second", Status = "ACTIVE", StartDate = original.StartDate, EndDate = original.EndDate });
            await db.SaveChangesAsync();
        }
        using var app = new TeamTestFactory(database, s); using var client = app.CreateAuthenticatedClient(s.Students[0]);
        var result = await Body<UserWorkflowContextDto>(await client.GetAsync(ContextUrl));
        Assert.Equal(2, result.CurrentSemesters.Count);
        Assert.Null(result.SelectedSemester);
        Assert.Contains("SEMESTER_SELECTION_REQUIRED", result.SemesterSelectionIssues);
        Allowed(result.Actions, "create_team", false);
        result = await Body<UserWorkflowContextDto>(await client.GetAsync(ContextUrl + $"?academicSemesterId={s.SemesterId}"));
        Allowed(result.Actions, "create_team", true);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(ContextUrl + $"?academicSemesterId={foreign.SemesterId}")).StatusCode);
    }

    [Fact]
    public async Task Registration_end_and_unconfigured_policy_disable_creation()
    {
        var s = await database.SeedAsync(); using var app = new TeamTestFactory(database, s, configured: false);
        using var client = app.CreateAuthenticatedClient(s.Students[0]);
        var context = await Body<UserWorkflowContextDto>(await client.GetAsync(ContextUrl));
        Allowed(context.Actions, "create_team", false, "TEAM_POLICY_UNCONFIGURED");
        await using (var db = database.CreateContext())
        {
            var period = (await db.ProjectPeriods.FindAsync(s.PeriodId))!;
            period.MinTeamSize = 2; period.MaxTeamSize = 3; period.EndAt = TeamDatabaseFixture.Now;
            await db.SaveChangesAsync();
        }
        context = await Body<UserWorkflowContextDto>(await client.GetAsync(ContextUrl));
        Assert.False(Assert.Single(context.Periods).IsOpen);
        Allowed(context.Actions, "create_team", false, "REGISTRATION_WINDOW_UNAVAILABLE");
    }

    [Fact]
    public async Task Team_actions_follow_membership_capacity_and_leadership_without_mutating_state()
    {
        var s = await database.SeedAsync(); using var app = new TeamTestFactory(database, s);
        using var leader = app.CreateAuthenticatedClient(s.Students[0]);
        using var member = app.CreateAuthenticatedClient(s.Students[1]);
        using var outsider = app.CreateAuthenticatedClient(s.Students[2]);
        var team = await CreateTeam(leader, s); var url = $"/api/v1/teams/{team.Id}/actions";
        var result = await Body<TeamWorkflowActionsDto>(await leader.GetAsync(url));
        Allowed(result.Actions, "invite_member", true);
        Allowed(result.Actions, "create_project_draft", false, "TOO_FEW_MEMBERS");
        Allowed(result.Actions, "leave_team", false, "TRANSFER_LEADERSHIP_FIRST");
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(url)).StatusCode);
        await Join(leader, member, team.Id, s.Students[1]);
        result = await Body<TeamWorkflowActionsDto>(await member.GetAsync(url));
        Allowed(result.Actions, "edit_team", false, "TEAM_LEADER_REQUIRED");
        Allowed(result.Actions, "leave_team", true);
        result = await Body<TeamWorkflowActionsDto>(await leader.GetAsync(url));
        Allowed(result.Actions, "create_project_draft", true);
        await Join(leader, outsider, team.Id, s.Students[2]);
        result = await Body<TeamWorkflowActionsDto>(await leader.GetAsync(url));
        Allowed(result.Actions, "invite_member", false, "TEAM_FULL");
        var current = await Body<UserWorkflowContextDto>(await leader.GetAsync(ContextUrl));
        Assert.Equal(team.Id, current.CurrentTeam!.Id);
        Allowed(current.Actions, "create_team", false, "TEAM_ALREADY_EXISTS");
        await using var db = database.CreateContext();
        var status = (await db.Teams.AsNoTracking().SingleAsync(t => t.Id == team.Id)).Status;
        var auditCount = await db.AuditLogs.CountAsync();
        (await db.ProjectPeriods.FindAsync(s.PeriodId))!.EndAt = TeamDatabaseFixture.Now;
        await db.SaveChangesAsync();
        result = await Body<TeamWorkflowActionsDto>(await leader.GetAsync(url));
        Assert.False(result.CanRegister);
        Assert.Equal(status, (await db.Teams.AsNoTracking().SingleAsync(t => t.Id == team.Id)).Status);
        Assert.Equal(auditCount, await db.AuditLogs.CountAsync());
    }

    [Fact]
    public async Task Project_actions_follow_real_submission_and_supervisor_window_gates()
    {
        var s = await database.SeedAsync(); using var app = new TeamTestFactory(database, s);
        using var leader = app.CreateAuthenticatedClient(s.Students[0]); using var member = app.CreateAuthenticatedClient(s.Students[1]);
        using var outsider = app.CreateAuthenticatedClient(s.Students[2]);
        var team = await CreateTeam(leader, s); await Join(leader, member, team.Id, s.Students[1]);
        var project = await Body<ProjectDto>(await leader.PostAsJsonAsync("/api/v1/projects", new CreateProjectDraftRequest(
            "Context proposal", "Description", "Objectives", "Problem", "Output", [s.SeMajorId], "Education", ["Dotnet"], ["Capstone"])));
        await using (var db = database.CreateContext())
        {
            var deptId = await db.Users.Where(u => u.Id == s.Students[0]).Select(u => u.DepartmentId).SingleAsync();
            var supUser = new User { Email = Guid.NewGuid().ToString("N") + "@sup.test", FullName = "Supervisor", PasswordHash = "unused", Status = "ACTIVE", AcademicProfileStatus = "VERIFIED", DepartmentId = deptId };
            var supProfile = new SupervisorProfile { User = supUser, IsAvailable = true, MaxActiveProjects = 5 };
            db.AddRange(supUser, supProfile);
            await db.SaveChangesAsync();
            db.SupervisorAssignments.Add(new SupervisorAssignment
            {
                ProjectId = project.Id,
                SupervisorProfileId = supProfile.Id,
                IsPrimary = true,
                AssignmentType = "PRIMARY",
                AssignedBy = supUser.Id,
                AssignedAt = TeamDatabaseFixture.Now,
                SupervisorRequest = new SupervisorRequest { ProjectId = project.Id, SupervisorProfileId = supProfile.Id, RequestedBy = s.Students[0], Status = "ACCEPTED", AssignmentType = "PRIMARY", RequestedAt = TeamDatabaseFixture.Now, RespondedAt = TeamDatabaseFixture.Now }
            });
            await db.SaveChangesAsync();
        }
        var url = $"/api/v1/projects/{project.Id}/actions";
        var actions = await Body<ProjectWorkflowActionsDto>(await leader.GetAsync(url));
        Allowed(actions.Actions, "submit_project", true);
        Allowed(actions.Actions, "resubmit_project", false);
        Allowed((await Body<ProjectWorkflowActionsDto>(await member.GetAsync(url))).Actions, "submit_project", false, "TEAM_LEADER_REQUIRED");
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(url)).StatusCode);
        await leader.PostAsync($"/api/v1/teams/{team.Id}/eligibility/check", null);
        project = await Body<ProjectDto>(await leader.PostAsJsonAsync($"/api/v1/projects/{project.Id}/submit", new { concurrencyToken = project.ConcurrencyToken }));
        actions = await Body<ProjectWorkflowActionsDto>(await leader.GetAsync(url));
        Assert.Equal(project.ConcurrencyToken, actions.ConcurrencyToken);
        Allowed(actions.Actions, "edit_project_draft", false);
        Allowed((await Body<TeamWorkflowActionsDto>(await leader.GetAsync($"/api/v1/teams/{team.Id}/actions"))).Actions,
            "invite_member", false, "ROSTER_LOCKED");
        await using (var db = database.CreateContext())
        {
            await db.SupervisorAssignments.Where(a => a.ProjectId == project.Id).ExecuteDeleteAsync();
            await db.SupervisorRequests.Where(r => r.ProjectId == project.Id).ExecuteDeleteAsync();
            (await db.Projects.FindAsync(project.Id))!.Status = "APPROVED";
            db.ProjectPeriods.Add(new ProjectPeriod { AcademicSemesterId = s.SemesterId, Code = "SUP", Name = "Supervisor selection",
                PeriodType = "SUPERVISOR_SELECTION", Status = "ACTIVE", StartAt = TeamDatabaseFixture.Now.AddDays(-1),
                EndAt = TeamDatabaseFixture.Now.AddDays(1), MaxProjectsPerSupervisor = 3 });
            await db.SaveChangesAsync();
        }
        actions = await Body<ProjectWorkflowActionsDto>(await leader.GetAsync(url));
        Allowed(actions.Actions, "view_supervisor_candidates", true);
        Allowed(actions.Actions, "send_supervisor_request", true);
        Allowed((await Body<ProjectWorkflowActionsDto>(await member.GetAsync(url))).Actions, "send_supervisor_request", false);
        await using (var db = database.CreateContext())
            await db.ProjectPeriods.Where(p => p.AcademicSemesterId == s.SemesterId && p.PeriodType == "SUPERVISOR_SELECTION")
                .ExecuteUpdateAsync(p => p.SetProperty(x => x.EndAt, TeamDatabaseFixture.Now));
        actions = await Body<ProjectWorkflowActionsDto>(await leader.GetAsync(url));
        Allowed(actions.Actions, "send_supervisor_request", false, "SUPERVISOR_SELECTION_POLICY_UNAVAILABLE");
    }

    [Fact]
    public async Task Interdisciplinary_active_project_with_primary_can_request_discipline_mentors()
    {
        var s = await database.SeedAsync(); using var app = new TeamTestFactory(database, s);
        using var leader = app.CreateAuthenticatedClient(s.Students[0]); using var member = app.CreateAuthenticatedClient(s.Students[1]);
        var team = await CreateTeam(leader, s); await Join(leader, member, team.Id, s.Students[1]);
        var project = await Body<ProjectDto>(await leader.PostAsJsonAsync("/api/v1/projects", new CreateProjectDraftRequest(
            "Inter proposal", "Description", "Objectives", "Problem", "Output", [s.SeMajorId, s.IsMajorId], "Education", ["Dotnet"], ["Capstone"])));

        await using (var db = database.CreateContext())
        {
            var deptId = await db.Users.Where(u => u.Id == s.Students[0]).Select(u => u.DepartmentId).SingleAsync();
            var supUser = new User { Email = Guid.NewGuid().ToString("N") + "@sup.test", FullName = "Primary Supervisor", PasswordHash = "unused", Status = "ACTIVE", AcademicProfileStatus = "VERIFIED", DepartmentId = deptId };
            var supProfile = new SupervisorProfile { User = supUser, IsAvailable = true, MaxActiveProjects = 5 };
            db.AddRange(supUser, supProfile);
            await db.SaveChangesAsync();

            db.SupervisorAssignments.Add(new SupervisorAssignment
            {
                ProjectId = project.Id,
                SupervisorProfileId = supProfile.Id,
                IsPrimary = true,
                AssignmentType = "PRIMARY",
                AssignedBy = supUser.Id,
                AssignedAt = TeamDatabaseFixture.Now,
                SupervisorRequest = new SupervisorRequest { ProjectId = project.Id, SupervisorProfileId = supProfile.Id, RequestedBy = s.Students[0], Status = "ACCEPTED", AssignmentType = "PRIMARY", RequestedAt = TeamDatabaseFixture.Now, RespondedAt = TeamDatabaseFixture.Now }
            });

            var p = await db.Projects.FindAsync(project.Id);
            p!.Status = "ACTIVE";

            db.ProjectPeriods.Add(new ProjectPeriod
            {
                AcademicSemesterId = s.SemesterId,
                Code = "SUP-MENTOR",
                Name = "Supervisor selection",
                PeriodType = "SUPERVISOR_SELECTION",
                Status = "ACTIVE",
                StartAt = TeamDatabaseFixture.Now.AddDays(-1),
                EndAt = TeamDatabaseFixture.Now.AddDays(1),
                MaxProjectsPerSupervisor = 3
            });
            await db.SaveChangesAsync();
        }

        var url = $"/api/v1/projects/{project.Id}/actions";
        var actions = await Body<ProjectWorkflowActionsDto>(await leader.GetAsync(url));
        Allowed(actions.Actions, "view_supervisor_candidates", true);
        Allowed(actions.Actions, "send_supervisor_request", true);
        Assert.NotNull(actions.SupervisorSlots);
        Assert.Contains(actions.SupervisorSlots, slot => slot.Slot == "PRIMARY" && slot.State == "CONFIRMED");
        Assert.Contains(actions.SupervisorSlots, slot => slot.Slot == "DISCIPLINE_MENTOR" && slot.State == "OPEN");
    }

    [Theory]
    [InlineData("/api/v1/auth/me/context?academicSemesterId=0")]
    [InlineData("/api/v1/teams/0/actions")]
    [InlineData("/api/v1/projects/-1/actions")]
    public async Task Invalid_ids_and_anonymous_requests_are_rejected(string url)
    {
        var s = await database.SeedAsync(); using var app = new TeamTestFactory(database, s);
        using var anonymous = app.CreateClient(); using var client = app.CreateAuthenticatedClient(s.Students[0]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task Inactive_accounts_cannot_read_context_even_with_valid_claims()
    {
        var s = await database.SeedAsync(); using var app = new TeamTestFactory(database, s);
        using var client = app.CreateAuthenticatedClient(s.Students[0]);
        await using (var db = database.CreateContext())
            await db.Users.Where(u => u.Id == s.Students[0]).ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, "INACTIVE"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(ContextUrl)).StatusCode);
    }

    [Fact]
    public async Task D18_3_submit_without_confirmed_supervisor_blocks_with_SUPERVISOR_NOT_CONFIRMED()
    {
        var s = await database.SeedAsync(); using var app = new TeamTestFactory(database, s);
        using var leader = app.CreateAuthenticatedClient(s.Students[0]);
        using var member = app.CreateAuthenticatedClient(s.Students[1]);
        var team = await CreateTeam(leader, s);
        await Join(leader, member, team.Id, s.Students[1]);

        var project = await Body<ProjectDto>(await leader.PostAsJsonAsync("/api/v1/projects", new CreateProjectDraftRequest(
            "No Supervisor Proposal", "Description", "Objectives", "Problem", "Output", [s.SeMajorId], "Education", ["Dotnet"], ["Capstone"])));

        var actions = await Body<ProjectWorkflowActionsDto>(await leader.GetAsync($"/api/v1/projects/{project.Id}/actions"));
        Allowed(actions.Actions, "submit_project", false, "SUPERVISOR_NOT_CONFIRMED");

        await leader.PostAsync($"/api/v1/teams/{team.Id}/eligibility/check", null);
        var submitRes = await leader.PostAsJsonAsync($"/api/v1/projects/{project.Id}/submit", new { concurrencyToken = project.ConcurrencyToken });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, submitRes.StatusCode);
        Assert.Contains("SUPERVISOR_NOT_CONFIRMED", await submitRes.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task D18_4_and_5_interdisciplinary_missing_mentor_and_added_third_major_block_with_MENTOR_NOT_CONFIRMED()
    {
        var s = await database.SeedAsync();
        long leadDeptId, thirdMajorId, supProfileId, mentorSeProfileId, mentorIsProfileId, mentorThirdProfileId;
        await using (var db = database.CreateContext())
        {
            leadDeptId = await db.Majors.Where(m => m.Id == s.SeMajorId).Select(m => m.DepartmentId).SingleAsync();
            var thirdMajor = new Major { Code = "DES", Name = "Design", DepartmentId = leadDeptId, IsActive = true };
            db.Majors.Add(thirdMajor);
            (await db.ProjectPeriods.FindAsync(s.PeriodId))!.MaxTeamSize = 4;
            await db.SaveChangesAsync();
            thirdMajorId = thirdMajor.Id;
            (await db.Users.FindAsync(s.Students[2]))!.MajorId = thirdMajorId;

            User MakeLecturer() => new() { Email = Guid.NewGuid().ToString("N") + "@sup.test", FullName = "Lecturer", PasswordHash = "unused", Status = "ACTIVE", AcademicProfileStatus = "VERIFIED", DepartmentId = leadDeptId };
            var p1 = new SupervisorProfile { User = MakeLecturer(), IsAvailable = true, MaxActiveProjects = 10 };
            var p2 = new SupervisorProfile { User = MakeLecturer(), IsAvailable = true, MaxActiveProjects = 10 };
            var p3 = new SupervisorProfile { User = MakeLecturer(), IsAvailable = true, MaxActiveProjects = 10 };
            var p4 = new SupervisorProfile { User = MakeLecturer(), IsAvailable = true, MaxActiveProjects = 10 };
            db.AddRange(p1, p2, p3, p4);
            await db.SaveChangesAsync();
            supProfileId = p1.Id; mentorSeProfileId = p2.Id; mentorIsProfileId = p3.Id; mentorThirdProfileId = p4.Id;
        }

        using var app = new TeamTestFactory(database, s, maxMembers: 4);
        using var leader = app.CreateAuthenticatedClient(s.Students[0]);
        using var isMember = app.CreateAuthenticatedClient(s.Students[4]);
        using var thirdMember = app.CreateAuthenticatedClient(s.Students[2]);

        var scope2 = new TeamAcademicScopeRequest("INTERDISCIPLINARY", null, leadDeptId,
            [new(s.SeMajorId, 1, 2, "Software"), new(s.IsMajorId, 1, 1, "Business")]);
        var team = await Body<TeamDto>(await leader.PostAsJsonAsync("/api/v1/teams", new { academicSemesterId = s.SemesterId, code = "HYB2", name = "Hybrid 2", academicScope = scope2 }));
        await Join(leader, isMember, team.Id, s.Students[4]);

        var project = await Body<ProjectDto>(await leader.PostAsJsonAsync("/api/v1/projects", new CreateProjectDraftRequest(
            "Interdisciplinary D18 Proposal", "Description", "Objectives", "Problem", "Output", [s.SeMajorId, s.IsMajorId], "Education", ["Dotnet"], ["Capstone"])));

        // Confirm Primary Supervisor + Mentor for SE, leaving IS mentor unconfirmed (Case 4: missing 1/2 mentor)
        await using (var db = database.CreateContext())
        {
            db.SupervisorAssignments.AddRange(
                new SupervisorAssignment
                {
                    ProjectId = project.Id,
                    SupervisorProfileId = supProfileId,
                    IsPrimary = true,
                    AssignmentType = "PRIMARY",
                    AssignedBy = s.Students[0],
                    AssignedAt = TeamDatabaseFixture.Now,
                    SupervisorRequest = new SupervisorRequest { ProjectId = project.Id, SupervisorProfileId = supProfileId, RequestedBy = s.Students[0], Status = "ACCEPTED", AssignmentType = "PRIMARY", RequestedAt = TeamDatabaseFixture.Now, RespondedAt = TeamDatabaseFixture.Now }
                },
                new SupervisorAssignment
                {
                    ProjectId = project.Id,
                    SupervisorProfileId = mentorSeProfileId,
                    IsPrimary = false,
                    AssignmentType = "DISCIPLINE_MENTOR",
                    MajorId = s.SeMajorId,
                    AssignedBy = s.Students[0],
                    AssignedAt = TeamDatabaseFixture.Now,
                    SupervisorRequest = new SupervisorRequest { ProjectId = project.Id, SupervisorProfileId = mentorSeProfileId, RequestedBy = s.Students[0], Status = "ACCEPTED", AssignmentType = "DISCIPLINE_MENTOR", MajorId = s.SeMajorId, RequestedAt = TeamDatabaseFixture.Now, RespondedAt = TeamDatabaseFixture.Now }
                });
            await db.SaveChangesAsync();
        }

        var actions = await Body<ProjectWorkflowActionsDto>(await leader.GetAsync($"/api/v1/projects/{project.Id}/actions"));
        Allowed(actions.Actions, "submit_project", false, $"MENTOR_NOT_CONFIRMED:{s.IsMajorId}");

        await leader.PostAsync($"/api/v1/teams/{team.Id}/eligibility/check", null);
        var missingMentorRes = await leader.PostAsJsonAsync($"/api/v1/projects/{project.Id}/submit", new { concurrencyToken = project.ConcurrencyToken });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missingMentorRes.StatusCode);
        Assert.Contains($"MENTOR_NOT_CONFIRMED:{s.IsMajorId}", await missingMentorRes.Content.ReadAsStringAsync());

        // Confirm 2nd mentor (IS) -> now both existing majors have mentors
        await using (var db = database.CreateContext())
        {
            db.SupervisorAssignments.Add(new SupervisorAssignment
            {
                ProjectId = project.Id,
                SupervisorProfileId = mentorIsProfileId,
                IsPrimary = false,
                AssignmentType = "DISCIPLINE_MENTOR",
                MajorId = s.IsMajorId,
                AssignedBy = s.Students[0],
                AssignedAt = TeamDatabaseFixture.Now,
                SupervisorRequest = new SupervisorRequest { ProjectId = project.Id, SupervisorProfileId = mentorIsProfileId, RequestedBy = s.Students[0], Status = "ACCEPTED", AssignmentType = "DISCIPLINE_MENTOR", MajorId = s.IsMajorId, RequestedAt = TeamDatabaseFixture.Now, RespondedAt = TeamDatabaseFixture.Now }
            });
            await db.SaveChangesAsync();
        }
        actions = await Body<ProjectWorkflowActionsDto>(await leader.GetAsync($"/api/v1/projects/{project.Id}/actions"));
        Allowed(actions.Actions, "submit_project", true);

        // Case 5: Add a 3rd major after the first 2 mentors are already confirmed -> submit is blocked again for the new 3rd major!
        team = await Body<TeamDto>(await leader.GetAsync($"/api/v1/teams/{team.Id}"));
        var scope3 = new TeamAcademicScopeRequest("INTERDISCIPLINARY", null, leadDeptId,
            [new(s.SeMajorId, 1, 2, "Software"), new(s.IsMajorId, 1, 1, "Business"), new(thirdMajorId, 1, 1, "Design")],
            team.AcademicScope!.ConcurrencyToken);
        await Body<TeamDto>(await leader.PutAsJsonAsync($"/api/v1/teams/{team.Id}/academic-scope", scope3));
        await Join(leader, thirdMember, team.Id, s.Students[2]);
        project = await Body<ProjectDto>(await leader.GetAsync($"/api/v1/projects/{project.Id}"));
        project = await Body<ProjectDto>(await leader.PutAsJsonAsync($"/api/v1/projects/{project.Id}/majors",
            new SetProjectMajorsRequest(project.ConcurrencyToken, [s.SeMajorId, s.IsMajorId, thirdMajorId])));

        actions = await Body<ProjectWorkflowActionsDto>(await leader.GetAsync($"/api/v1/projects/{project.Id}/actions"));
        Allowed(actions.Actions, "submit_project", false, $"MENTOR_NOT_CONFIRMED:{thirdMajorId}");

        await leader.PostAsync($"/api/v1/teams/{team.Id}/eligibility/check", null);
        var thirdMissingRes = await leader.PostAsJsonAsync($"/api/v1/projects/{project.Id}/submit", new { concurrencyToken = project.ConcurrencyToken });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, thirdMissingRes.StatusCode);
        Assert.Contains($"MENTOR_NOT_CONFIRMED:{thirdMajorId}", await thirdMissingRes.Content.ReadAsStringAsync());

        // Confirm 3rd mentor -> submit succeeds!
        await using (var db = database.CreateContext())
        {
            db.SupervisorAssignments.Add(new SupervisorAssignment
            {
                ProjectId = project.Id,
                SupervisorProfileId = mentorThirdProfileId,
                IsPrimary = false,
                AssignmentType = "DISCIPLINE_MENTOR",
                MajorId = thirdMajorId,
                AssignedBy = s.Students[0],
                AssignedAt = TeamDatabaseFixture.Now,
                SupervisorRequest = new SupervisorRequest { ProjectId = project.Id, SupervisorProfileId = mentorThirdProfileId, RequestedBy = s.Students[0], Status = "ACCEPTED", AssignmentType = "DISCIPLINE_MENTOR", MajorId = thirdMajorId, RequestedAt = TeamDatabaseFixture.Now, RespondedAt = TeamDatabaseFixture.Now }
            });
            await db.SaveChangesAsync();
        }
        var submitted = await Body<ProjectDto>(await leader.PostAsJsonAsync($"/api/v1/projects/{project.Id}/submit", new { concurrencyToken = project.ConcurrencyToken }));
        Assert.Equal("SUBMITTED", submitted.Status);
    }

    [Fact]
    public async Task Task2_5_student_proposal_exact_duplicate_title_returns_422_DUPLICATE_TOPIC_TITLE()
    {
        var s = await database.SeedAsync(); using var app = new TeamTestFactory(database, s);
        using var leader = app.CreateAuthenticatedClient(s.Students[0]);
        using var member = app.CreateAuthenticatedClient(s.Students[1]);
        var team = await CreateTeam(leader, s);
        await Join(leader, member, team.Id, s.Students[1]);

        await using (var db = database.CreateContext())
        {
            var leadDeptId = await db.Majors.Where(m => m.Id == s.SeMajorId).Select(m => m.DepartmentId).SingleAsync();
            db.Add(new AIPMS.Infrastructure.Persistence.Models.ProjectTopic
            {
                ProjectPeriodId = s.PeriodId,
                LeadDepartmentId = leadDeptId,
                ProjectMode = "SINGLE_MAJOR",
                PrimaryMajorId = s.SeMajorId,
                Code = "PUB1",
                Title = "Nền tảng Quản lý Đồ án Thông minh",
                Status = "PUBLISHED",
                CreatedBy = s.Students[0],
                UpdatedBy = s.Students[0],
                PublishedBy = s.Students[0],
                PublishedAt = TeamDatabaseFixture.Now,
                ConcurrencyToken = Guid.NewGuid()
            });
            await db.SaveChangesAsync();
        }

        var createDupRes = await leader.PostAsJsonAsync("/api/v1/projects", new CreateProjectDraftRequest(
            "  nen tang quan ly do an thong minh  ", "Description", "Objectives", "Problem", "Output", [s.SeMajorId], "Education", ["Dotnet"], ["Capstone"]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, createDupRes.StatusCode);
        Assert.Contains("DUPLICATE_TOPIC_TITLE", await createDupRes.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Task3_1_2_3_student_proposal_completeness_precheck_and_published_topic_exemption()
    {
        var s = await database.SeedAsync(); using var app = new TeamTestFactory(database, s);
        using var leader = app.CreateAuthenticatedClient(s.Students[0]);
        using var member = app.CreateAuthenticatedClient(s.Students[1]);
        var team = await CreateTeam(leader, s);
        await Join(leader, member, team.Id, s.Students[1]);

        var project = await Body<ProjectDto>(await leader.PostAsJsonAsync("/api/v1/projects", new CreateProjectDraftRequest(
            "Completeness Check Proposal", "Description", "Objectives", "Problem", "Output", [s.SeMajorId], "Education", ["Dotnet"], ["Capstone"])));

        await using (var db = database.CreateContext())
        {
            var deptId = await db.Users.Where(u => u.Id == s.Students[0]).Select(u => u.DepartmentId).SingleAsync();
            var supUser = new User { Email = Guid.NewGuid().ToString("N") + "@sup.test", FullName = "Supervisor", PasswordHash = "unused", Status = "ACTIVE", AcademicProfileStatus = "VERIFIED", DepartmentId = deptId };
            var supProfile = new SupervisorProfile { User = supUser, IsAvailable = true, MaxActiveProjects = 5 };
            db.AddRange(supUser, supProfile);
            await db.SaveChangesAsync();
            db.SupervisorAssignments.Add(new SupervisorAssignment
            {
                ProjectId = project.Id,
                SupervisorProfileId = supProfile.Id,
                IsPrimary = true,
                AssignmentType = "PRIMARY",
                AssignedBy = supUser.Id,
                AssignedAt = TeamDatabaseFixture.Now,
                SupervisorRequest = new SupervisorRequest { ProjectId = project.Id, SupervisorProfileId = supProfile.Id, RequestedBy = s.Students[0], Status = "ACCEPTED", AssignmentType = "PRIMARY", RequestedAt = TeamDatabaseFixture.Now, RespondedAt = TeamDatabaseFixture.Now }
            });
            // Task 3 Case 1: Clear problemStatement on STUDENT_PROPOSAL
            (await db.Projects.FindAsync(project.Id))!.ProblemStatement = "   ";
            await db.SaveChangesAsync();
        }

        var url = $"/api/v1/projects/{project.Id}/actions";
        var actions = await Body<ProjectWorkflowActionsDto>(await leader.GetAsync(url));
        Allowed(actions.Actions, "submit_project", false, "PROPOSAL_CONTENT_INCOMPLETE:problemStatement");

        await leader.PostAsync($"/api/v1/teams/{team.Id}/eligibility/check", null);
        project = await Body<ProjectDto>(await leader.GetAsync($"/api/v1/projects/{project.Id}"));
        var incompleteSubmit = await leader.PostAsJsonAsync($"/api/v1/projects/{project.Id}/submit", new { concurrencyToken = project.ConcurrencyToken });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, incompleteSubmit.StatusCode);
        Assert.Contains("PROPOSAL_CONTENT_INCOMPLETE:problemStatement", await incompleteSubmit.Content.ReadAsStringAsync());

        // Task 3 Case 2: All 6 fields present -> no PROPOSAL_CONTENT_INCOMPLETE:* issue
        project = await Body<ProjectDto>(await leader.PutAsJsonAsync($"/api/v1/projects/{project.Id}", new UpdateProjectDraftRequest(
            project.ConcurrencyToken, "Completeness Check Proposal", "Description", "Objectives", "Complete Problem Statement", "Output",
            [s.SeMajorId], "Education", ["Dotnet"], ["Capstone"])));
        actions = await Body<ProjectWorkflowActionsDto>(await leader.GetAsync(url));
        var submitAction = Assert.Single(actions.Actions, a => a.Code == "submit_project");
        Assert.DoesNotContain(submitAction.Reasons, r => r.StartsWith("PROPOSAL_CONTENT_INCOMPLETE:", StringComparison.Ordinal));
        Assert.True(submitAction.Allowed);

        // Task 3 Case 3: PUBLISHED_TOPIC does not emit PROPOSAL_CONTENT_INCOMPLETE:* even if problemStatement is blank
        await using (var db = database.CreateContext())
        {
            var row = (await db.Projects.FindAsync(project.Id))!;
            row.ProposalSource = "PUBLISHED_TOPIC";
            row.ProblemStatement = null;
            await db.SaveChangesAsync();
        }
        actions = await Body<ProjectWorkflowActionsDto>(await leader.GetAsync(url));
        submitAction = Assert.Single(actions.Actions, a => a.Code == "submit_project");
        Assert.DoesNotContain(submitAction.Reasons, r => r.StartsWith("PROPOSAL_CONTENT_INCOMPLETE:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Primary_supervisor_covers_own_discipline_so_interdisciplinary_it_mkt_only_needs_other_mentor()
    {
        var s = await database.SeedAsync();
        long leadDeptId, mktDeptId, mktMajorId, itPrimaryProfileId, mktMentorProfileId;
        await using (var db = database.CreateContext())
        {
            var leadDept = await db.Departments.SingleAsync(d => d.Id == db.Users.Where(u => u.Id == s.Students[0]).Select(u => u.DepartmentId).Single());
            leadDeptId = leadDept.Id;
            var mktDept = new Department { OrganizationId = leadDept.OrganizationId, Code = "MKT" + Guid.NewGuid().ToString("N")[..4], Name = "Marketing Dept", IsActive = true };
            db.Departments.Add(mktDept);
            await db.SaveChangesAsync();
            mktDeptId = mktDept.Id;
            var mktMajor = new Major { Code = "MKT", Name = "Marketing", DepartmentId = mktDeptId, IsActive = true };
            db.Majors.Add(mktMajor);
            await db.SaveChangesAsync();
            mktMajorId = mktMajor.Id;

            var mktStudent = await db.Users.FindAsync(s.Students[4]);
            mktStudent!.DepartmentId = mktDeptId;
            mktStudent.MajorId = mktMajorId;

            var itSup = new User { Email = Guid.NewGuid().ToString("N") + "@it.test", FullName = "GVHD Chinh IT", PasswordHash = "unused", Status = "ACTIVE", AcademicProfileStatus = "VERIFIED", DepartmentId = leadDeptId, MajorId = s.SeMajorId };
            var mktSup = new User { Email = Guid.NewGuid().ToString("N") + "@mkt.test", FullName = "Mentor MKT", PasswordHash = "unused", Status = "ACTIVE", AcademicProfileStatus = "VERIFIED", DepartmentId = mktDeptId, MajorId = mktMajorId };
            var pIt = new SupervisorProfile { User = itSup, IsAvailable = true, MaxActiveProjects = 10 };
            var pMkt = new SupervisorProfile { User = mktSup, IsAvailable = true, MaxActiveProjects = 10 };
            db.AddRange(itSup, mktSup, pIt, pMkt);
            await db.SaveChangesAsync();
            itPrimaryProfileId = pIt.Id;
            mktMentorProfileId = pMkt.Id;
        }

        using var app = new TeamTestFactory(database, s);
        using var leader = app.CreateAuthenticatedClient(s.Students[0]);
        using var mktMember = app.CreateAuthenticatedClient(s.Students[4]);

        var scope = new TeamAcademicScopeRequest("INTERDISCIPLINARY", null, leadDeptId,
            [new(s.SeMajorId, 1, 2, "Software"), new(mktMajorId, 1, 1, "Marketing")]);
        var team = await Body<TeamDto>(await leader.PostAsJsonAsync("/api/v1/teams", new { academicSemesterId = s.SemesterId, code = "ITMKT2", name = "IT MKT 2 Supervisors", academicScope = scope }));
        await Join(leader, mktMember, team.Id, s.Students[4]);

        var project = await Body<ProjectDto>(await leader.PostAsJsonAsync("/api/v1/projects", new CreateProjectDraftRequest(
            "IT x MKT 2-Supervisor Proposal", "Description", "Objectives", "Problem", "INT-01 Output", [s.SeMajorId, mktMajorId], "Education", ["Dotnet"], ["Capstone"])));

        // Step 1: Assign ONLY GVHD chinh (IT) -> SE major is automatically covered, ONLY Marketing mentor is missing!
        await using (var db = database.CreateContext())
        {
            db.SupervisorAssignments.Add(new SupervisorAssignment
            {
                ProjectId = project.Id,
                SupervisorProfileId = itPrimaryProfileId,
                IsPrimary = true,
                AssignmentType = "PRIMARY",
                AssignedBy = s.Students[0],
                AssignedAt = TeamDatabaseFixture.Now,
                SupervisorRequest = new SupervisorRequest { ProjectId = project.Id, SupervisorProfileId = itPrimaryProfileId, RequestedBy = s.Students[0], Status = "ACCEPTED", AssignmentType = "PRIMARY", RequestedAt = TeamDatabaseFixture.Now, RespondedAt = TeamDatabaseFixture.Now }
            });
            await db.SaveChangesAsync();
        }

        var actionsAfterPrimary = await Body<ProjectWorkflowActionsDto>(await leader.GetAsync($"/api/v1/projects/{project.Id}/actions"));
        var submitAfterPrimary = Assert.Single(actionsAfterPrimary.Actions, a => a.Code == "submit_project");
        Assert.DoesNotContain($"MENTOR_NOT_CONFIRMED:{s.SeMajorId}", submitAfterPrimary.Reasons);
        Assert.Contains($"MENTOR_NOT_CONFIRMED:{mktMajorId}", submitAfterPrimary.Reasons);
        Assert.NotNull(actionsAfterPrimary.SupervisorSlots);
        Assert.Contains(actionsAfterPrimary.SupervisorSlots, slot => slot.Slot == "DISCIPLINE_MENTOR" && slot.MajorId == s.SeMajorId && slot.State == "CONFIRMED");
        Assert.Contains(actionsAfterPrimary.SupervisorSlots, slot => slot.Slot == "DISCIPLINE_MENTOR" && slot.MajorId == mktMajorId && slot.State == "OPEN");

        // Step 2: Assign ONLY Mentor Marketing (2 supervisors total, NO separate IT mentor!) -> 0 mentor blockers!
        await using (var db = database.CreateContext())
        {
            db.SupervisorAssignments.Add(new SupervisorAssignment
            {
                ProjectId = project.Id,
                SupervisorProfileId = mktMentorProfileId,
                IsPrimary = false,
                AssignmentType = "DISCIPLINE_MENTOR",
                MajorId = mktMajorId,
                AssignedBy = s.Students[0],
                AssignedAt = TeamDatabaseFixture.Now,
                SupervisorRequest = new SupervisorRequest { ProjectId = project.Id, SupervisorProfileId = mktMentorProfileId, RequestedBy = s.Students[0], Status = "ACCEPTED", AssignmentType = "DISCIPLINE_MENTOR", MajorId = mktMajorId, RequestedAt = TeamDatabaseFixture.Now, RespondedAt = TeamDatabaseFixture.Now }
            });
            await db.SaveChangesAsync();
        }

        var actionsAfterMktMentor = await Body<ProjectWorkflowActionsDto>(await leader.GetAsync($"/api/v1/projects/{project.Id}/actions"));
        var submitAfterMktMentor = Assert.Single(actionsAfterMktMentor.Actions, a => a.Code == "submit_project");
        Assert.DoesNotContain(submitAfterMktMentor.Reasons, r => r.StartsWith("MENTOR_NOT_CONFIRMED:", StringComparison.Ordinal));
        Assert.DoesNotContain("SUPERVISOR_NOT_CONFIRMED", submitAfterMktMentor.Reasons);
        Assert.True(submitAfterMktMentor.Allowed, string.Join(", ", submitAfterMktMentor.Reasons));

        // Submitting the IT x MKT proposal succeeds with ONLY 2 supervisors (Primary IT + Mentor Marketing).
        await leader.PostAsync($"/api/v1/teams/{team.Id}/eligibility/check", null);
        var submitted = await Body<ProjectDto>(await leader.PostAsJsonAsync(
            $"/api/v1/projects/{project.Id}/submit",
            new { concurrencyToken = project.ConcurrencyToken }));
        Assert.Equal("SUBMITTED", submitted.Status);
    }
}
