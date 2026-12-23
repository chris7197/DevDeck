using System.Net;
using System.Text;

namespace chris7197.DevDeck.Core;

internal static class BuildDiagnosticsReport
{
    public static string FormatClipboard(BuildDiagnosticsResult result)
    {
        var text = new StringBuilder();
        text.AppendLine($"Build diagnostics — {Path.GetFileName(result.Solution)}");
        text.AppendLine($"{result.Analysis.Errors.Count} distinct detected errors.");
        if (!result.Analysis.HasBuildBoundary) text.AppendLine("Build boundary not found; retained output may include earlier builds.");
        foreach (var error in result.Analysis.Errors)
        {
            text.AppendLine().AppendLine($"Output line {error.OutputLine}: {error.Text}");
            text.AppendLine(error.Context);
        }
        return text.ToString();
    }

    public static string Create(BuildDiagnosticsResult result)
    {
        string directory = DeveloperReportStore.CreateDirectory("BuildDiagnostics", Path.GetFileNameWithoutExtension(result.Solution));
        string path = Path.Combine(directory, "build-errors.html");
        File.WriteAllText(path, Render(result), Encoding.UTF8);
        return path;
    }

    // Build output is untrusted text. Encode every dynamic value, never insert it into script or markup.
    internal static string Render(BuildDiagnosticsResult result)
    {
        static string H(string? value) => WebUtility.HtmlEncode(value ?? "");
        var html = new StringBuilder("""
            <!doctype html><html lang="en"><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'">
            <title>DevDeck — Build diagnostics</title>
            <style>
            :root{color-scheme:light dark;font-family:system-ui,sans-serif}body{max-width:1100px;margin:32px auto;padding:0 20px}
            h1{margin:0 0 8px}p{line-height:1.5}input{font:inherit;padding:10px;width:100%;box-sizing:border-box;margin:12px 0}
            article,details{border:1px solid #8886;border-radius:8px;padding:14px;margin:12px 0}
            article h2{font-size:15px;margin:0 0 8px;color:#d15a46;overflow-wrap:anywhere}
            pre{white-space:pre-wrap;overflow-wrap:anywhere;font-size:13px;background:#8881;padding:12px;border-radius:5px}
            small{opacity:.8}summary{cursor:pointer} [hidden]{display:none!important}
            </style><main><h1>Build diagnostics</h1>
            """);
        html.Append("<p>").Append(H(result.Solution)).Append("</p><p><strong>")
            .Append(result.Analysis.Errors.Count).Append(" distinct detected errors</strong></p>");
        if (!result.Analysis.HasBuildBoundary)
            html.Append("<p>Build boundary not found; this report covers retained output and may include previous builds.</p>");
        if (result.Analysis.Errors.Count == 0)
            html.Append("<p>No recognised error lines. Expand the retained output below to inspect custom build failures.</p>");
        html.Append("""<label for="filter">Filter detected errors</label><input id="filter" type="search" placeholder="Project, error code or message"><p id="matches" aria-live="polite"></p>""");
        foreach (var error in result.Analysis.Errors)
        {
            html.Append("<article><h2>").Append(H(error.Text)).Append("</h2><small>Output line ")
                .Append(error.OutputLine);
            if (error.SourcePath is not null && error.SourceLine is int line)
                html.Append(" · ").Append(H(error.SourcePath)).Append(':').Append(line);
            html.Append("</small><pre>").Append(H(error.Context)).Append("</pre></article>");
        }
        html.Append("<details><summary>Full retained output for the detected build</summary><pre>")
            .Append(H(result.Analysis.LatestOutput)).Append("</pre></details></main>");
        html.Append("""
            <script>
            const input=document.getElementById('filter'), articles=[...document.querySelectorAll('article')];
            function filter(){const q=input.value.toLowerCase();let n=0;for(const item of articles){item.hidden=!item.textContent.toLowerCase().includes(q);if(!item.hidden)n++}
            document.getElementById('matches').textContent=n+' matching errors';}
            input.addEventListener('input',filter);filter();
            </script></html>
            """);
        return html.ToString();
    }
}
