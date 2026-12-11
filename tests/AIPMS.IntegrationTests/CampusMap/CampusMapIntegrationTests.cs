using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AIPMS.Application.Common.Security;
using AIPMS.Application.Features.CampusMap;
using AIPMS.Infrastructure.Persistence.Models;
using AIPMS.IntegrationTests.Evaluations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.IntegrationTests.CampusMap;

public sealed class CampusMapIntegrationTests(EvaluationDraftDatabaseFixture database)
    : IClassFixture<EvaluationDraftDatabaseFixture>
{
    private static DateTime Now => EvaluationDraftDatabaseFixture.Now;
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private static async Task<T> ReadBody<T>(HttpResponseMessage response)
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

    private HttpClient ClientFor(AipmsWebApplicationFactory factory, long userId, string email, string role) =>
        factory.CreateAuthenticatedClient(userId, email, role, role);

    private AipmsWebApplicationFactory CreateFactory() =>
        new LiveDatabaseFactory(database.ConnectionString);

    private sealed class LiveDatabaseFactory(string connectionString) : AipmsWebApplicationFactory
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, cfg) =>
            {
                cfg.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:DefaultConnection"] = connectionString,
                });
            });
        }
    }

    [Fact(Skip = "Decommissioned in AI-PMS V5.2 (HTTP 410 FEATURE_DECOMMISSIONED_V5)")]
    public async Task CampusMap_EndToEnd_SchemaCoreSyncRbacSpatialImagesConflictsAndNavigation()
    {
        var s = await database.Seed(lockedSubmission: true, confirmedCommittee: false);

        long otherStudentId, eval1Id, eval2Id, roomAl301Id, roomAl302Id, roomCustomId;
        long session1Id, session2Id, project2Id;
        string session2Token;

        await using (var db = database.CreateContext())
        {
            var studentRoleId = await db.Roles.Where(r => r.Code == AppRoles.Student).Select(r => r.Id).SingleAsync();
            var lecturerRoleId = await db.Roles.Where(r => r.Code == AppRoles.Lecturer).Select(r => r.Id).SingleAsync();
            var majorId = await db.ProjectMajors.Where(pm => pm.ProjectId == s.ProjectId).Select(pm => pm.MajorId).FirstAsync();

            var otherStudent = new M.User
            {
                Email = $"other-stud-{Guid.NewGuid():N}@e2e.invalid",
                FullName = "Other Student",
                StudentCode = "DE189999",
                PasswordHash = "unused",
                Status = "ACTIVE",
                AcademicProfileStatus = "VERIFIED",
                DepartmentId = s.Scope.Users.DepartmentId,
                UserRoleUsers = [new() { RoleId = studentRoleId }],
            };
            var eval1 = new M.User
            {
                Email = $"eval1-{Guid.NewGuid():N}@e2e.invalid",
                FullName = "Chair Lecturer",
                PasswordHash = "unused",
                Status = "ACTIVE",
                DepartmentId = s.Scope.Users.DepartmentId,
                UserRoleUsers = [new() { RoleId = lecturerRoleId }],
            };
            var eval2 = new M.User
            {
                Email = $"eval2-{Guid.NewGuid():N}@e2e.invalid",
                FullName = "Secretary Lecturer",
                PasswordHash = "unused",
                Status = "ACTIVE",
                DepartmentId = s.Scope.Users.DepartmentId,
                UserRoleUsers = [new() { RoleId = lecturerRoleId }],
            };
            db.Users.AddRange(otherStudent, eval1, eval2);

            var r301 = new Room
            {
                Code = "AL-301", Building = "ALPHA", Floor = 3, Capacity = 25, Status = "ACTIVE",
                RoomClusterType = "IT", EquipmentTagsJson = "[\"Màn hình 75 inch\",\"HDMI\"]",
                CreatedAt = Now, UpdatedAt = Now,
            };
            var r302 = new Room
            {
                Code = "AL-302", Building = "ALPHA", Floor = 3, Capacity = 25, Status = "ACTIVE",
                RoomClusterType = "INTERDISCIPLINARY", EquipmentTagsJson = "[\"Máy chiếu 4K\"]",
                CreatedAt = Now, UpdatedAt = Now,
            };
            var rCustom = new Room
            {
                Code = "DE-201", Building = "ALPHA", Floor = 2, Capacity = 22, Status = "ACTIVE",
                RoomClusterType = "IT", CreatedAt = Now, UpdatedAt = Now,
            };
            db.Set<Room>().AddRange(r301, r302, rCustom);
            await db.SaveChangesAsync();

            otherStudentId = otherStudent.Id;
            eval1Id = eval1.Id;
            eval2Id = eval2.Id;
            roomAl301Id = r301.Id;
            roomAl302Id = r302.Id;
            roomCustomId = rCustom.Id;

            // Project 2 to create a real room conflict on AL-301
            var team2 = new M.Team
            {
                Code = "T2-" + Guid.NewGuid().ToString("N")[..6],
                Name = "Conflict Team 2",
                CreatedBy = otherStudentId,
                AcademicSemesterId = s.Scope.SemesterId,
                Status = "LOCKED",
            };
            var project2 = new M.Project
            {
                Code = "P2-" + Guid.NewGuid().ToString("N")[..6],
                Title = "Second Defense Project",
                CreatedBy = otherStudentId,
                Status = "FINAL_SUBMISSION",
                RegisteredAt = Now.AddDays(-20),
                Team = team2,
                ProjectMajors = [new() { MajorId = majorId }],
            };
            db.Projects.Add(project2);
            await db.SaveChangesAsync();
            project2Id = project2.Id;

            db.TeamMembers.Add(new M.TeamMember
            {
                TeamId = team2.Id,
                AcademicSemesterId = s.Scope.SemesterId,
                UserId = otherStudentId,
                IsLeader = true,
            });

            var comm1 = new DefenseCommittee
            {
                ProjectId = s.ProjectId, Name = "Council Alpha 1", Status = "CONFIRMED",
                CreatedBy = s.Scope.Users.Staff, CreatedAt = Now,
                Members =
                [
                    new() { UserId = eval1Id, MajorId = majorId, Role = "CHAIR" },
                    new() { UserId = eval2Id, MajorId = majorId, Role = "SECRETARY" },
                ],
            };
            var comm2 = new DefenseCommittee
            {
                ProjectId = project2Id, Name = "Council Alpha 2", Status = "CONFIRMED",
                CreatedBy = s.Scope.Users.Staff, CreatedAt = Now,
                Members =
                [
                    new() { UserId = eval2Id, MajorId = majorId, Role = "CHAIR" },
                ],
            };
            db.Set<DefenseCommittee>().AddRange(comm1, comm2);
            await db.SaveChangesAsync();

            var sess1 = new DefenseSession
            {
                ProjectId = s.ProjectId, CommitteeId = comm1.Id,
                StartAt = Now.AddHours(1), EndAt = Now.AddHours(2),
                Room = "AL-301", RoomId = roomAl301Id, Status = "SCHEDULED",
                CreatedBy = s.Scope.Users.Staff, CreatedAt = Now, ConcurrencyToken = Guid.NewGuid(),
            };
            var sess2 = new DefenseSession
            {
                ProjectId = project2Id, CommitteeId = comm2.Id,
                StartAt = Now.AddHours(1).AddMinutes(15), EndAt = Now.AddHours(2).AddMinutes(15),
                Room = "AL-301", RoomId = roomAl301Id, Status = "SCHEDULED",
                CreatedBy = s.Scope.Users.Staff, CreatedAt = Now, ConcurrencyToken = Guid.NewGuid(),
            };
            db.Set<DefenseSession>().AddRange(sess1, sess2);

            // Seed official core AI-PMS DefenseTechCheck (FAILED) on AL-301
            db.Set<DefenseTechCheck>().Add(new DefenseTechCheck
            {
                ProjectId = s.ProjectId,
                RoomId = roomAl301Id,
                CheckedBy = s.Scope.Users.Staff,
                Status = "FAILED",
                Notes = "HDMI cáp bị lỏng",
                CheckedAt = Now,
            });

            // Seed official core AI-PMS StudentDefenseAbsence for student in Project 1
            db.Set<StudentDefenseAbsence>().Add(new StudentDefenseAbsence
            {
                ProjectId = s.ProjectId,
                StudentId = s.Scope.Users.Student,
                RecordedBy = s.Scope.Users.Staff,
                Reason = "Báo ốm có giấy bệnh viện",
                MinutesReference = "BB-HD-01",
                RecordedAt = Now,
            });

            await db.SaveChangesAsync();
            session1Id = sess1.Id;
            session2Id = sess2.Id;
            session2Token = sess2.ConcurrencyToken.ToString("N");
        }

        using var factory = CreateFactory();
        var anon = factory.CreateClient();
        var student = ClientFor(factory, s.Scope.Users.Student, "student@e2e.invalid", AppRoles.Student);
        var otherStud = ClientFor(factory, otherStudentId, "other@e2e.invalid", AppRoles.Student);
        var council = ClientFor(factory, eval1Id, "eval1@e2e.invalid", AppRoles.Lecturer);
        var staff = ClientFor(factory, s.Scope.Users.Staff, "staff@e2e.invalid", AppRoles.DepartmentStaff);
        var outsideStaff = ClientFor(factory, s.Scope.Users.OutsideStaff, "outside@e2e.invalid", AppRoles.DepartmentStaff);
        var admin = ClientFor(factory, s.Scope.Users.Admin, "admin@e2e.invalid", AppRoles.Admin);

        // 1. Auth guard (401)
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/v1/campus-map/overview")).StatusCode);

        // 2. Overview, buildings, floors, rooms (including custom DE-201), and search
        var overview = await ReadBody<CampusOverviewDto>(await staff.GetAsync("/api/v1/campus-map/overview"));
        Assert.Equal("FPTU-DN", overview.Code);

        var buildings = await ReadBody<CampusBuildingDto[]>(await staff.GetAsync("/api/v1/campus-map/buildings"));
        Assert.Equal(2, buildings.Length);

        var customHits = await ReadBody<CampusSearchRoomHitDto[]>(await staff.GetAsync("/api/v1/campus-map/rooms/search?q=DE-201"));
        Assert.Contains(customHits, h => h.Code == "DE-201" && h.DbRoomId == roomCustomId);

        // 3. GetRoomDetail WITH 20261220_add_campus_3d_map.sql applied (verifies is_360_equirectangular mapping - ZERO HTTP 500!)
        var staffDetail = await ReadBody<CampusRoomDetailDto>(await staff.GetAsync("/api/v1/campus-map/rooms/AL-301"));
        Assert.Equal("AL-301", staffDetail.Summary.Code);
        Assert.Equal("GLB_DEFENSE_ROOM_V1", staffDetail.Summary.ModelAssetCode);
        Assert.Equal("/assets/campus-3d/models/rooms/defense_room.glb", staffDetail.Summary.ModelAssetUrl);
        Assert.False(staffDetail.EquipmentReadiness.Ready);
        Assert.Contains(staffDetail.EquipmentReadiness.Issues, i => i.Contains("HDMI cáp bị lỏng"));
        Assert.Equal(2, staffDetail.Sessions.Count);

        // 4. Privacy & Admin Isolation checks
        var studentDetail = await ReadBody<CampusRoomDetailDto>(await student.GetAsync("/api/v1/campus-map/rooms/AL-301"));
        var ownCard = Assert.Single(studentDetail.Sessions, c => c.SessionId == session1Id);
        var peerCard = Assert.Single(studentDetail.Sessions, c => c.SessionId == session2Id);
        Assert.True(ownCard.IsAssignedToCurrentUser);
        Assert.NotEmpty(ownCard.GroupMembers);
        Assert.False(peerCard.IsAssignedToCurrentUser);
        Assert.Equal("ĐÃ ĐẶT LỊCH", peerCard.ProjectCode);
        Assert.Empty(peerCard.GroupMembers);
        Assert.Empty(peerCard.Evaluators);

        var adminDetail = await ReadBody<CampusRoomDetailDto>(await admin.GetAsync("/api/v1/campus-map/rooms/AL-301"));
        Assert.All(adminDetail.Sessions, c =>
        {
            Assert.Equal("ĐÃ ĐẶT LỊCH", c.ProjectCode);
            Assert.Empty(c.GroupMembers);
            Assert.Empty(c.Evaluators);
        });

        // 5. My Assignments for student
        var myAssign = await ReadBody<CampusMyAssignmentsDto>(await student.GetAsync("/api/v1/campus-map/my-assignments"));
        Assert.Equal("HAS_ASSIGNMENTS", myAssign.UserState);
        Assert.Equal("AL-301", myAssign.PrimaryAssignment?.RoomCode);

        // 6. Core AI-PMS StudentDefenseAbsence sync in GetSessionAttendance + RBAC + MarkAttendance
        Assert.Equal(HttpStatusCode.Forbidden, (await otherStud.GetAsync($"/api/v1/campus-map/sessions/DEFENSE/{session1Id}/attendance")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsideStaff.GetAsync($"/api/v1/campus-map/sessions/DEFENSE/{session1Id}/attendance")).StatusCode);

        var roster = await ReadBody<CampusAttendanceRosterDto>(await council.GetAsync($"/api/v1/campus-map/sessions/DEFENSE/{session1Id}/attendance"));
        Assert.True(roster.CanMarkAttendance);
        var syncedStud = Assert.Single(roster.StudentAttendees, st => st.UserId == s.Scope.Users.Student);
        Assert.Equal("ABSENT", syncedStud.Status);
        Assert.Contains("Vắng bảo vệ (AI-PMS): Báo ốm có giấy bệnh viện", syncedStud.Note);

        // Student cannot mark attendance (403)
        var studMark = await student.PutAsJsonAsync($"/api/v1/campus-map/sessions/DEFENSE/{session1Id}/attendance",
            new MarkCampusAttendanceRequest([new(s.Scope.Users.Student, "STUDENT", "PRESENT", "")]));
        Assert.Equal(HttpStatusCode.Forbidden, studMark.StatusCode);

        // Marking arbitrary non-member user rejected (400 ValidationException)
        var invalidMark = await council.PutAsJsonAsync($"/api/v1/campus-map/sessions/DEFENSE/{session1Id}/attendance",
            new MarkCampusAttendanceRequest([new(999999, "STUDENT", "PRESENT", "")]));
        Assert.Equal(HttpStatusCode.BadRequest, invalidMark.StatusCode);

        // Council member checks in -> quorum updates cleanly
        var marked = await ReadBody<CampusAttendanceRosterDto>(await council.PutAsJsonAsync(
            $"/api/v1/campus-map/sessions/DEFENSE/{session1Id}/attendance",
            new MarkCampusAttendanceRequest([
                new(eval1Id, "COUNCIL_MEMBER", "PRESENT", "Đã có mặt"),
                new(eval2Id, "COUNCIL_MEMBER", "PRESENT", ""),
            ])));
        Assert.True(marked.Summary.QuorumMet);
        Assert.Matches(@"^\d{2}:\d{2}$", marked.CouncilAttendees.First(c => c.UserId == eval1Id).CheckedInAt!);

        // 7. Equipment CRUD + RBAC + cross-room IDOR guard
        Assert.Equal(HttpStatusCode.Forbidden, (await student.PostAsJsonAsync(
            "/api/v1/campus-map/rooms/AL-301/equipment",
            new SaveCampusEquipmentRequest("Loa", "AUDIO", 1, "WORKING", ""))).StatusCode);

        var createdEq = await ReadBody<CampusEquipmentItemDto>(await staff.PostAsJsonAsync(
            "/api/v1/campus-map/rooms/AL-301/equipment",
            new SaveCampusEquipmentRequest("Micro dự phòng", "AUDIO", 2, "WORKING", "OK")));
        Assert.Equal("AL-301", createdEq.RoomCode);

        // Cross-room IDOR delete on AL-302 for equipment belonging to AL-301 -> 404
        Assert.Equal(HttpStatusCode.NotFound, (await staff.DeleteAsync($"/api/v1/campus-map/rooms/AL-302/equipment/{createdEq.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await staff.DeleteAsync($"/api/v1/campus-map/rooms/AL-301/equipment/{createdEq.Id}")).StatusCode);

        // 8. Admin Spatial (legacy alias normalization + validation) & Room Images (is_360_equirectangular + XSS guard)
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.PutAsJsonAsync(
            "/api/v1/campus-map/admin/rooms/AL-301/spatial",
            new SaveCampusRoomSpatialRequest("defense_room", null, null, null, null, null, null, "GLB_DEFENSE_ROOM_V1", "verified", "Test"))).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(
            "/api/v1/campus-map/admin/rooms/AL-301/spatial",
            new SaveCampusRoomSpatialRequest("defense_room", null, null, null, null, null, null, "INVALID_GLB_CODE", "verified", "Test"))).StatusCode);

        var savedSpatial = await ReadBody<CampusRoomSummaryDto>(await admin.PutAsJsonAsync(
            "/api/v1/campus-map/admin/rooms/AL-301/spatial",
            new SaveCampusRoomSpatialRequest("defense_room", null, null, 6.0, 6.0, null, null, "GLB_DEFENSE_ROOM", "verified", "Hoàn công")));
        Assert.Equal("GLB_DEFENSE_ROOM_V1", savedSpatial.ModelAssetCode);
        Assert.Equal("/assets/campus-3d/models/rooms/defense_room.glb", savedSpatial.ModelAssetUrl);

        // Unsafe URL rejected (400 ValidationException)
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(
            "/api/v1/campus-map/admin/rooms/AL-301/images",
            new AddCampusRoomImageRequest("javascript:alert(1)", "Bad", "front", "Test", "verified", false))).StatusCode);

        // Valid 360 image saved & read back cleanly (proves is_360_equirectangular column mapping works end-to-end!)
        var savedImg = await ReadBody<CampusRoomImageDto>(await admin.PostAsJsonAsync(
            "/api/v1/campus-map/admin/rooms/AL-301/images",
            new AddCampusRoomImageRequest("/assets/campus-3d/reference/12.jpg", "Ảnh 360 AL-301", "center", "Khảo sát", "verified", true)));
        Assert.True(savedImg.Is360Equirectangular);

        var detailWithImg = await ReadBody<CampusRoomDetailDto>(await staff.GetAsync("/api/v1/campus-map/rooms/AL-301"));
        Assert.Contains(detailWithImg.Images, i => i.Id == savedImg.Id && i.Is360Equirectangular);

        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/v1/campus-map/admin/rooms/AL-302/images/{savedImg.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/v1/campus-map/admin/rooms/AL-301/images/{savedImg.Id}")).StatusCode);

        // 9. Conflict detection, Department scope, ConcurrencyToken, and Resolution
        var staffConflicts = await ReadBody<CampusConflictItemDto[]>(await staff.GetAsync("/api/v1/campus-map/conflicts"));
        Assert.Single(staffConflicts, c => c.RoomCode == "AL-301");

        var outsideConflicts = await ReadBody<CampusConflictItemDto[]>(await outsideStaff.GetAsync("/api/v1/campus-map/conflicts"));
        Assert.Empty(outsideConflicts);

        // OutsideStaff cannot resolve conflict in another department (403)
        Assert.Equal(HttpStatusCode.Forbidden, (await outsideStaff.PostAsJsonAsync(
            "/api/v1/campus-map/conflicts/resolve",
            new ResolveCampusConflictRequest("DEFENSE", session2Id, "move_room", roomAl302Id, session2Token, "Move"))).StatusCode);

        // Stale concurrency token -> 409 STALE_CONCURRENCY_TOKEN
        var staleRes = await staff.PostAsJsonAsync(
            "/api/v1/campus-map/conflicts/resolve",
            new ResolveCampusConflictRequest("DEFENSE", session2Id, "move_room", roomAl302Id, Guid.NewGuid().ToString("N"), "Move"));
        Assert.Equal(HttpStatusCode.Conflict, staleRes.StatusCode);
        Assert.Equal("STALE_CONCURRENCY_TOKEN", await ReadProblemCode(staleRes));

        // Valid move to free room AL-302 -> 200 & conflicts cleared
        var resolved = await staff.PostAsJsonAsync(
            "/api/v1/campus-map/conflicts/resolve",
            new ResolveCampusConflictRequest("DEFENSE", session2Id, "move_room", roomAl302Id, session2Token, "Chuyển sang phòng trống AL-302"));
        Assert.Equal(HttpStatusCode.OK, resolved.StatusCode);
        var conflictsAfter = await ReadBody<CampusConflictItemDto[]>(await staff.GetAsync("/api/v1/campus-map/conflicts"));
        Assert.Empty(conflictsAfter);

        // 10. A* & Dijkstra Navigation across Alpha & Gamma skybridge
        var navAlpha = await ReadBody<CampusNavigationResponseDto>(await student.GetAsync(
            "/api/v1/campus-map/navigation?startNodeId=nav-gate-main&targetRoomId=AL-301&routeProfile=fastest&algorithm=astar"));
        Assert.NotNull(navAlpha.Route);
        Assert.True(navAlpha.Route!.Found);
        Assert.True(navAlpha.Route.TotalDistanceM > 10);
        Assert.NotEmpty(navAlpha.Route.Steps);

        var navBridge = await ReadBody<CampusNavigationResponseDto>(await student.GetAsync(
            "/api/v1/campus-map/navigation?startRoomId=AL-301&targetRoomId=GM-301&routeProfile=covered&algorithm=dijkstra"));
        Assert.NotNull(navBridge.Route);
        Assert.True(navBridge.Route!.Found);
        Assert.Contains(navBridge.Route.PathPoints, p => p.NodeType == "SKYBRIDGE");
    }
}
