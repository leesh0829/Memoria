using System.Text.RegularExpressions;

namespace Memoria.Core.Reporting;

/// <summary>Legacy annotations are projected into calendar metadata, never report content.</summary>
public static class WorkLogMetadata
{
    private static readonly Regex TimeRange = new(
        @"[ \t]*\[[ \t]*(?<start>(?:[01]?[0-9]|2[0-3]):[0-5][0-9])[ \t]*(?:[~～\-–—][ \t]*(?<end>(?:[01]?[0-9]|2[0-3]):[0-5][0-9])?[ \t]*)?\][ \t]*",
        RegexOptions.CultureInvariant);

    private static string CanonicalTime(string value) => value.Length == 4 ? "0" + value : value;

    private static bool IsValidRange(Match match) =>
        !match.Groups["end"].Success
        || string.CompareOrdinal(CanonicalTime(match.Groups["start"].Value), CanonicalTime(match.Groups["end"].Value)) < 0;

    public static bool TryGetTimeRange(string text, out string? start, out string? end)
    {
        foreach (Match match in TimeRange.Matches(text))
        {
            if (!IsValidRange(match)) continue;
            start = CanonicalTime(match.Groups["start"].Value);
            end = match.Groups["end"].Success ? CanonicalTime(match.Groups["end"].Value) : null;
            return true;
        }
        start = null;
        end = null;
        return false;
    }

    public static string StripTimeAnnotations(string text) => TimeRange.Replace(text, match =>
    {
        if (!IsValidRange(match)) return match.Value;
        // Remove only spacing attached to the annotation. Preserve the remainder verbatim,
        // including names in brackets, newlines and whitespace in unrelated content.
        var after = match.Index + match.Length;
        return match.Index > 0 && after < text.Length
            && text[match.Index - 1] is not ('\r' or '\n')
            && text[after] is not ('\r' or '\n') ? " " : "";
    });

    public static bool IsUniversityText(string text) =>
        new[] { "대학교", "대학원", "OJT", "활동일지", "수강신청", "등록금", "학점" }
            .Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase));
}
