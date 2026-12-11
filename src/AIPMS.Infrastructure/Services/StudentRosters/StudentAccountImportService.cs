using System.Data;
using System.IO;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AIPMS.Application.Abstractions.Auditing;
using AIPMS.Application.Abstractions.Security;
using AIPMS.Application.Common.Exceptions;
using AIPMS.Application.Features.AccountSecurity.Commands;
using AIPMS.Application.Features.StudentRosters;
using AIPMS.Application.Features.StudentRosters.Abstractions;
using AIPMS.Infrastructure.Persistence.Generated;
using AIPMS.Infrastructure.Persistence.Generated.Models;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.Infrastructure.Services.Projects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace AIPMS.Infrastructure.Services.StudentRosters;

internal sealed class StudentAccountImportService(AipmsDbContext db, ICurrentUser currentUser,
    IPasswordHashingService passwords, IAuditTrail audit, TimeProvider clock) : IStudentAccountImportService
{
    private static readonly Regex ClassCodePattern = new("^[A-Z0-9][A-Z0-9._ /-]{0,49}$", RegexOptions.Compiled);

    private sealed record ImportAuthority(long ActorId, bool IsAdmin, long? DepartmentId);

    private async Task<ImportAuthority> RequireImportAuthorityAsync(long majorId, CancellationToken ct)
    {
        if (currentUser.UserId is not long id || !currentUser.IsAuthenticated) throw new UnauthorizedException();
        var actor = await db.Users.AsNoTracking()
            .Where(x => x.Id == id && x.Status == "ACTIVE")
            .Select(x => new
            {
                x.Id,
                x.DepartmentId,
                IsAdmin = x.UserRoleUsers.Any(r => r.Role.Code == "ADMIN"),
                IsDeptStaff = x.UserRoleUsers.Any(r => r.Role.Code == "DEPARTMENT_STAFF")
            })
            .SingleOrDefaultAsync(ct) ?? throw new ForbiddenException();

        if (actor.IsAdmin) return new(actor.Id, true, actor.DepartmentId);
        if (!actor.IsDeptStaff || !actor.DepartmentId.HasValue)
            throw new ForbiddenException("Only Admin or Department Staff can import students.", WorkflowErrorCodes.ScopeAccessDenied);

        var majorDeptId = await db.Majors.AsNoTracking()
            .Where(m => m.Id == majorId)
            .Select(m => (long?)m.DepartmentId)
            .SingleOrDefaultAsync(ct);

        if (majorDeptId.HasValue && majorDeptId.Value != actor.DepartmentId.Value)
            throw new ForbiddenException("Department staff can only import students belonging to their own department.", WorkflowErrorCodes.ScopeAccessDenied);

        return new(actor.Id, false, actor.DepartmentId);
    }

    public async Task<StudentAccountImportPreview> PreviewAsync(Stream file, string fileName, long majorId, CancellationToken ct, bool upsertExisting = false)
    {
        var auth = await RequireImportAuthorityAsync(majorId, ct);
        using var buffer = new MemoryStream();
        var block = new byte[81920];
        int read;
        while ((read = await file.ReadAsync(block, ct)) > 0)
        {
            if (buffer.Length + read > CurriculumFileReader.MaxBytes) throw CurriculumFileReader.Invalid("IMPORT_FILE_SIZE_INVALID");
            await buffer.WriteAsync(block.AsMemory(0, read), ct);
        }
        return await ValidateAsync(majorId, StudentAccountFileReader.Read(buffer.ToArray(), fileName), auth, upsertExisting, ct);
    }

    private async Task<StudentAccountImportPreview> ValidateAsync(
        long majorId, IReadOnlyList<StudentAccountImportRow> input, ImportAuthority auth, bool upsertExisting, CancellationToken ct)
    {
        var major = await db.Majors.Include(x => x.Department).ThenInclude(x => x.Organization)
            .SingleOrDefaultAsync(x => x.Id == majorId, ct);
        if (major is null || !major.IsActive || !major.Department.IsActive || !major.Department.Organization.IsActive)
            throw new ValidationException(new Dictionary<string, string[]> { ["majorId"] = ["IMPORT_ACTIVE_MAJOR_REQUIRED"] });
        if (input is null || input.Count is < 1 or > 500 || input.Any(x => x is null)) throw CurriculumFileReader.Invalid("IMPORT_REQUIRES_1_TO_500_ROWS");
        var rows = input.Select(x => x with { StudentCode = x.StudentCode?.Trim().ToUpperInvariant() ?? "", Email = x.Email?.Trim().ToLowerInvariant() ?? "",
            FullName = x.FullName?.Trim() ?? "", Phone = Optional(x.Phone), CurriculumCode = Optional(x.CurriculumCode),
            ClassCode = Optional(x.ClassCode)?.ToUpperInvariant(), SpecializationCode = Optional(x.SpecializationCode)?.ToUpperInvariant() }).ToArray();
        var emails = rows.Select(x => x.Email).ToArray(); var codes = rows.Select(x => x.StudentCode).ToArray();
        var existing = await db.Users.AsNoTracking().Where(x => emails.Contains(x.Email) || codes.Contains(x.StudentCode!))
            .Select(x => new
            {
                x.Id,
                x.Email,
                x.StudentCode,
                x.DepartmentId,
                IsStudent = x.UserRoleUsers.Any(r => r.Role.Code == "STUDENT"),
                HasNonStudentRole = x.UserRoleUsers.Any(r => r.Role.Code != "STUDENT")
            }).ToArrayAsync(ct);
        var specs = await db.DepartmentSpecializations.AsNoTracking()
            .Where(s => s.DepartmentId == major.DepartmentId && s.IsActive && (s.MajorId == null || s.MajorId == majorId))
            .Select(s => new { s.Id, s.Code, s.Name }).ToArrayAsync(ct);
        var duplicateEmails = rows.GroupBy(x => x.Email).Where(x => x.Count() > 1).Select(x => x.Key).ToHashSet();
        var duplicateCodes = rows.GroupBy(x => x.StudentCode).Where(x => x.Count() > 1).Select(x => x.Key).ToHashSet();
        var preview = rows.Select(row =>
        {
            var errors = new List<string>();
            bool Invalid(string value, int max, bool required = false) => required && value.Length == 0 || value.Length > max || value.Any(char.IsControl);
            if (Invalid(row.StudentCode, 50, true)) errors.Add("STUDENT_CODE_INVALID");
            if (Invalid(row.FullName, 255, true)) errors.Add("FULL_NAME_INVALID");
            if (Invalid(row.Email, 255, true) || !MailAddress.TryCreate(row.Email, out var parsed) || parsed.Address != row.Email || !row.Email.Contains('.')) errors.Add("EMAIL_INVALID");
            if (Invalid(row.Phone ?? "", 30)) errors.Add("PHONE_INVALID");
            if (Invalid(row.CurriculumCode ?? "", 100)) errors.Add("CURRICULUM_CODE_INVALID");
            if (Invalid(row.ClassCode ?? "", 50) || (!string.IsNullOrEmpty(row.ClassCode) && !ClassCodePattern.IsMatch(row.ClassCode))) errors.Add("CLASS_CODE_INVALID");
            if (!string.IsNullOrEmpty(row.SpecializationCode) && !specs.Any(s => string.Equals(s.Code, row.SpecializationCode, StringComparison.OrdinalIgnoreCase) || string.Equals(s.Name, row.SpecializationCode, StringComparison.OrdinalIgnoreCase)))
                errors.Add("SPECIALIZATION_NOT_FOUND");
            if (duplicateEmails.Contains(row.Email)) errors.Add("DUPLICATE_EMAIL");
            if (duplicateCodes.Contains(row.StudentCode)) errors.Add("DUPLICATE_STUDENT_CODE");

            var byEmail = existing.FirstOrDefault(x => string.Equals(x.Email, row.Email, StringComparison.OrdinalIgnoreCase));
            var byCode = existing.FirstOrDefault(x => string.Equals(x.StudentCode, row.StudentCode, StringComparison.OrdinalIgnoreCase));
            if (!upsertExisting)
            {
                if (byEmail is not null) errors.Add("EMAIL_ALREADY_EXISTS");
                if (byCode is not null) errors.Add("STUDENT_CODE_ALREADY_EXISTS");
            }
            else if (byEmail is not null || byCode is not null)
            {
                if (byEmail is not null && byCode is not null && byEmail.Id != byCode.Id)
                {
                    errors.Add("IDENTITY_CONFLICT");
                }
                else
                {
                    var matched = byEmail ?? byCode!;
                    if (!matched.IsStudent || matched.HasNonStudentRole)
                        errors.Add("NON_STUDENT_ACCOUNT_CONFLICT");
                    else if (!auth.IsAdmin && matched.DepartmentId.HasValue && matched.DepartmentId.Value != auth.DepartmentId)
                        errors.Add("CROSS_DEPARTMENT_UPDATE_FORBIDDEN");
                }
            }
            return new StudentAccountImportPreviewRow(row, errors);
        }).ToArray();
        return new(major.Id, major.Name, major.Department.Name, preview, preview.All(x => x.Errors.Count == 0));
    }

    public async Task<StudentAccountImportResult> CommitAsync(StudentAccountImportCommit request, CancellationToken ct)
    {
        await RequireImportAuthorityAsync(request.MajorId, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            var auth = await RequireImportAuthorityAsync(request.MajorId, ct);
            var actor = auth.ActorId;
            var preview = await ValidateAsync(request.MajorId, request.Rows, auth, request.UpsertExisting, ct);
            if (!preview.CanCommit)
            {
                if (preview.Rows.Any(x => x.Errors.Contains("CROSS_DEPARTMENT_UPDATE_FORBIDDEN")))
                    throw new ForbiddenException("Department staff cannot update student accounts belonging to another department.", WorkflowErrorCodes.ScopeAccessDenied);
                if (preview.Rows.Any(x => x.Errors.Any(e => e.EndsWith("_ALREADY_EXISTS", StringComparison.Ordinal) || e.EndsWith("_CONFLICT", StringComparison.Ordinal))))
                    throw new ConflictException("Student identities already exist or conflict. Preview the file again.");
                throw new ValidationException(new Dictionary<string, string[]> { ["rows"] = preview.Rows.SelectMany(x => x.Errors).Distinct().ToArray() });
            }
            var role = await db.Roles.SingleOrDefaultAsync(x => x.Code == "STUDENT", ct) ?? throw new ConflictException("Student role is not configured.");
            var departmentId = await db.Majors.Where(x => x.Id == request.MajorId).Select(x => x.DepartmentId).SingleAsync(ct);
            var specs = await db.DepartmentSpecializations.AsNoTracking()
                .Where(s => s.DepartmentId == departmentId && s.IsActive && (s.MajorId == null || s.MajorId == request.MajorId))
                .Select(s => new { s.Id, s.Code, s.Name }).ToArrayAsync(ct);

            var emails = preview.Rows.Select(r => r.Account.Email).ToArray();
            var codes = preview.Rows.Select(r => r.Account.StudentCode).ToArray();
            var existingUsers = request.UpsertExisting
                ? await db.Users.Where(x => emails.Contains(x.Email) || codes.Contains(x.StudentCode!)).ToListAsync(ct)
                : new List<User>();

            var now = clock.GetUtcNow().UtcDateTime;
            var createdUsers = new List<User>(preview.Rows.Count);
            var updatedUsers = new List<User>();
            var initialCredentials = request.RequireGoogleSso ? null : new List<StudentImportedCredential>(preview.Rows.Count);

            foreach (var item in preview.Rows.OrderBy(x => x.Account.Email, StringComparer.Ordinal))
            {
                var row = item.Account;
                long? specId = string.IsNullOrEmpty(row.SpecializationCode)
                    ? null
                    : specs.FirstOrDefault(s => string.Equals(s.Code, row.SpecializationCode, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(s.Name, row.SpecializationCode, StringComparison.OrdinalIgnoreCase))?.Id;

                var existingUser = request.UpsertExisting
                    ? existingUsers.FirstOrDefault(u => string.Equals(u.Email, row.Email, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(u.StudentCode, row.StudentCode, StringComparison.OrdinalIgnoreCase))
                    : null;

                if (existingUser is not null)
                {
                    existingUser.Email = row.Email;
                    existingUser.StudentCode = row.StudentCode;
                    existingUser.FullName = row.FullName;
                    existingUser.Phone = row.Phone ?? existingUser.Phone;
                    existingUser.CurriculumCode = row.CurriculumCode ?? existingUser.CurriculumCode;
                    existingUser.ClassCode = row.ClassCode ?? existingUser.ClassCode;
                    if (specId.HasValue) existingUser.SpecializationId = specId;
                    existingUser.MajorId = request.MajorId;
                    existingUser.DepartmentId = departmentId;
                    if (request.MarkProfilesVerified)
                    {
                        existingUser.AcademicProfileStatus = "VERIFIED";
                        existingUser.AcademicProfileReviewedBy = actor;
                        existingUser.AcademicProfileReviewedAt = now;
                    }
                    existingUser.UpdatedAt = now;
                    updatedUsers.Add(existingUser);
                    continue;
                }

                string rawPassword;
                if (request.RequireGoogleSso)
                {
                    rawPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                }
                else
                {
                    rawPassword = IssueTemporaryPasswordCommandHandler.GenerateStrongPassword(12);
                    initialCredentials!.Add(new StudentImportedCredential(row.StudentCode, row.FullName, row.Email, rawPassword));
                }

                var user = new User
                {
                    Email = row.Email,
                    StudentCode = row.StudentCode,
                    FullName = row.FullName,
                    Phone = row.Phone,
                    CurriculumCode = row.CurriculumCode,
                    ClassCode = row.ClassCode,
                    SpecializationId = specId,
                    MajorId = request.MajorId,
                    DepartmentId = departmentId,
                    Status = "ACTIVE",
                    AcademicProfileStatus = request.MarkProfilesVerified ? "VERIFIED" : "PENDING",
                    AcademicProfileReviewedBy = request.MarkProfilesVerified ? actor : null,
                    AcademicProfileReviewedAt = request.MarkProfilesVerified ? now : null,
                    GoogleEnrollmentPending = true,
                    MustChangePassword = !request.RequireGoogleSso,
                    PasswordHash = passwords.Hash(rawPassword),
                    CreatedAt = now,
                    UpdatedAt = now
                };
                user.UserRoleUsers.Add(new UserRole { RoleId = role.Id, AssignedBy = actor, AssignedAt = now });
                db.Users.Add(user);
                createdUsers.Add(user);
            }
            await db.SaveChangesAsync(ct);

            if (request.MarkProfilesVerified)
            {
                foreach (var verifiedUser in createdUsers.Concat(updatedUsers))
                {
                    db.AcademicProfileVerifications.Add(new()
                    {
                        UserId = verifiedUser.Id,
                        Status = "VERIFIED",
                        ReviewedBy = actor,
                        ReviewedAt = now,
                        RejectionReason = null
                    });
                }
                await db.SaveChangesAsync(ct);
            }
            else if (createdUsers.Count > 0)
            {
                var staffIds = await V4WorkflowNotificationHelper.GetDepartmentStaffIdsAsync(db, departmentId, ct);
                if (staffIds.Length > 0)
                {
                    await V4WorkflowNotificationHelper.EmitAsync(
                        db,
                        actor,
                        "STUDENT_ACCOUNTS_IMPORTED_PENDING_VERIFICATION",
                        $"Có {createdUsers.Count} hồ sơ sinh viên mới chờ xác minh",
                        $"Hệ thống vừa nhập lô {createdUsers.Count} sinh viên thuộc ngành {preview.MajorName} ở trạng thái chờ xác minh hồ sơ học vụ.",
                        "DEPARTMENT",
                        departmentId,
                        staffIds,
                        now,
                        enqueueEmail: false,
                        ct);
                }
            }

            await audit.RecordAsync(new AuditEntry(actor, "STUDENT_ACCOUNTS_IMPORTED", "USER", null,
                new Dictionary<string, object?>
                {
                    ["count"] = createdUsers.Count,
                    ["updated"] = updatedUsers.Count,
                    ["upsertExisting"] = request.UpsertExisting,
                    ["majorId"] = request.MajorId,
                    ["loginMethod"] = request.RequireGoogleSso ? "GOOGLE" : "PASSWORD",
                    ["markProfilesVerified"] = request.MarkProfilesVerified,
                    ["officialRosterReference"] = Optional(request.OfficialRosterReference)
                }), ct);
            await transaction.CommitAsync(ct);
            return new(createdUsers.Count, initialCredentials, request.MarkProfilesVerified, updatedUsers.Count);
        }
        catch (Exception ex)
        {
            for (Exception? inner = ex; inner is not null; inner = inner.InnerException)
                if (inner is SqlException { Number: 1205 or 1222 or 2601 or 2627 })
                    throw new ConflictException("The import conflicts with another update. Preview the file again.");
            throw;
        }
    }

    private static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
