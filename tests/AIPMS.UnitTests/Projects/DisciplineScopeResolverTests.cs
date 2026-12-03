using AIPMS.Infrastructure.Services.Projects;

namespace AIPMS.UnitTests.Projects;

public sealed class DisciplineScopeResolverTests
{
    [Theory]
    [InlineData("IT", "SE", "Software Engineering", true)]
    [InlineData("IT", "CNTT", "Cong nghe thong tin", true)]
    [InlineData("IT", "AI", "Artificial Intelligence", true)]
    [InlineData("MKT", "MKT", "Digital Marketing", true)]
    [InlineData("MKT", "MARCOM", "Brand Communication", true)]
    [InlineData("IT", "MKT", "Digital Marketing", false)]
    [InlineData("MKT", "SE", "Software Engineering", false)]
    // BUG-11 regression: prevent loose substring false-positives ("IS"/"SE" in BUSINESS, "CS" in ECONOMICS, "IT" in HOSPITALITY)
    [InlineData("IT", "BUS", "Business Administration", false)]
    [InlineData("IT", "ECON", "Economics", false)]
    [InlineData("IT", "HOSP", "Hospitality Management", false)]
    [InlineData("GENERAL", "HOSP", "Hospitality Management", true)]
    public void MatchesDiscipline_UsesTokenBoundariesWithoutFalsePositives(
        string channelScope,
        string? majorCode,
        string? majorName,
        bool expected)
    {
        Assert.Equal(expected, DisciplineScopeResolver.MatchesDiscipline(channelScope, majorCode, majorName));
    }

    [Fact]
    public void MatchesAnyDiscipline_SupportsMultiMajorMentors()
    {
        var mentorMajors = new (string? Code, string? Name)[]
        {
            ("SE", "Software Engineering"),
            ("MKT", "Digital Marketing")
        };

        Assert.True(DisciplineScopeResolver.MatchesAnyDiscipline("IT", mentorMajors));
        Assert.True(DisciplineScopeResolver.MatchesAnyDiscipline("MKT", mentorMajors));
        Assert.True(DisciplineScopeResolver.MatchesAnyDiscipline("GENERAL", mentorMajors));
    }
}
