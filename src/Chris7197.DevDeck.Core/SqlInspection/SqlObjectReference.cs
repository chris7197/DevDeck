using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace chris7197.DevDeck.Core;

/// <summary>A local database object name, not arbitrary SQL. Resolution is left to SQL Server's catalog collation.</summary>
public sealed record SqlObjectReference(string? Schema, string Name)
{
    public static string Quote(string value) => "[" + value.Replace("]", "]]") + "]";
    public string DisplayName => Schema is null ? Quote(Name) : Quote(Schema) + "." + Quote(Name);

    public static SqlObjectReference? FromSelection(string selection)
    {
        if (string.IsNullOrWhiteSpace(selection) || selection.Length > 1024) return null;
        var tokens = Tokens(selection, out bool valid);
        return valid ? ParseParts(tokens) : null;
    }

    /// <summary>Find the complete one/two-part identifier at the caret in a SQL buffer.
    /// Tokenize rather than regex-searching comments, strings or partial bracketed identifiers.</summary>
    public static SqlObjectReference? AtCaret(string sql, int offset)
    {
        if (offset < 0 || offset > sql.Length || sql.Length > chris7197SqlFormatter.MaxSqlCharacters)
            return null;
        var tokens = Tokens(sql, out _);
        int index = tokens.FindIndex(t => t.Offset <= offset && offset < t.Offset + t.Text.Length);
        if (index < 0 || (tokens[index].Offset == offset && tokens[index].Text is "(" or ")" or "," or ";"))
            index = tokens.FindLastIndex(t => t.Offset + t.Text.Length == offset);
        if (index < 0 || (!IsIdentifier(tokens[index]) && tokens[index].Text != ".")) return null;

        int first = index, last = index;
        // Include all adjacent identifiers/dots in that multipart chain (including
        // unsupported database/server qualifiers so we reject rather than truncate them).
        while (first > 0 && (tokens[first].Text == "." || tokens[first - 1].Text == "."))
            first--;
        while (last + 1 < tokens.Count && (tokens[last].Text == "." || tokens[last + 1].Text == "."))
            last++;
        return ParseParts(tokens.GetRange(first, last - first + 1));
    }

    public static int OffsetFromLineColumn(string text, int line, int column)
    {
        if (line < 1 || column < 1) return -1;
        int start = 0;
        for (int current = 1; current < line; current++)
        {
            int end = text.IndexOfAny(['\r', '\n'], start);
            if (end < 0) return -1;
            start = end + 1;
            if (text[end] == '\r' && start < text.Length && text[start] == '\n') start++;
        }
        int lineEnd = text.IndexOfAny(['\r', '\n'], start);
        if (lineEnd < 0) lineEnd = text.Length;
        return column - 1 <= lineEnd - start ? start + column - 1 : -1;
    }

    private static List<TSqlParserToken> Tokens(string text, out bool valid)
    {
        // A document may be syntactically incomplete while editing; use lexer
        // tokens even if there are parse errors elsewhere, not a full SQL AST.
        using var reader = new StringReader(text);
        IList<TSqlParserToken> tokens = new TSql160Parser(true).GetTokenStream(reader, out IList<ParseError> errors);
        valid = errors.Count == 0;
        return tokens.Where(t => !string.IsNullOrWhiteSpace(t.Text) && t.TokenType != TSqlTokenType.EndOfFile).ToList();
    }

    private static SqlObjectReference? ParseParts(List<TSqlParserToken> tokens)
    {
        if (tokens.Count == 1 && Decode(tokens[0]) is { } name)
            return new(null, name);
        if (tokens.Count == 3 && tokens[1].Text == "." &&
            Decode(tokens[0]) is { } schema && Decode(tokens[2]) is { } qualifiedName)
            return new(schema, qualifiedName);
        return null;
    }

    private static bool IsIdentifier(TSqlParserToken token) => Decode(token) is not null;

    private static string? Decode(TSqlParserToken token)
    {
        string value = token.Text;
        string type = token.TokenType.ToString();
        if (type == "Identifier")
        {
            if (value.StartsWith('@') || value.StartsWith('#')) return null;
        }
        else if (type is "QuotedIdentifier" or "AsciiStringOrQuotedIdentifier")
        {
            if (value.Length < 2) return null;
            if (value[0] == '[' && value[^1] == ']')
                value = value[1..^1].Replace("]]", "]");
            else if (value[0] == '"' && value[^1] == '"')
                value = value[1..^1].Replace("\"\"", "\"");
            else return null;
        }
        else return null;
        return value.Length is > 0 and <= 128 && !value.Any(char.IsControl) &&
            !value.StartsWith('#') && !value.StartsWith('@') ? value : null;
    }
}
