using System.Globalization;
using System.Text;

namespace CoolingControl;

internal readonly record struct CurvePoint(double SensorValue, double ControlValue, string Comment = "");

internal readonly record struct CurveIdentity(string Name, int Start, int End);

internal sealed class CurveTable
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required int Line { get; init; }
    public required int Start { get; init; }
    public required int End { get; init; }
    public required IReadOnlyList<CurvePoint> Points { get; init; }
    public required bool Editable { get; init; }
    public string? Reason { get; init; }
    internal IReadOnlyList<CurvePointSpan> PointSpans { get; init; } = [];
    internal bool HadPointComments { get; init; }
    internal bool SingleLine { get; init; }
}

internal readonly record struct CurvePointSpan(
    int SensorStart,
    int SensorEnd,
    int ControlStart,
    int ControlEnd,
    int PointEnd,
    int CommentStart,
    int CommentEnd,
    string TrailingComment,
    string Comment,
    bool CommentAfterTable);

internal readonly record struct CurveRewriteResult(bool Ok, string Text, string Message, bool CommentsDropped);

internal static class CurveTables
{
    public const string StarterCurve =
        "local starter_curve = {\n" +
        "    { sensor_value = 30, control_value = 20 },\n" +
        "    { sensor_value = 80, control_value = 100 }\n" +
        "}\n";

    public static IReadOnlyList<CurveTable> Find(string? text)
    {
        text ??= "";
        var tokens = LuaLexer.Tokenize(text);
        var tables = new List<ParsedTable>();
        var index = 0;
        while (index < tokens.Count)
        {
            if (tokens[index].Kind == TokenKind.Punct && tokens[index].Text == "{")
            {
                var parsed = TableParser.ParseTable(text, tokens, ref index, LookBackName(tokens, index));
                tables.Add(parsed);
                continue;
            }

            index++;
        }

        var found = new List<CurveTable>();
        foreach (var table in tables)
            Collect(text, table, found);
        return found;
    }

    public static CurveRewriteResult Rewrite(string? text, CurveIdentity identity, IReadOnlyList<CurvePoint>? points)
    {
        text ??= "";
        points ??= [];

        var match = Find(text).FirstOrDefault(curve =>
            curve.Editable
            && curve.Start == identity.Start
            && curve.End == identity.End
            && string.Equals(curve.Name, identity.Name ?? "", StringComparison.Ordinal));
        if (match == null)
            return Refuse(text, "The curve identity does not match the posted text.");

        if (points.Count < 2)
            return Refuse(text, "A curve needs at least two points.");

        var normalized = new CurvePoint[points.Count];
        for (var i = 0; i < points.Count; i++)
        {
            var comment = points[i].Comment ?? "";
            if (comment.Contains('\n') || comment.Contains('\r'))
                return Refuse(text, "A point comment cannot contain a line break.");
            if (!double.IsFinite(points[i].SensorValue) || !double.IsFinite(points[i].ControlValue))
                return Refuse(text, "Each point needs a finite sensor_value and control_value.");
            if (i > 0 && points[i].SensorValue <= points[i - 1].SensorValue)
                return Refuse(text, "sensor_value must be strictly increasing.");
            normalized[i] = points[i] with { Comment = comment };
        }

        var commentsUnchanged = CommentsMatch(match, normalized);
        var anyComment = normalized.Any(point => point.Comment.Length > 0);
        string rewritten;
        if (normalized.Length == match.Points.Count && commentsUnchanged)
        {
            rewritten = text[..match.Start] + ReplaceNumbers(text, match, normalized) + text[match.End..];
        }
        else if (normalized.Length == match.Points.Count && !(match.SingleLine && anyComment))
        {
            rewritten = ReplaceNumbersAndComments(text, match, normalized);
        }
        else
        {
            var replaceEnd = match.End;
            if (match.PointSpans.Count > 0 && match.PointSpans[^1].CommentAfterTable)
                replaceEnd = Math.Max(replaceEnd, match.PointSpans[^1].CommentEnd);
            rewritten = text[..match.Start] + FormatTable(text, match, normalized) + text[replaceEnd..];
        }

        if (string.IsNullOrEmpty(rewritten))
            return Refuse(text, "Script text is empty.");

        try
        {
            ScriptFile.EnsureSavableText(rewritten);
        }
        catch (InvalidOperationException ex)
        {
            return Refuse(text, ex.Message);
        }

        return new CurveRewriteResult(true, rewritten, "The curve was updated in the editor text.", false);
    }

    private static bool CommentsMatch(CurveTable match, IReadOnlyList<CurvePoint> points)
    {
        if (points.Count != match.Points.Count)
            return false;
        for (var i = 0; i < points.Count; i++)
        {
            if (!string.Equals(points[i].Comment ?? "", match.Points[i].Comment ?? "", StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private static CurveRewriteResult Refuse(string text, string message) =>
        new(false, text, message, false);

    private static void Collect(string text, ParsedTable table, List<CurveTable> found)
    {
        if (TryDescribe(text, table, out var curve))
            found.Add(curve);

        if (curve is { Editable: true })
            return;

        foreach (var child in table.ChildTables)
            Collect(text, child, found);
    }

    private static bool TryDescribe(string text, ParsedTable table, out CurveTable curve)
    {
        curve = null!;
        var arrayTables = table.ArrayValues.Where(value => value.Table != null).Select(value => value.Table!).ToList();
        var looksLikeCurve = arrayTables.Any(IsPointLike);
        if (!looksLikeCurve)
            return false;

        string? reason = null;
        var points = new List<CurvePoint>();
        var spans = new List<CurvePointSpan>();
        var hadComments = false;

        if (table.HashFields.Count > 0)
            reason = "The table has fields other than curve points.";
        else if (table.ArrayValues.Count != arrayTables.Count)
            reason = "The table is not a sequence of curve points.";
        else if (arrayTables.Count < 2)
            reason = "A curve needs at least two points.";
        else
        {
            foreach (var pointTable in arrayTables)
            {
                if (!TryReadPoint(text, pointTable, out var point, out var span, out reason))
                    break;
                points.Add(point);
                spans.Add(span);
                if (span.TrailingComment.Length > 0)
                    hadComments = true;
            }
        }

        if (reason == null && points.Count == arrayTables.Count && points.Count >= 2)
            AttachLastLineComment(text, table.End, points, spans, ref hadComments);

        var editable = reason == null && points.Count == arrayTables.Count && points.Count >= 2;
        if (!editable && reason == null)
            reason = "The table is outside the recognized curve shape.";

        var name = table.Name ?? "";
        curve = new CurveTable
        {
            Id = name + ":" + table.Start.ToString(CultureInfo.InvariantCulture) + ":" + table.End.ToString(CultureInfo.InvariantCulture),
            Name = name,
            Line = LineOf(text, table.Start),
            Start = table.Start,
            End = table.End,
            Points = editable ? points : [],
            Editable = editable,
            Reason = editable ? null : reason,
            PointSpans = editable ? spans : [],
            HadPointComments = hadComments,
            SingleLine = !text[table.Start..table.End].Contains('\n')
        };
        return true;
    }

    private static bool IsPointLike(ParsedTable table) =>
        table.HashFields.Any(field =>
            field.Key is "sensor_value" or "control_value");

    private static bool TryReadPoint(
        string text,
        ParsedTable table,
        out CurvePoint point,
        out CurvePointSpan span,
        out string? reason)
    {
        point = default;
        span = default;
        reason = null;

        if (table.ArrayValues.Count > 0)
        {
            reason = "A point uses a non-identifier key or an extra value.";
            return false;
        }

        if (table.HashFields.Any(field => field.Key == null))
        {
            reason = "A point uses a non-identifier key.";
            return false;
        }

        if (table.HashFields.Count != 2
            || table.HashFields.Select(field => field.Key).Distinct(StringComparer.Ordinal).Count() != 2
            || table.HashFields.Any(field => field.Key is not ("sensor_value" or "control_value")))
        {
            reason = table.HashFields.Any(field => field.Key is "sensor_value" or "control_value")
                ? (table.HashFields.Count < 2 ? "A point is missing sensor_value or control_value." : "A point has an extra key.")
                : "The table is outside the recognized curve shape.";
            return false;
        }

        var sensor = table.HashFields.First(field => field.Key == "sensor_value");
        var control = table.HashFields.First(field => field.Key == "control_value");
        if (sensor.Value.Number == null || control.Value.Number == null)
        {
            reason = "A point is not a numeric literal.";
            return false;
        }

        if (!double.IsFinite(sensor.Value.Number.Value.Value) || !double.IsFinite(control.Value.Number.Value.Value))
        {
            reason = "A point is not a finite number.";
            return false;
        }

        TryReadComment(text, table.End, out var commentStart, out var commentEnd, out var rawComment);
        var body = CommentBody(rawComment);
        point = new CurvePoint(sensor.Value.Number.Value.Value, control.Value.Number.Value.Value, body);
        span = new CurvePointSpan(
            sensor.Value.Number.Value.Start,
            sensor.Value.Number.Value.End,
            control.Value.Number.Value.Start,
            control.Value.Number.Value.End,
            table.End,
            commentStart,
            commentEnd,
            rawComment,
            body,
            false);
        return true;
    }

    private static void AttachLastLineComment(
        string text,
        int tableEnd,
        List<CurvePoint> points,
        List<CurvePointSpan> spans,
        ref bool hadComments)
    {
        if (points.Count == 0 || spans[^1].Comment.Length > 0)
            return;
        if (!TryReadComment(text, tableEnd, out var commentStart, out var commentEnd, out var rawComment))
            return;

        var body = CommentBody(rawComment);
        if (body.Length == 0 && rawComment.Length == 0)
            return;

        var last = points.Count - 1;
        points[last] = points[last] with { Comment = body };
        spans[last] = spans[last] with
        {
            CommentStart = commentStart,
            CommentEnd = commentEnd,
            TrailingComment = rawComment,
            Comment = body,
            CommentAfterTable = true
        };
        hadComments = true;
    }

    internal static string CommentBody(string raw)
    {
        if (!raw.StartsWith("--", StringComparison.Ordinal))
            return raw;
        var body = raw[2..];
        if (body.StartsWith(' '))
            body = body[1..];
        return body;
    }

    private static bool TryReadComment(string text, int after, out int start, out int end, out string raw)
    {
        start = -1;
        end = -1;
        raw = "";
        var i = after;
        while (i < text.Length && (text[i] == ' ' || text[i] == '\t'))
            i++;
        if (i < text.Length && text[i] == ',')
        {
            i++;
            while (i < text.Length && (text[i] == ' ' || text[i] == '\t'))
                i++;
        }

        if (i + 1 >= text.Length || text[i] != '-' || text[i + 1] != '-')
            return false;

        var commentEnd = text.IndexOf('\n', i);
        if (commentEnd < 0)
            commentEnd = text.Length;
        if (commentEnd > i && text[commentEnd - 1] == '\r')
            commentEnd--;

        start = i;
        end = commentEnd;
        raw = text[start..end];
        return true;
    }

    private static string ReplaceNumbers(string text, CurveTable curve, IReadOnlyList<CurvePoint> points)
    {
        var builder = new StringBuilder(text[curve.Start..curve.End]);
        var replacements = new List<(int Start, int End, string Value)>();
        for (var i = 0; i < points.Count; i++)
        {
            var span = curve.PointSpans[i];
            replacements.Add((span.SensorStart - curve.Start, span.SensorEnd - curve.Start, FormatNumber(points[i].SensorValue)));
            replacements.Add((span.ControlStart - curve.Start, span.ControlEnd - curve.Start, FormatNumber(points[i].ControlValue)));
        }

        foreach (var replacement in replacements.OrderByDescending(item => item.Start))
        {
            builder.Remove(replacement.Start, replacement.End - replacement.Start);
            builder.Insert(replacement.Start, replacement.Value);
        }

        return builder.ToString();
    }

    private static string ReplaceNumbersAndComments(string text, CurveTable curve, IReadOnlyList<CurvePoint> points)
    {
        var replacements = new List<(int Start, int End, string Value)>();
        for (var i = 0; i < points.Count; i++)
        {
            var span = curve.PointSpans[i];
            replacements.Add((span.SensorStart, span.SensorEnd, FormatNumber(points[i].SensorValue)));
            replacements.Add((span.ControlStart, span.ControlEnd, FormatNumber(points[i].ControlValue)));

            var posted = points[i].Comment ?? "";
            if (string.Equals(posted, span.Comment ?? "", StringComparison.Ordinal))
                continue;

            if (span.CommentStart >= 0)
            {
                var removeStart = CommentRemoveStart(text, span);
                if (posted.Length == 0)
                {
                    replacements.Add((removeStart, span.CommentEnd, ""));
                }
                else if (span.CommentAfterTable)
                {
                    replacements.Add((removeStart, span.CommentEnd, ""));
                    var insertAt = CommentInsertAt(text, span);
                    replacements.Add((insertAt, insertAt, " -- " + posted));
                }
                else
                {
                    replacements.Add((span.CommentStart, span.CommentEnd, "-- " + posted));
                }
            }
            else if (posted.Length > 0)
            {
                var insertAt = CommentInsertAt(text, span);
                replacements.Add((insertAt, insertAt, " -- " + posted));
            }
        }

        var builder = new StringBuilder(text);
        foreach (var replacement in replacements.OrderByDescending(item => item.Start).ThenByDescending(item => item.End))
        {
            builder.Remove(replacement.Start, replacement.End - replacement.Start);
            builder.Insert(replacement.Start, replacement.Value);
        }

        return builder.ToString();
    }

    private static int CommentRemoveStart(string text, CurvePointSpan span)
    {
        var start = span.CommentStart;
        while (start > 0 && (text[start - 1] == ' ' || text[start - 1] == '\t'))
            start--;
        return start;
    }

    private static int CommentInsertAt(string text, CurvePointSpan span)
    {
        var i = span.PointEnd;
        while (i < text.Length && (text[i] == ' ' || text[i] == '\t'))
            i++;
        if (i < text.Length && text[i] == ',')
            return i + 1;
        return span.PointEnd;
    }

    private static string FormatTable(string text, CurveTable curve, IReadOnlyList<CurvePoint> points)
    {
        var tableIndent = LineIndent(text, curve.Start);
        string pointIndent;
        string closeIndent;
        if (curve.SingleLine)
        {
            pointIndent = tableIndent + "    ";
            closeIndent = tableIndent;
        }
        else
        {
            var firstPoint = curve.PointSpans.Count > 0 ? curve.PointSpans[0].SensorStart : curve.Start;
            var pointLineStart = LineStart(text, firstPoint);
            var pointContent = LineContentStart(text, pointLineStart);
            pointIndent = pointContent < text.Length && text[pointContent] == '{'
                ? text[pointLineStart..pointContent]
                : tableIndent + "    ";
            var closeLineStart = LineStart(text, curve.End - 1);
            closeIndent = curve.End - 1 >= closeLineStart && text[closeLineStart..(curve.End - 1)].All(ch => ch is ' ' or '\t')
                ? text[closeLineStart..(curve.End - 1)]
                : tableIndent;
        }

        var builder = new StringBuilder();
        builder.Append('{');
        for (var i = 0; i < points.Count; i++)
        {
            builder.Append('\n');
            builder.Append(pointIndent);
            builder.Append("{ sensor_value = ");
            builder.Append(FormatNumber(points[i].SensorValue));
            builder.Append(", control_value = ");
            builder.Append(FormatNumber(points[i].ControlValue));
            builder.Append(" }");
            if (i < points.Count - 1)
                builder.Append(',');
            var comment = points[i].Comment ?? "";
            if (comment.Length > 0)
            {
                builder.Append(" -- ");
                builder.Append(comment);
            }
        }

        builder.Append('\n');
        builder.Append(closeIndent);
        builder.Append('}');
        return builder.ToString();
    }

    internal static string FormatNumber(double value)
    {
        if (value == Math.Truncate(value) && value is >= long.MinValue and <= long.MaxValue)
            return ((long)value).ToString(CultureInfo.InvariantCulture);
        return value.ToString("G17", CultureInfo.InvariantCulture);
    }

    private static string LookBackName(List<Token> tokens, int braceIndex)
    {
        var i = braceIndex - 1;
        if (i < 0 || tokens[i].Text != "=")
            return "";

        i--;
        if (i < 0 || tokens[i].Kind != TokenKind.Ident)
            return "";

        var parts = new List<string> { tokens[i].Text };
        i--;
        while (i >= 1 && tokens[i].Text == "." && tokens[i - 1].Kind == TokenKind.Ident)
        {
            parts.Add(tokens[i - 1].Text);
            i -= 2;
        }

        parts.Reverse();
        return string.Join(".", parts);
    }

    private static int LineOf(string text, int index)
    {
        var line = 1;
        for (var i = 0; i < index && i < text.Length; i++)
        {
            if (text[i] == '\n')
                line++;
        }

        return line;
    }

    private static int LineStart(string text, int index)
    {
        var i = Math.Min(index, text.Length);
        while (i > 0 && text[i - 1] != '\n')
            i--;
        return i;
    }

    private static string LineIndent(string text, int index)
    {
        var start = LineStart(text, index);
        var i = start;
        while (i < text.Length && (text[i] == ' ' || text[i] == '\t'))
            i++;
        return text[start..i];
    }

    private static int LineContentStart(string text, int lineStart)
    {
        var i = lineStart;
        while (i < text.Length && (text[i] == ' ' || text[i] == '\t'))
            i++;
        return i;
    }

    private enum TokenKind
    {
        Ident,
        Number,
        String,
        Punct
    }

    private readonly record struct Token(TokenKind Kind, string Text, int Start, int End);

    private sealed class ParsedTable
    {
        public required int Start { get; init; }
        public int End { get; set; }
        public required string Name { get; init; }
        public List<ParsedField> HashFields { get; } = [];
        public List<ParsedValue> ArrayValues { get; } = [];
        public List<ParsedTable> ChildTables { get; } = [];
    }

    private sealed class ParsedField
    {
        public string? Key { get; init; }
        public ParsedValue Value { get; init; } = new();
    }

    private sealed class ParsedValue
    {
        public ParsedTable? Table { get; init; }
        public ParsedNumber? Number { get; init; }
    }

    private readonly record struct ParsedNumber(double Value, int Start, int End);

    private static class TableParser
    {
        public static ParsedTable ParseTable(string text, List<Token> tokens, ref int index, string name)
        {
            var start = tokens[index].Start;
            index++;
            var table = new ParsedTable { Start = start, End = start + 1, Name = name };

            while (index < tokens.Count)
            {
                if (tokens[index].Text is "," or ";")
                {
                    index++;
                    continue;
                }

                if (tokens[index].Text == "}")
                {
                    table.End = tokens[index].End;
                    index++;
                    return table;
                }

                if (tokens[index].Kind == TokenKind.Ident
                    && index + 1 < tokens.Count
                    && tokens[index + 1].Text == "=")
                {
                    var key = tokens[index].Text;
                    index += 2;
                    var childName = string.IsNullOrEmpty(name) ? key : name + "." + key;
                    var value = ParseValue(text, tokens, ref index, childName);
                    table.HashFields.Add(new ParsedField { Key = key, Value = value });
                    if (value.Table != null)
                        table.ChildTables.Add(value.Table);
                    continue;
                }

                if (tokens[index].Text == "[")
                {
                    index++;
                    SkipUntil(tokens, ref index, "]");
                    if (index < tokens.Count && tokens[index].Text == "]")
                        index++;
                    if (index < tokens.Count && tokens[index].Text == "=")
                        index++;
                    var value = ParseValue(text, tokens, ref index, name);
                    table.HashFields.Add(new ParsedField { Key = null, Value = value });
                    if (value.Table != null)
                        table.ChildTables.Add(value.Table);
                    continue;
                }

                var arrayValue = ParseValue(text, tokens, ref index, name);
                table.ArrayValues.Add(arrayValue);
                if (arrayValue.Table != null)
                    table.ChildTables.Add(arrayValue.Table);
            }

            return table;
        }

        private static ParsedValue ParseValue(string text, List<Token> tokens, ref int index, string childName)
        {
            if (index >= tokens.Count)
                return new ParsedValue();

            if (tokens[index].Text == "{")
            {
                var nested = ParseTable(text, tokens, ref index, childName);
                return new ParsedValue { Table = nested };
            }

            if (TryReadNumber(tokens, ref index, out var number))
                return new ParsedValue { Number = number };

            SkipExpression(tokens, ref index);
            return new ParsedValue();
        }

        private static bool TryReadNumber(List<Token> tokens, ref int index, out ParsedNumber number)
        {
            number = default;
            var startIndex = index;
            var sign = 1;
            var start = tokens[index].Start;
            if (tokens[index].Text == "-" && index + 1 < tokens.Count && tokens[index + 1].Kind == TokenKind.Number)
            {
                sign = -1;
                index++;
            }

            if (index >= tokens.Count || tokens[index].Kind != TokenKind.Number)
            {
                index = startIndex;
                return false;
            }

            if (!TryParseNumber(tokens[index].Text, out var value))
            {
                index = startIndex;
                return false;
            }

            var end = tokens[index].End;
            index++;
            if (index < tokens.Count && tokens[index].Text is not ("," or ";" or "}" or "]" or ")"))
            {
                index = startIndex;
                SkipExpression(tokens, ref index);
                return false;
            }

            number = new ParsedNumber(sign * value, start, end);
            return true;
        }

        private static bool TryParseNumber(string text, out double value)
        {
            value = 0;
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return false;
            return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private static void SkipExpression(List<Token> tokens, ref int index)
        {
            var depth = 0;
            while (index < tokens.Count)
            {
                var text = tokens[index].Text;
                if (depth == 0 && text is "," or ";" or "}" or "]")
                    return;
                if (text is "(" or "{" or "[")
                    depth++;
                else if (text is ")" or "}" or "]")
                {
                    if (depth == 0)
                        return;
                    depth--;
                }

                index++;
            }
        }

        private static void SkipUntil(List<Token> tokens, ref int index, string close)
        {
            var depth = 0;
            while (index < tokens.Count)
            {
                var text = tokens[index].Text;
                if (depth == 0 && text == close)
                    return;
                if (text is "(" or "{" or "[")
                    depth++;
                else if (text is ")" or "}" or "]")
                    depth = Math.Max(0, depth - 1);
                index++;
            }
        }
    }

    private static class LuaLexer
    {
        public static List<Token> Tokenize(string text)
        {
            var tokens = new List<Token>();
            var i = 0;
            if (text.StartsWith("#!", StringComparison.Ordinal))
            {
                var end = text.IndexOf('\n');
                i = end < 0 ? text.Length : end + 1;
            }

            while (i < text.Length)
            {
                var ch = text[i];
                if (char.IsWhiteSpace(ch))
                {
                    i++;
                    continue;
                }

                if (ch == '-' && i + 1 < text.Length && text[i + 1] == '-')
                {
                    i = SkipComment(text, i);
                    continue;
                }

                if (ch is '"' or '\'')
                {
                    i = SkipShortString(text, i);
                    continue;
                }

                if (ch == '[')
                {
                    var longEnd = SkipLongBracket(text, i);
                    if (longEnd > i)
                    {
                        i = longEnd;
                        continue;
                    }
                }

                if (IsIdentStart(ch))
                {
                    var start = i++;
                    while (i < text.Length && IsIdent(text[i]))
                        i++;
                    tokens.Add(new Token(TokenKind.Ident, text[start..i], start, i));
                    continue;
                }

                if (char.IsDigit(ch) || (ch == '.' && i + 1 < text.Length && char.IsDigit(text[i + 1])))
                {
                    var start = i;
                    i = ReadNumber(text, i);
                    tokens.Add(new Token(TokenKind.Number, text[start..i], start, i));
                    continue;
                }

                tokens.Add(new Token(TokenKind.Punct, ch.ToString(), i, i + 1));
                i++;
            }

            return tokens;
        }

        private static int SkipComment(string text, int start)
        {
            var longEnd = SkipLongBracket(text, start + 2);
            if (longEnd > start + 2)
                return longEnd;

            var end = text.IndexOf('\n', start + 2);
            return end < 0 ? text.Length : end;
        }

        private static int SkipShortString(string text, int start)
        {
            var quote = text[start];
            var i = start + 1;
            while (i < text.Length)
            {
                if (text[i] == '\\')
                {
                    i += i + 1 < text.Length ? 2 : 1;
                    continue;
                }

                if (text[i] == quote)
                    return i + 1;
                i++;
            }

            return text.Length;
        }

        private static int SkipLongBracket(string text, int start)
        {
            if (start >= text.Length || text[start] != '[')
                return start;

            var i = start + 1;
            var eq = 0;
            while (i < text.Length && text[i] == '=')
            {
                eq++;
                i++;
            }

            if (i >= text.Length || text[i] != '[')
                return start;

            var close = "]" + new string('=', eq) + "]";
            var found = text.IndexOf(close, i + 1, StringComparison.Ordinal);
            return found < 0 ? text.Length : found + close.Length;
        }

        private static int ReadNumber(string text, int start)
        {
            var i = start;
            if (text[i] == '0' && i + 1 < text.Length && (text[i + 1] is 'x' or 'X'))
            {
                i += 2;
                while (i < text.Length && IsHex(text[i]))
                    i++;
                return i;
            }

            if (text[i] == '.')
            {
                i++;
                while (i < text.Length && char.IsDigit(text[i]))
                    i++;
            }
            else
            {
                while (i < text.Length && char.IsDigit(text[i]))
                    i++;
                if (i < text.Length && text[i] == '.' && (i + 1 >= text.Length || text[i + 1] != '.'))
                {
                    i++;
                    while (i < text.Length && char.IsDigit(text[i]))
                        i++;
                }
            }

            if (i < text.Length && (text[i] is 'e' or 'E'))
            {
                var j = i + 1;
                if (j < text.Length && (text[j] is '+' or '-'))
                    j++;
                if (j < text.Length && char.IsDigit(text[j]))
                {
                    i = j;
                    while (i < text.Length && char.IsDigit(text[i]))
                        i++;
                }
            }

            return i;
        }

        private static bool IsIdentStart(char ch) => ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_';
        private static bool IsIdent(char ch) => IsIdentStart(ch) || char.IsDigit(ch);
        private static bool IsHex(char ch) => char.IsDigit(ch) || ch is >= 'a' and <= 'f' or >= 'A' and <= 'F';
    }
}
