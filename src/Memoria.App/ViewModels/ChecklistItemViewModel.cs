// src/Memoria.App/ViewModels/ChecklistItemViewModel.cs
using System;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Memoria.Core.Models;

namespace Memoria.App.ViewModels;

public partial class ChecklistItemViewModel : ObservableObject
{
    public int Id { get; set; }
    public int NoteId { get; }
    public ItemKind Kind { get; }

    public bool IsTask => Kind == ItemKind.Task;
    public bool IsIssue => Kind == ItemKind.Issue;
    public bool IsHandoff => Kind == ItemKind.Handoff;
    public bool ShowCheckbox => IsTask || IsHandoff;

    [ObservableProperty]
    private string _text;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasValidWorkTime))]
    [NotifyPropertyChangedFor(nameof(WorkTimeError))]
    private string _workStartTime;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasValidWorkTime))]
    [NotifyPropertyChangedFor(nameof(WorkTimeError))]
    private string _workEndTime;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnclassified))]
    private bool _isUniversity;

    public string WorkTimeError
    {
        get
        {
            var start = WorkStartTime?.Trim() ?? "";
            var end = WorkEndTime?.Trim() ?? "";
            if (start.Length == 0 && end.Length == 0) return "";
            var hasStart = TimeOnly.TryParseExact(start, "HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var from);
            var hasEnd = TimeOnly.TryParseExact(end, "HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var until);
            if ((start.Length > 0 && !hasStart) || (end.Length > 0 && !hasEnd))
                return "시간을 HH:mm 형식으로 입력해 주세요. 비어 있는 시간은 미확인으로 처리됩니다.";
            if (!hasStart || !hasEnd) return "";
            return until > from ? "" : "종료시간은 시작시간 이후여야 합니다.";
        }
    }

    public bool HasValidWorkTime => WorkTimeError.Length == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStruck))]
    private bool _done;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnclassified))]
    [NotifyPropertyChangedFor(nameof(ClientSelectionId))]
    private int? _clientId;

    // ComboBox는 null SelectedValue를 선택 해제로 취급하므로 미분류 UI 값은 0을 쓴다.
    public int ClientSelectionId
    {
        get => ClientId ?? 0;
        set => ClientId = value == 0 ? null : value;
    }

    public DateTimeOffset? DoneAt { get; set; }
    public bool IsManual { get; set; }
    public int SortOrder { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public bool IsStruck => ShowCheckbox && Done;
    public bool IsUnclassified => ShowCheckbox && !IsUniversity && ClientId is null;

    /// 텍스트가 사용자 입력으로 바뀌었음을 표시(디바운스 FlushSaves 대상).
    public bool IsDirty { get; set; }

    public ChecklistItemViewModel(ChecklistItem model)
    {
        Id = model.Id;
        NoteId = model.NoteId;
        Kind = model.Kind;
        _text = model.Text;          // 필드 직접 대입 → OnTextChanged 미발생(생성 시 dirty 아님)
        _workStartTime = model.WorkStartTime ?? "";
        _workEndTime = model.WorkEndTime ?? "";
        _isUniversity = model.IsUniversity;
        _done = model.Done;
        _clientId = model.ClientId;
        DoneAt = model.DoneAt;
        IsManual = model.IsManual;
        SortOrder = model.SortOrder;
        CreatedAt = model.CreatedAt;
        UpdatedAt = model.UpdatedAt;
    }

    partial void OnTextChanged(string value) => IsDirty = true;
    partial void OnWorkStartTimeChanged(string value) => IsDirty = true;
    partial void OnWorkEndTimeChanged(string value) => IsDirty = true;
    partial void OnIsUniversityChanged(bool value) => IsDirty = true;

    public ChecklistItem ToModel() => new()
    {
        Id = Id,
        NoteId = NoteId,
        Kind = Kind,
        Text = Text,
        WorkStartTime = string.IsNullOrWhiteSpace(WorkStartTime) ? null : WorkStartTime.Trim(),
        WorkEndTime = string.IsNullOrWhiteSpace(WorkEndTime) ? null : WorkEndTime.Trim(),
        IsUniversity = IsUniversity,
        Done = Done,
        DoneAt = DoneAt,
        ClientId = ClientId,
        IsManual = IsManual,
        SortOrder = SortOrder,
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt,
    };
}
