using CoolingControl;
using Xunit;

namespace CoolingControl.Tests;

public class ScriptPageTests
{
    [Fact]
    public void ScriptPage_HasNoRemoteAssetUrl()
    {
        var html = StatusServer.ScriptPageHtml;

        Assert.DoesNotContain("http://", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script src", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<link", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@import", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ScriptPage_ValidateAndSaveReadScriptText()
    {
        var html = StatusServer.ScriptPageHtml;

        Assert.Contains("id=\"script-text\"", html);
        Assert.Contains("JSON.stringify({ text: document.getElementById('script-text').value })", html);
        Assert.Equal(2, CountOccurrences(html, "JSON.stringify({ text: document.getElementById('script-text').value })"));
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }
}
