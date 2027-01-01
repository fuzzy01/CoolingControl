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

    [Fact]
    public void ScriptPage_KeepsInsertAvailableWhenCurvesExist()
    {
        var html = StatusServer.ScriptPageHtml;

        Assert.Contains("id=\"insert-starter\"", html);
        Assert.Contains("id=\"insert-curve-table\"", html);
        Assert.Contains("Insert curve table", html);
        Assert.Contains("document.getElementById('insert-curve-table').hidden = editable.length === 0;", html);
        Assert.Contains("document.getElementById('insert-starter').addEventListener('click'", html);
        Assert.Contains("document.getElementById('insert-curve-table').addEventListener('click'", html);
        Assert.Contains("function nextStarterName(src)", html);
        Assert.Contains("if (!used.starter_curve) return 'starter_curve';", html);
        Assert.Contains("while (used['starter_curve_' + n]) n++;", html);
        Assert.Contains("function insertCurveIntoText(current, block)", html);
        Assert.Contains("return current.slice(0, at) + insertion + current.slice(at);", html);
        Assert.Contains("function insertionAfterLastCurve(src)", html);
        Assert.Contains("if (utf8Length(next) > 64 * 1024)", html);
        Assert.Contains("The insert was refused because the script would be larger than 64 KiB.", html);
        Assert.Contains("calculate_controls was left unchanged", html);
        Assert.Contains("local starter_curve", html);
        Assert.Contains("sensor_value = 30, control_value = 20", html);
        Assert.Contains("sensor_value = 80, control_value = 100", html);
    }

    [Fact]
    public void ScriptPage_HasChartTickAndPointValueHooks()
    {
        var html = StatusServer.ScriptPageHtml;

        Assert.Contains("id=\"curve-chart\"", html);
        Assert.Contains("id=\"curve-point-readout\"", html);
        Assert.Contains("window.devicePixelRatio", html);
        Assert.Contains("const tickMark = 6;", html);
        Assert.Contains("function keepFittedLabels(ticks, overlaps)", html);
        Assert.Contains("ctx.strokeStyle = '#e4e8ee';", html);
        Assert.Contains("ctx.fillStyle = '#5b6470';", html);
        Assert.Contains("ctx.fillStyle = '#333';", html);
        Assert.Contains("if (darkChart) ctx.strokeStyle = '#3d4654';", html);
        Assert.Contains("if (darkChart) ctx.fillStyle = '#9aa3ad';", html);
        Assert.Contains("if (darkChart) ctx.fillStyle = '#e6e8eb';", html);
        Assert.Contains("const chartAxis = darkChart ? '#6d7684' : '#c5cad3';", html);
        Assert.Contains("ctx.fillText('sensor_value'", html);
        Assert.Contains("ctx.fillText('control_value'", html);
        Assert.Contains("ctx.lineTo(point.x, plotBottom);", html);
        Assert.Contains("ctx.lineTo(plotLeft, point.y);", html);
        Assert.DoesNotContain("String(point.sensorValue) + ', ' + String(point.controlValue)", html);
        Assert.Contains("function formatPointReadout(index, point)", html);
        Assert.Contains("sensor_value ' + point.sensorValue + ', control_value '", html);
        Assert.Contains("document.getElementById('curve-chart').addEventListener('click'", html);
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
