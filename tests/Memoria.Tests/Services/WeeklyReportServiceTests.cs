using FluentAssertions;
using Memoria.Core.Classification;
using Memoria.Core.Data;
using Memoria.Core.Models;
using Memoria.Core.Reporting;
using Memoria.Core.Services;
using Memoria.Tests.Data;
using Xunit;

namespace Memoria.Tests.Services;

public class WeeklyReportServiceTests
{
    [Theory]
    [InlineData(ReportFormatKind.A)]
    [InlineData(ReportFormatKind.B)]
    [InlineData(ReportFormatKind.C)]
    public void Handoffs_AreExcludedFromTasksIssuesAndUnclassifiedCounts(ReportFormatKind format)
    {
        using var db = new TestDb();
        var (svc, notes, items, _) = Build(db);
        var day = new DateOnly(2026, 11, 20);
        var noteId = notes.Create(new Note { Type = NoteType.Checklist, LogDate = day });
        items.AddItem(new ChecklistItem { NoteId = noteId, Kind = ItemKind.Handoff, Text = "후임 전용", Done = true });
        items.AddItem(new ChecklistItem { NoteId = noteId, Kind = ItemKind.Task, Text = "내 업무" });
        items.AddItem(new ChecklistItem { NoteId = noteId, Kind = ItemKind.Issue, Text = "내 이슈" });
        var options = new ReportRenderOptions();
        var result = svc.BuildRange(day, day, options);
        result.Data.Tasks.Should().ContainSingle(t => t.Text == "내 업무");
        result.Data.Issues.Should().ContainSingle(i => i.Text == "내 이슈");
        result.UnclassifiedTaskCount.Should().Be(1);
        svc.Render(format, result.Data, options).Should().NotContain("후임 전용");
    }

    private static (WeeklyReportService Svc, NoteRepository Notes, ChecklistRepository Items, ClientRepository Clients) Build(TestDb db)
    {
        var notes = new NoteRepository(db.Factory);
        var items = new ChecklistRepository(db.Factory);
        var clients = new ClientRepository(db.Factory);
        var svc = new WeeklyReportService(
            new WeekCalculator(), notes, items, new ClientClassifier(), clients, new WeeklyReportRenderer());
        return (svc, notes, items, clients);
    }

    [Fact]
    public void Build_CollectsWeekTasks_ReclassifiesAuto_CountsUnclassified()
    {
        using var db = new TestDb();
        var (svc, notes, items, clients) = Build(db);
        var noteId = notes.Create(new Note { Type = NoteType.Checklist, LogDate = new DateOnly(2026, 6, 23) });
        items.AddItem(new ChecklistItem { NoteId = noteId, Kind = ItemKind.Task, Text = "SLD 점검", SortOrder = 0 });
        items.AddItem(new ChecklistItem { NoteId = noteId, Kind = ItemKind.Task, Text = "기타 정리", SortOrder = 1 });
        items.AddItem(new ChecklistItem { NoteId = noteId, Kind = ItemKind.Issue, Text = "장비 오류", SortOrder = 2 });

        var sldId = clients.GetAll().Single(c => c.Name == "SLD").Id;
        var options = new ReportRenderOptions
        {
            WeekStart = new DateOnly(2026, 6, 22),
            WeekEnd = new DateOnly(2026, 6, 26),
            Clients = clients.GetAll(enabledOnly: true),
        };

        var result = svc.Build(new DateOnly(2026, 6, 24), options);

        result.Monday.Should().Be(new DateOnly(2026, 6, 22));
        result.Friday.Should().Be(new DateOnly(2026, 6, 26));
        result.Data.Tasks.Should().HaveCount(2);
        result.Data.Issues.Should().HaveCount(1);
        result.UnclassifiedTaskCount.Should().Be(1);
        result.Data.Tasks.Should().Contain(t => t.Text == "SLD 점검" && t.ClientId == sldId);
        result.Data.Tasks.Should().Contain(t => t.Text == "기타 정리" && t.ClientId == null);
    }

    [Fact]
    public void Build_KeepsManualClassification()
    {
        using var db = new TestDb();
        var (svc, notes, items, clients) = Build(db);
        var noteId = notes.Create(new Note { Type = NoteType.Checklist, LogDate = new DateOnly(2026, 6, 23) });
        // 수동으로 코모텍 지정했지만 텍스트는 SLD → 재분류로 덮어쓰지 않아야 함
        var komotekId = clients.GetAll().Single(c => c.Name == "코모텍").Id;
        items.AddItem(new ChecklistItem
        {
            NoteId = noteId, Kind = ItemKind.Task, Text = "SLD 점검",
            IsManual = true, ClientId = komotekId,
        });

        var options = new ReportRenderOptions
        {
            WeekStart = new DateOnly(2026, 6, 22),
            WeekEnd = new DateOnly(2026, 6, 26),
            Clients = clients.GetAll(enabledOnly: true),
        };
        var result = svc.Build(new DateOnly(2026, 6, 23), options);

        result.Data.Tasks.Single().ClientId.Should().Be(komotekId);
    }

    [Fact]
    public void Render_DelegatesToRenderer_FormatB()
    {
        using var db = new TestDb();
        var (svc, notes, items, clients) = Build(db);
        var noteId = notes.Create(new Note { Type = NoteType.Checklist, LogDate = new DateOnly(2026, 6, 23) });
        items.AddItem(new ChecklistItem { NoteId = noteId, Kind = ItemKind.Task, Text = "SLD 점검", SortOrder = 0 });
        items.AddItem(new ChecklistItem { NoteId = noteId, Kind = ItemKind.Task, Text = "기타 정리", SortOrder = 1 });

        var options = new ReportRenderOptions
        {
            WeekStart = new DateOnly(2026, 6, 22),
            WeekEnd = new DateOnly(2026, 6, 26),
            Clients = clients.GetAll(enabledOnly: true),
        };
        var result = svc.Build(new DateOnly(2026, 6, 23), options);

        var text = svc.Render(ReportFormatKind.B, result.Data, options);

        text.Should().StartWith("[ 이승현 주간 보고 (06/22 ~ 06/26) ]:");
        text.Should().Contain("[ SLD ]\n  * SLD 점검");
        text.Should().Contain("[ 미분류 ]\n  * 기타 정리");
    }

    [Fact]
    public void BuildFromTexts_ClassifiesTasks_WrapsIssues_CountsUnclassified()
    {
        using var db = new TestDb();
        var (svc, _, _, clients) = Build(db);
        var sldId = clients.GetAll().Single(c => c.Name == "SLD").Id;
        var options = new ReportRenderOptions
        {
            WeekStart = new DateOnly(2026, 6, 22),
            WeekEnd = new DateOnly(2026, 6, 26),
            Clients = clients.GetAll(enabledOnly: true),
        };

        var result = svc.BuildFromTexts(
            new[] { "SLD 점검", "기타 정리" },
            new[] { "장비 오류" },
            new DateOnly(2026, 6, 22), new DateOnly(2026, 6, 26), options);

        result.Monday.Should().Be(new DateOnly(2026, 6, 22));
        result.Friday.Should().Be(new DateOnly(2026, 6, 26));
        result.Data.Tasks.Should().HaveCount(2);
        result.Data.Tasks.Should().OnlyContain(t => t.Done);   // 시트엔 완료여부 없음 → 전부 완료
        result.Data.Tasks.Should().Contain(t => t.Text == "SLD 점검" && t.ClientId == sldId);
        result.Data.Issues.Should().ContainSingle(i => i.Text == "장비 오류");
        result.UnclassifiedTaskCount.Should().Be(1);
    }

    [Fact]
    public void Build_IncludeDoneOnly_AffectsUnclassifiedCount()
    {
        using var db = new TestDb();
        var (svc, notes, items, clients) = Build(db);
        var noteId = notes.Create(new Note { Type = NoteType.Checklist, LogDate = new DateOnly(2026, 6, 23) });
        // 미분류 task 2개: 하나만 done
        items.AddItem(new ChecklistItem { NoteId = noteId, Kind = ItemKind.Task, Text = "잡무1", Done = true, SortOrder = 0 });
        items.AddItem(new ChecklistItem { NoteId = noteId, Kind = ItemKind.Task, Text = "잡무2", Done = false, SortOrder = 1 });

        var options = new ReportRenderOptions
        {
            WeekStart = new DateOnly(2026, 6, 22),
            WeekEnd = new DateOnly(2026, 6, 26),
            Clients = clients.GetAll(enabledOnly: true),
            IncludeDoneOnly = true,
        };

        var result = svc.Build(new DateOnly(2026, 6, 23), options);

        result.Data.Tasks.Should().HaveCount(2);   // Data는 전부 포함(렌더러가 필터)
        result.UnclassifiedTaskCount.Should().Be(1); // done인 미분류만 카운트
    }
    [Fact]
    public void Build_ClassifiesIssuesAndPreservesManualAssignmentsIncludingUnclassified()
    {
        using var db = new TestDb();
        var (svc, notes, items, clients) = Build(db);
        var noteId = notes.Create(new Note { Type = NoteType.Checklist, LogDate = new DateOnly(2026, 10, 19) });
        var enabled = clients.GetAll(enabledOnly: true);
        var sld = enabled.Single(c => c.Name == "SLD").Id;
        var mtp = enabled.Single(c => c.Name == "MTP").Id;
        items.AddItem(new() { NoteId = noteId, Kind = ItemKind.Issue, Text = "SLD 자동 분류" });
        items.AddItem(new() { NoteId = noteId, Kind = ItemKind.Issue, Text = "SLD 수동 MTP", IsManual = true, ClientId = mtp });
        items.AddItem(new() { NoteId = noteId, Kind = ItemKind.Issue, Text = "SLD 수동 미지정", IsManual = true });
        items.AddItem(new() { NoteId = noteId, Kind = ItemKind.Issue, Text = "전체 공지" });

        var result = svc.Build(new DateOnly(2026, 10, 19), new() { Clients = enabled });

        result.Data.Issues.Should().Contain(i => i.Text == "SLD 자동 분류" && i.ClientId == sld);
        result.Data.Issues.Should().Contain(i => i.Text == "SLD 수동 MTP" && i.ClientId == mtp);
        result.Data.Issues.Should().Contain(i => i.Text == "SLD 수동 미지정" && i.ClientId == null);
        result.Data.Issues.Should().Contain(i => i.Text == "전체 공지" && i.ClientId == null);
    }

    [Fact]
    public void SheetIssues_UseSameClientClassificationAndGroupedOutput()
    {
        using var db = new TestDb();
        var (svc, _, _, clients) = Build(db);
        var options = new ReportRenderOptions { Clients = clients.GetAll(enabledOnly: true) };
        var start = new DateOnly(2026, 10, 16);
        var result = svc.BuildFromTexts([], ["MTP 일정 조정", "공통 공지", "SLD 자율형공장 회의"], start, start.AddDays(6), options);
        var a = svc.Render(ReportFormatKind.A, result.Data, options);
        a.Should().Contain("[이슈]\n\n- 공통 공지\n\n■ MTP\n- 일정 조정\n\n■ ICC\n- 회의");
        result.Data.Issues.Should().Contain(i => i.Text == "MTP 일정 조정" && i.ClientId != null);
        result.Data.Issues.Should().Contain(i => i.Text == "공통 공지" && i.ClientId == null);
    }


    [Theory]
    [InlineData(ReportFormatKind.A)]
    [InlineData(ReportFormatKind.C)]
    public void Build_UsesEarliestLogDateForRepeatedUnfinishedTasks(ReportFormatKind format)
    {
        using var db = new TestDb();
        var (svc, notes, items, _) = Build(db);
        foreach (var day in new[] { 29, 23, 27 })
        {
            var noteId = notes.Create(new Note { Type = NoteType.Checklist, LogDate = new(2026, 10, day) });
            items.AddItem(new ChecklistItem { NoteId = noteId, Kind = ItemKind.Task, Text = "진행 중" });
        }
        var options = new ReportRenderOptions();
        var result = svc.BuildRange(new(2026, 10, 23), new(2026, 10, 29), options);
        result.Data.Tasks.Should().ContainSingle().Which.StartedDate.Should().Be(new DateOnly(2026, 10, 23));
        svc.Render(format, result.Data, options).Should().Contain("- 진행 중 (10/23~)");
    }

    [Theory]
    [InlineData(ReportFormatKind.A)]
    [InlineData(ReportFormatKind.B)]
    [InlineData(ReportFormatKind.C)]
    [InlineData(ReportFormatKind.D)]
    public void BuildRange_ExcludesUniversity_StripsTimesBeforeClassificationAndDeduplication(ReportFormatKind format)
    {
        using var db = new TestDb();
        var (service, notes, items, clients) = Build(db);
        var day = new DateOnly(2026, 11, 20);
        var noteId = notes.Create(new Note { Type = NoteType.Checklist, LogDate = day });
        items.AddItem(new ChecklistItem { NoteId = noteId, Text = "[10:30 ~ 11:00] SLD 점검", WorkStartTime = "10:30", WorkEndTime = "11:00" });
        items.AddItem(new ChecklistItem { NoteId = noteId, Text = "[13:00 ~ 14:00] SLD 점검" });
        items.AddItem(new ChecklistItem { NoteId = noteId, Text = "별도 과제", IsUniversity = true });
        items.AddItem(new ChecklistItem { NoteId = noteId, Kind = ItemKind.Issue, Text = "과제 이슈", IsUniversity = true });
        items.AddItem(new ChecklistItem { NoteId = noteId, Kind = ItemKind.Issue, Text = "[10:30 ~ 11:00] MTP 오류" });
        items.AddItem(new ChecklistItem { NoteId = noteId, Text = "[10:30 ~ 11:00]" });
        items.AddItem(new ChecklistItem { NoteId = noteId, Text = "회사 교육 실습 회의" });
        var options = new ReportRenderOptions { Clients = clients.GetAll(true), WeekStart = day, WeekEnd = day };
        var result = service.BuildRange(day, day, options);
        result.Data.Tasks.Should().HaveCount(2).And.Contain(t => t.Text == "SLD 점검" && t.ClientId != null);
        result.Data.Issues.Should().ContainSingle(i => i.Text == "MTP 오류" && i.ClientId != null);
        result.UnclassifiedTaskCount.Should().Be(1);
        service.Render(format, result.Data, options).Should().NotContain("10:30").And.NotContain("13:00")
            .And.NotContain("별도 과제").And.NotContain("과제 이슈");
    }

    [Fact]
    public void BuildFromTexts_StripsTimesAndExcludesUniversityForBothSections()
    {
        using var db = new TestDb();
        var (service, _, _, _) = Build(db);
        var day = new DateOnly(2026, 11, 20);
        var result = service.BuildFromTexts(
            ["[10:30 ~ 11:00] SLD 점검", "SLD 점검", "대학교 활동일지", "OJT 정리", "회사 교육"],
            ["[10:30 ~ 11:00] MTP 오류", "대학원 수강신청"], day, day, new());
        result.Data.Tasks.Should().HaveCount(2).And.Contain(t => t.Text == "SLD 점검");
        result.Data.Issues.Should().ContainSingle(i => i.Text == "MTP 오류");
        result.UnclassifiedTaskCount.Should().Be(1);
    }

    [Fact]
    public void TimeAnnotationCannotAssignAClient_InStoredOrImportedReports()
    {
        using var db = new TestDb();
        var (service, notes, items, clients) = Build(db);
        var client = clients.GetAll(true).First();
        clients.ReplaceRules(client.Id, [new ClientRule { Keyword = "10:30", Priority = -100 }]);
        var day = new DateOnly(2026, 11, 20);
        var noteId = notes.Create(new Note { Type = NoteType.Checklist, LogDate = day });
        items.AddItem(new ChecklistItem { NoteId = noteId, Text = "[10:30 ~ 11:00] 업무" });
        items.AddItem(new ChecklistItem { NoteId = noteId, Kind = ItemKind.Issue, Text = "[10:30 ~ 11:00] 이슈" });
        var stored = service.BuildRange(day, day, new());
        var imported = service.BuildFromTexts(["[10:30 ~ 11:00] 업무"], ["[10:30 ~ 11:00] 이슈"], day, day, new());
        foreach (var result in new[] { stored, imported })
        {
            result.Data.Tasks.Single().ClientId.Should().BeNull();
            result.Data.Issues.Single().ClientId.Should().BeNull();
            result.UnclassifiedTaskCount.Should().Be(1);
        }
    }

}
