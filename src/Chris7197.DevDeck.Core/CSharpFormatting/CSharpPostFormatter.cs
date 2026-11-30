using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace chris7197.DevDeck.Core;

/// <summary>Applies narrowly scoped, syntax-aware formatting edits to CSharpier output.</summary>
public static class CSharpPostFormatter
{
    private static readonly CSharpParseOptions _parseOptions = new(LanguageVersion.Preview);

    public static string Format(string code, CSharpFormattingSettings settings, CancellationToken cancellationToken = default)
    {
        settings.Validate();
        if (!settings.IsEnabled || string.IsNullOrWhiteSpace(code)) return code;

        // Be conservative around explicit formatter-ignore markers (including regions).
        if (code.Contains("csharpier-ignore", StringComparison.OrdinalIgnoreCase)) return code;

        SourceText source = SourceText.From(code);
        SyntaxNode root = Parse(source, cancellationToken);

        if (settings.KeepMethodSignaturesOnSingleLine)
        {
            var changes = new List<TextChange>();
            foreach (SyntaxNode node in root.DescendantNodes())
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (node)
                {
                    case BaseMethodDeclarationSyntax method:
                        AddSignatureChanges(source, FirstAfterAttributes(method, method.AttributeLists),
                            method.ParameterList.CloseParenToken, changes);
                        break;
                    case LocalFunctionStatementSyntax local:
                        AddSignatureChanges(source, FirstAfterAttributes(local, local.AttributeLists),
                            local.ParameterList.CloseParenToken, changes);
                        break;
                }
            }
            (source, root) = ApplyAndValidate(source, root, changes, cancellationToken);
        }

        if (settings.RemoveSingleLineBraces || settings.RemoveSingleLineElseBraces || settings.RemoveSingleLineLoopBraces)
            (source, root) = RemoveSingleLineBlocks(source, root, settings, cancellationToken);

        if (settings.EmbeddedStatementStyle != EmbeddedStatementStyle.Default)
        {
            var changes = new List<TextChange>();
            var movedIndents = new Dictionary<int, string>();
            foreach (SyntaxNode node in root.DescendantNodes())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryGetEmbeddedStatement(node, out SyntaxToken headerEnd, out StatementSyntax? body) && body is not null)
                    AddEmbeddedChanges(source, node, headerEnd, body, settings, movedIndents, changes);
            }
            (source, root) = ApplyAndValidate(source, root, changes, cancellationToken);
        }

        if (settings.BlankLineAfterGuardReturn)
            (source, root) = AddBlankLinesAfterGuardReturns(source, root, cancellationToken);

        return source.ToString();
    }

    private static (SourceText Source, SyntaxNode Root) AddBlankLinesAfterGuardReturns(SourceText source, SyntaxNode root, CancellationToken cancellationToken)
    {
        var changes = new List<TextChange>();

        foreach (SyntaxNode node in root.DescendantNodes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (node is not IfStatementSyntax { Else: null, Statement: ReturnStatementSyntax returnStatement } guard)
                continue;

            // Only separate a guard clause from its next sibling statement.
            // Never add whitespace before an enclosing brace or an else clause.
            SyntaxList<StatementSyntax> statements = guard.Parent switch
            {
                BlockSyntax block => block.Statements,
                SwitchSectionSyntax section => section.Statements,
                _ => default
            };

            int index = statements.IndexOf(guard);
            if (index < 0 || index + 1 >= statements.Count) continue;

            StatementSyntax next = statements[index + 1];
            int returnLine = LineNumber(source, returnStatement.SemicolonToken.SpanStart);
            int nextLine = LineNumber(source, next.SpanStart);

            // Leave existing blank lines and compact layouts alone. Do not move
            // comments or directives, or separate them from their statements.
            if (nextLine != returnLine + 1) continue;

            TextSpan gap = TextSpan.FromBounds(returnStatement.Span.End, next.SpanStart);
            if (!IsLayoutWhitespace(source.ToString(gap))) continue;

            int insertionPoint = source.Lines[nextLine].Start;
            changes.Add(new TextChange(new TextSpan(insertionPoint, 0), GetLineBreak(source, returnLine)));
        }

        return ApplyAndValidate(source, root, changes, cancellationToken);
    }

    private static SyntaxNode Parse(SourceText source, CancellationToken cancellationToken)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, _parseOptions, cancellationToken: cancellationToken);
        Diagnostic? error = tree.GetDiagnostics(cancellationToken).FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
        if (error is not null)
            throw new InvalidOperationException("DevDeck C# formatting skipped because Roslyn could not parse the file: " + error);
        return tree.GetRoot(cancellationToken);
    }

    private static (SourceText Source, SyntaxNode Root) ApplyAndValidate(SourceText source, SyntaxNode root,
        List<TextChange> changes, CancellationToken cancellationToken)
    {
        if (changes.Count == 0) return (source, root);
        SourceText updated = source.WithChanges(changes.OrderBy(change => change.Span.Start));
        SyntaxNode updatedRoot = Parse(updated, cancellationToken);
        if (!SyntaxFactory.AreEquivalent(root, updatedRoot))
            throw new InvalidOperationException("DevDeck C# formatting changed the syntax tree. The post-formatting changes were not written.");
        return (updated, updatedRoot);
    }

    private static (SourceText Source, SyntaxNode Root) RemoveSingleLineBlocks(SourceText source, SyntaxNode root, CSharpFormattingSettings settings, CancellationToken cancellationToken)
    {
        var changes = new List<TextChange>();
        var blocks = new List<BlockSyntax>();

        foreach (SyntaxNode node in root.DescendantNodes())
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool enabled = node switch
            {
                IfStatementSyntax => settings.RemoveSingleLineBraces,
                ElseClauseSyntax => settings.RemoveSingleLineElseBraces,
                ForStatementSyntax or CommonForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax => settings.RemoveSingleLineLoopBraces,
                _ => false
            };

            if (!enabled || !TryGetEmbeddedStatement(node, out SyntaxToken headerEnd, out StatementSyntax? body) || body is not BlockSyntax block)
                continue;

            if (TryAddBraceRemovalChanges(source, headerEnd, block, changes))
                blocks.Add(block);
        }

        if (blocks.Count == 0) return (source, root);

        // Brace removal changes the tree intentionally. Construct the exact expected
        // tree, then verify that the text edits did not change anything else.
        SyntaxNode expectedRoot = root.ReplaceNodes(blocks, (_, rewritten) => rewritten.Statements[0]);
        SourceText updated = source.WithChanges(changes.OrderBy(change => change.Span.Start));
        SyntaxNode updatedRoot = Parse(updated, cancellationToken);

        if (!SyntaxFactory.AreEquivalent(expectedRoot, updatedRoot))
            throw new InvalidOperationException("DevDeck C# formatting changed more than the selected braces. The post-formatting changes were not written.");

        return (updated, updatedRoot);
    }

    private static bool TryAddBraceRemovalChanges(SourceText source, SyntaxToken headerEnd, BlockSyntax block, List<TextChange> changes)
    {
        if (block.Statements.Count != 1) return false;

        StatementSyntax statement = block.Statements[0];
        if (!IsSimpleStatement(statement)) return false;

        // Do not move declarations (including out variables and pattern variables)
        // across a block boundary. Nested control flow is excluded by the allowlist.
        if (statement.DescendantNodesAndSelf().Any(node => node is DeclarationExpressionSyntax or VariableDesignationSyntax))
            return false;

        // Preserve comments, directives, disabled text and other non-layout trivia.
        if (block.DescendantTrivia(descendIntoTrivia: true).Any(trivia =>
            !trivia.IsKind(SyntaxKind.WhitespaceTrivia) && !trivia.IsKind(SyntaxKind.EndOfLineTrivia)))
            return false;

        int bodyLine = LineNumber(source, statement.SpanStart);
        int closeLine = LineNumber(source, block.CloseBraceToken.SpanStart);
        if (bodyLine != LineNumber(source, statement.Span.End - 1) ||
            LineNumber(source, block.OpenBraceToken.SpanStart) >= bodyLine || bodyLine >= closeLine)
            return false;

        TextSpan beforeOpen = TextSpan.FromBounds(headerEnd.Span.End, block.OpenBraceToken.SpanStart);
        TextSpan afterOpen = TextSpan.FromBounds(block.OpenBraceToken.Span.End, statement.SpanStart);
        TextSpan beforeClose = TextSpan.FromBounds(statement.Span.End, block.CloseBraceToken.SpanStart);
        TextSpan afterClose = TextSpan.FromBounds(block.CloseBraceToken.Span.End, source.Lines[closeLine].End);

        if (!IsLayoutWhitespace(source.ToString(beforeOpen)) || !IsLayoutWhitespace(source.ToString(afterOpen)) ||
            !IsLayoutWhitespace(source.ToString(beforeClose)) || !IsLayoutWhitespace(source.ToString(afterClose)))
            return false;

        // Retain CSharpier's indentation for the statement and its existing line ending.
        string indent = GetIndent(source, statement.SpanStart);
        string newLine = GetLineBreak(source, LineNumber(source, headerEnd.SpanStart));
        changes.Add(new TextChange(TextSpan.FromBounds(headerEnd.Span.End, statement.SpanStart), newLine + indent));
        changes.Add(new TextChange(TextSpan.FromBounds(statement.Span.End, source.Lines[closeLine].End), ""));
        return true;
    }

    private static SyntaxToken FirstAfterAttributes(SyntaxNode node, SyntaxList<AttributeListSyntax> attributes)
    {
        return attributes.Count == 0 ? node.GetFirstToken() : attributes[^1].GetLastToken().GetNextToken();
    }

    private static void AddSignatureChanges(SourceText source, SyntaxToken first, SyntaxToken last, List<TextChange> changes)
    {
        if (first.RawKind == 0 || last.RawKind == 0 || first.SpanStart >= last.SpanStart ||
            LineNumber(source, first.SpanStart) == LineNumber(source, last.SpanStart)) return;

        // Stage the entire signature, so a comment, directive or multiline literal
        // leaves the whole declaration untouched rather than partially flattening it.
        var pending = new List<TextChange>();
        SyntaxToken previous = first;
        if (HasLineBreak(previous.Text)) return;
        while (previous != last)
        {
            SyntaxToken next = previous.GetNextToken();
            if (next.RawKind == 0 || next.SpanStart > last.SpanStart || HasLineBreak(next.Text)) return;
            TextSpan gap = TextSpan.FromBounds(previous.Span.End, next.SpanStart);
            string whitespace = source.ToString(gap);
            if (!IsLayoutWhitespace(whitespace)) return;
            if (HasLineBreak(whitespace))
            {
                bool tight = previous.IsKind(SyntaxKind.OpenParenToken) || previous.IsKind(SyntaxKind.OpenBracketToken) ||
                    previous.IsKind(SyntaxKind.DotToken) || previous.IsKind(SyntaxKind.ColonColonToken) ||
                    next.IsKind(SyntaxKind.CloseParenToken) || next.IsKind(SyntaxKind.CloseBracketToken) ||
                    next.IsKind(SyntaxKind.CommaToken) || next.IsKind(SyntaxKind.DotToken) ||
                    next.IsKind(SyntaxKind.ColonColonToken) ||
                    (previous.IsKind(SyntaxKind.LessThanToken) && IsTypeList(previous.Parent)) ||
                    (next.IsKind(SyntaxKind.GreaterThanToken) && IsTypeList(next.Parent));
                pending.Add(new TextChange(gap, tight ? "" : " "));
            }
            previous = next;
        }
        changes.AddRange(pending);
    }

    private static bool IsTypeList(SyntaxNode? node) => node is TypeArgumentListSyntax or TypeParameterListSyntax;

    private static bool TryGetEmbeddedStatement(SyntaxNode node, out SyntaxToken headerEnd, out StatementSyntax? body)
    {
        (headerEnd, body) = node switch
        {
            IfStatementSyntax statement => (statement.CloseParenToken, statement.Statement),
            ElseClauseSyntax clause => (clause.ElseKeyword, clause.Statement),
            WhileStatementSyntax statement => (statement.CloseParenToken, statement.Statement),
            ForStatementSyntax statement => (statement.CloseParenToken, statement.Statement),
            CommonForEachStatementSyntax statement => (statement.CloseParenToken, statement.Statement),
            UsingStatementSyntax statement => (statement.CloseParenToken, statement.Statement),
            LockStatementSyntax statement => (statement.CloseParenToken, statement.Statement),
            FixedStatementSyntax statement => (statement.CloseParenToken, statement.Statement),
            DoStatementSyntax statement => (statement.DoKeyword, statement.Statement),
            _ => (default(SyntaxToken), null)
        };
        return body is not null;
    }

    private static void AddEmbeddedChanges(SourceText source, SyntaxNode header, SyntaxToken headerEnd, StatementSyntax body,
        CSharpFormattingSettings settings, Dictionary<int, string> movedIndents, List<TextChange> changes)
    {
        // Brace removal is handled in a separate pass. Preserve empty statements and else-if chains.
        if (body is BlockSyntax or EmptyStatementSyntax || (header is ElseClauseSyntax && body is IfStatementSyntax)) return;
        SyntaxToken first = body.GetFirstToken();
        SyntaxToken headerStart = header.GetFirstToken();
        if (headerEnd.RawKind == 0 || first.RawKind == 0 || headerEnd.Span.End > first.SpanStart) return;
        TextSpan gap = TextSpan.FromBounds(headerEnd.Span.End, first.SpanStart);
        if (!IsLayoutWhitespace(source.ToString(gap))) return;

        int headerLine = LineNumber(source, headerEnd.SpanStart);
        int bodyLine = LineNumber(source, first.SpanStart);
        int bodyEndLine = LineNumber(source, body.Span.End - 1);
        if (settings.EmbeddedStatementStyle == EmbeddedStatementStyle.SameLine)
        {
            // Nested control flow, wrapped headers/bodies and blank-line separation
            // stay with CSharpier. Joining them would undermine readability.
            if (!IsSimpleStatement(body) || bodyLine != headerLine + 1 || bodyEndLine != bodyLine ||
                LineNumber(source, headerStart.SpanStart) != headerLine) return;
            TextLine headerTextLine = source.Lines[headerLine];
            TextLine bodyTextLine = source.Lines[bodyLine];
            string joined = source.ToString(TextSpan.FromBounds(headerTextLine.Start, headerEnd.Span.End)) + " " +
                source.ToString(TextSpan.FromBounds(first.SpanStart, bodyTextLine.End));
            if (ColumnWidth(joined, settings.IndentSize) > settings.SameLineMaxLength) return;
            changes.Add(new TextChange(gap, " "));
            return;
        }

        if (bodyLine != headerLine || bodyEndLine != bodyLine) return;
        // Do not re-indent unrelated tokens on the same line (compact blocks or a trailing else).
        // CSharpier normally lays those out over multiple lines already.
        SyntaxToken following = body.GetLastToken().GetNextToken();
        if (following.RawKind != 0 && !following.IsKind(SyntaxKind.EndOfFileToken) &&
            LineNumber(source, following.SpanStart) == bodyEndLine &&
            !(header is DoStatementSyntax && following.IsKind(SyntaxKind.WhileKeyword))) return;

        string indent = movedIndents.TryGetValue(headerStart.SpanStart, out string? moved) ? moved :
            GetIndent(source, headerStart.SpanStart);
        indent += settings.UseTabs ? "\t" : new string(' ', settings.IndentSize);
        string newLine = GetLineBreak(source, headerLine);
        changes.Add(new TextChange(gap, newLine + indent));
        movedIndents[first.SpanStart] = indent;
    }

    private static bool IsSimpleStatement(StatementSyntax body) => body is ExpressionStatementSyntax or ReturnStatementSyntax or
        ThrowStatementSyntax or BreakStatementSyntax or ContinueStatementSyntax or GotoStatementSyntax or YieldStatementSyntax;

    private static bool IsLayoutWhitespace(string value) => value.All(c => c is ' ' or '\t' or '\r' or '\n');
    private static bool HasLineBreak(string value) => value.Contains('\r') || value.Contains('\n');
    private static int LineNumber(SourceText source, int position) => source.Lines.GetLineFromPosition(position).LineNumber;

    private static string GetIndent(SourceText source, int position)
    {
        TextLine line = source.Lines.GetLineFromPosition(position);
        int end = line.Start;
        while (end < position && source[end] is ' ' or '\t') end++;
        return source.ToString(TextSpan.FromBounds(line.Start, end));
    }

    private static string GetLineBreak(SourceText source, int lineNumber)
    {
        TextLine line = source.Lines[lineNumber];
        if (line.EndIncludingLineBreak > line.End)
            return source.ToString(TextSpan.FromBounds(line.End, line.EndIncludingLineBreak));
        if (lineNumber > 0)
        {
            TextLine previous = source.Lines[lineNumber - 1];
            return source.ToString(TextSpan.FromBounds(previous.End, previous.EndIncludingLineBreak));
        }
        return Environment.NewLine;
    }

    private static int ColumnWidth(string line, int tabSize)
    {
        int width = 0;
        foreach (char c in line) width += c == '\t' ? tabSize - width % tabSize : 1;
        return width;
    }
}
