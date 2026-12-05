// src/Memoria.App/ViewModels/ChecklistViewModel.cs
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Memoria.App.Services;
using Memoria.Core.Data;
using Memoria.Core.Models;
using Memoria.Core.Reporting;
using Memoria.Core.Services;

namespace Memoria.App.ViewModels;

public partial class ChecklistViewModel : ObservableObject
{
    public const string DailyLogGroupName = "일일업무일지";

    private readonly IChecklistRepository _checklist;
    private readonly IClientRepository _clients;
    private readonly ITaggingService _tagging;
    private readonly INoteRepository _notes;
    private readonly IGroupRepository _groups;
    private readonly IClipboardService _clipboard;

    private Note? _note;
    private DateOnly _loadedLogDate;
    private bool _loading;
    private bool _updatingClients;
    private readonly SemaphoreSlim _persistenceGate = new(1, 1);
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly System.Collections.Generic.HashSet<ChecklistItemViewModel> _observedItems = new();
    private const string InvalidWorkTimeMessage = "작업시간이 올바르지 않은 항목은 저장하지 않았습니다. HH:mm 형식과 시간 순서를 확인해 주세요. 입력 내용은 유지됩니다.";

    public ObservableCollection<ChecklistItemViewModel> Items { get; } = new();
    public ObservableCollection<Client> AvailableClients { get; } = new();

    public sealed record ClientChoice(int Id, string Name);
    public System.Collections.Generic.IReadOnlyList<ClientChoice> ClientChoices { get; private set; }
        = new[] { new ClientChoice(0, "미분류") };

    private void ApplyClients(System.Collections.Generic.IReadOnlyList<Client> clients)
    {
        var selected = Items.Select(item => (Item: item, item.ClientId)).ToList();
        _updatingClients = true;
        try
        {
            AvailableClients.Clear();
            foreach (var client in clients) AvailableClients.Add(client);
            ClientChoices = new[] { new ClientChoice(0, "미분류") }
                .Concat(clients.Select(client => new ClientChoice(client.Id, client.Name))).ToList();
            OnPropertyChanged(nameof(ClientChoices));
            foreach (var (item, clientId) in selected) item.ClientId = clientId;
        }
        finally { _updatingClients = false; }
    }

    public async Task RefreshClientsAsync()
    {
        try
        {
            var clients = await Task.Run(() => _clients.GetAll(enabledOnly: true));
            ApplyClients(clients);
        }
        catch (Exception ex)
        {
            OperationError = "고객사 목록을 불러오지 못했습니다.";
            AppLog.Error("Checklist.RefreshClients", ex);
        }
    }

    // 같은 Items를 종류별로 분리한다. 후임 작업은 본인 업무/이슈와 섞지 않는다.
    public ICollectionView TasksView { get; }
    public ICollectionView IssuesView { get; }
    public ICollectionView HandoffsView { get; }
    public ICollectionView UniversityView { get; }

    [ObservableProperty]
    private DateOnly _logDate;

    // Read(양식 출력) 탭: Write=false / Read=true. Read 진입 시 최신 상태로 출력 렌더.
    [ObservableProperty]
    private bool _isReadMode;

    [ObservableProperty]
    private string _taskOutput = "";

    [ObservableProperty]
    private string _issueOutput = "";

    [ObservableProperty]
    private string _handoffOutput = "";

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _loadingMessage = "저장하는 중…";

    [ObservableProperty]
    private string _operationError = "";

    /// 날짜 변경 요청(MainViewModel이 해당 날짜 체크리스트로 이동). VM은 _note를 직접 바꾸지 않는다.
    public event Action<DateOnly>? NavigateToDateRequested;
    /// draft(빈) 상태에서 첫 항목 추가로 실 노트가 생성됐을 때 그 id.
    public event Action<int>? NoteMaterialized;

    public ChecklistViewModel(
        IChecklistRepository checklist,
        IClientRepository clients,
        ITaggingService tagging,
        INoteRepository notes,
        IGroupRepository groups,
        IClipboardService clipboard)
    {
        _checklist = checklist;
        _clients = clients;
        _tagging = tagging;
        _notes = notes;
        _groups = groups;
        _clipboard = clipboard;

        TasksView = new ListCollectionView(Items)
            { Filter = o => o is ChecklistItemViewModel { IsTask: true, IsUniversity: false } };
        IssuesView = new ListCollectionView(Items)
            { Filter = o => o is ChecklistItemViewModel { IsIssue: true, IsUniversity: false } };
        HandoffsView = new ListCollectionView(Items)
            { Filter = o => o is ChecklistItemViewModel { IsHandoff: true, IsUniversity: false } };
        UniversityView = new ListCollectionView(Items)
            { Filter = o => o is ChecklistItemViewModel { IsUniversity: true } };
        Items.CollectionChanged += (_, _) =>
        {
            foreach (var item in _observedItems.Where(i => !Items.Contains(i)).ToList())
            {
                item.PropertyChanged -= OnItemMetadataChanged;
                _observedItems.Remove(item);
            }
            foreach (var item in Items.Where(i => !_observedItems.Contains(i)))
            {
                item.PropertyChanged += OnItemMetadataChanged;
                _observedItems.Add(item);
            }
        };
    }

    private void OnItemMetadataChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ChecklistItemViewModel.IsUniversity)) return;
        TasksView.Refresh();
        IssuesView.Refresh();
        HandoffsView.Refresh();
        UniversityView.Refresh();
    }

    public void Load(Note note)
        => ApplyLoad(note, ReadLoadSnapshot(note.Id));

    /// 저장소 조회만 백그라운드에서 실행하고 WPF 컬렉션 반영은 호출한 UI 컨텍스트에서 수행한다.
    /// ObservableCollection/ListCollectionView를 Task.Run 내부에서 변경하면 뷰가 비거나
    /// 스레드 소유권 예외가 발생하므로 두 단계를 명시적으로 분리한다.
    public async Task LoadAsync(Note note)
    {
        var snapshot = await Task.Run(() => ReadLoadSnapshot(note.Id));
        ApplyLoad(note, snapshot);
    }

    private ChecklistLoadSnapshot ReadLoadSnapshot(int noteId)
        => new(
            _clients.GetAll(enabledOnly: true),
            _checklist.GetByNote(noteId));

    private void ApplyLoad(Note note, ChecklistLoadSnapshot snapshot)
    {
        _loading = true;
        try
        {
            _note = note;
            LogDate = note.LogDate ?? DateOnly.FromDateTime(DateTime.Today);  // _loading 가드로 OnLogDateChanged 재영속화 방지
            _loadedLogDate = LogDate;

            ApplyClients(snapshot.Clients);

            Items.Clear();
            foreach (var item in snapshot.Items)
                Items.Add(new ChecklistItemViewModel(item));
        }
        finally
        {
            _loading = false;
        }
    }

    private sealed record ChecklistLoadSnapshot(
        IReadOnlyList<Client> Clients,
        IReadOnlyList<ChecklistItem> Items);

    /// 아직 노트가 없는 날짜의 빈 에디터. 첫 AddItem에서 실 노트를 생성(§lazy-create).
    public void LoadDraft(DateOnly date)
        => ApplyDraft(date, _clients.GetAll(enabledOnly: true));

    public async Task LoadDraftAsync(DateOnly date)
    {
        var clients = await Task.Run(() => _clients.GetAll(enabledOnly: true));
        ApplyDraft(date, clients);
    }

    private void ApplyDraft(DateOnly date, IReadOnlyList<Client> clients)
    {
        _loading = true;
        try
        {
            _note = null;
            LogDate = date;                       // _loading 가드로 이벤트 억제
            _loadedLogDate = date;
            ApplyClients(clients);
            Items.Clear();
        }
        finally { _loading = false; }
    }

    public void AddTask() => AddItem(ItemKind.Task);

    public void RestoreLogDateAfterBlockedNavigation()
    {
        _loading = true;
        try { LogDate = _note?.LogDate ?? _loadedLogDate; }
        finally { _loading = false; }
        OperationError = InvalidWorkTimeMessage;
    }

    public void AddIssue() => AddItem(ItemKind.Issue);

    public void AddHandoff() => AddItem(ItemKind.Handoff);

    public void AddUniversityTask() => AddItem(ItemKind.Task, isUniversity: true);

    [RelayCommand]
    private Task AddTaskAsync() => AddItemAsync(ItemKind.Task);

    [RelayCommand]
    private Task AddIssueAsync() => AddItemAsync(ItemKind.Issue);

    [RelayCommand]
    private Task AddHandoffAsync() => AddItemAsync(ItemKind.Handoff);

    [RelayCommand]
    private Task AddUniversityTaskAsync() => AddItemAsync(ItemKind.Task, isUniversity: true);

    // ---- Read(양식 출력) 탭 ----

    [RelayCommand]
    private void SetWriteMode() => IsReadMode = false;

    [RelayCommand]
    private async Task SetReadModeAsync()
    {
        var rendered = await RunBusyAsync("Checklist.BuildOutputs", "출력 내용을 만드는 중…", async () =>
        {
            await FlushSavesAsync();
            var clients = CanOffloadPersistence()
                ? await Task.Run(() => _clients.GetAll())
                : _clients.GetAll();
            var clientNames = clients.ToDictionary(c => c.Id, c => c.Name);
            var tasks = Items.Where(i => i.IsTask && !i.IsUniversity).Select(i => (i.Text, i.ClientId)).ToList();
            var issues = Items.Where(i => i.IsIssue && !i.IsUniversity).Select(i => i.Text).ToList();
            var handoffs = Items.Where(i => i.IsHandoff && !i.IsUniversity).Select(i => (i.Text, i.ClientId)).ToList();
            TaskOutput = DailyLogRenderer.RenderTasks(tasks, clientNames);
            IssueOutput = DailyLogRenderer.RenderIssues(issues);
            HandoffOutput = DailyLogRenderer.RenderTasks(handoffs, clientNames);
        });
        if (rendered) IsReadMode = true;
    }

    [RelayCommand]
    private void CopyTaskOutput() => _clipboard.SetText(TaskOutput ?? "");

    [RelayCommand]
    private void CopyIssueOutput() => _clipboard.SetText(IssueOutput ?? "");

    [RelayCommand]
    private void CopyHandoffOutput() => _clipboard.SetText(HandoffOutput ?? "");

    private ChecklistItemViewModel AddItem(ItemKind kind, bool isUniversity = false)
    {
        if (_note is null)   // draft → 실 노트 생성 후 진행
        {
            _note = CreateChecklistNote(_notes, _groups, LogDate);
            NoteMaterialized?.Invoke(_note.Id);
        }
        var now = DateTimeOffset.UtcNow;
        var model = new ChecklistItem
        {
            NoteId = _note!.Id,
            Kind = kind,
            IsUniversity = isUniversity,
            Text = "",
            Done = false,
            DoneAt = null,
            ClientId = null,
            IsManual = false,
            SortOrder = NextSortOrder(),
            CreatedAt = now,
            UpdatedAt = now,
        };
        model.Id = _checklist.AddItem(model);

        var vm = new ChecklistItemViewModel(model);
        Items.Add(vm);
        TouchNote();
        return vm;
    }

    private async Task AddItemAsync(ItemKind kind, bool isUniversity = false)
    {
        AppLog.Action("UI.ChecklistAdd", $"kind={kind} note_id={_note?.Id.ToString() ?? "draft"} item_count={Items.Count}");
        var currentNote = _note;
        var logDate = LogDate;
        var sortOrder = NextSortOrder();
        ChecklistAddResult? result = null;

        var added = await RunBusyAsync("Checklist.AddItem", "항목을 추가하는 중…", async () =>
        {
            result = await RunPersistenceAsync(() =>
            {
                var note = currentNote ?? CreateChecklistNote(_notes, _groups, logDate);
                var now = DateTimeOffset.UtcNow;
                var model = new ChecklistItem
                {
                    NoteId = note.Id,
                    Kind = kind,
                    IsUniversity = isUniversity,
                    Text = "",
                    Done = false,
                    DoneAt = null,
                    ClientId = null,
                    IsManual = false,
                    SortOrder = sortOrder,
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                model.Id = _checklist.AddItem(model);
                _notes.Touch(note.Id, now);
                note.UpdatedAt = now;
                return new ChecklistAddResult(note, model);
            });
        });

        if (!added || result is null) return;
        var materialized = _note is null;
        _note = result.Note;
        Items.Add(new ChecklistItemViewModel(result.Item));
        if (materialized) NoteMaterialized?.Invoke(result.Note.Id);
    }

    public void ToggleDone(ChecklistItemViewModel item)
    {
        if (!item.ShowCheckbox) return;

        item.Done = !item.Done;
        item.DoneAt = item.Done ? DateTimeOffset.UtcNow : null;
        item.UpdatedAt = DateTimeOffset.UtcNow;
        _checklist.UpdateItemMetadata(item.ToModel());
        TouchNote();
    }

    public void RemoveItem(ChecklistItemViewModel item)
    {
        _checklist.DeleteItem(item.Id);
        Items.Remove(item);
        TouchNote();
    }

    [RelayCommand]
    private async Task ToggleDoneAsync(ChecklistItemViewModel? item)
    {
        if (item is null || !item.ShowCheckbox) return;
        AppLog.Action("UI.ChecklistToggle", $"item_id={item.Id} note_id={_note?.Id.ToString() ?? "draft"}");

        var previousDone = item.Done;
        var previousDoneAt = item.DoneAt;
        var note = _note;
        var now = DateTimeOffset.UtcNow;
        item.Done = !item.Done;
        item.DoneAt = item.Done ? now : null;
        item.UpdatedAt = now;
        var model = item.ToModel();

        var saved = await RunBusyAsync("Checklist.ToggleDone", "완료 상태를 저장하는 중…", async () =>
        {
            await RunPersistenceAsync(() =>
            {
                _checklist.UpdateItemMetadata(model);
                if (note is not null) _notes.Touch(note.Id, now);
            });
        });

        if (saved)
        {
            if (note is not null) note.UpdatedAt = now;
        }
        else
        {
            item.Done = previousDone;
            item.DoneAt = previousDoneAt;
        }
    }

    [RelayCommand]
    private async Task RemoveItemAsync(ChecklistItemViewModel? item)
    {
        if (item is null) return;
        AppLog.Action("UI.ChecklistRemove", $"item_id={item.Id} note_id={_note?.Id.ToString() ?? "draft"}");
        var note = _note;
        var now = DateTimeOffset.UtcNow;

        var removed = await RunBusyAsync("Checklist.RemoveItem", "항목을 삭제하는 중…", async () =>
        {
            await RunPersistenceAsync(() =>
            {
                _checklist.DeleteItem(item.Id);
                if (note is not null) _notes.Touch(note.Id, now);
            });
        });

        if (!removed) return;
        Items.Remove(item);
        if (note is not null) note.UpdatedAt = now;
    }

    /// 디바운스 저장 시점에 호출. dirty(텍스트 변경) 항목만 자동태깅 적용 후 영속화한다.
    /// ApplyAutoTag는 할 일/후임 작업 중 !IsManual일 때 ClientId를 재계산한다(이슈/수동 항목 보존).
    public void FlushSaves()
    {
        var invalidTime = Items.Any(i => i.IsDirty && !i.HasValidWorkTime);
        OperationError = invalidTime ? InvalidWorkTimeMessage : "";
        var dirty = Items.Where(i => i.IsDirty && i.HasValidWorkTime).ToList();
        if (dirty.Count == 0) return;

        var updates = new List<ChecklistItem>(dirty.Count);
        foreach (var item in dirty)
        {
            var tagged = _tagging.ApplyAutoTag(item.ToModel());
            item.ClientId = tagged.ClientId;
            item.UpdatedAt = DateTimeOffset.UtcNow;
            updates.Add(item.ToModel());
        }
        _checklist.UpdateItems(updates);
        foreach (var item in dirty) item.IsDirty = false;
        TouchNote();
    }

    /// UI 컬렉션에서는 저장할 스냅샷만 캡처하고, 분류/SQLite 작업은 백그라운드에서
    /// 직렬 실행한다. 저장 중 추가 입력이 생기면 최신 dirty 상태를 유지해 다음
    /// 디바운스에서 다시 저장한다.
    public async Task FlushSavesAsync()
    {
        using (AppLog.Measure("Checklist.Flush.Wait", 100))
            if (!await _flushGate.WaitAsync(TimeSpan.FromSeconds(3)))
            {
                OperationError = "이전 저장 작업이 지연되고 있습니다. 입력 내용은 복구용 임시 저장에 유지됩니다.";
                AppLog.Warn("Checklist.Flush gate timeout after 3000ms");
                return;
            }
        try
        {
            var invalidTime = Items.Any(i => i.IsDirty && !i.HasValidWorkTime);
            OperationError = invalidTime ? InvalidWorkTimeMessage : "";
            var pending = Items
                .Where(i => i.IsDirty && i.HasValidWorkTime)
                .Select(i => new PendingChecklistSave(i, i.ToModel()))
                .ToList();
            if (pending.Count == 0) return;

            var note = _note;
            var now = DateTimeOffset.UtcNow;
            try
            {
                await RunPersistenceAsync(() =>
                {
                    foreach (var entry in pending)
                    {
                        var tagged = _tagging.ApplyAutoTag(entry.Model);
                        tagged.UpdatedAt = now;
                    }
                    _checklist.UpdateItems(pending.Select(p => p.Model).ToList());
                    if (note is not null) _notes.Touch(note.Id, now);
                });

                foreach (var entry in pending)
                {
                    var live = entry.ViewModel.ToModel();
                    if (!string.Equals(live.Text, entry.Model.Text, StringComparison.Ordinal)
                        || !string.Equals(live.WorkStartTime, entry.Model.WorkStartTime, StringComparison.Ordinal)
                        || !string.Equals(live.WorkEndTime, entry.Model.WorkEndTime, StringComparison.Ordinal)
                        || live.IsUniversity != entry.Model.IsUniversity) continue;
                    entry.ViewModel.ClientId = entry.Model.ClientId;
                    entry.ViewModel.UpdatedAt = entry.Model.UpdatedAt;
                    entry.ViewModel.IsDirty = false;
                }
                if (note is not null) note.UpdatedAt = now;
                OperationError = Items.Any(i => i.IsDirty && !i.HasValidWorkTime) ? InvalidWorkTimeMessage : "";
            }
            catch (Exception ex)
            {
                OperationError = "저장하지 못했습니다. 입력 내용은 유지되며 다시 저장을 시도합니다.";
                AppLog.Error("Checklist.FlushSaves", ex);
            }
        }
        finally
        {
            _flushGate.Release();
        }
    }

    /// 드롭다운으로 사용자가 고객사를 교정했을 때 호출(item.ClientId는 바인딩으로 이미 갱신됨).
    /// 수동 교정으로 표시하여 이후 자동 재분류로부터 보호한다.
    public void CommitClient(ChecklistItemViewModel item)
    {
        if (_loading || _updatingClients) return;
        item.IsManual = true;
        item.UpdatedAt = DateTimeOffset.UtcNow;
        _checklist.UpdateItemMetadata(item.ToModel());
        TouchNote();
    }

    [RelayCommand]
    private async Task CommitClientAsync(ChecklistItemViewModel? item)
    {
        if (item is null || _loading || _updatingClients) return;
        AppLog.Action("UI.ChecklistClient", $"item_id={item.Id} client_id={item.ClientId?.ToString() ?? "null"}");
        var note = _note;
        var now = DateTimeOffset.UtcNow;
        item.IsManual = true;
        item.UpdatedAt = now;
        var model = item.ToModel();

        var saved = await RunBusyAsync("Checklist.CommitClient", "고객사 설정을 저장하는 중…", async () =>
        {
            await RunPersistenceAsync(() =>
            {
                _checklist.UpdateItemMetadata(model);
                if (note is not null) _notes.Touch(note.Id, now);
            });
        });
        if (saved && note is not null) note.UpdatedAt = now;
    }

    partial void OnLogDateChanged(DateOnly value)
    {
        if (_loading) return;                    // Load/LoadDraft 초기값 설정은 무시(기존 가드)
        NavigateToDateRequested?.Invoke(value);  // 재-date 쓰기 제거 → 이동 요청만
    }

    /// 새 checklist 메모를 시스템 그룹 '일일업무일지'(M1 시드)에 배치하여 생성한다.
    /// 시스템 그룹이 없으면 GroupId=null(미분류)로 둔다.
    public static Note CreateChecklistNote(INoteRepository notes, IGroupRepository groups, DateOnly logDate)
    {
        var group = groups.GetAll()
            .FirstOrDefault(g => g.IsSystem && g.Name == DailyLogGroupName);

        var now = DateTimeOffset.UtcNow;
        var note = new Note
        {
            GroupId = group?.Id,
            Type = NoteType.Checklist,
            Title = null,
            Body = null,
            LogDate = logDate,
            Pinned = false,
            SortOrder = 0,
            DeletedAt = null,
            CreatedAt = now,
            UpdatedAt = now,
        };
        note.Id = notes.Create(note);
        return note;
    }

    /// 항목 순서 변경(드래그 등). sort_order 재부여는 메타 조작이므로 Note.UpdatedAt를 갱신하지 않는다.
    public void MoveItem(ChecklistItemViewModel item, int newIndex)
    {
        var oldIndex = Items.IndexOf(item);
        if (oldIndex < 0 || newIndex < 0 || newIndex >= Items.Count) return;

        Items.Move(oldIndex, newIndex);
        Renumber();
    }

    private void Renumber()
    {
        var updates = new List<ChecklistItem>();
        for (int i = 0; i < Items.Count; i++)
        {
            if (Items[i].SortOrder != i)
            {
                Items[i].SortOrder = i;
                updates.Add(Items[i].ToModel());   // UpdatedAt 보존(메타)
            }
        }
        _checklist.SetSortOrders(updates);
    }

    private int NextSortOrder() => Items.Count == 0 ? 0 : Items.Max(i => i.SortOrder) + 1;

    /// 콘텐츠 변경 시 부모 Note의 UpdatedAt 갱신(메타 조작 제외).
    private void TouchNote()
    {
        if (_note is null) return;
        _note.UpdatedAt = DateTimeOffset.UtcNow;
        _notes.Touch(_note.Id, _note.UpdatedAt);
    }

    private async Task<bool> RunBusyAsync(string operation, string message, Func<Task> action)
    {
        if (IsBusy) return false;
        IsBusy = true;
        LoadingMessage = message;
        OperationError = "";
        try
        {
            using var perf = AppLog.Measure(operation);
            await action();
            return true;
        }
        catch (Exception ex)
        {
            OperationError = "작업을 완료하지 못했습니다. 잠시 후 다시 시도해 주세요.";
            AppLog.Error(operation, ex);
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RunPersistenceAsync(Action action)
    {
        using (AppLog.Measure("Checklist.PersistenceGate.Wait", 100))
            if (!await _persistenceGate.WaitAsync(TimeSpan.FromSeconds(3)))
                throw new TimeoutException("체크리스트 저장 대기 시간이 3초를 초과했습니다.");
        try
        {
            using var perf = AppLog.Measure("Checklist.Persistence", 100);
            if (CanOffloadPersistence()) await Task.Run(action);
            else action();
        }
        finally { _persistenceGate.Release(); }
    }

    private async Task<T> RunPersistenceAsync<T>(Func<T> action)
    {
        using (AppLog.Measure("Checklist.PersistenceGate.Wait", 100))
            if (!await _persistenceGate.WaitAsync(TimeSpan.FromSeconds(3)))
                throw new TimeoutException("체크리스트 저장 대기 시간이 3초를 초과했습니다.");
        try
        {
            using var perf = AppLog.Measure("Checklist.Persistence", 100);
            return CanOffloadPersistence() ? await Task.Run(action) : action();
        }
        finally { _persistenceGate.Release(); }
    }

    // 실제 앱의 UI Dispatcher에서 호출될 때만 I/O를 작업 스레드로 보낸다.
    // WPF Dispatcher가 없는 단위 테스트에서는 같은 스레드에서 실행해
    // ListCollectionView의 스레드 소유권을 보존한다.
    private static bool CanOffloadPersistence()
        => Application.Current?.Dispatcher is { } dispatcher && dispatcher.CheckAccess();

    private sealed record ChecklistAddResult(Note Note, ChecklistItem Item);
    private sealed record PendingChecklistSave(ChecklistItemViewModel ViewModel, ChecklistItem Model);
}
