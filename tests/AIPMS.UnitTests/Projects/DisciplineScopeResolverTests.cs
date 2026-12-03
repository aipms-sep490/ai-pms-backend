using AIPMS.Infrastructure.Services.Projects;
using M = AIPMS.Infrastructure.Persistence.Generated.Models;

namespace AIPMS.UnitTests.Projects;

public sealed class DisciplineScopeResolverTests
{
    [Theory]
    [InlineData("Đất đai", "DAT DAI")]
    [InlineData("Quản lý đất đai", "QUAN LY DAT DAI")]
    [InlineData("Địa chất", "DIA CHAT")]
    [InlineData("Công nghệ thông tin", "CONG NGHE THONG TIN")]
    [InlineData("Truyền thông đa phương tiện", "TRUYEN THONG DA PHUONG TIEN")]
    [InlineData("  Information\t  Systems  ", "INFORMATION SYSTEMS")]
    public void NormalizeForMatching_StripsVietnameseDiacriticsAndNormalizesWhitespace(string input, string expected)
    {
        Assert.Equal(expected, DisciplineScopeResolver.NormalizeForMatching(input));
    }

    [Theory]
    // IT positives (codes with/without numeric suffixes + EN + Vietnamese)
    [InlineData("IT", "SE", "Software Engineering", true)]
    [InlineData("IT", "SE01", "Software Track", true)]
    [InlineData("IT", "IT2026", "Applied Computing", true)]
    [InlineData("IT", "CNTT", "Công nghệ thông tin", true)]
    [InlineData("IT", "KTPM", "Kỹ thuật phần mềm", true)]
    [InlineData("IT", "KHMT", "Khoa học máy tính", true)]
    [InlineData("IT", "HTTT", "Hệ thống thông tin", true)]
    [InlineData("IT", "AI", "Artificial Intelligence", true)]
    [InlineData("IT", "DS01", "Data Science", true)]
    [InlineData("IT", "IA", "An toàn thông tin", true)]
    [InlineData("IT", "", "Information Technology", true)]
    [InlineData("IT", "", "Information Systems", true)]
    [InlineData("IT", "", "Công nghệ thông tin", true)]
    [InlineData("IT", "", "Trí tuệ nhân tạo", true)]
    // MKT positives (codes with/without numeric suffixes + EN + Vietnamese)
    [InlineData("MKT", "MKT", "Digital Marketing", true)]
    [InlineData("MKT", "MKT01", "Marketing", true)]
    [InlineData("MKT", "DM02", "Digital Media", true)]
    [InlineData("MKT", "MARCOM", "Brand Communication", true)]
    [InlineData("MKT", "", "Branding", true)]
    [InlineData("MKT", "", "Communications", true)]
    [InlineData("MKT", "", "Truyền thông đa phương tiện", true)]
    [InlineData("MKT", "", "Quản trị thương hiệu", true)]
    [InlineData("MKT", "", "Quảng cáo", true)]
    // Cross-discipline negatives
    [InlineData("IT", "MKT01", "Digital Marketing", false)]
    [InlineData("IT", "DM02", "Truyền thông đa phương tiện", false)]
    [InlineData("MKT", "SE01", "Software Engineering", false)]
    [InlineData("MKT", "IT2026", "Information Technology", false)]
    // CL-04 Vietnamese diacritic false-boundary regressions ("Đất đai" != AI, "Địa chất" != IA)
    [InlineData("IT", "", "Đất đai", false)]
    [InlineData("MKT", "", "Đất đai", false)]
    [InlineData("IT", "QLDD", "Quản lý đất đai", false)]
    [InlineData("MKT", "QLDD", "Quản lý đất đai", false)]
    [InlineData("IT", "DC", "Địa chất", false)]
    [InlineData("MKT", "DC", "Địa chất", false)]
    // BUG-11 substring false-positive regressions ("IS"/"SE" in BUSINESS, "CS" in ECONOMICS, "IT" in HOSPITALITY)
    [InlineData("IT", "BUS", "Business", false)]
    [InlineData("MKT", "BUS", "Business Administration", false)]
    [InlineData("IT", "ECON", "Economics", false)]
    [InlineData("MKT", "ECON", "Economics", false)]
    [InlineData("IT", "HOSP", "Hospitality", false)]
    [InlineData("MKT", "HOSP", "Hospitality Management", false)]
    // General scope matches any major
    [InlineData("GENERAL", "HOSP", "Hospitality Management", true)]
    [InlineData("GENERAL", "QLDD", "Quản lý đất đai", true)]
    public void MatchesDiscipline_UsesUnicodeSafeTokenBoundariesWithoutFalsePositives(
        string channelScope,
        string? majorCode,
        string? majorName,
        bool expected)
    {
        Assert.Equal(expected, DisciplineScopeResolver.MatchesDiscipline(channelScope, majorCode, majorName));
    }

    [Fact]
    public void MatchesAnyDiscipline_SupportsTupleAndMajorOverloads()
    {
        var mentorMajors = new (string? Code, string? Name)[]
        {
            ("SE01", "Kỹ thuật phần mềm"),
            ("MKT01", "Truyền thông đa phương tiện")
        };

        Assert.True(DisciplineScopeResolver.MatchesAnyDiscipline("IT", mentorMajors));
        Assert.True(DisciplineScopeResolver.MatchesAnyDiscipline("MKT", mentorMajors));
        Assert.True(DisciplineScopeResolver.MatchesAnyDiscipline("GENERAL", mentorMajors));

        var majorEntities = new[]
        {
            new M.Major { Code = "QLDD", Name = "Quản lý đất đai" },
            new M.Major { Code = "DC", Name = "Địa chất" }
        };
        Assert.False(DisciplineScopeResolver.MatchesAnyDiscipline("IT", majorEntities));
        Assert.False(DisciplineScopeResolver.MatchesAnyDiscipline("MKT", majorEntities));
        Assert.True(DisciplineScopeResolver.MatchesAnyDiscipline("GENERAL", majorEntities));
    }
}
