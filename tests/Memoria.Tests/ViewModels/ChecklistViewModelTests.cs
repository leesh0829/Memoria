// tests/Memoria.Tests/ViewModels/ChecklistViewModelTests.cs
using System;
using System.Linq;
using FluentAssertions;
using Memoria.App.ViewModels;
using Memoria.Core.Models;
using Memoria.Tests.Fakes;
using Xunit;

namespace Memoria.Tests.ViewModels;

public class ChecklistViewModelTests
{
    [Fact]
    public async Task University_items_are_separate_and_excluded_from_company_Read()
    {
        var sut = CreateSut();
        sut.Load(SeedNote());
        await sut.AddUniversityTaskCommand.ExecuteAsync(null);
        var university = sut.Items.Single();
        university.Text = "대학교 활동일지";
        university.WorkStartTime = "12:00";
        university.WorkEndTime = "12:30";
        sut.AddTask();
        var company = sut.Items.Single(i => !i.IsUniversity);
        company.Text = "설비 점검 [13:00 ~ 14:00]";
        sut.UniversityView.Cast<ChecklistItemViewModel>().Should().ContainSingle().Which.Should().Be(university);
        sut.TasksView.Cast<ChecklistItemViewModel>().Should().ContainSingle().Which.Should().Be(company);
        await sut.SetReadModeCommand.ExecuteAsync(null);
        sut.TaskOutput.Should().Be("1. 설비 점검");
        sut.IssueOutput.Should().NotContain("대학교");
        var saved = _checklist.Items.Single(i => i.Id == university.Id);
        saved.IsUniversity.Should().BeTrue();
        saved.WorkStartTime.Should().Be("12:00");
        saved.WorkEndTime.Should().Be("12:30");
    }

    [Fact]
    public async Task Invalid_time_keeps_dirty_draft_without_overwriting_stored_values()
    {
        var sut = CreateSut();
        sut.Load(SeedNote());
        sut.AddTask();
        var item = sut.Items.Single();
        item.Text = "설비 점검";
        item.WorkStartTime = "13:00";
        item.WorkEndTime = "12:00";
        await sut.FlushSavesAsync();
        item.IsDirty.Should().BeTrue();
        item.WorkEndTime.Should().Be("12:00");
        _checklist.Items.Single(i => i.Id == item.Id).WorkStartTime.Should().BeNullOrEmpty();
        sut.OperationError.Should().NotBeEmpty();
        item.WorkEndTime = "14:00";
        await sut.FlushSavesAsync();
        item.IsDirty.Should().BeFalse();
        _checklist.Items.Single(i => i.Id == item.Id).WorkEndTime.Should().Be("14:00");
    }

    [Fact]
    public void Changing_university_flag_moves_item_between_views()
    {
        var sut = CreateSut();
        sut.Load(SeedNote());
        sut.AddTask();
        var item = sut.Items.Single();
        item.IsUniversity = true;
        sut.TasksView.Cast<ChecklistItemViewModel>().Should().BeEmpty();
        sut.UniversityView.Cast<ChecklistItemViewModel>().Should().ContainSingle();
        item.IsUniversity = false;
        sut.TasksView.Cast<ChecklistItemViewModel>().Should().ContainSingle();
        sut.UniversityView.Cast<ChecklistItemViewModel>().Should().BeEmpty();
    }

    [Fact]
    public async Task Time_edit_during_save_stays_dirty_until_the_new_snapshot_is_saved()
    {
        var sut = CreateSut();
        sut.Load(SeedNote());
        sut.AddTask();
        var item = sut.Items.Single();
        item.Text = "점검";
        item.WorkStartTime = "09:00";
        item.WorkEndTime = "10:00";
        _checklist.AfterUpdateItems = () =>
        {
            item.WorkStartTime = "09:30";
            item.WorkEndTime = "10:30";
            _checklist.AfterUpdateItems = null;
        };
        await sut.FlushSavesAsync();
        item.IsDirty.Should().BeTrue();
        item.WorkStartTime.Should().Be("09:30");
        _checklist.Items.Single(i => i.Id == item.Id).WorkStartTime.Should().Be("09:00");
        await sut.FlushSavesAsync();
        item.IsDirty.Should().BeFalse();
        _checklist.Items.Single(i => i.Id == item.Id).WorkEndTime.Should().Be("10:30");
    }

    [Fact]
    public async Task Completion_and_client_metadata_do_not_persist_invalid_time_draft()
    {
        var note = SeedNote();
        _checklist.AddItem(new ChecklistItem
        {
            NoteId = note.Id, Kind = ItemKind.Task, Text = "설비 점검",
            WorkStartTime = "09:00", WorkEndTime = "10:00",
        });
        var sut = CreateSut();
        sut.Load(note);
        var item = sut.Items.Single();
        item.WorkStartTime = "11:00";
        await sut.ToggleDoneCommand.ExecuteAsync(item);
        item.ClientId = 5;
        await sut.CommitClientCommand.ExecuteAsync(item);
        var stored = _checklist.Items.Single(i => i.Id == item.Id);
        stored.WorkStartTime.Should().Be("09:00");
        stored.WorkEndTime.Should().Be("10:00");
        stored.Done.Should().BeTrue();
        stored.ClientId.Should().Be(5);
        item.WorkStartTime.Should().Be("11:00");
        item.IsDirty.Should().BeTrue();
    }

    [Fact]
    public async Task Handoffs_HaveTheirOwnSectionCompletionAndReadOutput()
    {
        var sut = CreateSut();
        sut.Load(SeedNote());
        sut.AddTask();
        sut.AddIssue();
        await sut.AddHandoffCommand.ExecuteAsync(null);
        var handoff = sut.Items.Single(i => i.IsHandoff);
        handoff.Text = "후임 기록";
        handoff.ShowCheckbox.Should().BeTrue();
        sut.TasksView.Cast<ChecklistItemViewModel>().Should().ContainSingle(i => i.Kind == ItemKind.Task);
        sut.IssuesView.Cast<ChecklistItemViewModel>().Should().ContainSingle(i => i.Kind == ItemKind.Issue);
        sut.HandoffsView.Cast<ChecklistItemViewModel>().Should().ContainSingle().Which.Should().Be(handoff);
        await sut.ToggleDoneCommand.ExecuteAsync(handoff);
        handoff.Done.Should().BeTrue();
        handoff.IsStruck.Should().BeTrue();
        await sut.SetReadModeCommand.ExecuteAsync(null);
        sut.TaskOutput.Should().NotContain("후임 기록");
        sut.IssueOutput.Should().NotContain("후임 기록");
        sut.HandoffOutput.Should().Be("1. 후임 기록");
        sut.CopyHandoffOutputCommand.Execute(null);
        _clipboard.LastText.Should().Be(sut.HandoffOutput);
        var reloaded = CreateSut();
        reloaded.Load(_notes.Notes.Single());
        reloaded.Items.Single(i => i.IsHandoff).Text.Should().Be("후임 기록");
    }

    private readonly FakeChecklistRepository _checklist = new();
    private readonly FakeClientRepository _clients = new();
    private readonly FakeTaggingService _tagging = new();
    private readonly FakeNoteRepository _notes = new();
    private readonly FakeGroupRepository _groups = new();
    private readonly FakeClipboardService _clipboard = new();

    private ChecklistViewModel CreateSut() =>
        new(_checklist, _clients, _tagging, _notes, _groups, _clipboard);

    private Note SeedNote(int id = 1)
    {
        var note = new Note
        {
            Id = id,
            Type = NoteType.Checklist,
            LogDate = new DateOnly(2026, 6, 26),
            CreatedAt = new DateTimeOffset(2026, 6, 26, 8, 0, 0, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(2026, 6, 26, 8, 0, 0, TimeSpan.Zero),
        };
        _notes.Notes.Add(note);
        return note;
    }

    [Fact]
    public void Load_reads_items_sorted_by_sort_order()
    {
        var note = SeedNote();
        _checklist.AddItem(new ChecklistItem { NoteId = 1, Kind = ItemKind.Task, Text = "B", SortOrder = 1 });
        _checklist.AddItem(new ChecklistItem { NoteId = 1, Kind = ItemKind.Issue, Text = "A", SortOrder = 0 });

        var sut = CreateSut();
        sut.Load(note);

        sut.Items.Select(i => i.Text).Should().ContainInOrder("A", "B");
        sut.LogDate.Should().Be(new DateOnly(2026, 6, 26));
    }

    [Fact]
    public void Load_populates_only_enabled_clients_in_display_order()
    {
        var note = SeedNote();
        _clients.Clients.Add(new Client { Id = 1, Name = "SLD", SortOrder = 0, Enabled = true });
        _clients.Clients.Add(new Client { Id = 2, Name = "비활성", SortOrder = 1, Enabled = false });
        _clients.Clients.Add(new Client { Id = 3, Name = "MTP", SortOrder = 2, Enabled = true });

        var sut = CreateSut();
        sut.Load(note);

        sut.AvailableClients.Select(c => c.Name).Should().ContainInOrder("SLD", "MTP");
        sut.AvailableClients.Should().HaveCount(2);
    }

    [Fact]
    public void AddTask_creates_task_item_with_checkbox_and_persists()
    {
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);

        sut.AddTask();

        sut.Items.Should().HaveCount(1);
        sut.Items[0].Kind.Should().Be(ItemKind.Task);
        sut.Items[0].ShowCheckbox.Should().BeTrue();
        _checklist.Items.Should().ContainSingle(i => i.NoteId == 1 && i.Kind == ItemKind.Task);
    }

    [Fact]
    public async Task AddTaskCommand_persists_without_blocking_command_path()
    {
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);

        await sut.AddTaskCommand.ExecuteAsync(null);

        sut.Items.Should().ContainSingle(i => i.Kind == ItemKind.Task);
        _checklist.Items.Should().ContainSingle(i => i.NoteId == 1 && i.Kind == ItemKind.Task);
        sut.IsBusy.Should().BeFalse();
        sut.OperationError.Should().BeEmpty();
    }

    [Fact]
    public void AddIssue_creates_issue_item_without_checkbox()
    {
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);

        sut.AddIssue();

        sut.Items[0].Kind.Should().Be(ItemKind.Issue);
        sut.Items[0].ShowCheckbox.Should().BeFalse();
    }

    [Fact]
    public void Added_items_get_increasing_sort_order()
    {
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);

        sut.AddTask();
        sut.AddTask();

        sut.Items[0].SortOrder.Should().Be(0);
        sut.Items[1].SortOrder.Should().Be(1);
    }

    [Fact]
    public void RemoveItem_deletes_from_collection_and_repository()
    {
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);
        sut.AddTask();
        var item = sut.Items[0];

        sut.RemoveItem(item);

        sut.Items.Should().BeEmpty();
        _checklist.Items.Should().NotContain(i => i.Id == item.Id);
    }

    [Fact]
    public void AddItem_bumps_parent_note_updated_at()
    {
        var note = SeedNote();
        var before = note.UpdatedAt;
        var sut = CreateSut();
        sut.Load(note);

        sut.AddTask();

        _notes.Get(1)!.UpdatedAt.Should().BeAfter(before);
    }

    [Fact]
    public void ToggleDone_sets_done_strikethrough_and_done_at()
    {
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);
        sut.AddTask();
        var item = sut.Items[0];

        sut.ToggleDone(item);

        item.Done.Should().BeTrue();
        item.IsStruck.Should().BeTrue();
        item.DoneAt.Should().NotBeNull();
        _checklist.Items.Single(i => i.Id == item.Id).Done.Should().BeTrue();
    }

    [Fact]
    public void ToggleDone_twice_clears_done_and_done_at()
    {
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);
        sut.AddTask();
        var item = sut.Items[0];

        sut.ToggleDone(item);
        sut.ToggleDone(item);

        item.Done.Should().BeFalse();
        item.DoneAt.Should().BeNull();
    }

    [Fact]
    public void ToggleDone_ignores_issue_items()
    {
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);
        sut.AddIssue();
        var item = sut.Items[0];

        sut.ToggleDone(item);

        item.Done.Should().BeFalse();
        item.DoneAt.Should().BeNull();
    }

    [Fact]
    public void ToggleDone_bumps_parent_note_updated_at()
    {
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);
        sut.AddTask();
        var before = _notes.Get(1)!.UpdatedAt;
        var item = sut.Items[0];

        sut.ToggleDone(item);

        _notes.Get(1)!.UpdatedAt.Should().BeOnOrAfter(before);
    }

    [Fact]
    public void FlushSaves_applies_auto_tag_to_dirty_task()
    {
        _tagging.KeywordToClient["SLD"] = 6;
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);
        sut.AddTask();
        var item = sut.Items[0];

        item.Text = "SLD 자율형공장 정리";   // dirty
        sut.FlushSaves();

        item.ClientId.Should().Be(6);
        item.IsDirty.Should().BeFalse();
        _checklist.Items.Single(i => i.Id == item.Id).ClientId.Should().Be(6);
    }

    [Fact]
    public async Task FlushSavesAsync_persists_dirty_snapshot_and_clears_dirty()
    {
        _tagging.KeywordToClient["SLD"] = 6;
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);
        sut.AddTask();
        var item = sut.Items[0];
        item.Text = "SLD 점검";

        await sut.FlushSavesAsync();

        item.IsDirty.Should().BeFalse();
        item.ClientId.Should().Be(6);
        _checklist.Items.Single(i => i.Id == item.Id).Text.Should().Be("SLD 점검");
    }

    [Fact]
    public void FlushSaves_does_not_touch_non_dirty_items()
    {
        _tagging.KeywordToClient["SLD"] = 6;
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);
        sut.AddTask();
        var item = sut.Items[0];
        // 텍스트를 직접 만들었지만 FlushSaves 전에 dirty 해제 상황을 모사: 한번 flush
        item.Text = "SLD";
        sut.FlushSaves();
        item.IsDirty.Should().BeFalse();

        // 키워드 맵을 바꿔도, 다시 dirty 되지 않았으면 재태깅하지 않음
        _tagging.KeywordToClient.Clear();
        _tagging.KeywordToClient["MTP"] = 2;
        sut.FlushSaves();

        item.ClientId.Should().Be(6);   // 그대로 유지(재계산 안 함)
    }

    [Fact]
    public void FlushSaves_respects_manual_protection()
    {
        _tagging.KeywordToClient["SLD"] = 6;
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);
        sut.AddTask();
        var item = sut.Items[0];
        item.IsManual = true;
        item.ClientId = 99;

        item.Text = "SLD";   // dirty
        sut.FlushSaves();

        item.ClientId.Should().Be(99);  // 수동보호: 자동태깅이 덮지 않음
    }

    [Fact]
    public void FlushSaves_keeps_issue_client_null()
    {
        _tagging.KeywordToClient["SLD"] = 6;
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);
        sut.AddIssue();
        var item = sut.Items[0];

        item.Text = "SLD 관련 이슈";
        sut.FlushSaves();

        item.ClientId.Should().BeNull();
    }

    [Fact]
    public void CommitClient_marks_manual_and_persists()
    {
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);
        sut.AddTask();
        var item = sut.Items[0];

        item.ClientId = 3;          // 드롭다운 two-way 바인딩이 먼저 설정했다고 가정
        sut.CommitClient(item);

        item.IsManual.Should().BeTrue();
        item.IsUnclassified.Should().BeFalse();
        var saved = _checklist.Items.Single(i => i.Id == item.Id);
        saved.IsManual.Should().BeTrue();
        saved.ClientId.Should().Be(3);
    }

    [Fact]
    public void CommitClient_then_FlushSaves_does_not_overwrite_manual_choice()
    {
        _tagging.KeywordToClient["SLD"] = 6;
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);
        sut.AddTask();
        var item = sut.Items[0];

        item.ClientId = 3;
        sut.CommitClient(item);

        item.Text = "SLD 작업";   // dirty
        sut.FlushSaves();

        item.ClientId.Should().Be(3);   // 수동 교정 보호 유지
    }

    [Fact]
    public void CommitClient_to_null_marks_manual_unclassified()
    {
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);
        sut.AddTask();
        var item = sut.Items[0];

        item.ClientId = null;       // 사용자가 미분류로 명시 지정
        sut.CommitClient(item);

        item.IsManual.Should().BeTrue();
        item.IsUnclassified.Should().BeTrue();
    }

    [Fact]
    public void Changing_log_date_raises_navigate_event_and_does_not_write()
    {
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);
        DateOnly? raised = null;
        sut.NavigateToDateRequested += d => raised = d;

        sut.LogDate = new DateOnly(2026, 6, 27);

        raised.Should().Be(new DateOnly(2026, 6, 27));
        _notes.Updated.Should().BeEmpty();               // 재-date 쓰기 없음
        _notes.Get(1)!.LogDate.Should().Be(new DateOnly(2026, 6, 26));  // 원본 노트 날짜 불변
    }

    [Fact]
    public void Loading_note_does_not_raise_navigate_event()
    {
        var note = SeedNote();
        var sut = CreateSut();
        DateOnly? raised = null;
        sut.NavigateToDateRequested += d => raised = d;

        sut.Load(note);

        raised.Should().BeNull();
    }

    [Fact]
    public void AddTask_on_draft_materializes_note_and_raises_event()
    {
        _groups.Groups.Add(new Group { Id = 1, Name = "일일업무일지", IsSystem = true, SortOrder = 100 });
        var sut = CreateSut();
        int? materializedId = null;
        sut.NoteMaterialized += id => materializedId = id;

        sut.LoadDraft(new DateOnly(2026, 7, 8));
        sut.AddTask();

        materializedId.Should().NotBeNull();
        var created = _notes.Get(materializedId!.Value)!;
        created.Type.Should().Be(NoteType.Checklist);
        created.LogDate.Should().Be(new DateOnly(2026, 7, 8));
        created.GroupId.Should().Be(1);
        sut.Items.Should().ContainSingle();
        _checklist.Items.Should().ContainSingle(i => i.NoteId == created.Id);
    }

    [Fact]
    public void AddTask_on_loaded_note_does_not_create_new_note()
    {
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);

        sut.AddTask();

        _notes.Created.Should().BeEmpty();               // 실 노트 로드 상태 → materialize 안 함
        _checklist.Items.Should().ContainSingle(i => i.NoteId == 1);
    }

    [Fact]
    public void CreateChecklistNote_places_note_in_daily_log_system_group()
    {
        _groups.Groups.Add(new Group { Id = 1, Name = "일일업무일지", IsSystem = true, SortOrder = 100 });
        _groups.Groups.Add(new Group { Id = 2, Name = "주간보고", IsSystem = true, SortOrder = 101 });

        var note = ChecklistViewModel.CreateChecklistNote(_notes, _groups, new DateOnly(2026, 6, 26));

        note.Type.Should().Be(NoteType.Checklist);
        note.GroupId.Should().Be(1);
        note.LogDate.Should().Be(new DateOnly(2026, 6, 26));
        note.Id.Should().BeGreaterThan(0);
        _notes.Get(note.Id).Should().NotBeNull();
    }

    [Fact]
    public void CreateChecklistNote_leaves_group_null_when_system_group_missing()
    {
        var note = ChecklistViewModel.CreateChecklistNote(_notes, _groups, new DateOnly(2026, 6, 26));
        note.GroupId.Should().BeNull();
    }

    [Fact]
    public void MoveItem_reorders_collection_and_renumbers_sort_order()
    {
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);
        sut.AddTask();   // index 0
        sut.AddTask();   // index 1
        sut.AddTask();   // index 2
        var first = sut.Items[0];

        sut.MoveItem(first, 2);

        sut.Items.IndexOf(first).Should().Be(2);
        sut.Items[0].SortOrder.Should().Be(0);
        sut.Items[1].SortOrder.Should().Be(1);
        sut.Items[2].SortOrder.Should().Be(2);
        _checklist.Items.Single(i => i.Id == first.Id).SortOrder.Should().Be(2);
    }

    [Fact]
    public void MoveItem_does_not_bump_parent_note_updated_at()
    {
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);
        sut.AddTask();
        sut.AddTask();
        var beforeMove = _notes.Get(1)!.UpdatedAt;
        var first = sut.Items[0];

        sut.MoveItem(first, 1);

        _notes.Get(1)!.UpdatedAt.Should().Be(beforeMove);  // 메타 조작 → 미갱신
    }

    [Fact]
    public void MoveItem_ignores_out_of_range_index()
    {
        var note = SeedNote();
        var sut = CreateSut();
        sut.Load(note);
        sut.AddTask();
        var only = sut.Items[0];

        sut.MoveItem(only, 5);

        sut.Items.Should().HaveCount(1);
        sut.Items[0].Should().Be(only);
    }

    // ---- Read(양식 출력) 탭 ----

    [Fact]
    public void SetReadMode_renders_numbered_task_and_issue_outputs_with_client_prefix()
    {
        var note = SeedNote();
        _clients.Clients.Add(new Client { Id = 1, Name = "SLD", SortOrder = 0, Enabled = true });
        _clients.Clients.Add(new Client { Id = 2, Name = "SLD 자율형공장", SortOrder = 1, Enabled = true });
        _checklist.AddItem(new ChecklistItem { NoteId = 1, Kind = ItemKind.Task, Text = "비전회의", ClientId = 1, SortOrder = 0 });
        _checklist.AddItem(new ChecklistItem { NoteId = 1, Kind = ItemKind.Task, Text = "라인 셋업", ClientId = 2, SortOrder = 1 });
        _checklist.AddItem(new ChecklistItem { NoteId = 1, Kind = ItemKind.Issue, Text = "파주 출장", SortOrder = 2 });
        var sut = CreateSut();
        sut.Load(note);

        sut.SetReadModeCommand.Execute(null);

        sut.IsReadMode.Should().BeTrue();
        sut.TaskOutput.Should().Be("1. SLD 비전회의\n2. SLD 자율형공장 라인 셋업");
        sut.IssueOutput.Should().Be("1. 파주 출장");
    }

    [Fact]
    public void SetReadMode_flushes_pending_edits_and_autotags_before_render()
    {
        var note = SeedNote();
        _clients.Clients.Add(new Client { Id = 6, Name = "SLD", SortOrder = 0, Enabled = true });
        _tagging.KeywordToClient["점검"] = 6;
        var sut = CreateSut();
        sut.Load(note);
        sut.AddTask();
        var item = sut.Items.Single(i => i.IsTask);
        item.Text = "장비 점검";   // dirty (아직 저장/태깅 전)

        sut.SetReadModeCommand.Execute(null);

        item.IsDirty.Should().BeFalse();                 // Read 진입 시 FlushSaves 확정
        sut.TaskOutput.Should().Be("1. SLD 장비 점검");   // 자동태깅된 고객사 접두어 반영
    }

    [Fact]
    public void ReadMode_resolves_name_of_disabled_client()
    {
        var note = SeedNote();
        _clients.Clients.Add(new Client { Id = 9, Name = "옛고객사", SortOrder = 0, Enabled = false });
        _checklist.AddItem(new ChecklistItem { NoteId = 1, Kind = ItemKind.Task, Text = "잔무", ClientId = 9, SortOrder = 0 });
        var sut = CreateSut();
        sut.Load(note);

        sut.SetReadModeCommand.Execute(null);

        sut.TaskOutput.Should().Be("1. 옛고객사 잔무"); // 비활성 고객사도 이름 해석
    }

    [Fact]
    public void CopyTaskOutput_and_CopyIssueOutput_set_clipboard()
    {
        var note = SeedNote();
        _checklist.AddItem(new ChecklistItem { NoteId = 1, Kind = ItemKind.Task, Text = "할일", SortOrder = 0 });
        _checklist.AddItem(new ChecklistItem { NoteId = 1, Kind = ItemKind.Issue, Text = "이슈", SortOrder = 1 });
        var sut = CreateSut();
        sut.Load(note);
        sut.SetReadModeCommand.Execute(null);

        sut.CopyTaskOutputCommand.Execute(null);
        _clipboard.LastText.Should().Be("1. 할일");

        sut.CopyIssueOutputCommand.Execute(null);
        _clipboard.LastText.Should().Be("1. 이슈");
    }

    [Fact]
    public void SetWriteMode_returns_to_write_mode()
    {
        var sut = CreateSut();
        sut.SetReadModeCommand.Execute(null);
        sut.IsReadMode.Should().BeTrue();

        sut.SetWriteModeCommand.Execute(null);
        sut.IsReadMode.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async System.Threading.Tasks.Task IssueClient_CanBeAssignedAndCleared_AndSurvivesTextSave(bool asyncCommand)
    {
        var sut = CreateSut();
        sut.Load(SeedNote());
        sut.ClientChoices.First().Should().Be(new ChecklistViewModel.ClientChoice(0, "미분류"));
        sut.AddIssue();
        var item = sut.Items.Last();
        item.ClientSelectionId.Should().Be(0);
        item.ClientId.Should().BeNull();
        item.ClientSelectionId = 3;
        if (asyncCommand) await sut.CommitClientCommand.ExecuteAsync(item);
        else sut.CommitClient(item);
        item.Text = "SLD 관련 이슈";
        sut.FlushSaves();
        _checklist.Items.Single(i => i.Id == item.Id).ClientId.Should().Be(3);
        item.ClientSelectionId = 0;
        if (asyncCommand) await sut.CommitClientCommand.ExecuteAsync(item);
        else sut.CommitClient(item);
        item.ClientId.Should().BeNull();
        _checklist.Items.Single(i => i.Id == item.Id).ClientId.Should().BeNull();
    }


    [Fact]
    public async System.Threading.Tasks.Task RefreshClients_PreservesDraftTextAndIssueSelection()
    {
        var sut = CreateSut();
        sut.Load(SeedNote());
        sut.AddIssue();
        var issue = sut.Items.Single();
        issue.ClientId = 3;
        issue.Text = "저장 전 입력";
        _clients.Clients.Add(new Client { Id = 8, Name = "신규", Enabled = true });
        await sut.RefreshClientsAsync();
        sut.ClientChoices.Should().Contain(c => c.Id == 8 && c.Name == "신규");
        issue.ClientId.Should().Be(3);
        issue.Text.Should().Be("저장 전 입력");
        issue.IsDirty.Should().BeTrue();
    }

}
