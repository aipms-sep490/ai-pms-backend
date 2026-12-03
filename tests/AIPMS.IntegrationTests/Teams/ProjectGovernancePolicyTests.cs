using System.Net;
using System.Net.Http.Json;
using AIPMS.Application.Features.Projects.DTOs;
using AIPMS.Application.Features.Teams.DTOs;
using AIPMS.Application.Features.Semesters.DTOs;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Persistence.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Task = System.Threading.Tasks.Task;

namespace AIPMS.IntegrationTests.Teams;

public sealed partial class InterdisciplinaryWorkflowTests
{
    private async Task Policy(Scenario s, string modes, string sources)
    {
        await using var db = database.CreateContext();
        var repository = new SemesterRepository(db);
        await repository.ExecuteInTransactionAsync(() => repository.SetProjectPeriodGovernanceAsync(s.Team.PeriodId, modes, sources), default);
    }

    [Fact]
    public async Task Disabled_mode_blocks_team_creation_and_disabled_source_blocks_proposals_and_submission()
    {
        var s = await SeedAsync(); using var app = new TeamTestFactory(database, s.Team);
        using var leader = app.CreateAuthenticatedClient(s.Team.Students[0]);
        using var member = app.CreateAuthenticatedClient(s.Team.Students[4]);
        await Policy(s, "SINGLE_MAJOR", "STUDENT_PROPOSAL");
        Assert.Equal(HttpStatusCode.Conflict, (await leader.PostAsJsonAsync("/api/v1/teams", new {
            academicSemesterId = s.Team.SemesterId, code = "HYBRID", name = "Hybrid capstone", academicScope = Scope(s) })).StatusCode);
        await Policy(s, "INTERDISCIPLINARY", "STUDENT_PROPOSAL");
        var team = await Create(leader, s);
        var invitation = await Invite(leader, team.Id, s.Team.Students[4]);
        await Body<TeamDto>(await member.PostAsync($"/api/v1/teams/invitations/{invitation.Id}/accept", null));
        var draft = await Proposal(leader, s);
        var initialCheck = await Body<TeamEligibilityCheckDto>(await leader.PostAsync($"/api/v1/teams/{team.Id}/eligibility/check", null));
        Assert.Equal("PASS", initialCheck.Result);
        await Policy(s, "INTERDISCIPLINARY", "PUBLISHED_TOPIC");
        var staleCheck = await Body<TeamEligibilityCheckDto>(await leader.GetAsync($"/api/v1/teams/{team.Id}/eligibility"));
        Assert.Equal("STALE", staleCheck.Freshness);
        Assert.Equal(initialCheck.CheckId, staleCheck.CheckId);
        var staleSubmit = await leader.PostAsJsonAsync($"/api/v1/projects/{draft.Id}/submit", new { concurrencyToken = draft.ConcurrencyToken });
        Assert.Equal(HttpStatusCode.Conflict, staleSubmit.StatusCode);
        Assert.Contains("STALE", await staleSubmit.Content.ReadAsStringAsync());
        await Body<TeamEligibilityCheckDto>(await leader.PostAsync($"/api/v1/teams/{team.Id}/eligibility/check", null));
        var blocked = await leader.PostAsJsonAsync($"/api/v1/projects/{draft.Id}/submit", new { concurrencyToken = draft.ConcurrencyToken });
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Contains("PROPOSAL_SOURCE_NOT_ALLOWED", await blocked.Content.ReadAsStringAsync());
        await using var check = database.CreateContext();
        Assert.Equal("DRAFT", (await check.Projects.FindAsync(draft.Id))!.Status);
        Assert.False(await check.Set<ProjectRegistrationSnapshot>().AnyAsync(x => x.ProjectId == draft.Id));
    }

    [Fact]
    public async Task Published_topic_only_period_supports_atomic_creation_and_policy_snapshot_survives_later_edits()
    {
        var s = await SeedAsync(); using var app = new TeamTestFactory(database, s.Team);
        using var leader = app.CreateAuthenticatedClient(s.Team.Students[0]); using var member = app.CreateAuthenticatedClient(s.Team.Students[4]);
        var team = await Create(leader, s); var invitation = await Invite(leader, team.Id, s.Team.Students[4]);
        await Body<TeamDto>(await member.PostAsync($"/api/v1/teams/invitations/{invitation.Id}/accept", null));
        await Policy(s, "INTERDISCIPLINARY", "PUBLISHED_TOPIC");
        long topicId; int version;
        await using (var db = database.CreateContext())
        {
            version = (await db.ProjectPeriods.FindAsync(s.Team.PeriodId))!.PolicyVersion;
            var topic = new ProjectTopic { ProjectPeriodId = s.Team.PeriodId, LeadDepartmentId = s.LeadDepartment,
                ProjectMode = "INTERDISCIPLINARY", Code = "CATALOG", Title = "Hybrid topic", Status = "PUBLISHED",
                CreatedBy = s.LeadStaff, UpdatedBy = s.LeadStaff, PublishedBy = s.LeadStaff, PublishedAt = DateTime.UtcNow,
                ConcurrencyToken = Guid.NewGuid(), Requirements = [
                    new() { MajorId = s.Team.SeMajorId, DepartmentId = s.LeadDepartment, MinMembers = 1, MaxMembers = 2, Responsibility = "Software" },
                    new() { MajorId = s.Team.IsMajorId, DepartmentId = s.OtherDepartment, MinMembers = 1, MaxMembers = 1, Responsibility = "Business" }] };
            db.Add(topic); await db.SaveChangesAsync(); topicId = topic.Id;
        }
        var input = new CreateProjectDraftRequest("Proposal", "Description", "Objectives", "Problem", "Output",
            [s.Team.SeMajorId, s.Team.IsMajorId], "Education", ["Dotnet"], ["Capstone"]);
        Assert.Equal(HttpStatusCode.Conflict, (await leader.PostAsJsonAsync("/api/v1/projects", input)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await leader.PostAsJsonAsync("/api/v1/projects", input with { TopicId = long.MaxValue })).StatusCode);
        var draft = await Body<ProjectDto>(await leader.PostAsJsonAsync("/api/v1/projects", input with { TopicId = topicId }));
        Assert.Equal("PUBLISHED_TOPIC", draft.ProposalSource); Assert.Equal(topicId, draft.TopicId);
        var submitted = await Transition(leader, draft, "submit");
        await Assert.ThrowsAsync<AIPMS.Application.Common.Exceptions.ConflictException>(() =>
            Policy(s, "SINGLE_MAJOR,INTERDISCIPLINARY", "STUDENT_PROPOSAL"));
        long adminId;
        await using (var db = database.CreateContext())
        {
            var role = await db.Roles.SingleOrDefaultAsync(r => r.Code == "ADMIN")
                ?? new AIPMS.Infrastructure.Persistence.Generated.Models.Role { Code = "ADMIN", Name = "Admin", IsSystemRole = true };
            var admin = new AIPMS.Infrastructure.Persistence.Generated.Models.User { Email = Guid.NewGuid() + "@example.test",
                FullName = "Policy admin", PasswordHash = "unused", Status = "ACTIVE", UserRoleUsers = [new() { Role = role }] };
            db.Add(admin); await db.SaveChangesAsync(); adminId = admin.Id;
        }
        using var later = new TeamTestFactory(database, s.Team, customizeServices: services =>
            services.AddSingleton<TimeProvider>(new PolicySuccessorClock()));
        using var pureAdmin = later.CreateAuthenticatedClient(adminId, roles: ["ADMIN"]);
        using var manager = later.CreateAuthenticatedClient(s.LeadStaff, roles: ["DEPARTMENT_STAFF"]);
        var policyUrl = $"/api/v1/project-periods/{s.Team.PeriodId}";
        var current = await Body<PeriodPolicyDto>(await manager.GetAsync(policyUrl + "/effective-policy"));
        var request = new UpdatePeriodPolicyRequest(current.Version, "SUCCESSOR", current.Policy with {
            AllowedProjectModes = "SINGLE_MAJOR,INTERDISCIPLINARY", AllowedProposalSources = "STUDENT_PROPOSAL" },
            new(TeamDatabaseFixture.Now.AddSeconds(1)), new(current.EffectiveTo, TimeSpan.Zero));
        var adminPut = await pureAdmin.PutAsJsonAsync(policyUrl + "/policy", request);
        Assert.Equal(HttpStatusCode.Forbidden, adminPut.StatusCode);
        Assert.Contains("ADMIN_NOT_ACADEMIC_AUTHORITY", await adminPut.Content.ReadAsStringAsync());
        var successor = await Body<PeriodPolicyDto>(await manager.PutAsJsonAsync(policyUrl + "/policy", request));
        await Body<PeriodPolicyDto>(await manager.PutAsJsonAsync(policyUrl + "/policy", request with {
            ExpectedVersion = successor.Version, Operation = "PUBLISH", ConcurrencyToken = successor.ConcurrencyToken }));
        var review = await Review(leader, submitted.Id);
        Assert.Equal(version, review.LatestSubmission!.Evidence!.PolicyVersion);
        Assert.Equal("PUBLISHED_TOPIC", review.LatestSubmission.Evidence!.AllowedProposalSources);
        Assert.Equal("PUBLISHED_TOPIC", review.LatestSubmission.Evidence!.ProposalSource);
        await using var check = database.CreateContext();
        Assert.Single(await check.Projects.Where(p => p.TeamId == team.Id).ToListAsync());
        Assert.True((await check.ProjectPeriods.FindAsync(s.Team.PeriodId))!.PolicyVersion > version);
    }

    private sealed class PolicySuccessorClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(TeamDatabaseFixture.Now.AddSeconds(1));
    }

    [Fact]
    public async Task Equivalent_policy_does_not_increment_version_and_closed_period_rejects_changes()
    {
        var s = await SeedAsync();
        await Policy(s, "INTERDISCIPLINARY", "STUDENT_PROPOSAL");
        int version;
        await using (var db = database.CreateContext()) version = (await db.ProjectPeriods.FindAsync(s.Team.PeriodId))!.PolicyVersion;
        await Policy(s, " interdisciplinary,INTERDISCIPLINARY ", " student_proposal ");
        await using (var db = database.CreateContext())
        {
            var period = (await db.ProjectPeriods.FindAsync(s.Team.PeriodId))!;
            Assert.Equal(version, period.PolicyVersion); period.Status = "CLOSED"; await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<AIPMS.Application.Common.Exceptions.ConflictException>(() => Policy(s, "SINGLE_MAJOR", "PUBLISHED_TOPIC"));
    }

    [Fact]
    public async Task Snapshot_remains_authoritative_for_workspace_access_after_live_major_department_changes()
    {
        var s = await SeedAsync(); using var app = new TeamTestFactory(database, s.Team);
        using var leader = app.CreateAuthenticatedClient(s.Team.Students[0]); using var member = app.CreateAuthenticatedClient(s.Team.Students[4]);
        var team = await Create(leader, s); var invitation = await Invite(leader, team.Id, s.Team.Students[4]);
        await Body<TeamDto>(await member.PostAsync($"/api/v1/teams/invitations/{invitation.Id}/accept", null));
        var submitted = await Transition(leader, await Proposal(leader, s), "submit");
        long outsideStaff;
        await using (var db = database.CreateContext())
        {
            var department = new AIPMS.Infrastructure.Persistence.Generated.Models.Department {
                Code = Guid.NewGuid().ToString("N"), Name = "Outside", IsActive = true,
                OrganizationId = (await db.Departments.FindAsync(s.LeadDepartment))!.OrganizationId };
            var staff = new AIPMS.Infrastructure.Persistence.Generated.Models.User { Email = Guid.NewGuid() + "@test.local", FullName = "Outside staff",
                PasswordHash = "unused", Status = "ACTIVE", Department = department, UserRoleUsers = [new() {
                    RoleId = await db.Roles.Where(r => r.Code == "DEPARTMENT_STAFF").Select(r => r.Id).SingleAsync() }] };
            db.Users.Add(staff); await db.SaveChangesAsync(); outsideStaff = staff.Id;
            (await db.Majors.FindAsync(s.Team.IsMajorId))!.DepartmentId = department.Id;
            await db.SaveChangesAsync();
            var access = new AIPMS.Infrastructure.Services.Projects.ProjectAccessService(db);
            Assert.True(await access.CanAccessAsync(s.OtherStaff, submitted.Id));
            Assert.False(await access.CanAccessAsync(outsideStaff, submitted.Id));
        }
        using var outsider = app.CreateAuthenticatedClient(outsideStaff, roles: ["DEPARTMENT_STAFF"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync($"/api/v1/projects/{submitted.Id}/academic-review")).StatusCode);
        var review = await Review(leader, submitted.Id);
        Assert.Equal(s.OtherDepartment, review.LatestSubmission!.Evidence!.MajorDepartmentIds![s.Team.IsMajorId]);
    }

    [Fact]
    public async Task Pol04_ItMkt_And_MktOnly_Require_MktAttributionLimits_On_Submit()
    {
        static async System.Threading.Tasks.Task<string?> ReadCode(HttpResponseMessage response)
        {
            var text = await response.Content.ReadAsStringAsync();
            using var doc = System.Text.Json.JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == System.Text.Json.JsonValueKind.String) return c.GetString();
            if (doc.RootElement.TryGetProperty("errorCode", out var ec) && ec.ValueKind == System.Text.Json.JsonValueKind.String) return ec.GetString();
            return null;
        }

        // Case 1: IT_MKT interdisciplinary proposal with blank MktAttributionLimits -> 422 ATTRIBUTION_LIMITS_REQUIRED; with limits -> 200 OK
        var s1 = await SeedAsync();
        await using (var db = database.CreateContext())
        {
            var mktMajor = await db.Majors.SingleAsync(m => m.Id == s1.Team.IsMajorId);
            mktMajor.Code = "MKT";
            mktMajor.Name = "Digital Marketing";
            await db.SaveChangesAsync();
        }
        using (var app1 = new TeamTestFactory(database, s1.Team))
        {
            using var leader1 = app1.CreateAuthenticatedClient(s1.Team.Students[0]);
            using var mktMember1 = app1.CreateAuthenticatedClient(s1.Team.Students[4]);

            var itMktScope = new TeamAcademicScopeRequest(
                "INTERDISCIPLINARY",
                null,
                s1.LeadDepartment,
                [new(s1.Team.SeMajorId, 1, 2, "Software"), new(s1.Team.IsMajorId, 1, 2, "Marketing Pilot")],
                TrackCode: AIPMS.Domain.Teams.AcademicTrackCodes.ItMkt,
                HasIntegrationDeliverable: true);

            var team1 = await Body<TeamDto>(await leader1.PostAsJsonAsync("/api/v1/teams", new
            {
                academicSemesterId = s1.Team.SemesterId,
                code = "POL04-ITMKT",
                name = "POL-04 ITxMKT Team",
                academicScope = itMktScope
            }));
            var inv1 = await Invite(leader1, team1.Id, s1.Team.Students[4]);
            await Body<TeamDto>(await mktMember1.PostAsync($"/api/v1/teams/invitations/{inv1.Id}/accept", null));

            var draft1 = await Body<ProjectDto>(await leader1.PostAsJsonAsync("/api/v1/projects", new CreateProjectDraftRequest(
                "ITxMKT Proposal", "Description", "Objectives", "Problem", "INT-01: Analytics Bridge",
                [s1.Team.SeMajorId, s1.Team.IsMajorId], "MarTech", ["Dotnet"], ["Capstone"],
                IntegrationDeliverableSummary: "INT-01: Analytics Bridge",
                MktAttributionLimits: "   ")));
            await ConfirmSupervisorsAsync(draft1.Id);
            var elig1 = await Body<TeamEligibilityCheckDto>(await leader1.PostAsync($"/api/v1/teams/{team1.Id}/eligibility/check", null));
            Assert.Equal("PASS", elig1.Result);

            var blockedItMkt = await leader1.PostAsJsonAsync($"/api/v1/projects/{draft1.Id}/submit",
                new SubmitProjectRequest(draft1.ConcurrencyToken));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, blockedItMkt.StatusCode);
            Assert.Equal(AIPMS.Application.Common.Exceptions.WorkflowErrorCodes.AttributionLimitsRequired, await ReadCode(blockedItMkt));

            var updatedDraft1 = await Body<ProjectDto>(await leader1.PutAsJsonAsync($"/api/v1/projects/{draft1.Id}",
                new UpdateProjectDraftRequest(
                    draft1.ConcurrencyToken, draft1.Title, draft1.Description, draft1.Objectives,
                    draft1.ProblemStatement, draft1.ExpectedOutput, [s1.Team.SeMajorId, s1.Team.IsMajorId],
                    "MarTech", ["Dotnet"], ["Capstone"],
                    IntegrationDeliverableSummary: "INT-01: Analytics Bridge",
                    MktAttributionLimits: "Pilot chỉ đo lường CTR/lead nội bộ trong 2 tuần, không quy kết doanh thu dài hạn.")));

            var okItMkt = await leader1.PostAsJsonAsync($"/api/v1/projects/{updatedDraft1.Id}/submit",
                new SubmitProjectRequest(updatedDraft1.ConcurrencyToken));
            Assert.Equal(HttpStatusCode.OK, okItMkt.StatusCode);
            var submitted1 = await Body<ProjectDto>(okItMkt);
            Assert.Equal("SUBMITTED", submitted1.Status);
        }

        // Case 2: MKT_ONLY single-major proposal with blank MktAttributionLimits -> 422 ATTRIBUTION_LIMITS_REQUIRED; with limits -> 200 OK
        var s2 = await SeedAsync();
        await using (var db = database.CreateContext())
        {
            var mktMajor = await db.Majors.SingleAsync(m => m.Id == s2.Team.IsMajorId);
            mktMajor.Code = "MKT";
            mktMajor.Name = "Digital Marketing";
            var period = await db.ProjectPeriods.SingleAsync(p => p.Id == s2.Team.PeriodId);
            period.MinDistinctMajors = 1;
            await db.SaveChangesAsync();
        }
        using (var app2 = new TeamTestFactory(database, s2.Team))
        {
            using var leader2 = app2.CreateAuthenticatedClient(s2.Team.Students[4]);
            using var member2 = app2.CreateAuthenticatedClient(s2.Team.Students[5]);

            var mktOnlyScope = new TeamAcademicScopeRequest(
                "SINGLE_MAJOR",
                s2.Team.IsMajorId,
                s2.OtherDepartment,
                [new(s2.Team.IsMajorId, 2, 3, "Marketing Campaign")],
                TrackCode: AIPMS.Domain.Teams.AcademicTrackCodes.MktOnly);

            var team2 = await Body<TeamDto>(await leader2.PostAsJsonAsync("/api/v1/teams", new
            {
                academicSemesterId = s2.Team.SemesterId,
                code = "POL04-MKT",
                name = "POL-04 MKT Team",
                academicScope = mktOnlyScope
            }));
            var inv2 = await Invite(leader2, team2.Id, s2.Team.Students[5]);
            await Body<TeamDto>(await member2.PostAsync($"/api/v1/teams/invitations/{inv2.Id}/accept", null));

            var draft2 = await Body<ProjectDto>(await leader2.PostAsJsonAsync("/api/v1/projects", new CreateProjectDraftRequest(
                "MKT Only Proposal", "Description", "Objectives", "Problem", "Brand Pilot Report",
                [s2.Team.IsMajorId], "Marketing", ["GA4"], ["Brand"],
                MktAttributionLimits: null)));
            await ConfirmSupervisorsAsync(draft2.Id);
            var elig2 = await Body<TeamEligibilityCheckDto>(await leader2.PostAsync($"/api/v1/teams/{team2.Id}/eligibility/check", null));
            Assert.Equal("PASS", elig2.Result);

            var blockedMktOnly = await leader2.PostAsJsonAsync($"/api/v1/projects/{draft2.Id}/submit",
                new SubmitProjectRequest(draft2.ConcurrencyToken));
            Assert.Equal(HttpStatusCode.UnprocessableEntity, blockedMktOnly.StatusCode);
            Assert.Equal(AIPMS.Application.Common.Exceptions.WorkflowErrorCodes.AttributionLimitsRequired, await ReadCode(blockedMktOnly));

            var updatedDraft2 = await Body<ProjectDto>(await leader2.PutAsJsonAsync($"/api/v1/projects/{draft2.Id}",
                new UpdateProjectDraftRequest(
                    draft2.ConcurrencyToken, draft2.Title, draft2.Description, draft2.Objectives,
                    draft2.ProblemStatement, draft2.ExpectedOutput, [s2.Team.IsMajorId],
                    "Marketing", ["GA4"], ["Brand"],
                    MktAttributionLimits: "Giới hạn quy kết: chỉ đánh giá organic reach và khảo sát nhận diện thương hiệu trong phạm vi pilot.")));

            var okMktOnly = await leader2.PostAsJsonAsync($"/api/v1/projects/{updatedDraft2.Id}/submit",
                new SubmitProjectRequest(updatedDraft2.ConcurrencyToken));
            Assert.Equal(HttpStatusCode.OK, okMktOnly.StatusCode);
            var submitted2 = await Body<ProjectDto>(okMktOnly);
            Assert.Equal("SUBMITTED", submitted2.Status);
        }
    }
}
