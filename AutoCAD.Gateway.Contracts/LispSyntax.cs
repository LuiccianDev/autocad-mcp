using System.Text;

namespace AutoCAD.Gateway.Contracts;

/// <summary>
/// Pure lexical validator and string escaper for AutoLISP expressions sent through the LISP bridge.
/// </summary>
public static class LispSyntax
{
    /// <summary>Maximum allowed parenthesis or list nesting depth for AutoLISP expressions and results.</summary>
    public const int MaxNestingDepth = 64;

    /// <summary>
    /// Validates that an AutoLISP expression is non-empty, contains no NUL bytes,
    /// has balanced parentheses, strings, and inline block comments, and does not exceed <see cref="MaxNestingDepth"/>.
    /// </summary>
    /// <param name="code">AutoLISP source text to validate.</param>
    /// <returns><c>null</c> when valid; otherwise a concise diagnostic error message.</returns>
    public static string? Validate(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return "LISP expression must not be empty.";
        }

        if (code.Contains('\0'))
        {
            return "LISP expression must not contain NUL bytes.";
        }

        int depth = 0;
        bool inString = false;
        bool escaped = false;
        bool inLineComment = false;
        bool inBlockComment = false;

        for (int i = 0; i < code.Length; i++)
        {
            char c = code[i];

            if (inLineComment)
            {
                if (c == '\r' || c == '\n')
                {
                    inLineComment = false;
                }
                continue;
            }

            if (inBlockComment)
            {
                if (c == '|' && i + 1 < code.Length && code[i + 1] == ';')
                {
                    inBlockComment = false;
                    i++;
                }
                continue;
            }

            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (c == '\\')
                {
                    escaped = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }
                continue;
            }

            if (c == '"')
            {
                inString = true;
                continue;
            }

            if (c == ';')
            {
                if (i + 1 < code.Length && code[i + 1] == '|')
                {
                    inBlockComment = true;
                    i++;
                }
                else
                {
                    inLineComment = true;
                }
                continue;
            }

            if (c == '(')
            {
                depth++;
                if (depth > MaxNestingDepth)
                {
                    return $"LISP expression exceeds maximum parenthesis nesting depth of {MaxNestingDepth}.";
                }
            }
            else if (c == ')')
            {
                depth--;
                if (depth < 0)
                {
                    return "Unmatched closing parenthesis in LISP expression.";
                }
            }
        }

        if (inBlockComment)
        {
            return "Unclosed block comment ';|' in LISP expression.";
        }

        if (inString)
        {
            return "Unclosed string literal in LISP expression.";
        }

        if (depth != 0)
        {
            return "Unclosed opening parenthesis '(' in LISP expression.";
        }

        return null;
    }

    /// <summary>
    /// Escapes a string as a safe AutoLISP double-quoted literal, replacing CR/LF with spaces
    /// and stripping C0 control characters (<c>0x00..0x1F</c>, including NUL, Ctrl+C, and ESC) and DEL (<c>0x7F</c>).
    /// </summary>
    /// <param name="value">Raw string value to format.</param>
    /// <returns>Quoted and escaped AutoLISP string literal.</returns>
    public static string EscapeString(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n':
                case '\r': sb.Append(' '); break;
                default:
                    if (c >= 0x20 && c != 0x7F)
                    {
                        sb.Append(c);
                    }
                    break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }
}
