using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using FluentAssertions;
using Memoria.App.ViewModels;
using Memoria.Core.Models;
using Xunit;

namespace Memoria.Tests.App;

public class MainViewModelInvalidTimeNavigationTests
{
    private static (MainViewModel Main, ChecklistViewModel Editor, ChecklistItemViewModel Item, DateOnly Day) Setup()
    {
        var (main, notes, groups, _) = MainViewModelEditorHostTests.Build(
            workEntriesFactory: () => throw new InvalidOperationException("Blocked navigation must not create a work editor."));
        groups.Items.Add(new Group { Id = 1, Name = ChecklistViewModel.DailyLogGroupName, IsSystem = true });
        groups.Items.Add(new Group { Id = 2, Name = "다른 그룹" });
        main.LoadGroups();
        var day = new DateOnly(2026, 11, 20);
        var id = notes.Create(new Note { Type = NoteType.Checklist, GroupId = 1, LogDate = day });
        notes.Create(new Note { Type = NoteType.Plain, GroupId = 1, Body = "다른 메모" });
        main.NavigateToNote(id, 1);
        var editor = (ChecklistViewModel)main.CurrentEditor!;
        editor.AddTask();
        var item = editor.Items.Single();
        item.Text = "아직 저장하지 않은 본문";
        item.WorkStartTime = "10:";
        item.WorkEndTime = "";
        return (main, editor, item, day);
    }

    private static void AssertPreserved(MainViewModel main, ChecklistViewModel editor, ChecklistItemViewModel item, DateOnly day)
    {
        main.CurrentEditor.Should().BeSameAs(editor);
        editor.Items.Should().ContainSingle().Which.Should().BeSameAs(item);
        item.Text.Should().Be("아직 저장하지 않은 본문");
        item.WorkStartTime.Should().Be("10:");
        item.WorkEndTime.Should().BeEmpty();
        item.IsDirty.Should().BeTrue();
        editor.LogDate.Should().Be(day);
        editor.OperationError.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void SelectingAnotherNoteOrClearingSelection_PreservesInvalidDraftAndOriginalSelection()
    {
        var (main, editor, item, day) = Setup();
        var original = main.SelectedNote;
        main.SelectedNote = main.Notes.Single(n => n.Id != original!.Id);
        main.SelectedNote.Should().BeSameAs(original);
        AssertPreserved(main, editor, item, day);
        main.SelectedNote = null;
        main.SelectedNote.Should().BeSameAs(original);
        AssertPreserved(main, editor, item, day);
    }

    [Fact]
    public void DatePickerNavigation_PreservesInvalidDraftAndRestoresDisplayedDate()
    {
        var (main, editor, item, day) = Setup();
        var original = main.SelectedNote;
        editor.LogDate = day.AddDays(1);
        main.SelectedNote.Should().BeSameAs(original);
        AssertPreserved(main, editor, item, day);
        main.OpenChecklistForDate(day.AddDays(2));
        AssertPreserved(main, editor, item, day);
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("checklist")]
    [InlineData("work")]
    [InlineData("weekly")]
    [InlineData("group")]
    public void SectionAndNewEditorNavigation_PreserveInvalidDraftAndSidebar(string destination)
    {
        var (main, editor, item, day) = Setup();
        var originalNode = main.SelectedNode;
        var originalNote = main.SelectedNote;
        if (destination == "plain") main.NewPlainNoteCommand.Execute(null);
        else if (destination == "checklist") main.NewChecklistCommand.Execute(null);
        else if (destination == "work") main.OpenWorkEntriesCommand.Execute(null);
        else if (destination == "weekly") main.OpenWeeklyReportCommand.Execute(null);
        else main.SelectedNode = main.SidebarNodes.First(n => n.GroupId == 2);
        main.SelectedNode.Should().BeSameAs(originalNode);
        main.SelectedNote.Should().BeSameAs(originalNote);
        AssertPreserved(main, editor, item, day);
    }

    [Fact]
    public async Task AsyncSelectionPath_PreservesInvalidDraft()
    {
        var (main, editor, item, day) = Setup();
        var original = main.SelectedNote;
        var target = main.Notes.Single(n => n.Id != original!.Id);
        var method = typeof(MainViewModel).GetMethod("OpenSelectedNoteAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(main, [target])!;
        main.SelectedNote.Should().BeSameAs(original);
        AssertPreserved(main, editor, item, day);
    }

    [Fact]
    public void CorrectingTimes_AllowsNormalSelectionNavigation()
    {
        var (main, editor, item, _) = Setup();
        item.WorkStartTime = "10:30";
        item.WorkEndTime = "11:00";
        main.SelectedNote = main.Notes.Single(n => n.Id != main.SelectedNote!.Id);
        main.CurrentEditor.Should().BeSameAs(main);
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("checklist")]
    [InlineData("weekly")]
    public async Task AsyncNewEditorCommands_PreserveInvalidDraftAndSelection(string destination)
    {
        var (main, editor, item, day) = Setup();
        var original = main.SelectedNote;
        if (destination == "plain") await main.NewPlainNoteWithLoadingCommand.ExecuteAsync(null);
        else if (destination == "checklist") await main.NewChecklistWithLoadingCommand.ExecuteAsync(null);
        else await main.LoadWeeklyReportCommand.ExecuteAsync(null);
        main.SelectedNote.Should().BeSameAs(original);
        AssertPreserved(main, editor, item, day);
    }

}
