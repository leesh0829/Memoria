using FluentAssertions;
using Memoria.App.ViewModels;
using Memoria.Core;
using Memoria.Core.Classification;
using Memoria.Core.Data;
using Memoria.Core.Models;
using Memoria.Core.Reporting;
using Memoria.Core.Services;
using Memoria.Tests.Data;
using Memoria.Tests.Fakes;

namespace Memoria.Tests.ViewModels;

public class WeeklyReportFridayRangeTests
{
    [Theory]
    [InlineData(ReportFormatKind.A, 11)] // 금요일
    [InlineData(ReportFormatKind.C, 11)]
    [InlineData(ReportFormatKind.A, 13)] // 일요일도 같은 주
    [InlineData(ReportFormatKind.C, 13)]
    public void Generate_IncludesBothFridaysAndExcludesOutsideDays(ReportFormatKind format, int selectedDay)
    {
        using var db = new TestDb();
        var notes = new NoteRepository(db.Factory);
        var items = new ChecklistRepository(db.Factory);
        var clients = new ClientRepository(db.Factory);
        foreach (var day in new[] { 3, 4, 10, 11, 12 })
        {
            var id = notes.Create(new Note { Type = NoteType.Checklist, LogDate = new DateOnly(2026, 12, day) });
            items.AddItem(new ChecklistItem { NoteId = id, Kind = ItemKind.Task, Text = $"경계 업무 {day}번" });
            items.AddItem(new ChecklistItem { NoteId = id, Kind = ItemKind.Issue, Text = $"경계 이슈 {day}번" });
        }
        var week = new WeekCalculator();
        var svc = new WeeklyReportService(week, notes, items, new ClientClassifier(), clients, new WeeklyReportRenderer());
        var vm = new WeeklyReportViewModel(svc, week, notes, clients,
            new FakeGroupRepository(), new FakeSettingsRepository(), new FakeClipboardService(),
            new FakeConfirmationDialogService(),
            new WeeklyReportFixedTimeProvider(new DateTimeOffset(2026, 12, selectedDay, 9, 0, 0, TimeSpan.Zero)),
            new FakeSpreadsheetReader());

        vm.SelectedFormat = format;
        vm.GenerateCommand.Execute(null);

        vm.WeekRangeLabel.Should().Be("12/04 ~ 12/11");
        foreach (var day in new[] { 4, 10, 11 })
        {
            vm.ReportText.Should().Contain($"경계 업무 {day}번");
            vm.ReportText.Should().Contain($"경계 이슈 {day}번");
        }
        foreach (var day in new[] { 3, 12 })
        {
            vm.ReportText.Should().NotContain($"경계 업무 {day}번");
            vm.ReportText.Should().NotContain($"경계 이슈 {day}번");
        }
        notes.FindWeeklyReport(new DateOnly(2026, 12, 7), format)
            .Should().NotBeNull();
    }

    [Theory]
    [InlineData(ReportFormatKind.A)]
    [InlineData(ReportFormatKind.C)]
    public async Task GenerateFromSheet_IncludesBothFridaysAndExcludesOutsideDays(ReportFormatKind format)
    {
        using var db = new TestDb();
        var reader = new FakeSpreadsheetReader
        {
            Grid =
            [
                ["일자", "작업내역", "특이사항"],
                ["2026.12.03", "1. 제외 이전 업무", "1. 제외 이전 이슈"],
                ["2026.12.04", "1. 이전 금요일 업무", "1. 이전 금요일 이슈"],
                ["2026.12.11", "1. 이번 금요일 업무", "1. 이번 금요일 이슈"],
                ["2026.12.12", "1. 제외 다음 업무", "1. 제외 다음 이슈"],
            ],
        };
        var notes = new NoteRepository(db.Factory);
        var clients = new ClientRepository(db.Factory);
        var week = new WeekCalculator();
        var svc = new WeeklyReportService(week, notes, new ChecklistRepository(db.Factory),
            new ClientClassifier(), clients, new WeeklyReportRenderer());
        var settings = new FakeSettingsRepository();
        settings.Set(SettingsKeys.GoogleSheetId, "SHEET123");
        var vm = new WeeklyReportViewModel(svc, week, notes, clients,
            new FakeGroupRepository(), settings, new FakeClipboardService(), new FakeConfirmationDialogService(),
            new WeeklyReportFixedTimeProvider(new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero)), reader);

        vm.SelectedFormat = format;
        await vm.GenerateFromSheetCommand.ExecuteAsync(null);

        vm.WeekRangeLabel.Should().Be("12/04 ~ 12/11");
        vm.ReportText.Should().Contain("이전 금요일 업무").And.Contain("이번 금요일 업무")
            .And.Contain("이전 금요일 이슈").And.Contain("이번 금요일 이슈")
            .And.NotContain("제외");
    }
}
