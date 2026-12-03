using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using AIPMS.Application.Features.DepartmentDocuments;
using AIPMS.Application.Features.Files;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.IntegrationTests.Evaluations;

public sealed class DepartmentDocumentEndpointTests(EvaluationDraftDatabaseFixture database) : IClassFixture<EvaluationDraftDatabaseFixture>
{
    private static async Task<T> Body<T>(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    [Fact]
    public async Task Staff_publishes_versioned_template_and_student_reads_only_published_file()
    {
        using var app = new EvaluationFactory(database);
        var scenario = await database.Seed(false);
        long majorId, crossOrgStaffId;
        await using (var db = database.CreateContext())
        {
            majorId = await db.ProjectMajors.Where(x => x.ProjectId == scenario.ProjectId).Select(x => x.MajorId).SingleAsync();
            var staffRoleId = await db.Roles.Where(r => r.Code == "DEPARTMENT_STAFF").Select(r => r.Id).SingleAsync();
            var otherOrg = new M.Organization { Code = "ORG_X_" + Guid.NewGuid().ToString("N")[..6], Name = "External University", IsActive = true };
            var otherOrgDept = new M.Department { Code = "EXT_" + Guid.NewGuid().ToString("N")[..4], Name = "External Dept", IsActive = true, Organization = otherOrg };
            var crossOrgUser = new M.User
            {
                Email = $"cross_org_staff_{Guid.NewGuid():N}@e2e.invalid",
                FullName = "Cross Org Staff",
                PasswordHash = "unused",
                Status = "ACTIVE",
                Department = otherOrgDept,
                UserRoleUsers = [new() { RoleId = staffRoleId }]
            };
            db.Users.Add(crossOrgUser);
            await db.SaveChangesAsync();
            crossOrgStaffId = crossOrgUser.Id;
        }
        using var staff = app.CreateAuthenticatedClient(scenario.Scope.Users.Staff);
        using var sameOrgOtherDeptStaff = app.CreateAuthenticatedClient(scenario.Scope.Users.OutsideStaff);
        using var crossOrgStaff = app.CreateAuthenticatedClient(crossOrgStaffId);
        using var student = app.CreateAuthenticatedClient(scenario.Scope.Users.Student);
        var root = "/api/v1/academic/department-documents";

        async Task<HttpResponseMessage> Upload(string title)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(majorId.ToString()), "majorId");
            form.Add(new StringContent(scenario.PeriodId.ToString()), "projectPeriodId");
            form.Add(new StringContent("REPORT_TEMPLATE"), "code");
            form.Add(new StringContent(title), "title");
            var file = new ByteArrayContent(Encoding.ASCII.GetBytes("%PDF-1.4\nDepartment template"));
            file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            form.Add(file, "file", "report.pdf");
            return await staff.PostAsync(root, form);
        }

        var first = await Body<DepartmentDocumentDto>(await Upload("Report template v1"));
        Assert.Equal(1, first.Version);
        Assert.Equal("DRAFT", first.Status);
        var listUrl = $"{root}?majorId={majorId}&projectPeriodId={scenario.PeriodId}";
        Assert.Empty(await Body<DepartmentDocumentDto[]>(await student.GetAsync(listUrl)));
        // Same-org staff from another department only sees PUBLISHED docs (DRAFT is hidden -> empty array), and cannot download DRAFT.
        Assert.Empty(await Body<DepartmentDocumentDto[]>(await sameOrgOtherDeptStaff.GetAsync(listUrl)));
        Assert.Equal(HttpStatusCode.Forbidden, (await sameOrgOtherDeptStaff.GetAsync($"{root}/{first.Id}/download")).StatusCode);
        // Cross-org staff is strictly forbidden from listing or downloading.
        Assert.Equal(HttpStatusCode.Forbidden, (await crossOrgStaff.GetAsync(listUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await crossOrgStaff.GetAsync($"{root}/{first.Id}/download")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student.GetAsync($"{root}/{first.Id}/download")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await student.PostAsJsonAsync($"{root}/{first.Id}/publish",
            new ChangeDepartmentDocumentStatusRequest(first.ConcurrencyToken))).StatusCode);

        var published = await Body<DepartmentDocumentDto>(await staff.PostAsJsonAsync($"{root}/{first.Id}/publish",
            new ChangeDepartmentDocumentStatusRequest(first.ConcurrencyToken)));
        Assert.Equal("PUBLISHED", published.Status);
        Assert.Single(await Body<DepartmentDocumentDto[]>(await student.GetAsync(listUrl)));
        Assert.Single(await Body<DepartmentDocumentDto[]>(await sameOrgOtherDeptStaff.GetAsync(listUrl)));
        Assert.Equal(HttpStatusCode.Forbidden, (await crossOrgStaff.GetAsync(listUrl)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await crossOrgStaff.GetAsync($"{root}/{first.Id}/download")).StatusCode);
        var download = await student.GetAsync($"{root}/{first.Id}/download");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.StartsWith("%PDF-1.4", Encoding.ASCII.GetString(await download.Content.ReadAsByteArrayAsync()));

        var second = await Body<DepartmentDocumentDto>(await Upload("Report template v2"));
        Assert.Equal(2, second.Version);
        Assert.Equal(HttpStatusCode.Conflict, (await staff.PostAsJsonAsync($"{root}/{first.Id}/retire",
            new ChangeDepartmentDocumentStatusRequest(first.ConcurrencyToken))).StatusCode);
        var latest = await Body<DepartmentDocumentDto>(await staff.PostAsJsonAsync($"{root}/{second.Id}/publish",
            new ChangeDepartmentDocumentStatusRequest(second.ConcurrencyToken)));
        Assert.Equal("PUBLISHED", latest.Status);
        var visible = await Body<DepartmentDocumentDto[]>(await student.GetAsync(listUrl));
        Assert.Single(visible);
        Assert.Equal(second.Id, visible[0].Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await student.GetAsync($"{root}/{first.Id}/download")).StatusCode);
    }

    [Fact]
    public async Task Department_document_safe_preview_returns_xlsx_grid_and_enforces_scope()
    {
        using var app = new EvaluationFactory(database);
        var scenario = await database.Seed(false);
        long majorId, crossOrgStaffId;
        await using (var db = database.CreateContext())
        {
            majorId = await db.ProjectMajors.Where(x => x.ProjectId == scenario.ProjectId).Select(x => x.MajorId).SingleAsync();
            var staffRoleId = await db.Roles.Where(r => r.Code == "DEPARTMENT_STAFF").Select(r => r.Id).SingleAsync();
            var otherOrg = new M.Organization { Code = "ORG_SP_" + Guid.NewGuid().ToString("N")[..6], Name = "External Org SP", IsActive = true };
            var otherOrgDept = new M.Department { Code = "EXTSP_" + Guid.NewGuid().ToString("N")[..4], Name = "External Dept SP", IsActive = true, Organization = otherOrg };
            var crossOrgUser = new M.User
            {
                Email = $"cross_org_sp_{Guid.NewGuid():N}@e2e.invalid",
                FullName = "Cross Org Staff SP",
                PasswordHash = "unused",
                Status = "ACTIVE",
                Department = otherOrgDept,
                UserRoleUsers = [new() { RoleId = staffRoleId }]
            };
            db.Users.Add(crossOrgUser);
            await db.SaveChangesAsync();
            crossOrgStaffId = crossOrgUser.Id;
        }

        using var staff = app.CreateAuthenticatedClient(scenario.Scope.Users.Staff);
        using var student = app.CreateAuthenticatedClient(scenario.Scope.Users.Student);
        using var crossOrgStaff = app.CreateAuthenticatedClient(crossOrgStaffId);
        var root = "/api/v1/academic/department-documents";

        using var book = new XLWorkbook();
        book.Worksheets.Add("Checklist").Cell("A1").Value = "Template Criterion";
        using var xlsx = new MemoryStream();
        book.SaveAs(xlsx);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(majorId.ToString()), "majorId");
        form.Add(new StringContent(scenario.PeriodId.ToString()), "projectPeriodId");
        form.Add(new StringContent("XLSX_TPL"), "code");
        form.Add(new StringContent("Rubric Template XLSX"), "title");
        var file = new ByteArrayContent(xlsx.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        form.Add(file, "file", "rubric-template.xlsx");

        var doc = await Body<DepartmentDocumentDto>(await staff.PostAsync(root, form));

        // Author staff can safe-preview DRAFT -> 200 XLSX_GRID; student and cross-org staff get 403
        var staffPreview = await Body<OfficePreviewDto>(await staff.GetAsync($"{root}/{doc.Id}/safe-preview"));
        Assert.Equal("XLSX_GRID", staffPreview.Kind);
        Assert.Equal("Template Criterion", Assert.Single(staffPreview.Sheets).Rows[0][0]);
        Assert.Equal(HttpStatusCode.Forbidden, (await student.GetAsync($"{root}/{doc.Id}/safe-preview")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await crossOrgStaff.GetAsync($"{root}/{doc.Id}/safe-preview")).StatusCode);

        // Publish -> authorized student gets 200 XLSX_GRID; cross-org staff still gets 403
        await Body<DepartmentDocumentDto>(await staff.PostAsJsonAsync($"{root}/{doc.Id}/publish",
            new ChangeDepartmentDocumentStatusRequest(doc.ConcurrencyToken)));
        var studentPreview = await Body<OfficePreviewDto>(await student.GetAsync($"{root}/{doc.Id}/safe-preview"));
        Assert.Equal("XLSX_GRID", studentPreview.Kind);
        Assert.Equal("Template Criterion", Assert.Single(studentPreview.Sheets).Rows[0][0]);
        Assert.Equal(HttpStatusCode.Forbidden, (await crossOrgStaff.GetAsync($"{root}/{doc.Id}/safe-preview")).StatusCode);
    }

    [Fact]
    public async Task Office_preview_requires_authentication_and_returns_readonly_grid()
    {
        using var app = new EvaluationFactory(database);
        var scenario = await database.Seed(false);
        using var anonymous = app.CreateClient();
        using var student = app.CreateAuthenticatedClient(scenario.Scope.Users.Student);
        using var book = new XLWorkbook();
        book.Worksheets.Add("Gate").Cell("A1").Value = "Requirement";
        using var bytes = new MemoryStream();
        book.SaveAs(bytes);
        MultipartFormDataContent Form()
        {
            var content = new MultipartFormDataContent();
            var file = new ByteArrayContent(bytes.ToArray());
            file.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
            content.Add(file, "file", "gate.xlsx");
            return content;
        }
        using (var unauthenticatedForm = Form())
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/api/v1/files/office-preview", unauthenticatedForm)).StatusCode);
        using var authenticatedForm = Form();
        var preview = await Body<OfficePreviewDto>(await student.PostAsync("/api/v1/files/office-preview", authenticatedForm));
        Assert.Equal("XLSX_GRID", preview.Kind);
        Assert.Equal("Requirement", Assert.Single(preview.Sheets).Rows[0][0]);
    }
}
