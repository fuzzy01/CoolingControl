using CoolingControl;
using Xunit;

namespace CoolingControl.Tests;

public class DashboardFooterTests
{
    [Fact]
    public void DashboardPage_KeepsFooterLabelsAndValueIds()
    {
        var html = StatusServer.DashboardPageHtml;

        Assert.Contains("Uptime", html);
        Assert.Contains("Last Update", html);
        Assert.Contains("Update Interval", html);
        Assert.Contains(">Script</div>", html);
        Assert.Contains("id=\"uptime\"", html);
        Assert.Contains("id=\"last-update\"", html);
        Assert.Contains("id=\"update-interval\"", html);
        Assert.Contains("id=\"script-path\"", html);
        Assert.Contains("getElementById('uptime')", html);
        Assert.Contains("getElementById('last-update')", html);
        Assert.Contains("getElementById('update-interval')", html);
        Assert.Contains("getElementById('script-path')", html);
    }

    [Fact]
    public void DashboardPage_WrapsEachFooterLabelWithItsValue()
    {
        var html = StatusServer.DashboardPageHtml;

        const string uptime = "<div class=\"info-item\"><div class=\"info-item-label\">Uptime</div><div class=\"info-item-value\" id=\"uptime\"></div></div>";
        const string lastUpdate = "<div class=\"info-item\"><div class=\"info-item-label\">Last Update</div><div class=\"info-item-value\" id=\"last-update\"></div></div>";
        const string updateInterval = "<div class=\"info-item\"><div class=\"info-item-label\">Update Interval</div><div class=\"info-item-value\" id=\"update-interval\"></div></div>";
        const string script = "<div class=\"info-item\"><div class=\"info-item-label\">Script</div><div class=\"info-item-value\" id=\"script-path\"></div></div>";

        Assert.Contains(uptime, html);
        Assert.Contains(lastUpdate, html);
        Assert.Contains(updateInterval, html);
        Assert.Contains(script, html);

        var uptimeAt = html.IndexOf(uptime, StringComparison.Ordinal);
        var lastUpdateAt = html.IndexOf(lastUpdate, StringComparison.Ordinal);
        var updateIntervalAt = html.IndexOf(updateInterval, StringComparison.Ordinal);
        var scriptAt = html.IndexOf(script, StringComparison.Ordinal);
        Assert.True(uptimeAt >= 0);
        Assert.True(lastUpdateAt > uptimeAt);
        Assert.True(updateIntervalAt > lastUpdateAt);
        Assert.True(scriptAt > updateIntervalAt);

        Assert.DoesNotContain("<div class=\"info-grid\"><div class=\"info-item-label\">Uptime</div>", html);
        Assert.DoesNotContain("id=\"uptime\"></div><div class=\"info-item-label\">Last Update</div>", html);
        Assert.DoesNotContain("id=\"last-update\"></div><div class=\"info-item-label\">Update Interval</div>", html);
        Assert.DoesNotContain("id=\"update-interval\"></div><div class=\"info-item-label\">Script</div>", html);
    }

    [Fact]
    public void DashboardPage_HasNoExtraRemoteAsset()
    {
        var html = StatusServer.DashboardPageHtml;

        Assert.Contains("https://cdn.jsdelivr.net/npm/chart.js", html);
        Assert.Equal(1, CountOccurrences(html, "https://"));
        Assert.DoesNotContain("http://", html, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, CountOccurrences(html, "<script src"));
        Assert.DoesNotContain("<link", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@import", html, StringComparison.OrdinalIgnoreCase);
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
