using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.ProjectChecklists;
using AIPMS.Domain.Teams;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.IntegrationTests.Evaluations;
using Microsoft.EntityFrameworkCore;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.IntegrationTests.Security;

public sealed class ProjectChecklistAuthorizationTests(EvaluationDraftDatabaseFixture database)
    : IClassFixture<EvaluationDraftDatabaseFixture>
{
    private static DateTime Now => EvaluationDraftDatabaseFixture.Now;
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private static async Task<T> Body<T>(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {text}");
        return JsonSerializer.Deserialize<T>(text, JsonOpts)!;
    }

    private static async Task<string?> ReadProblemCode(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) return c.GetString();
        if (doc.RootElement.TryGetProperty("errorCode", out var ec) && ec.ValueKind == JsonValueKind.String) return ec.GetString();
        return null;
    }

    [Fact]
    public async Task Checklist_And_Diff_Enforce_FailClosed_AuthZ_N6_Masking_And_Revoked_Reviewer()
    {
        var s = await database.Seed(false);
        long itMajorId, unrelatedStudentId, unrelatedLecturerId, otherDeptStaffId, revokedReviewerId, activeReviewerId, primarySupId;

        await using (var db = database.CreateContext())
        {
            var project = await db.Projects.SingleAsync(p => p.Id == s.ProjectId);
            project.Status = "ACTIVE";
            project.TrackCode = AcademicTrackCodes.ItOnly;
            itMajorId = await db.ProjectMajors.Where(pm => pm.ProjectId == s.ProjectId).Select(pm => pm.MajorId).FirstAsync();

            var stuRoleId = await db.Roles.Where(r => r.Code == AppRoles.Student).Select(r => r.Id).SingleAsync();
            var lecRoleId = await db.Roles.Where(r => r.Code == AppRoles.Lecturer).Select(r => r.Id).SingleAsync();
            var staffRoleId = await db.Roles.Where(r => r.Code == AppRoles.DepartmentStaff).Select(r => r.Id).SingleAsync();
            var otherDeptId = (await db.Users.SingleAsync(u => u.Id == s.Scope.Users.OtherLecturer)).DepartmentId!.Value;

            var unrelatedStu = new M.User
            {
                Email = $"chk_unrel_stu_{Guid.NewGuid():N}@e2e.invalid",
                FullName = "Unrelated Student",
                PasswordHash = "unused",
                Status = "ACTIVE",
                DepartmentId = s.Scope.Users.DepartmentId,
                MajorId = itMajorId,
                UserRoleUsers = [new() { RoleId = stuRoleId }]
            };
            var unrelatedLec = new M.User
            {
                Email = $"chk_unrel_lec_{Guid.NewGuid():N}@e2e.invalid",
                FullName = "Unrelated Lecturer",
                PasswordHash = "unused",
                Status = "ACTIVE",
                DepartmentId = s.Scope.Users.DepartmentId,
                UserRoleUsers = [new() { RoleId = lecRoleId }]
            };
            var otherStaff = new M.User
            {
                Email = $"chk_other_staff_{Guid.NewGuid():N}@e2e.invalid",
                FullName = "Other Dept Staff",
                PasswordHash = "unused",
                Status = "ACTIVE",
                DepartmentId = otherDeptId,
                UserRoleUsers = [new() { RoleId = staffRoleId }]
            };
            var revokedRev = new M.User
            {
                Email = $"chk_rev_rev_{Guid.NewGuid():N}@e2e.invalid",
                FullName = "Revoked Gate Reviewer",
                PasswordHash = "unused",
                Status = "ACTIVE",
                DepartmentId = s.Scope.Users.DepartmentId,
                UserRoleUsers = [new() { RoleId = lecRoleId }]
            };
            db.Users.AddRange(unrelatedStu, unrelatedLec, otherStaff, revokedRev);
            await db.SaveChangesAsync();

            unrelatedStudentId = unrelatedStu.Id;
            unrelatedLecturerId = unrelatedLec.Id;
            otherDeptStaffId = otherStaff.Id;
            revokedReviewerId = revokedRev.Id;
            activeReviewerId = s.Scope.Users.Lecturer;
            primarySupId = await db.SupervisorAssignments.Where(a => a.ProjectId == s.ProjectId && a.IsPrimary)
                .Select(a => a.SupervisorProfile.UserId).SingleAsync();

            var tpl = new ReviewGateTemplate
            {
                Code = "TPL-CHKSEC-" + Guid.NewGuid().ToString("N")[..6],
                Name = "Checklist Security Gate Template",
                Mode = "SINGLE_MAJOR",
                Major = "IT_ONLY",
                Status = "PUBLISHED",
                Version = 1,
                CreatedBy = s.Scope.Users.Staff,
                CreatedAt = Now,
                UpdatedAt = Now
            };
            db.ReviewGateTemplates.Add(tpl);
            await db.SaveChangesAsync();

            var g1 = new ProjectGateInstance
            {
                ProjectId = s.ProjectId,
                TemplateId = tpl.Id,
                TemplateVersion = 1,
                Code = "G1",
                Sequence = 1,
                Title = "Review 1",
                Objective = "Check auth",
                Status = "IN_PROGRESS",
                ReviewEligibility = "READY",
                Required = true,
                WindowStart = Now.AddDays(-5),
                WindowEnd = Now.AddDays(5),
                CreatedAt = Now
            };
            db.ProjectGateInstances.Add(g1);
            await db.SaveChangesAsync();

            db.GateReviewerAssignments.AddRange(
                new GateReviewerAssignment
                {
                    GateInstanceId = g1.Id,
                    ReviewerId = activeReviewerId,
                    Scope = "COMMON",
                    Status = "PENDING_REVIEW",
                    ValidFrom = Now.AddDays(-1),
                    ValidUntil = Now.AddDays(5)
                },
                new GateReviewerAssignment
                {
                    GateInstanceId = g1.Id,
                    ReviewerId = revokedReviewerId,
                    Scope = "COMMON",
                    Status = "REVOKED",
                    ValidFrom = Now.AddDays(-5),
                    ValidUntil = Now.AddDays(5),
                    RevokedAt = Now.AddMinutes(-5),
                    RevokedBy = s.Scope.Users.Staff,
                    RevocationReason = "Reassigned reviewer"
                });
            await db.SaveChangesAsync();
        }

        using var app = new EvaluationFactory(database);
        using var leadStaff = app.CreateAuthenticatedClient(s.Scope.Users.Staff, roles: [AppRoles.DepartmentStaff]);
        using var teamStudent = app.CreateAuthenticatedClient(s.Scope.Users.Student, roles: [AppRoles.Student]);
        using var primarySup = app.CreateAuthenticatedClient(primarySupId, roles: [AppRoles.Lecturer]);
        using var activeReviewer = app.CreateAuthenticatedClient(activeReviewerId, roles: [AppRoles.Lecturer]);
        using var revokedReviewer = app.CreateAuthenticatedClient(revokedReviewerId, roles: [AppRoles.Lecturer]);
        using var unrelatedStudent = app.CreateAuthenticatedClient(unrelatedStudentId, roles: [AppRoles.Student]);
        using var unrelatedLecturer = app.CreateAuthenticatedClient(unrelatedLecturerId, roles: [AppRoles.Lecturer]);
        using var otherStaffClient = app.CreateAuthenticatedClient(otherDeptStaffId, roles: [AppRoles.DepartmentStaff]);

        // Create + Publish Master Template and instantiate DRAFT project checklist
        var masterTpl = await Body<MasterChecklistTemplateDto>(await leadStaff.PostAsJsonAsync("/api/v1/checklist-templates",
            new CreateMasterChecklistTemplateRequest(s.Scope.SemesterId, AcademicTrackCodes.ItOnly, "CHK-SEC1", "Security Checklist", s.Scope.Users.DepartmentId,
            [new("IT-01", "Core", "IT", itMajorId, "NONE", "Working build?", "Mandatory", 1.0m)])));
        await Body<MasterChecklistTemplateDto>(await leadStaff.PostAsync($"/api/v1/checklist-templates/{masterTpl.Id}/publish", null));
        var draftChk = await Body<ProjectGateChecklistDto>(
            await leadStaff.PostAsync($"/api/v1/projects/{s.ProjectId}/review-gates/G1/checklist?templateId={masterTpl.Id}", null));

        // 1. Negative (DRAFT): Team student cannot read DRAFT checklist -> 403
        var stuDraft = await teamStudent.GetAsync($"/api/v1/projects/{s.ProjectId}/review-gates/G1/checklist");
        Assert.Equal(HttpStatusCode.Forbidden, stuDraft.StatusCode);

        // 2. Negative (IDOR on DRAFT & Diff): Unrelated student, unrelated lecturer, other-dept staff -> 403 SCOPE_ACCESS_DENIED
        foreach (var rogue in new[] { unrelatedStudent, unrelatedLecturer, otherStaffClient })
        {
            var r1 = await rogue.GetAsync($"/api/v1/projects/{s.ProjectId}/review-gates/G1/checklist");
            Assert.Equal(HttpStatusCode.Forbidden, r1.StatusCode);
            Assert.Equal(WorkflowErrorCodes.ScopeAccessDenied, await ReadProblemCode(r1));

            var rDiff = await rogue.GetAsync($"/api/v1/projects/{s.ProjectId}/checklists/{draftChk.Id}/diff");
            Assert.Equal(HttpStatusCode.Forbidden, rDiff.StatusCode);
            Assert.Equal(WorkflowErrorCodes.ScopeAccessDenied, await ReadProblemCode(rDiff));
        }

        // Team student cannot access diff preview either -> 403 SCOPE_ACCESS_DENIED
        var stuDiff = await teamStudent.GetAsync($"/api/v1/projects/{s.ProjectId}/checklists/{draftChk.Id}/diff");
        Assert.Equal(HttpStatusCode.Forbidden, stuDiff.StatusCode);
        Assert.Equal(WorkflowErrorCodes.ScopeAccessDenied, await ReadProblemCode(stuDiff));

        // Positive: Lead staff CAN access diff preview -> 200
        var staffDiff = await Body<ChecklistDiffPreviewDto>(await leadStaff.GetAsync($"/api/v1/projects/{s.ProjectId}/checklists/{draftChk.Id}/diff"));
        Assert.Equal(draftChk.Id, staffDiff.ChecklistId);

        // Publish + record advisory evaluation (reviewer-score is decommissioned 410 in V5.2)
        await Body<ProjectGateChecklistDto>(await leadStaff.PostAsync($"/api/v1/projects/{s.ProjectId}/checklists/{draftChk.Id}/publish", null));
        await Body<ProjectGateChecklistDto>(await primarySup.PostAsJsonAsync($"/api/v1/projects/{s.ProjectId}/checklists/{draftChk.Id}/advisory",
            new SubmitAdvisoryEvaluationRequest([new("IT-01", "READY", "Secret advisor note")], "RECOMMEND_DEFENSE")));
        var decommissionedReviewerScore = await activeReviewer.PostAsJsonAsync($"/api/v1/projects/{s.ProjectId}/checklists/{draftChk.Id}/reviewer-score",
            new SubmitReviewerEvaluationRequest([new("IT-01", 1.0m, "Secret reviewer note")], "RECOMMEND_DEFENSE"));
        Assert.Equal(HttpStatusCode.Gone, decommissionedReviewerScore.StatusCode);
        Assert.Equal(WorkflowErrorCodes.FeatureDecommissionedV5, await ReadProblemCode(decommissionedReviewerScore));

        // 3. Negative (IDOR on PUBLISHED): Unrelated student, unrelated lecturer, other-dept staff STILL get 403 SCOPE_ACCESS_DENIED
        foreach (var rogue in new[] { unrelatedStudent, unrelatedLecturer, otherStaffClient })
        {
            var rPub = await rogue.GetAsync($"/api/v1/projects/{s.ProjectId}/review-gates/G1/checklist");
            Assert.Equal(HttpStatusCode.Forbidden, rPub.StatusCode);
            Assert.Equal(WorkflowErrorCodes.ScopeAccessDenied, await ReadProblemCode(rPub));
        }

        // 4. Negative (Revoked Gate Reviewer): returns 403 ASSIGNMENT_REVOKED
        var revRes = await revokedReviewer.GetAsync($"/api/v1/projects/{s.ProjectId}/review-gates/G1/checklist");
        Assert.Equal(HttpStatusCode.Forbidden, revRes.StatusCode);
        Assert.Equal(WorkflowErrorCodes.AssignmentRevoked, await ReadProblemCode(revRes));

        // 5. Positive (N6 Masking for Team Student on PUBLISHED): 200 OK with scores/notes/recommendations completely masked
        var stuView = await Body<ProjectGateChecklistDto>(await teamStudent.GetAsync($"/api/v1/projects/{s.ProjectId}/review-gates/G1/checklist"));
        Assert.Null(stuView.ScoreSummary);
        Assert.Equal("PENDING", stuView.AdvisorRecommendation);
        Assert.Equal("PENDING", stuView.ReviewerRecommendation);
        Assert.Equal("PENDING_RECOMMENDATIONS", stuView.Review3ConsensusStatus);
        Assert.All(stuView.Items, item =>
        {
            Assert.Null(item.ReviewerScore);
            Assert.Null(item.ReviewerNotes);
            Assert.Null(item.AdvisoryNotes);
        });

        // 6. Positive: Lead Staff, Primary Supervisor, and Active Reviewer read full unmasked advisory notes -> 200 OK
        foreach (var allowed in new[] { leadStaff, primarySup, activeReviewer })
        {
            var fullView = await Body<ProjectGateChecklistDto>(await allowed.GetAsync($"/api/v1/projects/{s.ProjectId}/review-gates/G1/checklist"));
            Assert.Equal("RECOMMEND_DEFENSE", fullView.AdvisorRecommendation);
            Assert.Contains(fullView.Items, i => i.AdvisoryNotes == "Secret advisor note");
        }
    }

    [Fact]
    public async Task MasterChecklistTemplate_Put_Delete_TrackScope_And_AuthZ_Enforce_Invariants()
    {
        var s = await database.Seed(false);
        long itMajorId, otherDeptStaffId, pureAdminId, gateInstanceId;

        await using (var db = database.CreateContext())
        {
            var project = await db.Projects.SingleAsync(p => p.Id == s.ProjectId);
            project.Status = "ACTIVE";
            project.TrackCode = AcademicTrackCodes.ItOnly;
            itMajorId = await db.ProjectMajors.Where(pm => pm.ProjectId == s.ProjectId).Select(pm => pm.MajorId).FirstAsync();

            var staffRoleId = await db.Roles.Where(r => r.Code == AppRoles.DepartmentStaff).Select(r => r.Id).SingleAsync();
            var adminRoleId = await db.Roles.Where(r => r.Code == AppRoles.Admin).Select(r => r.Id).SingleAsync();
            var otherDeptId = (await db.Users.SingleAsync(u => u.Id == s.Scope.Users.OtherLecturer)).DepartmentId!.Value;

            var otherStaff = new M.User
            {
                Email = $"cl07_other_staff_{Guid.NewGuid():N}@e2e.invalid",
                FullName = "CL07 Other Dept Staff",
                PasswordHash = "unused",
                Status = "ACTIVE",
                DepartmentId = otherDeptId,
                UserRoleUsers = [new() { RoleId = staffRoleId }]
            };
            var pureAdmin = new M.User
            {
                Email = $"cl07_pure_admin_{Guid.NewGuid():N}@e2e.invalid",
                FullName = "CL07 Pure Admin",
                PasswordHash = "unused",
                Status = "ACTIVE",
                DepartmentId = s.Scope.Users.DepartmentId,
                UserRoleUsers = [new() { RoleId = adminRoleId }]
            };
            db.Users.AddRange(otherStaff, pureAdmin);

            var gateTpl = new ReviewGateTemplate
            {
                Code = "TPL-CL07-" + Guid.NewGuid().ToString("N")[..6],
                Name = "CL07 Gate Template",
                Mode = "SINGLE_MAJOR",
                Major = "IT_ONLY",
                Status = "PUBLISHED",
                Version = 1,
                CreatedBy = s.Scope.Users.Staff,
                CreatedAt = Now,
                UpdatedAt = Now
            };
            db.ReviewGateTemplates.Add(gateTpl);
            await db.SaveChangesAsync();

            var g1 = new ProjectGateInstance
            {
                ProjectId = s.ProjectId,
                TemplateId = gateTpl.Id,
                TemplateVersion = 1,
                Code = "G1",
                Sequence = 1,
                Title = "Review 1",
                Objective = "CL07 reference check",
                Status = "IN_PROGRESS",
                ReviewEligibility = "READY",
                Required = true,
                WindowStart = Now.AddDays(-5),
                WindowEnd = Now.AddDays(5),
                CreatedAt = Now
            };
            db.ProjectGateInstances.Add(g1);
            await db.SaveChangesAsync();

            otherDeptStaffId = otherStaff.Id;
            pureAdminId = pureAdmin.Id;
            gateInstanceId = g1.Id;
        }

        using var app = new EvaluationFactory(database);
        using var leadStaff = app.CreateAuthenticatedClient(s.Scope.Users.Staff, roles: [AppRoles.DepartmentStaff]);
        using var otherStaffClient = app.CreateAuthenticatedClient(otherDeptStaffId, roles: [AppRoles.DepartmentStaff]);
        using var pureAdminClient = app.CreateAuthenticatedClient(pureAdminId, roles: [AppRoles.Admin]);
        using var studentClient = app.CreateAuthenticatedClient(s.Scope.Users.Student, roles: [AppRoles.Student]);
        using var lecturerClient = app.CreateAuthenticatedClient(s.Scope.Users.Lecturer, roles: [AppRoles.Lecturer]);

        // 1. Negative: Invalid TrackScope on POST -> 422
        var invalidCreate = await leadStaff.PostAsJsonAsync("/api/v1/checklist-templates",
            new CreateMasterChecklistTemplateRequest(s.Scope.SemesterId, AcademicTrackCodes.ItOnly, "CL07-BAD", "Bad Scope", s.Scope.Users.DepartmentId,
            [new("BAD-01", "Core", "FINANCE", itMajorId, "NONE", "Invalid scope?", "Mandatory", 1.0m)]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalidCreate.StatusCode);

        // 2. Positive: Create DRAFT template with lowercase TrackScope -> normalized uppercase
        var created = await Body<MasterChecklistTemplateDto>(await leadStaff.PostAsJsonAsync("/api/v1/checklist-templates",
            new CreateMasterChecklistTemplateRequest(s.Scope.SemesterId, AcademicTrackCodes.ItOnly, "CL07-TPL1", "Initial Draft Name", s.Scope.Users.DepartmentId,
            [
                new("IT-01", "Core", "it", itMajorId, "NONE", "Working build?", "Mandatory", 1.0m),
                new("CM-01", "Common", "common", null, "NONE", "Scope aligned?", "Recommended", 0.5m)
            ])));
        Assert.Equal("DRAFT", created.Status);
        Assert.Equal("IT", created.Items.Single(i => i.ItemCode == "IT-01").TrackScope);
        Assert.Equal("COMMON", created.Items.Single(i => i.ItemCode == "CM-01").TrackScope);

        // 3. Negative: Invalid TrackScope on PUT -> 422
        var invalidPut = await leadStaff.PutAsJsonAsync($"/api/v1/checklist-templates/{created.Id}",
            new UpdateMasterChecklistTemplateRequest("Updated Name", created.ConcurrencyToken,
            [new("IT-01", "Core", "UNKNOWN_SCOPE", itMajorId, "NONE", "Question?", "Mandatory", 1.0m)]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalidPut.StatusCode);

        // 4. Negative: Stale concurrency token on PUT -> 409 STALE_CONCURRENCY_TOKEN
        var stalePut = await leadStaff.PutAsJsonAsync($"/api/v1/checklist-templates/{created.Id}",
            new UpdateMasterChecklistTemplateRequest("Stale Update", Guid.NewGuid().ToString("N"),
            [new("IT-01", "Core", "IT", itMajorId, "NONE", "Question?", "Mandatory", 1.0m)]));
        Assert.Equal(HttpStatusCode.Conflict, stalePut.StatusCode);
        Assert.Equal(WorkflowErrorCodes.StaleConcurrencyToken, await ReadProblemCode(stalePut));

        // 5. Negative: Pure ADMIN -> 403 ADMIN_NOT_ACADEMIC_AUTHORITY; other dept staff -> 403 SCOPE_ACCESS_DENIED; student/lecturer -> 403
        var adminPut = await pureAdminClient.PutAsJsonAsync($"/api/v1/checklist-templates/{created.Id}",
            new UpdateMasterChecklistTemplateRequest("Admin Edit", created.ConcurrencyToken,
            [new("IT-01", "Core", "IT", itMajorId, "NONE", "Question?", "Mandatory", 1.0m)]));
        Assert.Equal(HttpStatusCode.Forbidden, adminPut.StatusCode);
        Assert.Equal(WorkflowErrorCodes.AdminNotAcademicAuthority, await ReadProblemCode(adminPut));

        var adminDel = await pureAdminClient.DeleteAsync($"/api/v1/checklist-templates/{created.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, adminDel.StatusCode);
        Assert.Equal(WorkflowErrorCodes.AdminNotAcademicAuthority, await ReadProblemCode(adminDel));

        var otherPut = await otherStaffClient.PutAsJsonAsync($"/api/v1/checklist-templates/{created.Id}",
            new UpdateMasterChecklistTemplateRequest("Other Dept Edit", created.ConcurrencyToken,
            [new("IT-01", "Core", "IT", itMajorId, "NONE", "Question?", "Mandatory", 1.0m)]));
        Assert.Equal(HttpStatusCode.Forbidden, otherPut.StatusCode);
        Assert.Equal(WorkflowErrorCodes.ScopeAccessDenied, await ReadProblemCode(otherPut));

        var otherDel = await otherStaffClient.DeleteAsync($"/api/v1/checklist-templates/{created.Id}");
        Assert.Equal(HttpStatusCode.Forbidden, otherDel.StatusCode);
        Assert.Equal(WorkflowErrorCodes.ScopeAccessDenied, await ReadProblemCode(otherDel));

        Assert.Equal(HttpStatusCode.Forbidden, (await studentClient.DeleteAsync($"/api/v1/checklist-templates/{created.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await lecturerClient.DeleteAsync($"/api/v1/checklist-templates/{created.Id}")).StatusCode);

        // 6. Positive: PUT DRAFT template succeeds -> 200 with rotated token and audit trail
        var updated = await Body<MasterChecklistTemplateDto>(await leadStaff.PutAsJsonAsync($"/api/v1/checklist-templates/{created.Id}",
            new UpdateMasterChecklistTemplateRequest("Updated Draft Name", created.ConcurrencyToken,
            [
                new("IT-01", "Core", "integration", itMajorId, "NONE", "Updated build question?", "Mandatory", 1.5m),
                new("MKT-01", "Marketing", "mkt", null, "NONE", "Attribution limits documented?", "Conditional", 0.5m)
            ])));
        Assert.Equal("Updated Draft Name", updated.Name);
        Assert.NotEqual(created.ConcurrencyToken, updated.ConcurrencyToken);
        Assert.Equal("INTEGRATION", updated.Items.Single(i => i.ItemCode == "IT-01").TrackScope);
        Assert.Equal("MKT", updated.Items.Single(i => i.ItemCode == "MKT-01").TrackScope);

        // 7. Negative: DELETE DRAFT referenced by a project gate checklist -> 409 TEMPLATE_IN_USE
        long refChecklistId;
        await using (var db = database.CreateContext())
        {
            var refChk = new ProjectGateChecklist
            {
                ProjectId = s.ProjectId,
                GateInstanceId = gateInstanceId,
                TemplateId = updated.Id,
                Version = 1,
                Status = "DRAFT",
                ConcurrencyToken = Guid.NewGuid(),
                CreatedAt = Now,
                UpdatedAt = Now
            };
            db.ProjectGateChecklists.Add(refChk);
            await db.SaveChangesAsync();
            refChecklistId = refChk.Id;
        }
        var delInUse = await leadStaff.DeleteAsync($"/api/v1/checklist-templates/{updated.Id}");
        Assert.Equal(HttpStatusCode.Conflict, delInUse.StatusCode);
        Assert.Equal(WorkflowErrorCodes.TemplateInUse, await ReadProblemCode(delInUse));

        // Remove the reference so we can test DELETE DRAFT -> 204 cleanly
        await using (var db = database.CreateContext())
        {
            var row = await db.ProjectGateChecklists.SingleAsync(c => c.Id == refChecklistId);
            db.ProjectGateChecklists.Remove(row);
            await db.SaveChangesAsync();
        }

        // 8. Positive: DELETE unreferenced DRAFT template -> 204 NoContent + row removed + audit logged
        var delOk = await leadStaff.DeleteAsync($"/api/v1/checklist-templates/{updated.Id}");
        Assert.Equal(HttpStatusCode.NoContent, delOk.StatusCode);
        await using (var db = database.CreateContext())
        {
            Assert.False(await db.ReviewGateChecklistTemplates.AnyAsync(t => t.Id == updated.Id));
            Assert.True(await db.AuditLogs.AnyAsync(a => a.Action == "MASTER_CHECKLIST_TEMPLATE_UPDATED" && a.EntityId == updated.Id.ToString()));
            Assert.True(await db.AuditLogs.AnyAsync(a => a.Action == "MASTER_CHECKLIST_TEMPLATE_DELETED" && a.EntityId == updated.Id.ToString()));
        }

        // 9. Negative: PUT and DELETE on PUBLISHED template -> 409 IMMUTABLE_VERSION
        var pubDraft = await Body<MasterChecklistTemplateDto>(await leadStaff.PostAsJsonAsync("/api/v1/checklist-templates",
            new CreateMasterChecklistTemplateRequest(s.Scope.SemesterId, AcademicTrackCodes.ItOnly, "CL07-PUB", "Published Template", s.Scope.Users.DepartmentId,
            [new("IT-01", "Core", "IT", itMajorId, "NONE", "Published check?", "Mandatory", 1.0m)])));
        var published = await Body<MasterChecklistTemplateDto>(await leadStaff.PostAsync($"/api/v1/checklist-templates/{pubDraft.Id}/publish", null));

        var putPub = await leadStaff.PutAsJsonAsync($"/api/v1/checklist-templates/{published.Id}",
            new UpdateMasterChecklistTemplateRequest("Mutate Published", published.ConcurrencyToken,
            [new("IT-01", "Core", "IT", itMajorId, "NONE", "Mutated?", "Mandatory", 1.0m)]));
        Assert.Equal(HttpStatusCode.Conflict, putPub.StatusCode);
        Assert.Equal(WorkflowErrorCodes.ImmutableVersion, await ReadProblemCode(putPub));

        var delPub = await leadStaff.DeleteAsync($"/api/v1/checklist-templates/{published.Id}");
        Assert.Equal(HttpStatusCode.Conflict, delPub.StatusCode);
        Assert.Equal(WorkflowErrorCodes.ImmutableVersion, await ReadProblemCode(delPub));
    }
}
