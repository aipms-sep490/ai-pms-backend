using System.Net;
using System.Net.Http.Json;
using System.Text;
using AIPMS.Application.Features.StudentRosters;
using AIPMS.IntegrationTests.Teams;
using Microsoft.EntityFrameworkCore;
using Task = System.Threading.Tasks.Task;

namespace AIPMS.IntegrationTests.StudentRosters;

public sealed class StudentAccountImportTests(TeamDatabaseFixture database) : IClassFixture<TeamDatabaseFixture>
{
    private const string Root = "/api/v1/users/student-import/";
    private static StudentAccountImportRow Row() => new(2, Guid.NewGuid().ToString("N"), "Imported Student", $"import-{Guid.NewGuid():N}@gmail.com", "0123456789", "BIT_SE");
    private static async Task<StudentAccountImportPreview> Preview(HttpClient client, long majorId, params StudentAccountImportRow[] rows)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(majorId.ToString()), "majorId");
        var csv = "MSSV,Ho ten,Email,SDT,Khung\n" + string.Join('\n', rows.Select(r => $"{r.StudentCode},{r.FullName},{r.Email},{r.Phone},{r.CurriculumCode}"));
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(csv)), "file", "students.csv");
        var response = await client.PostAsync(Root + "preview", form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<StudentAccountImportPreview>())!;
    }

    [Fact]
    public async Task Preview_then_commit_creates_only_students_and_repeat_is_conflict()
    {
        var scenario = await database.SeedAsync(); var admin = await CurriculumImportTests.SeedAdmin(database, scenario);
        using var app = new TeamTestFactory(database, scenario); using var client = app.CreateAuthenticatedClient(admin, roles: ["ADMIN"]);
        var input = Row(); var preview = await Preview(client, scenario.SeMajorId, input);
        Assert.True(preview.CanCommit);
        await using var db = database.CreateContext();
        Assert.False(await db.Users.AnyAsync(x => x.Email == input.Email));
        var request = new StudentAccountImportCommit(scenario.SeMajorId, preview.Rows.Select(x => x.Account).ToArray());
        var response = await client.PostAsJsonAsync(Root + "commit", request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(1, (await response.Content.ReadFromJsonAsync<StudentAccountImportResult>())!.Created);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(Root + "commit", request)).StatusCode);
        var user = await db.Users.Include(x => x.UserRoleUsers).ThenInclude(x => x.Role).SingleAsync(x => x.Email == input.Email);
        Assert.True(user.GoogleEnrollmentPending); Assert.Equal("ACTIVE", user.Status); Assert.Equal("VERIFIED", user.AcademicProfileStatus);
        Assert.Equal(admin, user.AcademicProfileReviewedBy);
        Assert.True(await db.AcademicProfileVerifications.AnyAsync(v => v.UserId == user.Id && v.Status == "VERIFIED" && v.ReviewedBy == admin));
        Assert.Equal("STUDENT", Assert.Single(user.UserRoleUsers).Role.Code); Assert.Equal(scenario.SeMajorId, user.MajorId);
        Assert.Equal("0123456789", user.Phone); Assert.Equal("BIT_SE", user.CurriculumCode);
        Assert.False(string.IsNullOrWhiteSpace(user.PasswordHash));
        Assert.True(await db.AuditLogs.AnyAsync(x => x.ActorUserId == admin && x.Action == "STUDENT_ACCOUNTS_IMPORTED"));
        Assert.False((await Preview(client, scenario.SeMajorId, input)).CanCommit);
    }

    [Fact]
    public async Task Preview_rejects_duplicate_invalid_and_existing_identities()
    {
        var scenario = await database.SeedAsync(); var admin = await CurriculumImportTests.SeedAdmin(database, scenario);
        using var app = new TeamTestFactory(database, scenario); using var client = app.CreateAuthenticatedClient(admin, roles: ["ADMIN"]);
        var row = Row(); var preview = await Preview(client, scenario.SeMajorId, row, row with { StudentCode = row.StudentCode.ToLowerInvariant() }, Row() with { Email = "bad", StudentCode = $"S{scenario.Students[0]}" });
        Assert.False(preview.CanCommit); Assert.Contains("DUPLICATE_EMAIL", preview.Rows[0].Errors);
        Assert.Contains("DUPLICATE_STUDENT_CODE", preview.Rows[1].Errors);
        Assert.Contains("EMAIL_INVALID", preview.Rows[2].Errors); Assert.Contains("STUDENT_CODE_ALREADY_EXISTS", preview.Rows[2].Errors);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Audit_failure_or_new_duplicate_rolls_back_the_whole_batch(bool failAudit)
    {
        var scenario = await database.SeedAsync(); var admin = await CurriculumImportTests.SeedAdmin(database, scenario);
        using var app = new TeamTestFactory(database, scenario, failAuditAction: failAudit ? "STUDENT_ACCOUNTS_IMPORTED" : null);
        using var client = app.CreateAuthenticatedClient(admin, roles: ["ADMIN"]);
        var first = Row(); var second = Row();
        var preview = await Preview(client, scenario.SeMajorId, first, second);
        if (!failAudit)
        {
            await using var edit = database.CreateContext(); var user = await edit.Users.FindAsync(scenario.Students[0]);
            user!.Email = second.Email; await edit.SaveChangesAsync();
        }
        var response = await client.PostAsJsonAsync(Root + "commit", new StudentAccountImportCommit(scenario.SeMajorId, preview.Rows.Select(x => x.Account).ToArray()));
        Assert.Equal(failAudit ? HttpStatusCode.InternalServerError : HttpStatusCode.Conflict, response.StatusCode);
        await using var db = database.CreateContext(); Assert.False(await db.Users.AnyAsync(x => x.Email == first.Email));
        Assert.False(await db.AuditLogs.AnyAsync(x => x.ActorUserId == admin && x.Action == "STUDENT_ACCOUNTS_IMPORTED"));
    }

    [Fact]
    public async Task Concurrent_commits_create_one_batch()
    {
        var scenario = await database.SeedAsync(); var admin = await CurriculumImportTests.SeedAdmin(database, scenario);
        using var app = new TeamTestFactory(database, scenario); using var client = app.CreateAuthenticatedClient(admin, roles: ["ADMIN"]);
        var request = new StudentAccountImportCommit(scenario.SeMajorId, [Row()]);
        var responses = await Task.WhenAll(client.PostAsJsonAsync(Root + "commit", request), client.PostAsJsonAsync(Root + "commit", request));
        Assert.Single(responses, x => x.StatusCode == HttpStatusCode.Created); Assert.Single(responses, x => x.StatusCode == HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Authorization_and_inactive_major_are_rechecked_on_commit()
    {
        var scenario = await database.SeedAsync(); var admin = await CurriculumImportTests.SeedAdmin(database, scenario);
        using var app = new TeamTestFactory(database, scenario); var request = new StudentAccountImportCommit(scenario.SeMajorId, [Row()]);
        using var anonymous = app.CreateClient(); Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(Root + "commit", request)).StatusCode);
        using var student = app.CreateAuthenticatedClient(scenario.Students[0]); Assert.Equal(HttpStatusCode.Forbidden, (await student.PostAsJsonAsync(Root + "commit", request)).StatusCode);
        using var forged = app.CreateAuthenticatedClient(scenario.Students[0], roles: ["ADMIN"]); Assert.Equal(HttpStatusCode.Forbidden, (await forged.PostAsJsonAsync(Root + "commit", request)).StatusCode);
        using var client = app.CreateAuthenticatedClient(admin, roles: ["ADMIN"]);
        await using var db = database.CreateContext();
        var major = await db.Majors.FindAsync(scenario.SeMajorId); major!.IsActive = false; await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Root + "commit", request)).StatusCode);
    }

    [Fact]
    public async Task Commit_auto_verifies_profiles_for_admin_import_and_supports_explicit_pending_mode()
    {
        var scenario = await database.SeedAsync(); var admin = await CurriculumImportTests.SeedAdmin(database, scenario);
        using var app = new TeamTestFactory(database, scenario); using var client = app.CreateAuthenticatedClient(admin, roles: ["ADMIN"]);

        // 1. Admin commit with MarkProfilesVerified=true succeeds without requiring DEPARTMENT_STAFF or OfficialRosterReference
        var verifiedInput = Row(); var preview1 = await Preview(client, scenario.SeMajorId, verifiedInput);
        Assert.True(preview1.CanCommit);
        var res1 = await client.PostAsJsonAsync(Root + "commit",
            new StudentAccountImportCommit(scenario.SeMajorId, preview1.Rows.Select(x => x.Account).ToArray(), RequireGoogleSso: false, MarkProfilesVerified: true));
        Assert.Equal(HttpStatusCode.Created, res1.StatusCode);
        var result1 = (await res1.Content.ReadFromJsonAsync<StudentAccountImportResult>())!;
        Assert.True(result1.ProfilesMarkedVerified);
        Assert.NotNull(result1.InitialCredentials);

        await using var db1 = database.CreateContext();
        var verifiedUser = await db1.Users.SingleAsync(u => u.Email == verifiedInput.Email);
        Assert.Equal("VERIFIED", verifiedUser.AcademicProfileStatus);
        Assert.True(verifiedUser.GoogleEnrollmentPending);
        Assert.True(verifiedUser.MustChangePassword);
        Assert.Equal(admin, verifiedUser.AcademicProfileReviewedBy);
        Assert.True(await db1.AcademicProfileVerifications.AnyAsync(v => v.UserId == verifiedUser.Id && v.Status == "VERIFIED"));

        // 2. Explicit MarkProfilesVerified=false still creates PENDING profile
        var pendingInput = Row(); var preview2 = await Preview(client, scenario.SeMajorId, pendingInput);
        var res2 = await client.PostAsJsonAsync(Root + "commit",
            new StudentAccountImportCommit(scenario.SeMajorId, preview2.Rows.Select(x => x.Account).ToArray(), RequireGoogleSso: true, MarkProfilesVerified: false));
        Assert.Equal(HttpStatusCode.Created, res2.StatusCode);
        var result2 = (await res2.Content.ReadFromJsonAsync<StudentAccountImportResult>())!;
        Assert.False(result2.ProfilesMarkedVerified);

        await using var db2 = database.CreateContext();
        var pendingUser = await db2.Users.SingleAsync(u => u.Email == pendingInput.Email);
        Assert.Equal("PENDING", pendingUser.AcademicProfileStatus);
    }

    [Fact]
    public async Task Preview_parses_semicolon_csv_and_excel_sep_directive()
    {
        var scenario = await database.SeedAsync(); var admin = await CurriculumImportTests.SeedAdmin(database, scenario);
        using var app = new TeamTestFactory(database, scenario); using var client = app.CreateAuthenticatedClient(admin, roles: ["ADMIN"]);
        var row = Row();
        var csv = $"sep=;\r\nMSSV;Họ tên;Email;SĐT;Khung;Lớp;Chuyên ngành hẹp\r\n{row.StudentCode};{row.FullName};{row.Email};{row.Phone};{row.CurriculumCode};SE18D01;\r\n";
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(scenario.SeMajorId.ToString()), "majorId");
        form.Add(new ByteArrayContent(new UTF8Encoding(true).GetBytes(csv)), "file", "students-vn-excel.csv");
        var response = await client.PostAsync(Root + "preview", form);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var preview = (await response.Content.ReadFromJsonAsync<StudentAccountImportPreview>())!;
        Assert.True(preview.CanCommit);
        var parsed = Assert.Single(preview.Rows);
        Assert.Equal(row.StudentCode.ToUpperInvariant(), parsed.Account.StudentCode);
        Assert.Equal(row.Email.ToLowerInvariant(), parsed.Account.Email);
        Assert.Equal("SE18D01", parsed.Account.ClassCode);
    }

    private async Task<long> SeedDualRoleAdminStaff(long departmentId)
    {
        await using var db = database.CreateContext();
        var adminRole = await db.Roles.SingleOrDefaultAsync(x => x.Code == "ADMIN")
            ?? db.Roles.Add(new() { Code = "ADMIN", Name = "Admin", IsSystemRole = true }).Entity;
        var staffRole = await db.Roles.SingleOrDefaultAsync(x => x.Code == "DEPARTMENT_STAFF")
            ?? db.Roles.Add(new() { Code = "DEPARTMENT_STAFF", Name = "Department Staff", IsSystemRole = true }).Entity;
        await db.SaveChangesAsync();

        var user = new AIPMS.Infrastructure.Persistence.Generated.Models.User
        {
            Email = $"dual-{Guid.NewGuid():N}@example.test",
            FullName = "Dual Role Admin Staff",
            PasswordHash = "unused",
            Status = "ACTIVE",
            DepartmentId = departmentId,
            UserRoleUsers = [new() { RoleId = adminRole.Id }, new() { RoleId = staffRole.Id }]
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    [Fact]
    public async Task Commit_allows_mark_profiles_verified_for_dual_role_staff_with_official_roster_reference()
    {
        var scenario = await database.SeedAsync();
        long seDeptId;
        await using (var db = database.CreateContext())
            seDeptId = await db.Majors.Where(m => m.Id == scenario.SeMajorId).Select(m => m.DepartmentId).SingleAsync();

        var dualActor = await SeedDualRoleAdminStaff(seDeptId);
        using var app = new TeamTestFactory(database, scenario);
        using var client = app.CreateAuthenticatedClient(dualActor, roles: ["ADMIN", "DEPARTMENT_STAFF"]);

        var input = Row();
        var preview = await Preview(client, scenario.SeMajorId, input);
        Assert.True(preview.CanCommit);

        const string rosterRef = "QD-2026-SE-ROSTER-001";
        var response = await client.PostAsJsonAsync(Root + "commit",
            new StudentAccountImportCommit(
                scenario.SeMajorId,
                preview.Rows.Select(x => x.Account).ToArray(),
                RequireGoogleSso: true,
                MarkProfilesVerified: true,
                OfficialRosterReference: rosterRef));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var result = (await response.Content.ReadFromJsonAsync<StudentAccountImportResult>())!;
        Assert.Equal(1, result.Created);
        Assert.True(result.ProfilesMarkedVerified);

        await using var verifyDb = database.CreateContext();
        var created = await verifyDb.Users.SingleAsync(u => u.Email == input.Email);
        Assert.Equal("VERIFIED", created.AcademicProfileStatus);
        Assert.Equal(dualActor, created.AcademicProfileReviewedBy);
        Assert.True(await verifyDb.AcademicProfileVerifications.AnyAsync(v => v.UserId == created.Id && v.Status == "VERIFIED"));

        var audit = await verifyDb.AuditLogs
            .OrderByDescending(a => a.Id)
            .FirstAsync(a => a.ActorUserId == dualActor && a.Action == "STUDENT_ACCOUNTS_IMPORTED");
        Assert.Contains(rosterRef, audit.DetailsJson ?? "", StringComparison.Ordinal);
        Assert.Contains("officialRosterReference", audit.DetailsJson ?? "", StringComparison.Ordinal);
    }
}
