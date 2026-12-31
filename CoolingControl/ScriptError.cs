using System.Text.RegularExpressions;

namespace CoolingControl;

internal static class ScriptError
{
    private static readonly Regex LinePattern = new(@":(\d+):", RegexOptions.CultureInvariant);

    public static int? TryParseLine(string? message)
    {
        if (string.IsNullOrEmpty(message))
            return null;

        var match = LinePattern.Match(message);
        if (!match.Success)
            return null;

        return int.TryParse(match.Groups[1].Value, out var line) ? line : null;
    }
}
