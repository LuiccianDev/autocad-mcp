namespace AutoCAD.Gateway.Contracts;

/// <summary>
/// Pure lexical validator for AutoLISP expressions sent through the LISP bridge.
/// </summary>
public static class LispSyntax
{
    /// <summary>
    /// Validates that an AutoLISP expression is non-empty, contains no NUL bytes,
    /// and has balanced parentheses, strings, and inline block comments.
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
    /// Builds the AutoCAD command-loop dispatch expression used by <c>LispBridge</c>.
    /// Omits <c>(vl-load-com)</c> unless <paramref name="allowLispCom"/> is explicitly true.
    /// </summary>
    public static string BuildDispatchExpression(string token, bool allowLispCom = false) =>
        "(progn " +
        (allowLispCom ? "(vl-load-com)" : string.Empty) +
        "((lambda (*error* _amcp_ce _amcp_v _amcp_ok)" +
        "(setq _amcp_ce (getvar \"CMDECHO\"))" +
        "(setvar \"CMDECHO\" 0)" +
        $"(setq *error* (function (lambda (msg) (setvar \"CMDECHO\" _amcp_ce) (acad-mcp-err \"{token}\" (if msg (vl-princ-to-string msg) \"AutoLISP error\")) (princ))))" +
        $"(setq _amcp_v (vl-catch-all-apply (function (lambda () (eval (read (acad-mcp-source \"{token}\")))))))" +
        "(setvar \"CMDECHO\" _amcp_ce)" +
        "(if (vl-catch-all-error-p _amcp_v)" +
        $"(acad-mcp-err \"{token}\" (vl-catch-all-error-message _amcp_v))" +
        "(progn " +
        $"(setq _amcp_ok (vl-catch-all-apply (function (lambda () (acad-mcp-ok \"{token}\" _amcp_v)))))" +
        "(if (vl-catch-all-error-p _amcp_ok)" +
        $"(acad-mcp-ok \"{token}\" (vl-princ-to-string _amcp_v))))))" +
        "*error* nil nil nil)(princ))\n";
}
