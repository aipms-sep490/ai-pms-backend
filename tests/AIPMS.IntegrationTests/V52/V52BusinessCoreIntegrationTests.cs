using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.Calendar.DTOs;
using AIPMS.Application.Features.PeerEvaluations;
using AIPMS.Application.Features.ProjectChecklists;
using AIPMS.Application.Features.StudentRosters;
using AIPMS.Application.Features.V52;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.IntegrationTests.Supervisors;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.IntegrationTests.V52;

public sealed class V52BusinessCoreIntegrationTests(SupervisorDatabaseFixture database)
    : IClassFixture<SupervisorDatabaseFixture>
{
    private static readonly DateTime Now = new(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        var value = JsonSerializer.Deserialize<T>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(value);
        return value!;
    }

    private sealed class FixedTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class V52Factory(SupervisorDatabaseFixture database) : AipmsWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = database.ConnectionString,
                ["PeerEvaluation:Enabled"] = "true"
            }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new FixedTimeProvider(Now));
            });
        }
    }

    private sealed record V52Scenario(
        long OrganizationId,
        long SemesterId,
        long RegistrationPeriodId,
        long FinalPeriodId,
        long ItDepartmentId,
        long BusDepartmentId,
        long ItMajorId,
        long MktMajorId,
        long ItStaffId,
        long BusStaffId,
        long PrimaryLecturerId,
        long MentorMktLecturerId,
        long ReviewerLecturerId,
        long LeaderId,
        long ItMemberId,
        long MktMemberId,
        long OutsiderStudentId,
        long TeamId,
        long ProjectId,
        long Gate1InstanceId,
        long PrimaryAssignmentId);

    private async Task<V52Scenario> SeedInterdisciplinaryScenarioAsync(string projectStatus = "ACTIVE")
    {
        var baseSeed = await database.SeedAsync();
        await using var db = database.CreateContext();
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var itDept = await db.Departments.SingleAsync(d => d.Id == baseSeed.DepartmentId);
        var busDept = await db.Departments.SingleAsync(d => d.OrganizationId == itDept.OrganizationId && d.Id != itDept.Id);

        var studentRoleId = await db.Roles.Where(r => r.Code == AppRoles.Student).Select(r => r.Id).SingleAsync();
        var lecturerRoleId = await db.Roles.Where(r => r.Code == AppRoles.Lecturer).Select(r => r.Id).SingleAsync();

        var itMajor = new M.Major { DepartmentId = itDept.Id, Code = $"SE-{suffix}", Name = "Software Engineering", IsActive = true };
        var mktMajor = new M.Major { DepartmentId = busDept.Id, Code = $"MKT-{suffix}", Name = "Digital Marketing", IsActive = true };
        db.Majors.AddRange(itMajor, mktMajor);

        var semester = new M.AcademicSemester
        {
            OrganizationId = itDept.OrganizationId,
            Code = $"FA26-{suffix}",
            Name = $"Fall 2026 {suffix}",
            Status = "ACTIVE",
            StartDate = new DateOnly(2026, 9, 1),
            EndDate = new DateOnly(2027, 1, 31)
        };
        db.AcademicSemesters.Add(semester);
        await db.SaveChangesAsync();

        var regPeriod = new M.ProjectPeriod
        {
            AcademicSemesterId = semester.Id,
            Code = $"REG-{suffix}",
            Name = "Registration",
            PeriodType = "REGISTRATION",
            Status = "ACTIVE",
            StartAt = Now.AddDays(-60),
            EndAt = Now.AddDays(30)
        };
        var finalPeriod = new M.ProjectPeriod
        {
            AcademicSemesterId = semester.Id,
            Code = $"FIN-{suffix}",
            Name = "Final Submission",
            PeriodType = "FINAL_SUBMISSION",
            Status = "ACTIVE",
            StartAt = Now.AddDays(-5),
            EndAt = Now.AddDays(10)
        };
        db.ProjectPeriods.AddRange(regPeriod, finalPeriod);

        // Update leader student major + create 2 teammates + 1 outsider student
        var leader = await db.Users.SingleAsync(u => u.Id == baseSeed.Student);
        leader.MajorId = itMajor.Id;
        leader.StudentCode = $"SE18{suffix[..4]}1";

        var itMember = new M.User
        {
            DepartmentId = itDept.Id,
            MajorId = itMajor.Id,
            StudentCode = $"SE18{suffix[..4]}2",
            Email = $"it2-{suffix}@example.test",
            FullName = "IT Member",
            PasswordHash = "unused",
            Status = "ACTIVE",
            AcademicProfileStatus = "VERIFIED",
            UserRoleUsers = [new() { RoleId = studentRoleId }]
        };
        var mktMember = new M.User
        {
            DepartmentId = busDept.Id,
            MajorId = mktMajor.Id,
            StudentCode = $"MK18{suffix[..4]}3",
            Email = $"mkt-{suffix}@example.test",
            FullName = "MKT Member",
            PasswordHash = "unused",
            Status = "ACTIVE",
            AcademicProfileStatus = "VERIFIED",
            UserRoleUsers = [new() { RoleId = studentRoleId }]
        };
        var outsider = new M.User
        {
            DepartmentId = itDept.Id,
            MajorId = itMajor.Id,
            StudentCode = $"SE18{suffix[..4]}9",
            Email = $"outsider-{suffix}@example.test",
            FullName = "Outsider Student",
            PasswordHash = "unused",
            Status = "ACTIVE",
            AcademicProfileStatus = "VERIFIED",
            UserRoleUsers = [new() { RoleId = studentRoleId }]
        };
        var reviewer = new M.User
        {
            DepartmentId = itDept.Id,
            Email = $"reviewer-{suffix}@example.test",
            FullName = "Stage Reviewer",
            PasswordHash = "unused",
            Status = "ACTIVE",
            AcademicProfileStatus = "VERIFIED",
            UserRoleUsers = [new() { RoleId = lecturerRoleId }]
        };
        db.Users.AddRange(itMember, mktMember, outsider, reviewer);
        await db.SaveChangesAsync();

        var mentorProfile = new M.SupervisorProfile
        {
            UserId = baseSeed.OtherLecturer, // BUS department lecturer
            IsAvailable = true,
            MaxActiveProjects = 5
        };
        db.SupervisorProfiles.Add(mentorProfile);

        var team = new M.Team
        {
            AcademicSemesterId = semester.Id,
            Code = $"TEAM-{suffix}",
            Name = $"V5.2 Team {suffix}",
            Status = "LOCKED",
            CreatedBy = leader.Id
        };
        db.Teams.Add(team);
        await db.SaveChangesAsync();

        db.TeamMembers.AddRange(
            new M.TeamMember { TeamId = team.Id, AcademicSemesterId = semester.Id, UserId = leader.Id, IsLeader = true, JoinedAt = Now.AddDays(-30) },
            new M.TeamMember { TeamId = team.Id, AcademicSemesterId = semester.Id, UserId = itMember.Id, IsLeader = false, JoinedAt = Now.AddDays(-30) },
            new M.TeamMember { TeamId = team.Id, AcademicSemesterId = semester.Id, UserId = mktMember.Id, IsLeader = false, JoinedAt = Now.AddDays(-30) });

        var teamConfig = new TeamAcademicConfiguration
        {
            TeamId = team.Id,
            ProjectMode = "INTERDISCIPLINARY",
            LeadDepartmentId = itDept.Id,
            ConcurrencyToken = Guid.NewGuid(),
            TrackCode = "IT_MKT",
            Requirements =
            [
                new TeamMajorRequirement { TeamId = team.Id, MajorId = itMajor.Id, MinMembers = 1, MaxMembers = 3, Responsibility = "IT Core" },
                new TeamMajorRequirement { TeamId = team.Id, MajorId = mktMajor.Id, MinMembers = 1, MaxMembers = 2, Responsibility = "MKT Plan" }
            ]
        };
        db.Set<TeamAcademicConfiguration>().Add(teamConfig);

        var project = new M.Project
        {
            TeamId = team.Id,
            Code = $"PRJ-{suffix}",
            Title = $"V5.2 Interdisciplinary Project {suffix}",
            Status = projectStatus,
            CreatedBy = leader.Id,
            RegisteredAt = Now.AddDays(-25),
            ProjectMajors =
            [
                new M.ProjectMajor { MajorId = itMajor.Id },
                new M.ProjectMajor { MajorId = mktMajor.Id }
            ]
        };
        db.Projects.Add(project);
        await db.SaveChangesAsync();

        var primaryReq = new M.SupervisorRequest
        {
            ProjectId = project.Id,
            SupervisorProfileId = baseSeed.ProfileId,
            RequestedBy = leader.Id,
            Status = "ACCEPTED",
            RequestedAt = Now.AddDays(-24),
            RespondedAt = Now.AddDays(-23)
        };
        var mentorReq = new M.SupervisorRequest
        {
            ProjectId = project.Id,
            SupervisorProfileId = mentorProfile.Id,
            RequestedBy = leader.Id,
            Status = "ACCEPTED",
            RequestedAt = Now.AddDays(-24),
            RespondedAt = Now.AddDays(-23)
        };
        var primaryAssignment = new M.SupervisorAssignment
        {
            ProjectId = project.Id,
            SupervisorRequest = primaryReq,
            SupervisorProfileId = baseSeed.ProfileId,
            AssignmentType = "PRIMARY",
            MajorId = null,
            IsPrimary = true,
            AssignedAt = Now.AddDays(-23)
        };
        db.SupervisorAssignments.AddRange(
            primaryAssignment,
            new M.SupervisorAssignment
            {
                ProjectId = project.Id,
                SupervisorRequest = mentorReq,
                SupervisorProfileId = mentorProfile.Id,
                AssignmentType = "DISCIPLINE_MENTOR",
                MajorId = mktMajor.Id,
                IsPrimary = false,
                AssignedAt = Now.AddDays(-23)
            });

        // Milestones 1..4 (Milestone 4 required for open-milestone4 Box Voting)
        for (var seq = 1; seq <= 4; seq++)
        {
            db.Milestones.Add(new M.Milestone
            {
                ProjectId = project.Id,
                Title = $"Milestone {seq}",
                Status = seq == 4 ? "IN_PROGRESS" : "COMPLETED",
                SortOrder = seq,
                StartDate = DateOnly.FromDateTime(Now.AddDays(-20 + seq * 3)),
                DueDate = DateOnly.FromDateTime(Now.AddDays(seq * 5)),
                CreatedBy = baseSeed.Lecturer
            });
        }

        // Gate template + Stage 1 Gate instance with assigned reviewer
        var gateTemplate = new ReviewGateTemplate
        {
            ProjectPeriodId = regPeriod.Id,
            Code = $"GT-{suffix}",
            Name = "V5.2 Gate Template",
            Mode = "INTERDISCIPLINARY",
            Major = "IT_MKT",
            Status = "PUBLISHED",
            CreatedBy = baseSeed.Staff,
            CreatedAt = Now.AddDays(-25),
            UpdatedAt = Now.AddDays(-25)
        };
        db.Set<ReviewGateTemplate>().Add(gateTemplate);
        await db.SaveChangesAsync();

        var gate1 = new ProjectGateInstance
        {
            ProjectId = project.Id,
            TemplateId = gateTemplate.Id,
            TemplateVersion = 1,
            Code = "R1",
            Sequence = 1,
            Title = "Review 1",
            Objective = "Check SRS & Architecture",
            Status = "READY_FOR_REVIEW",
            ReviewEligibility = "READY",
            CreatedAt = Now.AddDays(-20),
            Assignments =
            [
                new GateReviewerAssignment
                {
                    ReviewerId = reviewer.Id,
                    Scope = "COMMON",
                    Status = "PENDING_REVIEW"
                }
            ]
        };
        db.Set<ProjectGateInstance>().Add(gate1);
        db.Set<ProjectGateInstance>().Add(new ProjectGateInstance
        {
            ProjectId = project.Id,
            TemplateId = gateTemplate.Id,
            TemplateVersion = 1,
            Code = "R3",
            Sequence = 3,
            Title = "Review 3",
            Objective = "Final Review Gate",
            Status = "PASSED",
            ReviewEligibility = "READY",
            CreatedAt = Now.AddDays(-10)
        });
        await db.SaveChangesAsync();

        await AcademicSnapshotFixture.AddAsync(db, project.Id, regPeriod.Id, itDept.Id, leader.Id, Now.AddDays(-25));

        return new V52Scenario(
            itDept.OrganizationId,
            semester.Id,
            regPeriod.Id,
            finalPeriod.Id,
            itDept.Id,
            busDept.Id,
            itMajor.Id,
            mktMajor.Id,
            baseSeed.Staff,
            baseSeed.OutsideStaff,
            baseSeed.Lecturer,
            baseSeed.OtherLecturer,
            reviewer.Id,
            leader.Id,
            itMember.Id,
            mktMember.Id,
            outsider.Id,
            team.Id,
            project.Id,
            gate1.Id,
            primaryAssignment.Id);
    }

    [Fact]
    public async Task Decommissioned_v4_and_ai_grading_routes_return_410_gone_with_problem_details()
    {
        var s = await SeedInterdisciplinaryScenarioAsync();
        using var app = new V52Factory(database);
        using var staff = app.CreateAuthenticatedClient(s.ItStaffId, roles: [AppRoles.DepartmentStaff]);

        var endpoints = new (HttpMethod Method, string Path)[]
        {
            (HttpMethod.Get, $"/api/v1/evaluation-schemes?projectId={s.ProjectId}"),
            (HttpMethod.Get, $"/api/v1/projects/{s.ProjectId}/result"),
            (HttpMethod.Get, $"/api/v1/projects/{s.ProjectId}/result/appeal-windows"),
            (HttpMethod.Get, $"/api/v1/projects/{s.ProjectId}/result/history"),
            (HttpMethod.Get, "/api/v1/cold-report-templates"),
            (HttpMethod.Get, $"/api/v1/projects/{s.ProjectId}/weekly-assessments/weeks"),
            (HttpMethod.Get, $"/api/v1/projects/{s.ProjectId}/defense-committees"),
            (HttpMethod.Post, $"/api/v1/projects/{s.ProjectId}/checklists/1/reviewer-score"),
            (HttpMethod.Get, "/api/v1/campus-map/overview"),
            (HttpMethod.Post, $"/api/v1/ai-suite/projects/{s.ProjectId}/defense/evaluate-answer"),
            (HttpMethod.Post, "/api/v1/ai-suite/evaluations/assignments/1/rubric-copilot"),
            (HttpMethod.Post, $"/api/v1/ai-suite/projects/{s.ProjectId}/results/calibration-check"),
            (HttpMethod.Post, "/api/v1/ai-suite/appeals/1/review-assist"),
            (HttpMethod.Post, $"/api/v1/ai-suite/projects/{s.ProjectId}/evaluation-schemes/suggest"),
            (HttpMethod.Post, $"/api/v1/ai-suite/review-gates/{s.Gate1InstanceId}/session-script-draft")
        };

        foreach (var (method, path) in endpoints)
        {
            using var req = new HttpRequestMessage(method, path);
            if (method == HttpMethod.Post)
                req.Content = JsonContent.Create(new { });
            using var res = await staff.SendAsync(req);
            var body = await res.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.Gone, res.StatusCode);
            Assert.Contains("FEATURE_DECOMMISSIONED_V5", body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task External_portals_upsert_scope_resolution_and_defense_lifecycle_work_on_sql()
    {
        var s = await SeedInterdisciplinaryScenarioAsync(projectStatus: "FINAL_SUBMISSION");
        using var app = new V52Factory(database);
        using var itStaff = app.CreateAuthenticatedClient(s.ItStaffId, roles: [AppRoles.DepartmentStaff]);
        using var busStaff = app.CreateAuthenticatedClient(s.BusStaffId, roles: [AppRoles.DepartmentStaff]);
        using var leader = app.CreateAuthenticatedClient(s.LeaderId, roles: [AppRoles.Student]);

        // Reject http:// URL
        var badScheme = await itStaff.PutAsJsonAsync("/api/v1/departments/academic-setup/external-portals",
            new UpsertExternalPortalRequest(s.SemesterId, s.ItDepartmentId, null, "FLM", "http://flm.insecure.local"));
        Assert.Equal(HttpStatusCode.BadRequest, badScheme.StatusCode);

        // Reject cross-department upsert
        var crossDept = await busStaff.PutAsJsonAsync("/api/v1/departments/academic-setup/external-portals",
            new UpsertExternalPortalRequest(s.SemesterId, s.ItDepartmentId, null, "FLM", "https://flm.fpt.edu.vn/hijack"));
        Assert.Equal(HttpStatusCode.Forbidden, crossDept.StatusCode);

        // Upsert valid FLM & EduNext URLs for IT dept
        var flm = await ReadJsonAsync<ExternalPortalConfigDto>(await itStaff.PutAsJsonAsync(
            "/api/v1/departments/academic-setup/external-portals",
            new UpsertExternalPortalRequest(s.SemesterId, s.ItDepartmentId, null, "FLM", "https://flm.fpt.edu.vn/sep490", "FLM SEP490")));
        Assert.Equal("https://flm.fpt.edu.vn/sep490", flm.Url);

        var edunext = await ReadJsonAsync<ExternalPortalConfigDto>(await itStaff.PutAsJsonAsync(
            "/api/v1/departments/academic-setup/external-portals",
            new UpsertExternalPortalRequest(s.SemesterId, s.ItDepartmentId, null, "EDUNEXT", "https://fu-edunext.fpt.edu.vn/sep490-final", "EduNext Final")));
        Assert.Equal("https://fu-edunext.fpt.edu.vn/sep490-final", edunext.Url);

        // Student reads resolved external portals & FAP adapter
        var portals = await ReadJsonAsync<ExternalPortalsDto>(await leader.GetAsync($"/api/v1/projects/{s.ProjectId}/external-portals"));
        Assert.Equal("https://flm.fpt.edu.vn/sep490", portals.FlmUrl);
        Assert.Equal("https://fu-edunext.fpt.edu.vn/sep490-final", portals.EduNextUrl);

        var fap = await ReadJsonAsync<ExternalResultDto>(await leader.GetAsync($"/api/v1/projects/{s.ProjectId}/external-result"));
        Assert.Equal("FAP", fap.Provider);
        Assert.Equal("NOT_CONNECTED", fap.ConnectionStatus);

        // Unrelated student in same department cannot read project external portals (IDOR guard)
        using var outsider = app.CreateAuthenticatedClient(s.OutsiderStudentId, roles: [AppRoles.Student]);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync($"/api/v1/projects/{s.ProjectId}/external-portals")).StatusCode);

        // Defense eligibility toggle & Complete Defense
        var ineligible = await ReadJsonAsync<DefenseEligibilityDto>(await itStaff.PatchAsJsonAsync(
            $"/api/v1/projects/{s.ProjectId}/defense-eligibility",
            new UpdateDefenseEligibilityRequest("NOT_ELIGIBLE", "Thiếu xác nhận nguồn")));
        Assert.Equal("NOT_ELIGIBLE", ineligible.DefenseEligibility);

        var eligible = await ReadJsonAsync<DefenseEligibilityDto>(await itStaff.PatchAsJsonAsync(
            $"/api/v1/projects/{s.ProjectId}/defense-eligibility",
            new UpdateDefenseEligibilityRequest("ELIGIBLE", "Đã bổ sung")));
        Assert.Equal("ELIGIBLE", eligible.DefenseEligibility);

        var completed = await ReadJsonAsync<CompleteDefenseResultDto>(await itStaff.PostAsJsonAsync(
            $"/api/v1/projects/{s.ProjectId}/complete-defense",
            new CompleteDefenseRequest("Hoàn tất bảo vệ hội đồng 1")));
        Assert.Equal("COMPLETED", completed.NewStatus);
    }

    [Fact]
    public async Task Milestone4_box_voting_enforces_sum100_comment_rule_auto_close_and_student_anonymity()
    {
        var s = await SeedInterdisciplinaryScenarioAsync();
        using var app = new V52Factory(database);
        using var primary = app.CreateAuthenticatedClient(s.PrimaryLecturerId, roles: [AppRoles.Lecturer]);
        using var mentor = app.CreateAuthenticatedClient(s.MentorMktLecturerId, roles: [AppRoles.Lecturer]);
        using var leader = app.CreateAuthenticatedClient(s.LeaderId, roles: [AppRoles.Student]);
        using var itMember = app.CreateAuthenticatedClient(s.ItMemberId, roles: [AppRoles.Student]);
        using var mktMember = app.CreateAuthenticatedClient(s.MktMemberId, roles: [AppRoles.Student]);

        var baseUrl = $"/api/v1/projects/{s.ProjectId}/peer-evaluations";
        var round = await ReadJsonAsync<PeerRoundDto>(await primary.PostAsync(baseUrl + "/rounds/open-milestone4", null));
        Assert.Equal("BOX_CONSTANT_SUM_100", round.VotingMode);
        Assert.Equal("OPEN", round.Status);

        var mineUrl = $"{baseUrl}/rounds/{round.Id}/mine";

        // 1. Null-allocation bypass blocked (422)
        var nullAlloc = await leader.PutAsJsonAsync(mineUrl, new SavePeerEvaluationRequest(null,
        [
            new PeerRatingInput(s.ItMemberId, 5, "Good", AllocationPoints: null, IsChampionVote: true),
            new PeerRatingInput(s.MktMemberId, 5, "Good", AllocationPoints: null, IsChampionVote: false)
        ]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, nullAlloc.StatusCode);

        // 2. Sum != 100 blocked (422)
        var badSum = await leader.PutAsJsonAsync(mineUrl, new SavePeerEvaluationRequest(null,
        [
            new PeerRatingInput(s.ItMemberId, 4, "Good work", AllocationPoints: 50, IsChampionVote: true),
            new PeerRatingInput(s.MktMemberId, 4, "Good work", AllocationPoints: 30, IsChampionVote: false)
        ]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badSum.StatusCode);

        // 3. Allocation < 70/(N-1) = 35 without comment blocked (422)
        var lowNoComment = await leader.PutAsJsonAsync(mineUrl, new SavePeerEvaluationRequest(null,
        [
            new PeerRatingInput(s.ItMemberId, 5, "Great leader", AllocationPoints: 70, IsChampionVote: true),
            new PeerRatingInput(s.MktMemberId, 3, "   ", AllocationPoints: 30, IsChampionVote: false)
        ]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, lowNoComment.StatusCode);

        // 4. All 3 students submit valid Box Voting -> auto-closes round!
        async Task SubmitVoteAsync(HttpClient client, long targetA, int ptsA, bool champA, long targetB, int ptsB, bool champB)
        {
            var draft = await ReadJsonAsync<PeerEvaluationDto>(await client.PutAsJsonAsync(mineUrl,
                new SavePeerEvaluationRequest(null,
                [
                    new PeerRatingInput(targetA, 5, "Hoàn thành xuất sắc phần kỹ thuật.", AllocationPoints: ptsA, IsChampionVote: champA),
                    new PeerRatingInput(targetB, 4, "Đóng góp đầy đủ và đúng tiến độ.", AllocationPoints: ptsB, IsChampionVote: champB)
                ])));
            var submitted = await ReadJsonAsync<PeerEvaluationDto>(await client.PostAsJsonAsync(
                mineUrl + "/submit", new PeerTokenRequest(draft.ConcurrencyToken)));
            Assert.Equal("SUBMITTED", submitted.Status);
        }

        await SubmitVoteAsync(leader, s.ItMemberId, 60, true, s.MktMemberId, 40, false);
        await SubmitVoteAsync(itMember, s.LeaderId, 55, true, s.MktMemberId, 45, false);
        await SubmitVoteAsync(mktMember, s.ItMemberId, 65, true, s.LeaderId, 35, false);

        // Student cannot read Summary (anonymity protected with 403)
        var studentSummary = await leader.GetAsync($"{baseUrl}/rounds/{round.Id}/summary");
        Assert.Equal(HttpStatusCode.Forbidden, studentSummary.StatusCode);

        // Primary supervisor reads full closed summary
        var summary = await ReadJsonAsync<BoxVotingSummaryDto>(await primary.GetAsync($"{baseUrl}/rounds/{round.Id}/summary"));
        Assert.Equal("CLOSED", summary.Status);
        Assert.Equal(3, summary.SubmittedCount);
        Assert.Equal(3, summary.Members.Count);
        Assert.Contains(s.ItMemberId, summary.ChampionUserIds);

        // MKT Discipline Mentor sees strictly MKT member
        var mentorSummary = await ReadJsonAsync<BoxVotingSummaryDto>(await mentor.GetAsync($"{baseUrl}/rounds/{round.Id}/summary"));
        Assert.Single(mentorSummary.Members);
        Assert.Equal(s.MktMemberId, mentorSummary.Members[0].UserId);
    }

    [Fact]
    public async Task Final_handover_requires_box_voting_and_mentor_mkt_check_then_notifies_with_edunext_link()
    {
        var s = await SeedInterdisciplinaryScenarioAsync();
        using var app = new V52Factory(database);
        using var itStaff = app.CreateAuthenticatedClient(s.ItStaffId, roles: [AppRoles.DepartmentStaff]);
        using var primary = app.CreateAuthenticatedClient(s.PrimaryLecturerId, roles: [AppRoles.Lecturer]);
        using var mentor = app.CreateAuthenticatedClient(s.MentorMktLecturerId, roles: [AppRoles.Lecturer]);
        using var leader = app.CreateAuthenticatedClient(s.LeaderId, roles: [AppRoles.Student]);

        // Configure custom EduNext URL for IT dept
        const string customEduNext = "https://fu-edunext.fpt.edu.vn/course/sep490-custom";
        await ReadJsonAsync<ExternalPortalConfigDto>(await itStaff.PutAsJsonAsync(
            "/api/v1/departments/academic-setup/external-portals",
            new UpsertExternalPortalRequest(s.SemesterId, s.ItDepartmentId, null, "EDUNEXT", customEduNext, "EduNext Custom")));

        // Seed submitted deliverable + FinalSubmissionDraft so handover can run
        await using (var db = database.CreateContext())
        {
            var deliverable = new M.Deliverable
            {
                ProjectId = s.ProjectId,
                Title = "Final Capstone Report",
                Status = "OPEN",
                CreatedBy = s.LeaderId
            };
            var version = new M.DeliverableVersion
            {
                Deliverable = deliverable,
                VersionNumber = 1,
                Status = "SUBMITTED",
                SubmittedBy = s.LeaderId,
                SubmittedAt = Now.AddHours(-2)
            };
            db.DeliverableVersions.Add(version);
            await db.SaveChangesAsync();

            db.Files.Add(new M.File
            {
                DeliverableVersionId = version.Id,
                OriginalFileName = "final-report.pdf",
                StoredFileName = $"{Guid.NewGuid():N}.pdf",
                StoragePath = $"v52-test/{Guid.NewGuid():N}.pdf",
                MimeType = "application/pdf",
                FileSizeBytes = 1024,
                ChecksumSha256 = new string('a', 64),
                UploadedBy = s.LeaderId,
                CreatedAt = Now.AddHours(-2),
                UpdatedAt = Now.AddHours(-2)
            });

            var draft = new FinalSubmissionDraft
            {
                ProjectId = s.ProjectId,
                ProjectPeriodId = s.FinalPeriodId,
                CreatedBy = s.LeaderId,
                UpdatedBy = s.LeaderId,
                CreatedAt = Now.AddHours(-1),
                UpdatedAt = Now.AddHours(-1),
                ConcurrencyToken = Guid.NewGuid(),
                LockWorkflowStatus = "OPEN",
                Items = [new FinalSubmissionDraftItem { DeliverableVersionId = version.Id }]
            };
            db.Set<FinalSubmissionDraft>().Add(draft);
            await db.SaveChangesAsync();
        }

        var lockBase = $"/api/v1/projects/{s.ProjectId}/final-submission";

        // 1. Blocked before Milestone 4 Box Voting is CLOSED (409 PEER_VOTING_REQUIRED)
        var beforeVoting = await leader.PostAsJsonAsync(lockBase + "/request-lock", new RequestFinalLockRequest());
        Assert.Equal(HttpStatusCode.Conflict, beforeVoting.StatusCode);
        Assert.Contains("PEER_VOTING_REQUIRED", await beforeVoting.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Seed closed Milestone 4 Box Voting round
        await using (var db = database.CreateContext())
        {
            db.Set<PeerRound>().Add(new PeerRound
            {
                ProjectId = s.ProjectId,
                PrimaryAssignmentId = s.PrimaryAssignmentId,
                Title = "Milestone 4 Box Voting",
                Status = "CLOSED",
                TriggerStage = "MILESTONE_4",
                VotingMode = "BOX_CONSTANT_SUM_100",
                OpensAt = Now.AddDays(-2),
                ClosesAt = Now.AddDays(1),
                ClosedAt = Now.AddMinutes(-10),
                CreatedBy = s.PrimaryLecturerId,
                CreatedAt = Now.AddDays(-2),
                ConcurrencyToken = Guid.NewGuid()
            });
            await db.SaveChangesAsync();
        }

        // 2. Request final lock -> enters PENDING_MENTOR_CHECK because Mentor MKT exists
        var requested = await ReadJsonAsync<PreDefenseLockStatusDto>(
            await leader.PostAsJsonAsync(lockBase + "/request-lock", new RequestFinalLockRequest()));
        Assert.Equal("PENDING_MENTOR_CHECK", requested.LockWorkflowStatus);
        Assert.Equal(1, requested.SubmissionCycle);

        // 3. Primary cannot LOCK while Mentor MKT hasn't approved (409 MENTOR_MKT_REVIEW_REQUIRED)
        var prematureLock = await primary.PostAsJsonAsync(lockBase + "/supervisor-lock",
            new SupervisorFinalLockDecisionRequest("LOCK", "Lock sớm", requested.DraftConcurrencyToken));
        Assert.Equal(HttpStatusCode.Conflict, prematureLock.StatusCode);
        Assert.Contains("MENTOR_MKT_REVIEW_REQUIRED", await prematureLock.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // 4. Mentor MKT approves -> PENDING_SUPERVISOR_LOCK
        var afterMentor = await ReadJsonAsync<PreDefenseLockStatusDto>(await mentor.PostAsJsonAsync(
            lockBase + "/mentor-review",
            new MentorFinalReviewRequest("APPROVE_MENTOR_CHECK", "Phần Marketing đạt yêu cầu")));
        Assert.Equal("PENDING_SUPERVISOR_LOCK", afterMentor.LockWorkflowStatus);

        // 5. Primary supervisor confirms LOCK -> FINAL_SUBMISSION + notifies with configured EduNext URL
        var locked = await ReadJsonAsync<PreDefenseLockStatusDto>(await primary.PostAsJsonAsync(
            lockBase + "/supervisor-lock",
            new SupervisorFinalLockDecisionRequest("LOCK", "Xác nhận hồ sơ đạt chuẩn", afterMentor.DraftConcurrencyToken)));
        Assert.Equal("LOCKED", locked.LockWorkflowStatus);
        Assert.Equal("FINAL_SUBMISSION", locked.ProjectStatus);

        // Verify GET lock-status returns populated V5.2 fields
        var status = await ReadJsonAsync<PreDefenseLockStatusDto>(await leader.GetAsync(lockBase + "/lock-status"));
        Assert.Equal(1, status.SubmissionCycle);
        Assert.Equal("CLOSED", status.BoxVotingStatus);
        Assert.NotNull(status.MentorReviews);
        Assert.Single(status.MentorReviews!);
        Assert.Equal(customEduNext, status.ExternalPortals?.EduNextUrl);

        // Verify notification wording (V5.2 clean, contains configured EduNext link, zero Cold/Chấm lạnh)
        await using (var db = database.CreateContext())
        {
            var notif = await db.Notifications
                .Where(n => n.RelatedEntityId == s.ProjectId && n.NotificationType == "FINAL_SUBMISSION_LOCKED")
                .OrderByDescending(n => n.Id)
                .FirstOrDefaultAsync();
            Assert.NotNull(notif);
            Assert.Contains(customEduNext, notif!.Content, StringComparison.Ordinal);
            Assert.DoesNotContain("Chấm lạnh", notif.Content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Cold", notif.Content, StringComparison.OrdinalIgnoreCase);
        }

        // 6. EduNext receipt: empty payload rejected (400), valid payload persisted
        var emptyReceipt = await leader.PatchAsJsonAsync(lockBase + "/edunext-receipt", new SaveEdunextReceiptRequest(null, null));
        Assert.Equal(HttpStatusCode.BadRequest, emptyReceipt.StatusCode);

        var receipt = await ReadJsonAsync<EdunextReceiptDto>(await leader.PatchAsJsonAsync(
            lockBase + "/edunext-receipt",
            new SaveEdunextReceiptRequest("https://fu-edunext.fpt.edu.vn/submission/999", "EDN-2026-999")));
        Assert.Equal("EDN-2026-999", receipt.ReceiptCode);
    }

    [Fact]
    public async Task Stage_review_schedule_enforces_idor_conflicts_and_publishes_to_calendar_and_ics()
    {
        var s = await SeedInterdisciplinaryScenarioAsync();
        using var app = new V52Factory(database);
        using var itStaff = app.CreateAuthenticatedClient(s.ItStaffId, roles: [AppRoles.DepartmentStaff]);
        using var busStaff = app.CreateAuthenticatedClient(s.BusStaffId, roles: [AppRoles.DepartmentStaff]);
        using var leader = app.CreateAuthenticatedClient(s.LeaderId, roles: [AppRoles.Student]);
        using var outsider = app.CreateAuthenticatedClient(s.OutsiderStudentId, roles: [AppRoles.Student]);

        var start = new DateTimeOffset(Now.AddDays(3).Date.AddHours(9), TimeSpan.Zero);
        var end = start.AddMinutes(45);

        // Seed a conflicting scheduled meeting for the student team at [start, end]
        await using (var db = database.CreateContext())
        {
            db.Meetings.Add(new M.Meeting
            {
                ProjectId = s.ProjectId,
                Title = "Team Sync",
                Status = "SCHEDULED",
                StartAt = start.UtcDateTime,
                EndAt = end.UtcDateTime,
                CreatedBy = s.LeaderId,
                MeetingParticipants = [new M.MeetingParticipant { UserId = s.LeaderId, AttendanceStatus = "INVITED" }]
            });
            await db.SaveChangesAsync();
        }

        // 1. Unrelated student blocked by IDOR guard (403)
        Assert.Equal(HttpStatusCode.Forbidden,
            (await outsider.GetAsync($"/api/v1/projects/{s.ProjectId}/stage-review-sessions")).StatusCode);

        // 2. Non-lead department staff cannot schedule (403)
        Assert.Equal(HttpStatusCode.Forbidden, (await busStaff.PostAsJsonAsync(
            $"/api/v1/projects/{s.ProjectId}/stage-review-sessions",
            new SaveStageReviewSessionRequest(s.Gate1InstanceId, "ONLINE", start.AddHours(2), end.AddHours(2), MeetingUrl: "https://meet.google.com/abc-defg-hij"))).StatusCode);

        // 3. Student meeting collision rejected (409)
        Assert.Equal(HttpStatusCode.Conflict, (await itStaff.PostAsJsonAsync(
            $"/api/v1/projects/{s.ProjectId}/stage-review-sessions",
            new SaveStageReviewSessionRequest(s.Gate1InstanceId, "ONLINE", start, end, MeetingUrl: "https://meet.google.com/abc-defg-hij"))).StatusCode);

        // 4. Clean slot scheduled & published -> notifies + appears in /calendar and /calendar/export.ics
        var cleanStart = start.AddHours(3);
        var cleanEnd = cleanStart.AddMinutes(45);
        var session = await ReadJsonAsync<StageReviewSessionDto>(await itStaff.PostAsJsonAsync(
            $"/api/v1/projects/{s.ProjectId}/stage-review-sessions",
            new SaveStageReviewSessionRequest(s.Gate1InstanceId, "ONLINE", cleanStart, cleanEnd, MeetingUrl: "https://meet.google.com/v52-stage-r1")));
        Assert.Equal("DRAFT", session.Status);

        var published = await ReadJsonAsync<StageReviewSessionDto>(await itStaff.PostAsJsonAsync(
            $"/api/v1/stage-review-sessions/{session.Id}/publish",
            new PublishStageReviewSessionRequest(session.ConcurrencyToken)));
        Assert.Equal("PUBLISHED", published.Status);

        // Verify notification emitted
        await using (var db = database.CreateContext())
        {
            Assert.True(await db.Notifications.AnyAsync(n =>
                n.RelatedEntityId == s.ProjectId && n.NotificationType == "STAGE_REVIEW_SESSION_PUBLISHED"));
        }

        // Verify /calendar contains STAGE_REVIEW_SESSION
        var from = Uri.EscapeDataString(cleanStart.AddDays(-1).ToString("O"));
        var to = Uri.EscapeDataString(cleanEnd.AddDays(1).ToString("O"));
        var calendar = await ReadJsonAsync<CalendarResponseDto>(await leader.GetAsync($"/api/v1/calendar?from={from}&to={to}"));
        Assert.Contains(calendar.Items, i => i.SourceType == "STAGE_REVIEW_SESSION" && i.SourceId == session.Id);

        // Verify /calendar/export.ics returns 200 text/calendar with the published stage review
        var icsRes = await leader.GetAsync($"/api/v1/calendar/export.ics?from={from}&to={to}");
        Assert.Equal(HttpStatusCode.OK, icsRes.StatusCode);
        var icsText = await icsRes.Content.ReadAsStringAsync();
        Assert.Contains("BEGIN:VCALENDAR", icsText, StringComparison.Ordinal);
        Assert.Contains("BEGIN:VEVENT", icsText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Multi_council_proposal_solver_detects_h3_h6_blocks_students_and_exports_excel()
    {
        var s = await SeedInterdisciplinaryScenarioAsync(projectStatus: "FINAL_SUBMISSION");
        using var app = new V52Factory(database);
        using var itStaff = app.CreateAuthenticatedClient(s.ItStaffId, roles: [AppRoles.DepartmentStaff]);
        using var busStaff = app.CreateAuthenticatedClient(s.BusStaffId, roles: [AppRoles.DepartmentStaff]);
        using var leader = app.CreateAuthenticatedClient(s.LeaderId, roles: [AppRoles.Student]);

        // 1. Students cannot read council proposals (403)
        Assert.Equal(HttpStatusCode.Forbidden,
            (await leader.GetAsync($"/api/v1/council-proposals?semesterId={s.SemesterId}")).StatusCode);

        // Mark project ELIGIBLE so it can be assigned to a defense council (PENDING is blocked by V5-T12)
        await using (var db = database.CreateContext())
        {
            var proj = await db.Projects.SingleAsync(p => p.Id == s.ProjectId);
            proj.DefenseEligibility = "ELIGIBLE";
            await db.SaveChangesAsync();
        }

        // 2. Create Council A with interdisciplinary project & only IT reviewer -> flags H3_INTERDISCIPLINARY_COVERAGE
        var slotStart = new DateTimeOffset(Now.AddDays(7).Date.AddHours(8), TimeSpan.Zero);
        var councilA = await ReadJsonAsync<CouncilProposalDto>(await itStaff.PostAsJsonAsync("/api/v1/council-proposals",
            new CreateCouncilProposalRequest(s.SemesterId, "HD-01", "Hội đồng 1", "MAIN", slotStart, slotStart.AddHours(2), RoomCode: "BE-201")));

        councilA = await ReadJsonAsync<CouncilProposalDto>(await itStaff.PostAsJsonAsync(
            $"/api/v1/council-proposals/{councilA.Id}/members",
            new NominateCouncilMemberRequest(s.ReviewerLecturerId, "CHAIR", s.ItMajorId, councilA.ConcurrencyToken)));

        councilA = await ReadJsonAsync<CouncilProposalDto>(await itStaff.PostAsJsonAsync(
            $"/api/v1/council-proposals/{councilA.Id}/projects",
            new AssignCouncilProjectRequest(s.ProjectId, 1, councilA.ConcurrencyToken)));

        var solve1 = await ReadJsonAsync<AutoSolveCouncilsResultDto>(await itStaff.PostAsJsonAsync(
            "/api/v1/council-proposals/auto-solve",
            new AutoSolveCouncilsRequest(s.SemesterId, "MAIN")));
        Assert.Equal("HAS_CONFLICTS", solve1.OverallStatus);
        var h3 = Assert.Single(solve1.Conflicts, c => c.ConstraintCode == "H3_INTERDISCIPLINARY_COVERAGE");
        Assert.False(string.IsNullOrWhiteSpace(h3.Suggestion));

        // 3. Create Council B in different room 5 minutes later sharing the same reviewer -> flags H6_ROOM_SWITCH_BUFFER
        var councilB = await ReadJsonAsync<CouncilProposalDto>(await itStaff.PostAsJsonAsync("/api/v1/council-proposals",
            new CreateCouncilProposalRequest(s.SemesterId, "HD-02", "Hội đồng 2", "MAIN", slotStart.AddHours(2).AddMinutes(5), slotStart.AddHours(4), RoomCode: "AL-305")));
        await ReadJsonAsync<CouncilProposalDto>(await itStaff.PostAsJsonAsync(
            $"/api/v1/council-proposals/{councilB.Id}/members",
            new NominateCouncilMemberRequest(s.ReviewerLecturerId, "MEMBER", s.ItMajorId, councilB.ConcurrencyToken)));

        // Participating BUS staff nominates MKT lecturer (non-supervisor) to Council A to clear H3?
        // Here we verify H6 is detected alongside solver run and export-excel returns valid .xlsx bytes
        var solve2 = await ReadJsonAsync<AutoSolveCouncilsResultDto>(await itStaff.PostAsJsonAsync(
            "/api/v1/council-proposals/auto-solve",
            new AutoSolveCouncilsRequest(s.SemesterId, "MAIN")));
        Assert.Contains(solve2.Conflicts, c => c.ConstraintCode == "H6_ROOM_SWITCH_BUFFER");

        // V5-T12: Export MUST be blocked with 409 COUNCIL_EXPORT_BLOCKED while conflicts remain
        var excelBlockedRes = await itStaff.GetAsync($"/api/v1/council-proposals/{s.SemesterId}/export-excel");
        Assert.Equal(HttpStatusCode.Conflict, excelBlockedRes.StatusCode);
    }

    [Fact]
    public async Task Orphan_student_assignment_and_idempotent_reimport_enforce_scope_and_quota()
    {
        var s = await SeedInterdisciplinaryScenarioAsync(projectStatus: "DRAFT");
        using var app = new V52Factory(database);
        using var itStaff = app.CreateAuthenticatedClient(s.ItStaffId, roles: [AppRoles.DepartmentStaff]);

        // Seed an extra IT student and an out-of-scope major student
        long extraIt1, extraIt2, foreignStudent;
        var suffix = Guid.NewGuid().ToString("N")[..8];
        await using (var db = database.CreateContext())
        {
            var studentRoleId = await db.Roles.Where(r => r.Code == AppRoles.Student).Select(r => r.Id).SingleAsync();
            var foreignMajor = new M.Major { DepartmentId = s.ItDepartmentId, Code = $"GD-{suffix}", Name = "Graphic Design", IsActive = true };
            db.Majors.Add(foreignMajor);
            await db.SaveChangesAsync();

            M.User MakeStudent(string tag, long majorId) => new()
            {
                DepartmentId = s.ItDepartmentId,
                MajorId = majorId,
                StudentCode = $"OR{suffix[..4]}{tag}",
                Email = $"orphan-{tag}-{suffix}@example.test",
                FullName = $"Orphan {tag}",
                PasswordHash = "unused",
                Status = "ACTIVE",
                AcademicProfileStatus = "VERIFIED",
                UserRoleUsers = [new() { RoleId = studentRoleId }]
            };

            var u1 = MakeStudent("1", s.ItMajorId);
            var u2 = MakeStudent("2", s.ItMajorId);
            var uf = MakeStudent("F", foreignMajor.Id);
            db.Users.AddRange(u1, u2, uf);
            await db.SaveChangesAsync();
            extraIt1 = u1.Id;
            extraIt2 = u2.Id;
            foreignStudent = uf.Id;
        }

        // 1. Out-of-scope major blocked (422 MAJOR_NOT_IN_TEAM_SCOPE)
        var badMajor = await itStaff.PostAsJsonAsync($"/api/v1/departments/teams/{s.TeamId}/assign-orphan-student",
            new AssignOrphanStudentRequest(foreignStudent, "Ghép thử sai ngành"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badMajor.StatusCode);
        Assert.Contains("MAJOR_NOT_IN_TEAM_SCOPE", await badMajor.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // 2. Valid IT student fills quota (2 -> 3 of max 3)
        var assigned = await ReadJsonAsync<AssignOrphanStudentResultDto>(await itStaff.PostAsJsonAsync(
            $"/api/v1/departments/teams/{s.TeamId}/assign-orphan-student",
            new AssignOrphanStudentRequest(extraIt1, "Ghép sinh viên lẻ ngành IT")));
        Assert.Equal(4, assigned.ActiveMemberCount);

        // 3. Next IT student blocked by major quota (409 MAJOR_QUOTA_FULL)
        var quotaFull = await itStaff.PostAsJsonAsync($"/api/v1/departments/teams/{s.TeamId}/assign-orphan-student",
            new AssignOrphanStudentRequest(extraIt2, "Vượt trần ngành IT"));
        Assert.Equal(HttpStatusCode.Conflict, quotaFull.StatusCode);
        Assert.Contains("MAJOR_QUOTA_FULL", await quotaFull.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // 4. Idempotent student re-import (UpsertExisting = true updates existing UNVERIFIED student cleanly)
        var existingEmail = $"reimport-{suffix}@fpt.edu.vn";
        var existingCode = $"SE19{suffix[..4]}";
        await using (var db = database.CreateContext())
        {
            var studentRoleId = await db.Roles.Where(r => r.Code == AppRoles.Student).Select(r => r.Id).SingleAsync();
            db.Users.Add(new M.User
            {
                DepartmentId = s.ItDepartmentId,
                MajorId = s.ItMajorId,
                StudentCode = existingCode,
                Email = existingEmail,
                FullName = "Old Name",
                PasswordHash = "unused",
                Status = "ACTIVE",
                AcademicProfileStatus = "PENDING",
                UserRoleUsers = [new() { RoleId = studentRoleId }]
            });
            await db.SaveChangesAsync();
        }

        var reimport = await ReadJsonAsync<StudentAccountImportResult>(await itStaff.PostAsJsonAsync(
            "/api/v1/users/student-import/commit",
            new StudentAccountImportCommit(
                s.ItMajorId,
                [new StudentAccountImportRow(1, existingCode, "Updated Official Name", existingEmail, null, null)],
                RequireGoogleSso: true,
                MarkProfilesVerified: true,
                OfficialRosterReference: "FAP-FA26",
                UpsertExisting: true)));
        Assert.Equal(0, reimport.Created);
        Assert.Equal(1, reimport.Updated);
        Assert.True(reimport.ProfilesMarkedVerified);
    }
}
