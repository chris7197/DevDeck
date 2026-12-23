using System.Globalization;
using System.Text.RegularExpressions;

namespace chris7197.DevDeck.Core;

public sealed record BuildDiagnostic(int OutputLine, string Text, string? SourcePath, int? SourceLine, int? SourceColumn, string Context);
public sealed record BuildOutputAnalysis(string LatestOutput, IReadOnlyList<BuildDiagnostic> Errors, bool HasBuildBoundary);

/// <summary>Pure parser; line numbers refer to the original Output pane, not the trimmed report.</summary>
public static class BuildOutputParser
{
    private static readonly Regex Prefix = new(@"^\s*\d+>", RegexOptions.CultureInvariant);
    private static readonly Regex ProjectStart = new(@"^\s*-+\s*(?:Build|Rebuild(?: All)?|Clean)\s+started:\s*Project:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Summary = new(@"^\s*=+\s*(?:Build|Rebuild(?: All)?|Clean)\s*:", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Start = new(@"^\s*(?:Build|Rebuild(?: All)?|Clean)\s+started\s+at\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Diagnostic = new(
        @"(?:^|:\s*)\s*(?<severity>(?:fatal\s+)?error|warning)(?:\s+[A-Z][A-Z0-9]*\d+)?\s*:\s*\S",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
    private static readonly Regex Custom = new(
        @"^\s*(?:(?:fatal\s+)?error\b\s+[^\s:]|\[error\]|##\[error\]|\[err\]|Unhandled exception\b|Exception occurred during build\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
    private static readonly Regex NonError = new(@"^\s*(?:error\s+(?:count|list|level|handling|reporting)\b|\d+\s+error)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Source = new(
        @"^(?<file>.+?)\((?<line>\d+)(?:,(?<column>\d+)(?:,\d+,\d+)?)?\)\s*:\s*(?:fatal\s+)?error\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
    private static readonly Regex Project = new(@"\s+\[(?<project>[^\[\]]+\.(?:csproj|vbproj|fsproj|sqlproj|vcxproj|proj))\]\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static BuildOutputAnalysis Parse(string output)
    {
        string[] lines = output.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        int start = 0, lastSummary = -1;
        bool boundary = false;
        bool projectStartedAfterSummary = false;
        for (int i = 0; i < lines.Length; i++)
        {
            if (Start.IsMatch(lines[i]))
            {
                start = i;
                boundary = true;
            }
            else if (Summary.IsMatch(lines[i]))
            {
                start = Math.Max(start, lastSummary + 1);
                lastSummary = i;
                projectStartedAfterSummary = false;
                boundary = true;
            }
            else if (lastSummary >= 0 && !projectStartedAfterSummary && ProjectStart.IsMatch(Prefix.Replace(lines[i], "")))
            {
                // A cancelled/incomplete later build may have project headers but no trailing summary.
                start = Math.Max(start, lastSummary + 1);
                projectStartedAfterSummary = true;
            }
        }

        var errors = new List<BuildDiagnostic>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = start; i < lines.Length; i++)
        {
            string text = Prefix.Replace(lines[i], "").Trim();
            if (text.Length == 0 || NonError.IsMatch(text)) continue;
            var diagnostic = Diagnostic.Match(text);
            // Use the first severity token, not words embedded in the diagnostic message.
            if (diagnostic.Success ? diagnostic.Groups["severity"].Value.Equals("warning", StringComparison.OrdinalIgnoreCase)
                : !Custom.IsMatch(text)) continue;
            if (!seen.Add(text)) continue;
            var location = Source.Match(text);
            string? file = location.Success ? location.Groups["file"].Value.Trim() : null;
            int? line = PositiveInt(location.Groups["line"].Value);
            int? column = PositiveInt(location.Groups["column"].Value);
            if (file is not null && !Path.IsPathFullyQualified(file))
            {
                var project = Project.Match(text);
                string? projectFile = project.Success ? project.Groups["project"].Value : null;
                // Never guess relative paths against the DevDeck host or solution directory.
                file = projectFile is not null && Path.IsPathFullyQualified(projectFile)
                    ? TryCombine(projectFile, file) : null;
            }
            int from = Math.Max(start, i - 2);
            int to = Math.Min(lines.Length - 1, i + 2);
            errors.Add(new(i + 1, text, file, line, column, string.Join(Environment.NewLine, lines[from..(to + 1)])));
        }
        return new(string.Join(Environment.NewLine, lines[start..]), errors, boundary);
    }

    private static int? PositiveInt(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0 ? n : null;

    private static string? TryCombine(string project, string file)
    {
        try { return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project)!, file)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return null; }
    }
}
