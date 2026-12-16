using System.Text;

namespace AquaSynth.Dsl;

internal readonly record struct PatchScriptStatement(string Text, int Line);

internal static class PatchScriptStatements
{
    public static IEnumerable<PatchScriptStatement> Enumerate(string script)
    {
        var results = new List<PatchScriptStatement>();
        var normalized = script.Replace("\r\n", "\n");
        var current = new StringBuilder();
        var segmentStartLine = 1;
        var hasContent = false;

        string? pending = null;
        var pendingLine = 1;

        var lineNumber = 1;
        var inString = false;
        var inLineComment = false;
        var inBlockComment = false;
        var parenDepth = 0;
        var bracketDepth = 0;
        var braceDepth = 0;

        for (var i = 0; i < normalized.Length; i++)
        {
            var ch = normalized[i];
            var next = i + 1 < normalized.Length ? normalized[i + 1] : '\0';

            if (inLineComment)
            {
                if (ch == '\n')
                {
                    inLineComment = false;
                    var depth = parenDepth + bracketDepth + braceDepth;
                    if (depth == 0)
                    {
                        var segment = FlushCurrent(current, ref hasContent);
                        ProcessSegment(results, segment, segmentStartLine, terminatedBySemicolon: false, ref pending, ref pendingLine);
                    }
                    else if (hasContent)
                    {
                        current.Append('\n');
                    }

                    lineNumber++;
                }

                continue;
            }

            if (inBlockComment)
            {
                if (ch == '*' && next == '/')
                {
                    inBlockComment = false;
                    i++;
                    if (hasContent && current.Length > 0 && !char.IsWhiteSpace(current[^1]))
                    {
                        current.Append(' ');
                    }
                }
                else if (ch == '\n')
                {
                    if (parenDepth + bracketDepth + braceDepth > 0 && hasContent)
                    {
                        current.Append('\n');
                    }

                    lineNumber++;
                }

                continue;
            }

            if (inString)
            {
                AppendChar(current, ch, lineNumber, ref hasContent, ref segmentStartLine);
                if (ch == '\\' && next != '\0')
                {
                    current.Append(next);
                    if (next == '\n')
                    {
                        lineNumber++;
                    }
                    i++;
                }
                else if (ch == '"')
                {
                    inString = false;
                }
                else if (ch == '\n')
                {
                    lineNumber++;
                }

                continue;
            }

            if (ch == '"')
            {
                inString = true;
                AppendChar(current, ch, lineNumber, ref hasContent, ref segmentStartLine);
                continue;
            }

            if (ch == '#' || (ch == '/' && next == '/'))
            {
                inLineComment = true;
                if (ch == '/')
                {
                    i++;
                }
                continue;
            }

            if (ch == '/' && next == '*')
            {
                inBlockComment = true;
                i++;
                continue;
            }

            switch (ch)
            {
                case '(':
                    parenDepth++;
                    AppendChar(current, ch, lineNumber, ref hasContent, ref segmentStartLine);
                    continue;
                case ')':
                    if (parenDepth > 0) parenDepth--;
                    AppendChar(current, ch, lineNumber, ref hasContent, ref segmentStartLine);
                    continue;
                case '[':
                    bracketDepth++;
                    AppendChar(current, ch, lineNumber, ref hasContent, ref segmentStartLine);
                    continue;
                case ']':
                    if (bracketDepth > 0) bracketDepth--;
                    AppendChar(current, ch, lineNumber, ref hasContent, ref segmentStartLine);
                    continue;
                case '{':
                    braceDepth++;
                    AppendChar(current, ch, lineNumber, ref hasContent, ref segmentStartLine);
                    continue;
                case '}':
                    if (braceDepth > 0) braceDepth--;
                    AppendChar(current, ch, lineNumber, ref hasContent, ref segmentStartLine);
                    continue;
            }

            var currentDepth = parenDepth + bracketDepth + braceDepth;
            if (ch == ';' && currentDepth == 0)
            {
                var segment = FlushCurrent(current, ref hasContent);
                ProcessSegment(results, segment, segmentStartLine, terminatedBySemicolon: true, ref pending, ref pendingLine);
                continue;
            }

            if (ch == '\n')
            {
                if (currentDepth == 0)
                {
                    var segment = FlushCurrent(current, ref hasContent);
                    ProcessSegment(results, segment, segmentStartLine, terminatedBySemicolon: false, ref pending, ref pendingLine);
                }
                else if (hasContent)
                {
                    current.Append('\n');
                }

                lineNumber++;
                continue;
            }

            AppendChar(current, ch, lineNumber, ref hasContent, ref segmentStartLine);
        }

        var trailing = FlushCurrent(current, ref hasContent);
        ProcessSegment(results, trailing, segmentStartLine, terminatedBySemicolon: false, ref pending, ref pendingLine);

        if (pending is not null)
        {
            results.Add(new PatchScriptStatement(pending, pendingLine));
        }

        return results;
    }

    private static void AppendChar(StringBuilder current, char ch, int lineNumber, ref bool hasContent, ref int segmentStartLine)
    {
        if (!hasContent)
        {
            if (char.IsWhiteSpace(ch))
            {
                return;
            }

            hasContent = true;
            segmentStartLine = lineNumber;
        }

        current.Append(ch);
    }

    private static string FlushCurrent(StringBuilder current, ref bool hasContent)
    {
        if (!hasContent || current.Length == 0)
        {
            current.Clear();
            hasContent = false;
            return string.Empty;
        }

        var text = current.ToString().Trim();
        current.Clear();
        hasContent = false;
        return text;
    }

    private static void ProcessSegment(
        List<PatchScriptStatement> results,
        string statement,
        int lineNumber,
        bool terminatedBySemicolon,
        ref string? pending,
        ref int pendingLine)
    {
        if (statement.Length > 0)
        {
            if (pending is not null && IsExpressionContinuation(pending, statement))
            {
                pending = $"{pending}\n{statement}";
            }
            else if (pending is not null && !IsExpressionStatement(pending) && IsFieldContinuation(statement))
            {
                pending = $"{pending} {statement}";
            }
            else
            {
                if (pending is not null)
                {
                    results.Add(new PatchScriptStatement(pending, pendingLine));
                }

                pending = statement;
                pendingLine = lineNumber;
            }
        }

        if (terminatedBySemicolon && pending is not null)
        {
            results.Add(new PatchScriptStatement(pending, pendingLine));
            pending = null;
        }
    }

    private static bool IsFieldContinuation(string statement)
    {
        var firstTokenEnd = statement.IndexOfAny([' ', '\t', '\n']);
        var firstToken = firstTokenEnd < 0 ? statement : statement[..firstTokenEnd];
        var eq = firstToken.IndexOf('=');
        if (eq <= 0)
        {
            return false;
        }

        var lhs = firstToken[..eq].ToLowerInvariant();
        return lhs is not ("output" or "process" or "master" or "out");
    }

    private static bool IsExpressionStatement(string pending)
    {
        var cmd = LeadingCommand(pending);
        return cmd is "fn" or "sig" or "signal" or "lib" or "import" or "faust" or "output" or "process" or "master" or "out";
    }

    private static bool IsExpressionContinuation(string pending, string statement)
    {
        if (!IsExpressionStatement(pending))
        {
            return false;
        }

        if (StartsWithWord(statement, "with"))
        {
            return true;
        }

        if (statement[0] == '{' && EndsWithWord(pending, "with"))
        {
            return true;
        }

        if (statement.StartsWith("<:", StringComparison.Ordinal) ||
            statement.StartsWith(":>", StringComparison.Ordinal) ||
            statement.StartsWith("==", StringComparison.Ordinal) ||
            statement.StartsWith("!=", StringComparison.Ordinal) ||
            statement.StartsWith("<=", StringComparison.Ordinal) ||
            statement.StartsWith(">=", StringComparison.Ordinal))
        {
            return true;
        }

        if (statement[0] is ':' or ',' or '+' or '-' or '*' or '/' or '%' or '^' or '&' or '|' or '~' or '@')
        {
            return true;
        }

        return EndsWithContinuationOperator(pending);
    }

    private static bool EndsWithContinuationOperator(string text)
    {
        var trimmed = text.TrimEnd();
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (EndsWithWord(trimmed, "with"))
        {
            return true;
        }

        return trimmed[^1] is ':' or ',' or '+' or '-' or '*' or '/' or '%' or '^' or '&' or '|' or '=' or '~' or '@';
    }

    private static string LeadingCommand(string text)
    {
        var i = 0;
        while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '_' or '-'))
        {
            i++;
        }

        return text[..i].ToLowerInvariant();
    }

    private static bool StartsWithWord(string text, string word)
    {
        if (!text.StartsWith(word, StringComparison.Ordinal))
        {
            return false;
        }

        if (text.Length == word.Length)
        {
            return true;
        }

        var next = text[word.Length];
        return char.IsWhiteSpace(next) || next == '{';
    }

    private static bool EndsWithWord(string text, string word)
    {
        var trimmed = text.TrimEnd();
        if (!trimmed.EndsWith(word, StringComparison.Ordinal))
        {
            return false;
        }

        if (trimmed.Length == word.Length)
        {
            return true;
        }

        var prev = trimmed[trimmed.Length - word.Length - 1];
        return !char.IsLetterOrDigit(prev) && prev != '_';
    }
}
