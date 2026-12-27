using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using PlanViewer.Core.Models;

namespace PlanViewer.Core.Services;

/// <summary>
/// Puts the plan's captured parameter values back into a statement's text (#467).
///
/// <para><b>Why this exists.</b> The statement text in a plan is what SQL Server compiled, not what
/// anyone typed. Under <c>PARAMETERIZATION FORCED</c> the engine rewrites literals into <c>@0</c>,
/// <c>@1</c> … before compiling, so the plan honestly records a statement nobody can run — every
/// parameter is undeclared. The same shape shows up for stored procedure parameters and for
/// <c>sp_executesql</c>. In all three cases the values are sitting in the plan's
/// <c>ParameterList</c>, which the parser already reads into
/// <see cref="PlanStatement.Parameters"/>; nothing was putting them back.</para>
///
/// <para><b>Values arrive pre-quoted.</b> A string is <c>'123456'</c> and stays that way. A number
/// is <c>(5)</c> and loses its wrapper, because <c>(5)</c> pasted into an <c>IN</c> list is not
/// what anyone means. A uniqueidentifier is <c>{guid'…'}</c>, which is showplan notation and not
/// T-SQL at all.</para>
/// </summary>
public static class ParameterSubstitution
{
    /// <summary>
    /// Rewrites <paramref name="statementText"/> with every parameter that has a value in
    /// <paramref name="parameters"/> replaced by that value.
    ///
    /// <para>Runtime values win over compiled values: the compiled value is what the plan was built
    /// for, the runtime value is what the execution being looked at actually passed, and the point
    /// of copying a statement out is to run the case in front of you.</para>
    ///
    /// <para>Parameters in the list that never appear in the text are ignored, and names in the text
    /// with no value in the list are left alone — a plan with <c>OPTION(RECOMPILE)</c> or local
    /// variables carries names without values, and inventing something there would be worse than
    /// leaving the name visible.</para>
    ///
    /// <para>A value whose literal is not of the parameter's declared type is written as a CAST to that
    /// type (see <see cref="Typed"/>), except where T-SQL takes only a literal.</para>
    ///
    /// <para>A procedure's header is dropped when the statement behind it gets a value: with it, the text
    /// would create the procedure and not run the statement. A function's or trigger's text comes back as
    /// it was, because its statement cannot run outside it. The BEGIN, ELSE and END words of the blocks around
    /// a statement go in the same way (see <see cref="WithoutBlockWords"/>).</para>
    ///
    /// <para>A value holding a backslash before a line break is written as
    /// <see cref="KeepBackslashBreaks"/> says, so the text then differs from the value the plan
    /// recorded, and the server reads the recorded one.</para>
    /// </summary>
    public static ParameterSubstitutionResult Apply(
        string? statementText,
        IReadOnlyList<PlanParameter>? parameters)
    {
        if (string.IsNullOrEmpty(statementText))
            return new ParameterSubstitutionResult(statementText ?? "", 0);

        var values = BuildValueLookup(parameters);
        if (values.Count == 0)
            return new ParameterSubstitutionResult(statementText, 0);

        /* A plan from the plan cache or Query Store keeps an sp_executesql statement's declaration
           list in front of it: "(@p1 int, @p2 int)SELECT …". The names in that list declare the
           parameters, they do not read them. Substituted, they became "(10 int, 20 int)SELECT …",
           which is neither the plan's text nor runnable. So only the statement after the list gets
           values, and when it gets any, the list is dropped: this text is meant to run, and a
           declaration list is not T-SQL on its own. Nothing substituted leaves the text as it was.
           A list that never closes is text the plan cut off at 4,000 characters inside the list,
           so there is no statement to put values into. */
        var bodyStart = DeclarationListEnd(statementText);
        if (bodyStart < 0)
            return new ParameterSubstitutionResult(statementText, 0);

        if (bodyStart == 0 && FindModuleHeader(statementText) is { } header)
        {
            // A header with no end is one the plan cut off, so no statement follows it.
            if (!header.IsProcedure || header.End < 0)
                return new ParameterSubstitutionResult(statementText, 0);
            bodyStart = header.End;
        }

        var text = WithoutBlockWords(bodyStart == 0 ? statementText : statementText[bodyStart..].TrimStart());

        /* One fact about the whole statement, settled up front: inside an EXEC statement, every
           token sitting to the left of an "=" is an assignment target — the return-status variable
           or a named argument's name — because EXEC grammar has no other use for "=" at all. A
           per-token back-scan cannot see this for the FIRST named argument (what precedes it is
           the procedure name, not a keyword), which is how "EXEC dbo.p @debug = @debug" got its
           left-hand side substituted into "EXEC dbo.p 1 = @debug". */
        var tokens = Tokenize(text);
        var assignsThroughEquals = StatementLeadsWithExec(text, tokens);

        var sb = new StringBuilder(text.Length);
        var substitutions = 0;
        var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hints = FindOptimizeForHints(text, tokens);
        var literalOnly = FindLiteralOnlySpans(text, tokens);
        var lengthMatters = LengthMatters(tokens);
        var i = 0;

        while (i < text.Length)
        {
            var c = text[i];

            /* Regions where an @name is text, not a parameter. A string literal is the case that
               matters in practice — LIKE 'kexin%' sits right next to the parameters in the #466
               repro — but a delimited identifier can hold anything, and a comment is not code. */
            if (c == '\'' || c == '"')
            {
                i = CopyDelimited(text, i, c, c, sb);
                continue;
            }

            if (c == '[')
            {
                i = CopyDelimited(text, i, '[', ']', sb);
                continue;
            }

            if (c == '-' && i + 1 < text.Length && text[i + 1] == '-')
            {
                i = CopyLineComment(text, i, sb);
                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i = CopyBlockComment(text, i, sb);
                continue;
            }

            /* A whole token, or nothing. "@1" inside "@11" is a different parameter, and "@0" at the
               tail of an identifier such as "t@0" is part of that identifier. The scan below claims
               the longest run of identifier characters, which handles the first; the preceding
               character is checked here, which handles the second. */
            if (c == '@' && !IsIdentifierPart(i > 0 ? text[i - 1] : '\0'))
            {
                var end = i + 1;
                while (end < text.Length && IsIdentifierPart(text[end]))
                    end++;

                var token = text[i..end];
                /* The left side of an OPTIMIZE FOR pair names a variable and the right side is
                   already a constant, so nothing in the list takes a value (#812). */
                if (values.TryGetValue(token, out var captured)
                    && !hints.Exists(h => i > h.ListStart && i < h.ListEnd)
                    && !IsAssignmentTarget(text, i, end, assignsThroughEquals))
                {
                    var value = assignsThroughEquals || literalOnly.Exists(span => i >= span.Start && i < span.End)
                        ? captured.Literal
                        : Typed(captured.Literal, captured.DataType, lengthMatters);

                    /* A minus sign directly in front of a negative value would make "--", which
                       starts a comment and takes the rest of the line with it ("b-@p1" with -5).
                       Only that case gets parentheses: an EXEC argument must be a constant, and
                       "(-5)" is not one. */
                    if (value.StartsWith('-') && i > 0 && text[i - 1] == '-')
                        sb.Append('(').Append(value).Append(')');
                    else
                        sb.Append(value);
                    substitutions++;
                    replaced.Add(token);
                }
                else
                {
                    sb.Append(token);
                }

                i = end;
                continue;
            }

            sb.Append(c);
            i++;
        }

        if (substitutions == 0)
            return new ParameterSubstitutionResult(statementText, 0);

        /* With the declaration list or the procedure header gone, no parameter it named is declared any more, whether or
           not the statement read it (#817). */
        if (bodyStart > 0)
            replaced.UnionWith(FindVariableNames(statementText[..bodyStart]));

        return new ParameterSubstitutionResult(CommentOutOptimizeFor(sb.ToString(), replaced), substitutions);
    }

    private readonly record struct Token(int Start, int End, string Text)
    {
        public bool Is(string word) => Text.Equals(word, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A procedure, function or trigger header at the start of a text: the @names it declares, and where the
    /// statement behind it starts, or -1 when the text ends inside the header.
    /// </summary>
    internal sealed record ModuleHeader(bool IsProcedure, int End, List<string> Names);

    /// <summary>
    /// The header that <paramref name="text"/> opens with, as the first statement of a cached module plan does.
    /// Null for any other text. The header ends at the AS after its parameters, for a function also at BEGIN or
    /// RETURN. The block words that open the body go with it, because their END belongs to a later statement.
    /// </summary>
    internal static ModuleHeader? FindModuleHeader(string text)
    {
        var tokens = Tokenize(text);
        if (tokens.Count < 2 || !(tokens[0].Is("CREATE") || tokens[0].Is("ALTER")))
            return null;

        var kind = tokens[1].Is("OR") && tokens.Count > 3 ? tokens[3] : tokens[1];
        var isProcedure = kind.Is("PROC") || kind.Is("PROCEDURE");
        if (!isProcedure && !kind.Is("FUNCTION") && !kind.Is("TRIGGER"))
            return null;

        // "@d int = @@DATEFIRST" declares @d only: what follows the = is its default.
        bool IsDeclaredName(int at) => tokens[at].Text.StartsWith('@') && tokens[at - 1].Text != "=";

        var names = new List<string>();
        var depth = 0;
        for (var t = 2; t < tokens.Count; t++)
        {
            if (IsDeclaredName(t))
                names.Add(tokens[t].Text);
            else if (tokens[t].Text == "(")
                depth++;
            else if (tokens[t].Text == ")")
                depth--;
            else if (depth != 0)
                continue;
            else if (tokens[t].Is("BEGIN") || tokens[t].Is("RETURN"))
                return new ModuleHeader(isProcedure, tokens[t].Start, names);
            else if (tokens[t].Is("AS")
                // Not "@a AS int" or "WITH EXECUTE AS OWNER".
                && !IsDeclaredName(t - 1) && !tokens[t - 1].Is("EXECUTE") && !tokens[t - 1].Is("EXEC"))
            {
                return new ModuleHeader(isProcedure, tokens[StatementStart(tokens, t + 1) - 1].End, names);
            }
        }

        return new ModuleHeader(isProcedure, -1, names);
    }

    /* After BEGIN or END, these make it a statement of its own and not the edge of a block. */
    private static readonly HashSet<string> NotABlock = new(StringComparer.OrdinalIgnoreCase)
        { "TRAN", "TRANSACTION", "DISTRIBUTED", "DIALOG", "CONVERSATION" };

    private static bool IsBlockWord(List<Token> tokens, int at, string word) =>
        tokens[at].Is(word) && !(at + 1 < tokens.Count && NotABlock.Contains(tokens[at + 1].Text));

    /// <summary>
    /// The first token at or after <paramref name="from"/> that is not a semicolon or a word of a block:
    /// ELSE, BEGIN and END, with TRY, CATCH or ATOMIC WITH (...) behind them.
    /// </summary>
    private static (int At, bool CrossedBlockWord) SkipBlockWords(List<Token> tokens, int from)
    {
        var crossed = false;
        var at = from;
        while (at < tokens.Count)
        {
            if (tokens[at].Text == ";")
            {
                at++;
                continue;
            }

            if (!tokens[at].Is("ELSE") && !IsBlockWord(tokens, at, "BEGIN") && !IsBlockWord(tokens, at, "END"))
                break;

            crossed = true;
            var isElse = tokens[at++].Is("ELSE");
            if (isElse || at == tokens.Count)
                continue;

            if (tokens[at].Is("TRY") || tokens[at].Is("CATCH"))
            {
                at++;
            }
            else if (tokens[at].Is("ATOMIC"))
            {
                while (at < tokens.Count && tokens[at].Text != ")")
                    at++;
                at = Math.Min(at + 1, tokens.Count);
            }
        }

        return (at, crossed);
    }

    /// <summary>
    /// Where the statement at <paramref name="from"/> starts behind the block words that the plan records in
    /// front of it. <paramref name="from"/> itself when there are none, when nothing follows them, and when
    /// the text also holds the END of such a block.
    /// </summary>
    private static int StatementStart(List<Token> tokens, int from)
    {
        var (start, crossed) = SkipBlockWords(tokens, from);
        if (!crossed || start == tokens.Count)
            return from;

        var open = 0;
        for (var t = start; t < tokens.Count; t++)
        {
            if (tokens[t].Is("CASE") || IsBlockWord(tokens, t, "BEGIN"))
                open++;
            else if (IsBlockWord(tokens, t, "END") && --open < 0)
                return from;
        }

        return start;
    }

    /// <summary>
    /// <paramref name="text"/> without the words of the blocks around the statement, which the plan records in
    /// front of it and which cannot run without the rest of the block. The text as it is when there are none.
    /// </summary>
    internal static string WithoutBlockWords(string text)
    {
        var tokens = Tokenize(text);
        var start = StatementStart(tokens, 0);
        return start == 0 ? text : text[tokens[start].Start..];
    }

    /// <summary>
    /// Whether every BEGIN and CASE of a batch has its END, and no END or ELSE stands without its own. The END
    /// that closes the last block of a batch belongs to no statement, so a plan does not hold it.
    /// </summary>
    internal static bool BlocksClose(string batch)
    {
        var tokens = Tokenize(batch);
        var first = tokens.FindIndex(t => t.Text != ";");
        if (first >= 0 && tokens[first].Is("ELSE"))
            return false;

        var open = 0;
        for (var t = 0; t < tokens.Count; t++)
        {
            if (tokens[t].Is("CASE") || IsBlockWord(tokens, t, "BEGIN"))
                open++;
            else if (IsBlockWord(tokens, t, "END") && --open < 0)
                return false;
        }

        return open == 0;
    }

    /// <summary>
    /// Whether the statement holds something that reads a string's declared length: ISNULL, UNION, UNPIVOT, or
    /// SELECT ... INTO, which gives it to the new column. The INTO of any other statement does not.
    /// </summary>
    private static bool LengthMatters(List<Token> tokens)
    {
        var depth = 0;
        var selects = false;
        foreach (var token in tokens)
        {
            if (token.Is("ISNULL") || token.Is("UNION") || token.Is("UNPIVOT"))
                return true;

            if (token.Text == "(")
                depth++;
            else if (token.Text == ")")
                depth--;
            else if (depth != 0)
                continue;
            else if (token.Is("SELECT"))
                selects = true;
            else if (token.Is("INSERT") || token.Is("UPDATE") || token.Is("DELETE") || token.Is("MERGE")
                || token.Is("FETCH") || token.Is("RECEIVE"))
                selects = false;
            else if (selects && token.Is("INTO"))
                return true;
        }

        return false;
    }

    /* Their arguments can be a literal or a variable, never an expression. */
    private static readonly HashSet<string> LiteralOnlyCalls = new(StringComparer.OrdinalIgnoreCase)
    {
        "CONTAINS", "FREETEXT", "CONTAINSTABLE", "FREETEXTTABLE", "CHANGETABLE",
        "SEMANTICKEYPHRASETABLE", "SEMANTICSIMILARITYTABLE", "SEMANTICSIMILARITYDETAILSTABLE"
    };

    private static readonly HashSet<string> ExecEnds = new(StringComparer.OrdinalIgnoreCase)
        { ";", "SELECT", "INSERT", "UPDATE", "DELETE", "MERGE", "DECLARE", "SET", "IF", "WHILE", "BEGIN", "END" };

    /// <summary>
    /// The parts of a statement where T-SQL takes a literal or a variable but no expression, so a value
    /// cannot be written as a CAST there.
    /// </summary>
    private static List<(int Start, int End)> FindLiteralOnlySpans(string text, List<Token> tokens)
    {
        var spans = new List<(int, int)>();

        void AddThrough(int first, int last) =>
            spans.Add((tokens[first].Start, last < tokens.Count ? tokens[last].End : text.Length));

        // The index of the parenthesis that closes the one at open, and of the last comma directly inside it.
        (int Close, int Comma) Closing(int open)
        {
            var depth = 0;
            var comma = open;
            for (var t = open; t < tokens.Count; t++)
            {
                if (tokens[t].Text == "(")
                    depth++;
                else if (tokens[t].Text == ")" && --depth == 0)
                    return (t, comma);
                else if (tokens[t].Text == "," && depth == 1)
                    comma = t;
            }

            return (tokens.Count, comma);
        }

        var lead = SkipBlockWords(tokens, 0).At;
        for (var t = 0; t + 1 < tokens.Count; t++)
        {
            var called = tokens[t + 1].Text == "(";
            if (called && LiteralOnlyCalls.Contains(tokens[t].Text))
            {
                AddThrough(t, Closing(t + 1).Close);
            }
            else if (called && (tokens[t].Is("STRING_AGG") || tokens[t].Is("OPENJSON")))
            {
                // The separator, and the path, which SQL Server 2016 takes only as a literal or a variable.
                var (close, separator) = Closing(t + 1);
                if (separator > t + 1)
                    AddThrough(separator, close);
            }
            else if (tokens[t].Is("SYSTEM_TIME") && t > 0 && tokens[t - 1].Is("FOR")
                && !tokens[t + 1].Is("ALL"))
            {
                // AS OF a, FROM a TO b, BETWEEN a AND b, CONTAINED IN (a, b)
                AddThrough(t, t + (tokens[t + 1].Is("AS") ? 3 : tokens[t + 1].Is("CONTAINED") ? 7 : 4));
            }
            else if (tokens[t].Is("ABSOLUTE") || tokens[t].Is("RELATIVE"))
            {
                AddThrough(t, t + 1);
            }
            else if (tokens[t].Is("RECEIVE") && (t == lead || tokens[t - 1].Text == ";" || (t > 1 && tokens[t - 2].Is("WAITFOR"))))
            {
                AddThrough(t, tokens.Count);
            }
            else if (tokens[t].Is("EXEC") || tokens[t].Is("EXECUTE"))
            {
                var end = t + 1;
                while (end < tokens.Count && !ExecEnds.Contains(tokens[end].Text))
                    end++;
                AddThrough(t, end);
            }
        }

        return spans;
    }

    /* The types CAST can name in any database. A type of the user's own exists only in its database. */
    private static readonly Regex SystemType = new(
        @"\A(?:sys\.)?(?<name>bigint|int|smallint|tinyint|bit|decimal|numeric|money|smallmoney|float|real"
        + @"|date|time|datetime|datetime2|smalldatetime|datetimeoffset|char|varchar|text|nchar|nvarchar|ntext"
        + @"|binary|varbinary|image|uniqueidentifier|xml|sql_variant|hierarchyid|geometry|geography"
        + @"|timestamp|rowversion|sysname|json|vector)"
        + @"(?: *\( *(?<size>max|[0-9]+)(?: *, *(?<scale>[0-9]+|float16|float32))? *\))?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// The literal as it is when it already has the parameter's type, and otherwise in a CAST to that type.
    /// A string or binary literal is as long as its value, not as the parameter:
    /// <paramref name="lengthMatters"/> says that the statement holds something that reads the length, such
    /// as ISNULL, which cuts its second argument to the first one's.
    /// </summary>
    private static string Typed(string literal, string dataType, bool lengthMatters)
    {
        var type = SystemType.Match(dataType);
        return !type.Success || HasType(literal, type, lengthMatters) ? literal : $"CAST({literal} AS {dataType})";
    }

    private static bool HasType(string literal, Match type, bool lengthMatters)
    {
        var size = type.Groups["size"].Value;
        bool HasLength(int length) =>
            !size.Equals("max", StringComparison.OrdinalIgnoreCase)
            && (!lengthMatters || size == length.ToString(CultureInfo.InvariantCulture));

        switch (type.Groups["name"].Value.ToLowerInvariant())
        {
            case "int":
                return int.TryParse(literal, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);
            case "float":
                return size.Length == 0 && Regex.IsMatch(literal, @"\A-?[0-9][0-9.]*[eE]");
            case "money":
                return literal.Contains('$') && literal[0] != '\'' && literal[0] != 'N';
            case "decimal" or "numeric":
                var number = Regex.Match(literal, @"\A-?0*(?<whole>[0-9]*)\.(?<fraction>[0-9]*)\z");
                var scale = number.Groups["fraction"].Length;
                var precision = Math.Max(1, number.Groups["whole"].Length + scale);
                return number.Success
                    && size == precision.ToString(CultureInfo.InvariantCulture)
                    && type.Groups["scale"].Value == scale.ToString(CultureInfo.InvariantCulture);
            case "varchar":
                return literal[0] == '\'' && HasLength(literal[1..^1].Replace("''", "'").Length);
            case "nvarchar":
                return literal.StartsWith("N'", StringComparison.Ordinal)
                    && HasLength(literal[2..^1].Replace("''", "'").Length);
            case "varbinary":
                return literal.StartsWith("0x", StringComparison.Ordinal) && HasLength((literal.Length - 1) / 2);
            default:
                return false;
        }
    }

    private static readonly Regex DateAndTime = new(
        @"\A'([0-9]{4}-[0-9]{2}-[0-9]{2}) ([0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,3})?)'\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// The literal for a datetime or smalldatetime value, with a T between its date and its time. The plan
    /// writes a space there, and SQL Server then reads the day and the month by the login's DATEFORMAT. The
    /// newer types read the plan's form the same way under every setting, so theirs stays as it is.
    /// </summary>
    internal static string LanguageSafe(string literal, string dataType) =>
        dataType.Equals("datetime", StringComparison.OrdinalIgnoreCase)
        || dataType.Equals("smalldatetime", StringComparison.OrdinalIgnoreCase)
            ? DateAndTime.Replace(literal, "'$1T$2'")
            : literal;

    /// <summary>
    /// One <c>OPTIMIZE FOR (…)</c> hint: the token index of <c>OPTIMIZE</c> and of the list's
    /// closing parenthesis (-1 when the text ends inside the list), and the list's span.
    /// </summary>
    private readonly record struct OptimizeForHint(int First, int Close, int ListStart, int ListEnd);

    /// <summary>
    /// The words, delimited regions and punctuation of a statement, without whitespace and comments.
    /// </summary>
    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var skipped = new StringBuilder();
        var i = 0;

        while (i < text.Length)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            skipped.Clear();

            if (char.IsWhiteSpace(c))
            {
                i++;
            }
            else if (c == '-' && next == '-')
            {
                i = CopyLineComment(text, i, skipped);
            }
            else if (c == '/' && next == '*')
            {
                i = CopyBlockComment(text, i, skipped);
            }
            else
            {
                var end = i + 1;
                if (c == '\'' || c == '"')
                {
                    end = CopyDelimited(text, i, c, c, skipped);
                }
                else if (c == '[')
                {
                    end = CopyDelimited(text, i, '[', ']', skipped);
                }
                else if (IsIdentifierPart(c))
                {
                    while (end < text.Length && IsIdentifierPart(text[end]))
                        end++;
                }

                tokens.Add(new Token(i, end, text[i..end]));
                i = end;
            }
        }

        return tokens;
    }

    /// <summary>
    /// The <c>OPTIMIZE FOR (…)</c> hints in a statement. <c>OPTIMIZE FOR UNKNOWN</c> has no list and
    /// is not one of them.
    /// </summary>
    private static List<OptimizeForHint> FindOptimizeForHints(string text, List<Token> tokens)
    {
        var hints = new List<OptimizeForHint>();

        for (var t = 0; t + 2 < tokens.Count; t++)
        {
            if (!tokens[t].Text.Equals("OPTIMIZE", StringComparison.OrdinalIgnoreCase)
                || !tokens[t + 1].Text.Equals("FOR", StringComparison.OrdinalIgnoreCase)
                || tokens[t + 2].Text != "(")
                continue;

            var depth = 0;
            var close = -1;
            for (var j = t + 2; j < tokens.Count && close < 0; j++)
            {
                if (tokens[j].Text == "(")
                    depth++;
                else if (tokens[j].Text == ")" && --depth == 0)
                    close = j;
            }

            hints.Add(new OptimizeForHint(
                t, close, tokens[t + 2].Start, close < 0 ? text.Length : tokens[close].Start));
        }

        return hints;
    }

    /// <summary>
    /// The variables that an <c>OPTIMIZE FOR (…)</c> list gives <c>UNKNOWN</c>, in the order they are named. A plan
    /// has no compiled value for one of them. <c>OPTIMIZE FOR UNKNOWN</c> has no list and names none.
    /// </summary>
    internal static List<string> OptimizeForUnknownNames(string? text) => OptimizeForNames(text, givenUnknown: true);

    /// <summary>
    /// The variables that an <c>OPTIMIZE FOR (…)</c> list gives a value of its own, as in <c>(@p = 4)</c>. That value is
    /// the compiled one because the query asks for it. A list that the plan cut off names none.
    /// </summary>
    internal static List<string> OptimizeForValueNames(string? text) => OptimizeForNames(text, givenUnknown: false);

    /// <summary>
    /// Whether a runtime value that differs from the compiled one can be parameter sniffing, by the parameter's name: not
    /// for a parameter that <see cref="OptimizeForValueNames"/> gives.
    /// </summary>
    internal static Func<string, bool> CanBeSniffed(string? text)
    {
        var given = OptimizeForValueNames(text);
        return name => !given.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Why the statement's text cannot show whether a hint gave the compiled value of the parameter
    /// <paramref name="name"/>, or null when it can. A plan guide or a Query Store hint leaves no trace in the text, and
    /// the plan cuts a long text before its OPTION clause.
    /// </summary>
    /// <param name="hasFullText">Whether the hints were read from the whole statement, as <see cref="HintText"/> says.</param>
    internal static string? SniffingDoubt(PlanStatement statement, string name, bool hasFullText)
    {
        if (!string.IsNullOrEmpty(statement.PlanGuideName))
            return $"The plan guide {statement.PlanGuideName} may have given the compiled value.";

        if (OptimizeForValueNames(statement.QueryStoreStatementHintText).Contains(name, StringComparer.OrdinalIgnoreCase))
            return $"The Query Store hint {Regex.Replace(statement.QueryStoreStatementHintText!.Trim(), @"\s+", " ")} may have given the compiled value.";

        return statement.IsTextTruncated && !hasFullText
            ? "The plan has only the start of the query text, so a hint that gave the compiled value may be missing."
            : null;
    }

    /// <summary>
    /// The text to read the statement's hints from, and whether it is the whole statement. A text that the plan cut is
    /// taken from <paramref name="fullText"/>, the query the plan was captured from, when the statement can be told
    /// apart there. Otherwise it is the plan's copy.
    /// </summary>
    internal static (string Text, bool IsWhole) HintText(PlanStatement statement, string? fullText)
    {
        if (!statement.IsTextTruncated)
            return (statement.StatementText, true);

        return fullText != null && WholeStatement(fullText, statement.StatementText.Trim()) is { } whole
            ? (whole, true)
            : (statement.StatementText, false);
    }

    /// <summary>
    /// The statement in <paramref name="text"/> that starts with <paramref name="copy"/>, up to its end. Null when the
    /// copy is not there, is there twice, or is inside a literal or a comment, and when another statement follows with
    /// no semicolon between them, because a hint behind it can belong to either.
    /// </summary>
    private static string? WholeStatement(string text, string copy)
    {
        int start = -1, copyEnd = -1;
        for (var at = text.IndexOf(copy[0]); at >= 0; at = text.IndexOf(copy[0], at + 1))
        {
            var end = EndOfCopy(text, at, copy);
            if (end < 0)
                continue;
            if (start >= 0)
                return null;
            (start, copyEnd) = (at, end);
        }

        if (start < 0)
            return null;

        var tokens = Tokenize(text);
        var first = tokens.FindIndex(t => t.End > start);
        if (first < 0 || tokens[first].Start < start || tokens[first].Start >= copyEnd)
            return null;

        var depth = 0;
        var inOption = false;
        // A WITH list and an INSERT have a statement word of their own still to come.
        var wordAhead = tokens[first].Is("WITH");
        for (var t = first; t < tokens.Count; t++)
        {
            var token = tokens[t];
            if (token.Text == "(")
            {
                depth++;
            }
            else if (token.Text == ")")
            {
                // The OPTION clause is the last one of a statement.
                if (--depth == 0 && inOption)
                    return text[start..token.End];
            }
            else if (depth != 0)
            {
                continue;
            }
            else if (token.Text == ";" && token.Start >= copyEnd)
            {
                return text[start..token.Start];
            }
            else if (token.Is("OPTION") && t + 1 < tokens.Count && tokens[t + 1].Text == "(")
            {
                inOption = true;
            }
            else if (token.Is("VALUES"))
            {
                wordAhead = false;
            }
            else if (StatementWords.Contains(token.Text)
                     && !(token.Is("MERGE") && t + 1 < tokens.Count && tokens[t + 1].Is("JOIN")))
            {
                if (token.Start >= copyEnd && !wordAhead && !BeforeAnotherPart.Contains(tokens[t - 1].Text))
                    return null;
                wordAhead = token.Is("INSERT");
            }
        }

        return text[start..];
    }

    /// <summary>The words that start a statement that can have hints.</summary>
    private static readonly HashSet<string> StatementWords = new(StringComparer.OrdinalIgnoreCase)
        { "SELECT", "INSERT", "UPDATE", "DELETE", "MERGE" };

    /// <summary>The words after which one of <see cref="StatementWords"/> goes on with the same statement.</summary>
    private static readonly HashSet<string> BeforeAnotherPart = new(StringComparer.OrdinalIgnoreCase)
        { "UNION", "ALL", "EXCEPT", "INTERSECT", "THEN" };

    /// <summary>Where <paramref name="copy"/> ends in <paramref name="text"/> when it starts at <paramref name="at"/>,
    /// any whitespace equal to any other, or -1 when it does not.</summary>
    private static int EndOfCopy(string text, int at, string copy)
    {
        var i = 0;
        while (i < copy.Length)
        {
            if (at >= text.Length)
                return -1;

            if (char.IsWhiteSpace(copy[i]) && char.IsWhiteSpace(text[at]))
            {
                while (i < copy.Length && char.IsWhiteSpace(copy[i]))
                    i++;
                while (at < text.Length && char.IsWhiteSpace(text[at]))
                    at++;
            }
            else if (copy[i++] != text[at++])
            {
                return -1;
            }
        }

        return at;
    }

    private static List<string> OptimizeForNames(string? text, bool givenUnknown)
    {
        var names = new List<string>();
        if (string.IsNullOrEmpty(text) || !text.Contains("OPTIMIZE", StringComparison.OrdinalIgnoreCase))
            return names;

        var tokens = Tokenize(text);
        foreach (var (first, close, _, _) in FindOptimizeForHints(text, tokens))
        {
            // An item is "@name UNKNOWN" or "@name = value". A list that never closes is read to where the text ends
            // for UNKNOWN; its last value can be cut, so it gives none.
            if (close < 0 && !givenUnknown)
                continue;

            var end = close < 0 ? tokens.Count : close;
            for (var t = first + 3; t + 1 < end; t++)
            {
                if (tokens[t].Text.StartsWith('@')
                    && tokens[t + 1].Text.Equals(givenUnknown ? "UNKNOWN" : "=", StringComparison.OrdinalIgnoreCase)
                    && !names.Contains(tokens[t].Text, StringComparer.OrdinalIgnoreCase))
                    names.Add(tokens[t].Text);
            }
        }

        return names;
    }

    /// <summary>Comments out each <c>OPTIMIZE FOR</c> item whose variable the text no longer has, which
    /// would be error 137 or 322 (#812, #817). A hint with no item left goes whole, with the comma or the
    /// <c>OPTION</c> clause that would otherwise be left broken.</summary>
    private static string CommentOutOptimizeFor(string text, HashSet<string> gone)
    {
        var tokens = Tokenize(text);
        var hints = FindOptimizeForHints(text, tokens);

        // Last first, and the text is read again after each one: two hints side by side share a comma.
        for (var h = hints.Count - 1; h >= 0; h--)
        {
            var (first, close, _, _) = hints[h];
            if (close < 0)
                continue;

            // The list's items as token ranges. A value is one literal, so every comma separates two.
            var items = new List<(int First, int Last)>();
            var itemFirst = first + 3;
            for (var t = itemFirst; t <= close; t++)
            {
                if (t < close && tokens[t].Text != ",")
                    continue;

                if (t > itemFirst)
                    items.Add((itemFirst, t - 1));
                itemFirst = t + 1;
            }

            bool IsGone(int item) => gone.Contains(tokens[items[item].First].Text);

            var goneCount = 0;
            for (var item = 0; item < items.Count; item++)
                goneCount += IsGone(item) ? 1 : 0;

            if (goneCount == 0)
                continue;

            if (goneCount < items.Count)
            {
                /* Each run of gone items goes with the comma after it, and the run that ends the
                   list with the comma before it. Last run first, so the positions in front hold. */
                for (var last = items.Count - 1; last >= 0; last--)
                {
                    if (!IsGone(last))
                        continue;

                    var from = last;
                    while (from > 0 && IsGone(from - 1))
                        from--;

                    text = last == items.Count - 1
                        ? CommentOut(text, tokens[items[from].First - 1].Start, tokens[items[last].Last].End)
                        : CommentOut(text, tokens[items[from].First].Start, tokens[items[last].Last + 1].End);
                    last = from;
                }
            }
            else
            {
                var before = first > 0 ? tokens[first - 1].Text : "";
                var after = close + 1 < tokens.Count ? tokens[close + 1].Text : "";

                if (after == ",")
                    text = CommentOut(text, tokens[first].Start, tokens[close + 1].End);
                else if (before == ",")
                    text = CommentOut(text, tokens[first - 1].Start, tokens[close].End);
                else if (before == "(" && after == ")" && first > 1
                    && tokens[first - 2].Text.Equals("OPTION", StringComparison.OrdinalIgnoreCase))
                    text = CommentOut(text, tokens[first - 2].Start, tokens[close + 1].End);
                else
                    continue;
            }

            tokens = Tokenize(text);
            hints = FindOptimizeForHints(text, tokens);
            h = hints.Count;
        }

        return text;
    }

    /// <summary>
    /// Puts a block comment around a span. A comment marker inside it, in a string value for
    /// instance, would end the comment early or open one that never ends.
    /// </summary>
    private static string CommentOut(string text, int start, int end)
    {
        var span = text[start..end].Replace("*/", "* /").Replace("/*", "/ *");
        return text[..start] + "/* " + span + " */" + text[end..];
    }

    /// <summary>
    /// Where the statement starts in text that opens with an <c>sp_executesql</c> declaration list,
    /// such as <c>(@p1 int, @p2 decimal(18,2))SELECT …</c>. Returns 0 when the text has no list,
    /// and -1 when the list never closes: a plan cuts statement text off at 4,000 characters, and
    /// the declarations for a long IN list can fill all of them. The list ends at the parenthesis
    /// that closes its first one, so the parentheses of a type are counted, not taken for the end.
    /// A statement cannot begin with <c>(@</c>, so that opening always means a list.
    /// <c>ReproScriptBuilder</c> strips the list with this too. (The web project compiles this
    /// file without it, so the name is not a cref.)
    /// </summary>
    internal static int DeclarationListEnd(string text)
    {
        var i = 0;
        while (i < text.Length && char.IsWhiteSpace(text[i]))
            i++;

        if (i + 1 >= text.Length || text[i] != '(' || text[i + 1] != '@')
            return 0;

        var depth = 0;
        for (; i < text.Length; i++)
        {
            if (text[i] == '(')
                depth++;
            else if (text[i] == ')' && --depth == 0)
                return i + 1;
        }

        return -1; // the list never closes: the text was cut off inside it
    }

    private static readonly HashSet<string> SelectModifiers =
        new(StringComparer.OrdinalIgnoreCase) { "DISTINCT", "ALL", "TOP", "PERCENT", "WITH", "TIES" };

    /// <summary>
    /// True when the parameter token spanning <paramref name="start"/> to <paramref name="end"/> is
    /// being assigned TO rather than read from, in which case its value must not be written over it.
    ///
    /// <para><b>Why (#482).</b> <c>SELECT @job_name = name, @owner_sid = owner_sid FROM …</c> is a
    /// real committed plan, and its ParameterList records both of those variables with a compiled
    /// value of <c>NULL</c>. Substituted blindly it reads <c>SELECT NULL = name, NULL = owner_sid</c>
    /// — not merely unrunnable but quietly misleading, because it now looks like a comparison. That
    /// mattered less while substitution was something you asked for on the clipboard; #482 makes it
    /// what the advice, the exports and the MCP tools show by default.</para>
    ///
    /// <para>The lead-ins recognised: <c>SELECT @a = …</c> and <c>SET @a = …</c>, with one balanced
    /// parenthesized group tolerated between the keyword and the target so <c>SELECT TOP (1) @a =
    /// …</c> is the assignment it is, as are <c>SELECT TOP 1 @a = …</c> and every compound operator
    /// (<c>@a += …</c>); the second and later items of either list, via the comma; any
    /// token in front of an <c>=</c> when the statement is an EXEC
    /// (<paramref name="assignsThroughEquals"/> — see <see cref="StatementLeadsWithExec"/>); and
    /// <c>FETCH … INTO @a, @b</c>, which assigns with no <c>=</c> anywhere. A parameter on the right
    /// of an <c>=</c> is a read and is left to be substituted, and so is one followed by <c>&gt;=</c>,
    /// <c>&lt;=</c>, <c>&lt;&gt;</c> or <c>!=</c>, since the scan forward from the token meets that
    /// operator's first character rather than the <c>=</c>.</para>
    /// </summary>
    private static bool IsAssignmentTarget(string text, int start, int end, bool assignsThroughEquals)
    {
        var forward = end;
        while (forward < text.Length && char.IsWhiteSpace(text[forward]))
            forward++;

        /* "@a += x" and the other compound operators only ever assign (#812). */
        if (forward + 1 < text.Length
            && "+-*/%&|^".Contains(text[forward])
            && text[forward + 1] == '=')
            return true;

        var followedByLoneEquals =
            forward < text.Length
            && text[forward] == '='
            && !(forward + 1 < text.Length && text[forward + 1] == '=');

        /* FETCH ... INTO @a, @b assigns without any "=": what follows the token is a comma or the
           end of the statement, so the forward scan has nothing to find and the question is
           answered entirely by what leads the list. Checked only on the no-equals path — "INTO
           @a =" is not a shape T-SQL has — which keeps every "=" case on the scans below. */
        if (!followedByLoneEquals)
            return IsFetchIntoTarget(text, start);

        /* EXEC @rc = dbo.proc, and the FIRST named argument of EXEC dbo.p @debug = @debug. The
           back-scan below cannot see either (what precedes them is a procedure name, not SELECT
           or SET), but EXEC grammar has no reads-then-"=" shape at all, so inside one the "="
           alone settles it. Later named arguments were already caught by the comma rule; this
           makes the first one match its siblings. */
        if (assignsThroughEquals)
            return true;

        var back = start - 1;
        while (back >= 0 && char.IsWhiteSpace(text[back]))
            back--;

        if (back < 0)
            return false;

        /* "SELECT @a = x, @b = y" — everything after the first comma is still a select list. */
        if (text[back] == ',')
            return true;

        /* Walk back over what can stand between SELECT and its first target: DISTINCT or ALL,
           and TOP with its count, bare ("TOP 1", "TOP @n") or in parentheses, then PERCENT and
           WITH TIES (#812). Anything else in front of the target means it is read, not assigned. */
        while (true)
        {
            while (back >= 0 && char.IsWhiteSpace(text[back]))
                back--;

            if (back < 0)
                return false;

            // TOP's parenthesized count, skipped as one balanced unit.
            if (text[back] == ')')
            {
                var depth = 0;
                while (back >= 0)
                {
                    if (text[back] == ')')
                    {
                        depth++;
                    }
                    else if (text[back] == '(' && --depth == 0)
                    {
                        back--;
                        break;
                    }

                    back--;
                }

                /* Unbalanced means truncated statement text. With no way to tell what leads in,
                   stay on the substitute side. */
                if (depth != 0)
                    return false;

                continue;
            }

            var word = ReadWordEndingAt(text, ref back);
            if (word.Length == 0)
                return false;

            if (word.Equals("SELECT", StringComparison.OrdinalIgnoreCase)
                || word.Equals("SET", StringComparison.OrdinalIgnoreCase))
                return true;

            if (SelectModifiers.Contains(word))
                continue;

            // A bare count belongs to the TOP in front of it.
            var beforeCount = back;
            while (beforeCount >= 0 && char.IsWhiteSpace(text[beforeCount]))
                beforeCount--;

            if (!ReadWordEndingAt(text, ref beforeCount).Equals("TOP", StringComparison.OrdinalIgnoreCase))
                return false;
        }
    }

    /// <summary>
    /// True when the token at <paramref name="start"/> sits in an INTO list — <c>FETCH … INTO @a,
    /// @b</c> — which assigns into its variables with no <c>=</c> in sight.
    ///
    /// <para>The walk hops backwards over "<c>, @name</c>" pairs so every member of the list is
    /// protected, not just the first. The hop insists each prior list item is itself an @token,
    /// which is how the commas of an IN list, a VALUES row, or a positional EXEC argument list —
    /// all places a parameter is read — fall out: at the first non-variable item, or at the "("
    /// that opens them. <c>INSERT INTO @tv</c> lands here too, and "assignment target" is the
    /// right answer there as well — a table variable's NAME is never a value to write over.</para>
    /// </summary>
    private static bool IsFetchIntoTarget(string text, int start)
    {
        var back = start - 1;

        while (true)
        {
            while (back >= 0 && char.IsWhiteSpace(text[back]))
                back--;

            if (back < 0)
                return false;

            if (text[back] == ',')
            {
                back--;
                while (back >= 0 && char.IsWhiteSpace(text[back]))
                    back--;

                var previousItem = ReadWordEndingAt(text, ref back);
                if (previousItem.Length == 0 || previousItem[0] != '@')
                    return false;

                continue;
            }

            return ReadWordEndingAt(text, ref back)
                .Equals("INTO", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Whether the statement's leading keyword chain reaches EXEC or EXECUTE, in which case an
    /// <c>=</c> can only ever mean assignment — the return-status variable or a named argument.
    ///
    /// <para>Why that holds statement-wide rather than per argument: T-SQL restricts an EXEC
    /// argument's VALUE to a literal, a variable, NULL, or DEFAULT. An expression — a CASE, a
    /// subquery, arithmetic — is a compile error there (<c>Incorrect syntax</c>), so no legal
    /// compiled statement can put a read like <c>CASE WHEN @x = 1 …</c> to the right of a named
    /// argument. The only <c>@name =</c> pairs that can exist in the region this flag governs are
    /// assignments. A hand-crafted plan file can of course contain anything, but its author already
    /// controls the whole statement text, so precision against it protects nothing.</para>
    ///
    /// <para>The chain is EXEC itself, or the INSERT … EXEC prelude: INSERT, an optional INTO, the
    /// target's possibly bracketed and dotted name, an optional parenthesized column list. The walk
    /// is forward from the start and gives up at the first character that cannot belong to such a
    /// prelude — an operator, a quote, a semicolon — so a SELECT or UPDATE never gets anywhere near
    /// a false positive: it hits its own <c>=</c> or <c>*</c> within a few tokens. Bracketed name
    /// parts are skipped opaquely so a procedure named [exec] cannot read as the keyword, and
    /// EXEC('…') is no counterexample — the string stays opaque to Apply's main loop, so nothing
    /// inside it is substituted regardless of what this answers. Leading comments, semicolons and block
    /// words are skipped.</para>
    ///
    /// <para>A batch may leave EXEC out of its first statement. A text that opens with a dotted or
    /// delimited name can be nothing else, and neither can one that opens with a name that is no
    /// statement's keyword and has an argument right behind it.</para>
    /// </summary>
    private static bool StatementLeadsWithExec(string text, List<Token> statement)
    {
        var lead = SkipBlockWords(statement, 0).At;
        if (lead == statement.Count)
            return false;

        if (lead + 1 < statement.Count && IsIdentifierPart(text[statement[lead].Start])
            && !TakesAnArgument.Contains(statement[lead].Text)
            && (statement[lead + 1].Text[0] is '@' or '\'' or '-' || char.IsAsciiDigit(statement[lead + 1].Text[0])
                || (statement[lead + 1].Is("N") && lead + 2 < statement.Count
                    && statement[lead + 2].Text[0] == '\'' && statement[lead + 2].Start == statement[lead + 1].End)))
            return true;

        var i = statement[lead].Start;

        /* A handful of tokens is all the INSERT ... EXEC prelude can hold. The bound is a fuse
           against pathological text, not part of the grammar. */
        for (var tokens = 0; tokens < 8; tokens++)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
                i++;

            if (i >= text.Length)
                return false;

            var c = text[i];

            // The INSERT target's column list, skipped as one balanced unit.
            if (c == '(')
            {
                var depth = 0;
                while (i < text.Length)
                {
                    if (text[i] == '(')
                    {
                        depth++;
                    }
                    else if (text[i] == ')' && --depth == 0)
                    {
                        i++;
                        break;
                    }
                    else if (text[i] is '[' or '"')
                    {
                        // A parenthesis inside a delimited column name is not the list's.
                        i = SkipDoubledDelimiters(text, text.IndexOf(text[i] == '[' ? ']' : '"', i + 1));
                        if (i < 0)
                            return false;
                    }

                    i++;
                }

                if (depth != 0)
                    return false;

                continue;
            }

            // A delimited name part, skipped opaquely; dots just join parts.
            if (c == '[' || c == '"')
            {
                if (tokens == 0)
                    return true;

                var close = text.IndexOf(c == '[' ? ']' : '"', i + 1);
                close = SkipDoubledDelimiters(text, close);
                if (close < 0)
                    return false;

                i = close + 1;
                continue;
            }

            if (c == '.')
            {
                i++;
                continue;
            }

            if (!IsIdentifierPart(c))
                return false;

            var wordStart = i;
            while (i < text.Length && IsIdentifierPart(text[i]))
                i++;

            var word = text[wordStart..i];
            if (word.Equals("EXEC", StringComparison.OrdinalIgnoreCase)
                || word.Equals("EXECUTE", StringComparison.OrdinalIgnoreCase)
                || (tokens == 0 && i < text.Length && text[i] == '.'))
                return true;
        }

        return false;
    }

    /* The words that can open a statement, or a part of one, with a variable or a literal right behind them. */
    private static readonly HashSet<string> TakesAnArgument = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "SET", "PRINT", "RETURN", "INSERT", "UPDATE", "DELETE", "MERGE", "DECLARE", "IF", "WHILE",
        "OPEN", "CLOSE", "DEALLOCATE", "KILL", "THROW", "RECEIVE", "EXEC", "EXECUTE", "WHERE"
    };

    /// <summary>
    /// The delimiter that ends a name, from the first one found at <paramref name="close"/>: a doubled
    /// <c>]]</c> or <c>""</c> is one character of the name. -1 when the name does not end.
    /// </summary>
    private static int SkipDoubledDelimiters(string text, int close)
    {
        while (close >= 0 && close + 1 < text.Length && text[close + 1] == text[close])
            close = text.IndexOf(text[close], close + 2);

        return close;
    }

    /// <summary>
    /// The identifier run ending at <paramref name="back"/>, or the empty string when the character
    /// there is not part of one. Leaves <paramref name="back"/> on the character before the run.
    /// </summary>
    private static string ReadWordEndingAt(string text, ref int back)
    {
        var wordEnd = back + 1;
        while (back >= 0 && IsIdentifierPart(text[back]))
            back--;

        return text[(back + 1)..wordEnd];
    }

    /// <summary>
    /// Accepts a value only when it's a single self-contained literal:
    /// NULL, a number, a 0x binary value, or one complete N'...' string with every
    /// embedded quote doubled. Such values can't escape the slot they are put into.
    /// Shared by the "with values" statement text and the repro script.
    /// </summary>
    internal static bool IsSafeLiteral(string value)
    {
        if (value.Equals("NULL", StringComparison.OrdinalIgnoreCase))
            return true;

        /* \A and \z throughout: $ would also accept a value that ends in a line break. */

        /* Integer/decimal/float/money forms: -12, 3.14, 1.5E+3, $9.99. A plan writes decimal(10,0) as 5.
           with the point, and negative money as $-9.99. [0-9], not \d,
           which also matches digits from other scripts that T-SQL doesn't read as numbers. */
        if (Regex.IsMatch(value, @"\A(-?\$?|\$-)[0-9]+(\.[0-9]*)?([eE][+-]?[0-9]+)?\z"))
            return true;

        /* Binary literal */
        if (Regex.IsMatch(value, @"\A0x[0-9A-Fa-f]*\z"))
            return true;

        /* One complete string literal — every embedded quote must be doubled */
        if (Regex.IsMatch(value, @"\AN?'([^']|'')*'\z"))
            return true;

        return false;
    }

    /// <summary>
    /// The @names a statement reads, in order of first appearance, without repeats. Names inside
    /// string literals, quoted or bracketed identifiers and comments are text, not variables, and
    /// <c>@@ROWCOUNT</c> and the other system functions are not variables either, so none of
    /// those count. Used by the repro script and the Parameters card for their unresolved-variable
    /// lists.
    /// </summary>
    internal static List<string> FindVariableNames(string? text)
    {
        var names = new List<string>();
        if (string.IsNullOrEmpty(text))
            return names;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var skipped = new StringBuilder();
        var i = 0;

        while (i < text.Length)
        {
            var c = text[i];
            skipped.Clear();

            if (c == '\'' || c == '"')
            {
                i = CopyDelimited(text, i, c, c, skipped);
                continue;
            }

            if (c == '[')
            {
                i = CopyDelimited(text, i, '[', ']', skipped);
                continue;
            }

            if (c == '-' && i + 1 < text.Length && text[i + 1] == '-')
            {
                i = CopyLineComment(text, i, skipped);
                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i = CopyBlockComment(text, i, skipped);
                continue;
            }

            if (c == '@' && !IsIdentifierPart(i > 0 ? text[i - 1] : '\0'))
            {
                var end = i + 1;
                while (end < text.Length && IsIdentifierPart(text[end]))
                    end++;

                var token = text[i..end];
                if (token.Length > 1 && token[1] != '@' && seen.Add(token))
                    names.Add(token);

                i = end;
                continue;
            }

            i++;
        }

        return names;
    }

    /// <summary>
    /// Maps parameter name to the literal that should replace it and its declared type, skipping parameters with no
    /// captured value at all.
    /// </summary>
    private static Dictionary<string, (string Literal, string DataType)> BuildValueLookup(
        IReadOnlyList<PlanParameter>? parameters)
    {
        var values = new Dictionary<string, (string Literal, string DataType)>(StringComparer.OrdinalIgnoreCase);
        if (parameters == null)
            return values;

        foreach (var param in parameters)
        {
            if (string.IsNullOrEmpty(param.Name))
                continue;

            var raw = !string.IsNullOrEmpty(param.RuntimeValue)
                ? param.RuntimeValue
                : param.CompiledValue;

            if (string.IsNullOrEmpty(raw))
                continue;

            /* The plan file is untrusted input, and this text is meant to be copied and run. A value
               that is not one complete literal could carry other statements, so it is left out and
               the parameter name stays in the text, as it does for a parameter with no value. */
            var value = StripGuidWrapper(StripOuterParentheses(raw));
            if (!IsSafeLiteral(value))
                continue;

            /* First name wins. Duplicates in a ParameterList are not expected, but silently taking
               the last one would make the result depend on document order for no reason. */
            values.TryAdd(param.Name, (KeepBackslashBreaks(LanguageSafe(value, param.DataType)), param.DataType));
        }

        return values;
    }

    /* A backslash right before a line break. */
    private static readonly Regex BackslashBreak = new(@"\\(\r\n|\n|\r)", RegexOptions.CultureInvariant);

    /// <summary>
    /// What to write inside a '...' literal so that its backslashes and line breaks arrive as they
    /// are. To the server a backslash right before a line break continues the string: it removes a
    /// backslash before CRLF or LF together with the break, and one before a lone CR on its own.
    /// So such a backslash is written twice, followed by a break for the second one to take.
    /// Seen on SQL Server 2022 (16.0.4255). No other version was checked.
    /// Takes a literal's contents or a whole literal; the quotes are the caller's to double.
    /// </summary>
    internal static string KeepBackslashBreaks(string literal) =>
        BackslashBreak.Replace(literal, match => match.Groups[1].Value switch
        {
            /* A lone CR survives a continuation, so the second backslash takes a CRLF before it. */
            "\r" => "\\\\\r\n\r",
            var newline => "\\\\" + newline + newline,
        });

    /// <summary>
    /// Copies a delimited region — string literal, quoted identifier, or bracketed identifier —
    /// verbatim, and returns the index just past it. Doubled delimiters escape, so <c>'it''s'</c>
    /// is one literal. An unterminated region runs to the end of the text, which is what SQL Server
    /// would do with it and what a truncated statement text looks like.
    /// </summary>
    private static int CopyDelimited(string text, int start, char open, char close, StringBuilder sb)
    {
        sb.Append(open);
        var i = start + 1;

        while (i < text.Length)
        {
            if (text[i] == close)
            {
                if (i + 1 < text.Length && text[i + 1] == close)
                {
                    sb.Append(close).Append(close);
                    i += 2;
                    continue;
                }

                sb.Append(close);
                return i + 1;
            }

            sb.Append(text[i]);
            i++;
        }

        return i;
    }

    /// <summary>Copies a <c>--</c> comment up to its line break. To SQL Server a lone CR is one too.</summary>
    private static int CopyLineComment(string text, int start, StringBuilder sb)
    {
        var i = start;
        while (i < text.Length && text[i] != '\n' && text[i] != '\r')
        {
            sb.Append(text[i]);
            i++;
        }
        return i;
    }

    /// <summary>
    /// Copies a block comment verbatim. T-SQL nests these, so the depth is tracked rather than
    /// stopping at the first <c>*&#47;</c>.
    /// </summary>
    private static int CopyBlockComment(string text, int start, StringBuilder sb)
    {
        var depth = 0;
        var i = start;

        while (i < text.Length)
        {
            if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*')
            {
                depth++;
                sb.Append("/*");
                i += 2;
                continue;
            }

            if (i + 1 < text.Length && text[i] == '*' && text[i + 1] == '/')
            {
                depth--;
                sb.Append("*/");
                i += 2;
                if (depth == 0)
                    return i;
                continue;
            }

            sb.Append(text[i]);
            i++;
        }

        return i;
    }

    /// <summary>
    /// T-SQL identifier body characters. <c>@</c> is one of them, which is why <c>@@ROWCOUNT</c>
    /// reads as a single token and never matches a parameter named <c>@ROWCOUNT</c>.
    /// </summary>
    private static bool IsIdentifierPart(char c) =>
        char.IsLetterOrDigit(c) || c == '_' || c == '@' || c == '#' || c == '$';

    /// <summary>
    /// Unwraps a showplan-parenthesized value: <c>(5)</c> becomes <c>5</c>.
    ///
    /// <para>Only one level comes off, and only when the opening parenthesis is closed by the very
    /// last character. A value whose outer parentheses are two separate pairs is not a wrapper, and
    /// slicing the ends off it would produce text that no longer parses.</para>
    /// </summary>
    private static string StripOuterParentheses(string value)
    {
        if (value.Length < 2 || value[0] != '(' || value[^1] != ')')
            return value;

        var depth = 0;
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '(')
            {
                depth++;
            }
            else if (value[i] == ')')
            {
                depth--;
                if (depth == 0)
                    return i == value.Length - 1 ? value[1..^1] : value;
            }
        }

        return value;
    }

    /// <summary>
    /// Unwraps showplan's uniqueidentifier notation: <c>{guid'AB12…'}</c> becomes <c>'AB12…'</c>.
    /// The braces are showplan's, not T-SQL's, and would be a syntax error if pasted.
    /// </summary>
    private static string StripGuidWrapper(string value)
    {
        if (value.StartsWith("{guid'", StringComparison.OrdinalIgnoreCase)
            && value.EndsWith("'}", StringComparison.Ordinal))
        {
            return "'" + value[6..^2] + "'";
        }

        return value;
    }
}

/// <summary>
/// The rewritten statement text and how many parameter references were actually replaced.
/// </summary>
/// <param name="Text">
/// The statement with values substituted, or the original text unchanged when nothing was replaced.
/// </param>
/// <param name="SubstitutionCount">
/// Replacements made. Zero means the statement gains nothing from being offered in substituted form,
/// which is how the UI decides whether the menu entry is worth showing.
/// </param>
public sealed record ParameterSubstitutionResult(string Text, int SubstitutionCount);
