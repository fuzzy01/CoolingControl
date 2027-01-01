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
        Assert.Equal(3, CountOccurrences(html, "JSON.stringify({ text: document.getElementById('script-text').value })"));
        Assert.Contains("fetch('/api/script'", html);
        Assert.Contains("method: 'PUT'", html);
        Assert.Contains("/api/script/curves", html);
        Assert.Contains("/api/script/curves/rewrite", html);
        Assert.Contains("text: document.getElementById('script-text').value", html);
        Assert.Contains("local starter_curve", html);
        Assert.Contains("sensor_value = 30, control_value = 20", html);
        Assert.Contains("sensor_value = 80, control_value = 100", html);
        Assert.Contains("data-field=\"comment\"", html);
        Assert.Contains("id=\"curve-chart\"", html);
        Assert.Contains("curve-edit-row", html);
        Assert.Contains("comment: point.comment || ''", html);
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
