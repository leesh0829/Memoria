using Memoria.Core.Classification;
using Memoria.Core.Data;
using Memoria.Core.Models;
using Memoria.Core.Reporting;

namespace Memoria.Core.Services;

public sealed class WeeklyReportService : IWeeklyReportService
{
    private readonly IWeekCalculator _week;
    private readonly INoteRepository _notes;
    private readonly IChecklistRepository _checklist;
    private readonly IClientClassifier _classifier;
    private readonly IClientRepository _clients;
    private readonly IWeeklyReportRenderer _renderer;

    public WeeklyReportService(
        IWeekCalculator week,
        INoteRepository notes,
        IChecklistRepository checklist,
        IClientClassifier classifier,
        IClientRepository clients,
        IWeeklyReportRenderer renderer)
    {
        _week = week;
        _notes = notes;
        _checklist = checklist;
        _classifier = classifier;
        _clients = clients;
        _renderer = renderer;
    }

    public WeeklyReportBuildResult Build(DateOnly anyDateInWeek, ReportRenderOptions options)
    {
        var (monday, friday) = _week.GetWorkWeek(anyDateInWeek);
        return BuildRange(monday, friday, options);
    }

    public WeeklyReportBuildResult BuildRange(DateOnly monday, DateOnly friday, ReportRenderOptions options)
    {
        var rules = _clients.GetRules();
        var enabledIds = _clients.GetAll(enabledOnly: true).Select(c => c.Id).ToHashSet();

        var tasks = new List<ReportTask>();
        var issues = new List<ReportIssue>();

        var notes = _notes.GetChecklistsInWeek(monday, friday);
        var itemsByNote = _checklist.GetByNotes(notes.Select(n => n.Id).ToArray())
            .ToLookup(i => i.NoteId);
        foreach (var note in notes)
        {
            foreach (var item in itemsByNote[note.Id])
            {
                if (item.Kind == ItemKind.Handoff || item.IsUniversity) continue;
                var text = WorkLogMetadata.StripTimeAnnotations(item.Text);
                if (string.IsNullOrWhiteSpace(text)) continue;
                int? clientId = item.IsManual
                    ? item.ClientId
                    : _classifier.Classify(text, rules, enabledIds);
                if (item.Kind == ItemKind.Task)
                {
                    tasks.Add(new ReportTask(text, clientId, item.Done,
                        item.Done ? (item.DoneAt is { } completed
                            ? DateOnly.FromDateTime(completed.LocalDateTime) : note.LogDate) : null,
                        StartedDate: note.LogDate));
                }
                else if (item.Kind == ItemKind.Issue)
                {
                    issues.Add(new ReportIssue(text, clientId));
                }
            }
        }

        tasks = ReportTaskDeduplicator.Merge(tasks).ToList();
        var relevant = options.IncludeDoneOnly ? tasks.Where(t => t.Done) : tasks;
        int unclassified = relevant.Count(t => t.ClientId is null);

        var data = new WeeklyReportData(tasks, issues);
        return new WeeklyReportBuildResult(data, unclassified, monday, friday);
    }

    public string Render(ReportFormatKind format, WeeklyReportData data, ReportRenderOptions options)
        => _renderer.Render(format, data, options);

    public WeeklyReportBuildResult BuildFromTexts(
        IReadOnlyList<string> taskTexts, IReadOnlyList<string> issueTexts,
        DateOnly monday, DateOnly friday, ReportRenderOptions options)
    {
        var rules = _clients.GetRules();
        var enabledIds = _clients.GetAll(enabledOnly: true).Select(c => c.Id).ToHashSet();

        var tasks = taskTexts
            .Where(t => !WorkLogMetadata.IsUniversityText(t))
            .Select(WorkLogMetadata.StripTimeAnnotations)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => new ReportTask(t, _classifier.Classify(t, rules, enabledIds), Done: true))
            .ToList();
        var issues = issueTexts
            .Where(t => !WorkLogMetadata.IsUniversityText(t))
            .Select(WorkLogMetadata.StripTimeAnnotations)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => new ReportIssue(t, _classifier.Classify(t, rules, enabledIds))).ToList();

        tasks = ReportTaskDeduplicator.Merge(tasks).ToList();
        var relevant = options.IncludeDoneOnly ? tasks.Where(t => t.Done) : tasks;
        int unclassified = relevant.Count(t => t.ClientId is null);

        var data = new WeeklyReportData(tasks, issues);
        return new WeeklyReportBuildResult(data, unclassified, monday, friday);
    }
}
