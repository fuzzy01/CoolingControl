using CoolingControl;
using Xunit;

namespace CoolingControl.Tests;

public class ThemePageTests
{
    [Fact]
    public void DashboardPage_HasThemeSwitchStorageKeyAndHeadApplyScript()
    {
        AssertThemePage(StatusServer.DashboardPageHtml);
    }

    [Fact]
    public void HardwarePage_HasThemeSwitchStorageKeyAndHeadApplyScript()
    {
        AssertThemePage(StatusServer.HardwarePageHtml);
    }

    [Fact]
    public void ScriptPage_HasThemeSwitchStorageKeyAndHeadApplyScript()
    {
        AssertThemePage(StatusServer.ScriptPageHtml);
    }

    [Fact]
    public void DashboardPage_KeepsExistingChartJsCdnOnly()
    {
        var html = StatusServer.DashboardPageHtml;

        Assert.Contains("https://cdn.jsdelivr.net/npm/chart.js", html);
        Assert.Equal(1, CountOccurrences(html, "https://"));
        Assert.DoesNotContain("http://", html, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, CountOccurrences(html, "<script src"));
        Assert.DoesNotContain("<link", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@import", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HardwarePage_HasNoRemoteAssetUrl()
    {
        var html = StatusServer.HardwarePageHtml;

        Assert.DoesNotContain("http://", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script src", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<link", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@import", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ScriptPage_ThemeScriptIsInlineAndHasNoRemoteAssetUrl()
    {
        var html = StatusServer.ScriptPageHtml;

        Assert.Contains("localStorage.getItem('coolingcontrol-theme')", html);
        Assert.DoesNotContain("<script src", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<link", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", html, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertThemePage(string html)
    {
        Assert.Contains("theme-switch", html);
        Assert.Contains(">Dark</button>", html);
        Assert.Contains("coolingcontrol-theme", html);
        Assert.Contains("localStorage", html);
        Assert.Contains("data-theme", html);
        Assert.Contains("color-scheme", html);
        Assert.Contains("html[data-theme=\"dark\"]", html);

        var apply = html.IndexOf("localStorage.getItem('coolingcontrol-theme')", StringComparison.Ordinal);
        var style = html.IndexOf("<style>", StringComparison.OrdinalIgnoreCase);
        var headEnd = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        Assert.True(apply >= 0);
        Assert.True(style > apply);
        Assert.True(headEnd > apply);
        Assert.Contains("document.documentElement.setAttribute('data-theme', theme);", html);
        Assert.Contains("document.documentElement.style.colorScheme = theme;", html);
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }
}
