using FluentAssertions;
using Memoria.Core.Reporting;

namespace Memoria.Tests.Reporting;

public class WorkLogMetadataTests
{
    [Theory]
    [InlineData("[10:30 ~ 11:00] [김대리] 점검", "[김대리] 점검")]
    [InlineData("점검 [10:30～11:00]", "점검")]
    [InlineData("점검 [11:30]", "점검")]
    [InlineData("점검 [8:30 ~]", "점검")]
    [InlineData("점검 [8:30 ~ 9:30]", "점검")]
    [InlineData("SLD [10:30-11:00] 점검", "SLD 점검")]
    [InlineData("[10:30–11:00] 점검 [13:00—14:00]", "점검")]
    [InlineData("  [김 대리]  원문  ", "  [김 대리]  원문  ")]
    [InlineData("10:30 ~ 11:00 점검", "10:30 ~ 11:00 점검")]
    [InlineData("[회의 10:30 ~ 11:00]", "[회의 10:30 ~ 11:00]")]
    [InlineData("[10:30 ~ 11:00] [김  대리]  원문", "[김  대리]  원문")]
    [InlineData("첫 줄\n[10:30 ~ 11:00] 둘째 줄", "첫 줄\n둘째 줄")]
    [InlineData("[24:00 ~ 25:00] 점검", "[24:00 ~ 25:00] 점검")]
    [InlineData("[11:00 ~ 10:30] 점검", "[11:00 ~ 10:30] 점검")]
    public void StripTimeAnnotations_OnlyRemovesValidBracketedRanges(string text, string expected)
        => WorkLogMetadata.StripTimeAnnotations(text).Should().Be(expected);

    [Fact]
    public void TryGetTimeRange_ProjectsCanonicalTimes_AndNoMatchClearsBothOutputs()
    {
        WorkLogMetadata.TryGetTimeRange("[담당자] [10:30 ~ 11:00] 작업", out var start, out var end).Should().BeTrue();
        start.Should().Be("10:30");
        end.Should().Be("11:00");
        WorkLogMetadata.TryGetTimeRange("[담당자] 10:30 ~ 11:00", out start, out end).Should().BeFalse();
        start.Should().BeNull();
        end.Should().BeNull();
    }

    [Theory]
    [InlineData("점검 [8:30]", "08:30", null)]
    [InlineData("점검 [08:30 ~]", "08:30", null)]
    [InlineData("점검 [8:30 ~ 9:30]", "08:30", "09:30")]
    public void Legacy_partial_time_is_kept_for_calendar_without_inventing_an_end(
        string text, string expectedStart, string? expectedEnd)
    {
        WorkLogMetadata.TryGetTimeRange(text, out var start, out var end).Should().BeTrue();
        start.Should().Be(expectedStart);
        end.Should().Be(expectedEnd);
    }

    [Theory]
    [InlineData("대학교 수업", true)]
    [InlineData("대학원 과제", true)]
    [InlineData("OJT 작성", true)]
    [InlineData("활동일지 제출", true)]
    [InlineData("수강신청", true)]
    [InlineData("등록금 납부", true)]
    [InlineData("학점 확인", true)]
    [InlineData("SLD 교육 및 실습 회의", false)]
    public void IsUniversityText_UsesOnlyUnmistakableUniversityTerms(string text, bool expected)
        => WorkLogMetadata.IsUniversityText(text).Should().Be(expected);
}
