using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace chris7197.DevDeck.Core;

/// <summary>Applies the DevDeck brace style to already-formatted C# without changing other whitespace.</summary>
public static class SingleLineBraceFormatter
{
    public static (string Text, int RemovedBlocks) Format(string source, CSharpFormattingSettings settings,
        CancellationToken cancellationToken = default)
    {
        if (!settings.RemoveSingleLineBraces && !settings.RemoveSingleLineElseBraces && !settings.RemoveSingleLineLoopBraces)
            return (source, 0);

        var text = SourceText.From(source);
        var options = new CSharpParseOptions(LanguageVersion.Preview);
        var tree = CSharpSyntaxTree.ParseText(text, options, cancellationToken: cancellationToken);
        if (tree.GetDiagnostics(cancellationToken).Any(d => d.Severity == DiagnosticSeverity.Error))
            return (source, 0);

        var changes = new List<TextChange>();
        var root = tree.GetRoot(cancellationToken);
        foreach (var block in root.DescendantNodes().OfType<BlockSyntax>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsEnabledBody(block, settings) || !IsSafeBlock(block))
                continue;

            var statement = block.Statements[0];
            var openLine = text.Lines.GetLineFromPosition(block.OpenBraceToken.SpanStart);
            var closeLine = text.Lines.GetLineFromPosition(block.CloseBraceToken.SpanStart);
            var statementLine = text.Lines.GetLineFromPosition(statement.SpanStart);

            // Only remove standalone brace lines around exactly one physical line of code.
            // CSharpier has already indented the statement as an embedded statement should be.
            if (statement.Span.End > statementLine.End ||
                statementLine.LineNumber != openLine.LineNumber + 1 ||
                closeLine.LineNumber != statementLine.LineNumber + 1 ||
                !ContainsOnly(text, openLine, block.OpenBraceToken.Span) ||
                !ContainsOnly(text, closeLine, block.CloseBraceToken.Span) ||
                !ContainsOnly(text, statementLine, statement.Span))
                continue;

            changes.Add(new TextChange(openLine.SpanIncludingLineBreak, ""));
            changes.Add(new TextChange(closeLine.SpanIncludingLineBreak, ""));
        }

        if (changes.Count == 0)
            return (source, 0);

        var formatted = text.WithChanges(changes.OrderBy(change => change.Span.Start));
        var formattedTree = CSharpSyntaxTree.ParseText(formatted, options, cancellationToken: cancellationToken);
        if (formattedTree.GetDiagnostics(cancellationToken).Any(d => d.Severity == DiagnosticSeverity.Error))
            return (source, 0);

        return (formatted.ToString(), changes.Count / 2);
    }

    private static bool IsEnabledBody(BlockSyntax block, CSharpFormattingSettings settings)
    {
        // Restrict removal to control-flow bodies. Never touch methods, using/lock,
        // try/catch, switch sections, local scopes or other standalone blocks.
        return block.Parent switch
        {
            IfStatementSyntax owner when owner.Statement == block => settings.RemoveSingleLineBraces,
            ElseClauseSyntax owner when owner.Statement == block => settings.RemoveSingleLineElseBraces,
            ForStatementSyntax owner when owner.Statement == block => settings.RemoveSingleLineLoopBraces,
            CommonForEachStatementSyntax owner when owner.Statement == block => settings.RemoveSingleLineLoopBraces,
            WhileStatementSyntax owner when owner.Statement == block => settings.RemoveSingleLineLoopBraces,
            DoStatementSyntax owner when owner.Statement == block => settings.RemoveSingleLineLoopBraces,
            _ => false
        };
    }

    private static bool IsSafeBlock(BlockSyntax block)
    {
        if (block.Statements.Count != 1 || block.Parent is null || block.Parent.ContainsDirectives)
            return false;

        // Preserve explicit formatter exclusions and all comments/directives within the block.
        if (block.Parent.GetLeadingTrivia().Any(t => t.ToString().Contains("csharpier-ignore", StringComparison.OrdinalIgnoreCase)) ||
            block.DescendantTrivia(descendIntoTrivia: true).Any(t =>
                !t.IsKind(SyntaxKind.WhitespaceTrivia) && !t.IsKind(SyntaxKind.EndOfLineTrivia)))
            return false;

        var statement = block.Statements[0];
        // An allow-list prevents dangling else, local declaration/label problems and
        // accidental removal of a scope around a nested control-flow statement.
        if (statement is not (ExpressionStatementSyntax or ReturnStatementSyntax or ThrowStatementSyntax or
            BreakStatementSyntax or ContinueStatementSyntax or YieldStatementSyntax))
            return false;

        // Conservatively preserve scope for out-var, deconstruction and pattern declarations.
        return !statement.DescendantNodes().Any(node => node is VariableDesignationSyntax);
    }

    private static bool ContainsOnly(SourceText text, TextLine line, TextSpan span)
    {
        return string.IsNullOrWhiteSpace(text.ToString(TextSpan.FromBounds(line.Start, span.Start))) &&
            string.IsNullOrWhiteSpace(text.ToString(TextSpan.FromBounds(span.End, line.End)));
    }
}
