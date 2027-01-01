using CoolingControl;
using Xunit;

namespace CoolingControl.Tests;

public class CurveTableTests
{
    [Fact]
    public void Find_ReturnsTheFourAioSampleTables()
    {
        var text = ReadSample("cooling_control_aio_sample.lua");
        var curves = CurveTables.Find(text).Where(curve => curve.Editable).ToList();

        Assert.Equal(
            ["cpu_fan_curve", "case_fan_cpu_curve", "vrm_fan_cpu_curve", "case_fan_gpu_curve"],
            curves.Select(curve => curve.Name));
        Assert.All(curves, curve => Assert.True(curve.Points.Count >= 2));
        Assert.Equal(60, curves[0].Points[0].SensorValue);
        Assert.Equal(20, curves[0].Points[0].ControlValue);
    }

    [Fact]
    public void Find_ReturnsNestedProfileTables()
    {
        var text = ReadSample("cooling_control_profiles_sample.lua");
        var curves = CurveTables.Find(text).Where(curve => curve.Editable).ToList();

        Assert.Equal(12, curves.Count);
        Assert.Contains(curves, curve => curve.Name == "curves.silent.cpu_fan");
        var silentCpu = curves.Single(curve => curve.Name == "curves.silent.cpu_fan");
        Assert.Equal(5, silentCpu.Points.Count);
        Assert.Equal(100, silentCpu.Points[^1].SensorValue);
        Assert.Equal(100, silentCpu.Points[^1].ControlValue);
    }

    [Theory]
    [InlineData("cooling_control.lua")]
    [InlineData("cooling_control_cfg_access_sample.lua")]
    public void Find_ReturnsNoCurveForScriptsWithoutTables(string fileName)
    {
        var curves = CurveTables.Find(ReadSample(fileName));
        Assert.Empty(curves);
    }

    [Fact]
    public void Find_IgnoresACurveInsideACommentOrAString()
    {
        const string text = """
            -- local hidden = { { sensor_value = 10, control_value = 20 }, { sensor_value = 30, control_value = 40 } }
            --[[ { { sensor_value = 11, control_value = 21 }, { sensor_value = 31, control_value = 41 } } ]]
            local note = "{ { sensor_value = 12, control_value = 22 }, { sensor_value = 32, control_value = 42 } }"
            local visible_curve = { { sensor_value = 50, control_value = 60 }, { sensor_value = 70, control_value = 80 } }
            """;

        var curves = CurveTables.Find(text).Where(curve => curve.Editable).ToList();
        Assert.Single(curves);
        Assert.Equal("visible_curve", curves[0].Name);
    }

    [Fact]
    public void Find_ReadsAOneLineGpuStyleTable()
    {
        var text = ReadSample("cooling_control_gpu_sample.lua");
        var curves = CurveTables.Find(text).Where(curve => curve.Editable).ToList();

        Assert.Single(curves);
        Assert.Equal("gpu_fan_curve", curves[0].Name);
        Assert.Equal(0, curves[0].Points[0].ControlValue);
        Assert.Equal(3, curves[0].Points.Count);
    }

    [Fact]
    public void Rewrite_ChangingOneControlValueKeepsTheRestOfTheFileAndThePointComment()
    {
        var text = ReadSample("cooling_control_aio_sample.lua");
        var curve = CurveTables.Find(text).Single(item => item.Name == "cpu_fan_curve");
        var points = curve.Points.ToList();
        points[1] = points[1] with { ControlValue = 45 };

        var result = CurveTables.Rewrite(text, new CurveIdentity(curve.Name, curve.Start, curve.End), points);

        Assert.True(result.Ok);
        Assert.Contains("{ sensor_value = 75, control_value = 45 }, -- Normal load / Gaming", result.Text);
        Assert.Equal(text[..curve.Start], result.Text[..curve.Start]);
        var rewrittenCurve = CurveTables.Find(result.Text).Single(item => item.Name == "cpu_fan_curve");
        Assert.Equal(text[curve.End..], result.Text[rewrittenCurve.End..]);
        Assert.Contains("case_fan_cpu_curve", result.Text);
        Assert.Contains("function calculate_controls(sensors)", result.Text);
    }

    [Fact]
    public void Rewrite_AddingAPointKeepsSurroundingTextAndCanBeFoundAgain()
    {
        var text = ReadSample("cooling_control_aio_sample.lua");
        var curve = CurveTables.Find(text).Single(item => item.Name == "vrm_fan_cpu_curve");
        var points = curve.Points.ToList();
        points.Add(new CurvePoint(90, 100));

        var result = CurveTables.Rewrite(text, new CurveIdentity(curve.Name, curve.Start, curve.End), points);

        Assert.True(result.Ok);
        Assert.Equal(text[..curve.Start], result.Text[..curve.Start]);
        var found = CurveTables.Find(result.Text).Single(item => item.Name == "vrm_fan_cpu_curve");
        Assert.Equal(4, found.Points.Count);
        Assert.Equal(90, found.Points[^1].SensorValue);
        Assert.Equal(100, found.Points[^1].ControlValue);
        var suffixStart = curve.PointSpans[^1].CommentAfterTable ? curve.PointSpans[^1].CommentEnd : curve.End;
        Assert.Equal(text[suffixStart..], result.Text[found.End..]);
    }

    [Fact]
    public void Rewrite_RefusesRemovingAPointWhenOneWouldRemain()
    {
        var text = "local gpu_fan_curve = { { sensor_value = 61, control_value = 0 }, { sensor_value = 62, control_value = 30 } }\n";
        var curve = CurveTables.Find(text).Single();
        var result = CurveTables.Rewrite(
            text,
            new CurveIdentity(curve.Name, curve.Start, curve.End),
            [curve.Points[0]]);

        Assert.False(result.Ok);
        Assert.Equal(text, result.Text);
        Assert.Contains("two points", result.Message);
    }

    [Fact]
    public void Rewrite_RefusesWhenSensorValueIsNotStrictlyIncreasing()
    {
        var text = ReadSample("cooling_control_gpu_sample.lua");
        var curve = CurveTables.Find(text).Single(item => item.Editable);
        var points = curve.Points.ToList();
        points[1] = new CurvePoint(points[0].SensorValue, points[1].ControlValue);

        var result = CurveTables.Rewrite(text, new CurveIdentity(curve.Name, curve.Start, curve.End), points);

        Assert.False(result.Ok);
        Assert.Equal(text, result.Text);
        Assert.Contains("strictly increasing", result.Message);
    }

    [Fact]
    public void Rewrite_RefusesANonFiniteValue()
    {
        var text = ReadSample("cooling_control_gpu_sample.lua");
        var curve = CurveTables.Find(text).Single(item => item.Editable);
        var points = curve.Points.ToList();
        points[0] = new CurvePoint(points[0].SensorValue, double.NaN);

        var result = CurveTables.Rewrite(text, new CurveIdentity(curve.Name, curve.Start, curve.End), points);

        Assert.False(result.Ok);
        Assert.Equal(text, result.Text);
    }

    [Fact]
    public void Rewrite_RefusesWhenTheCurveIdentityDoesNotMatchTheText()
    {
        var text = ReadSample("cooling_control_gpu_sample.lua");
        var curve = CurveTables.Find(text).Single(item => item.Editable);
        var result = CurveTables.Rewrite(
            text,
            new CurveIdentity(curve.Name, curve.Start + 1, curve.End),
            curve.Points);

        Assert.False(result.Ok);
        Assert.Equal(text, result.Text);
        Assert.Contains("identity", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2230)]
    public void Rewrite_AcceptsControlValuesOutsidePercentRange(double controlValue)
    {
        var text = "local cpu_fan_curve = { { sensor_value = 45, control_value = 600 }, { sensor_value = 85, control_value = 1300 } }\n";
        var curve = CurveTables.Find(text).Single();
        var points = new[]
        {
            new CurvePoint(45, controlValue),
            new CurvePoint(85, 2230)
        };

        var result = CurveTables.Rewrite(text, new CurveIdentity(curve.Name, curve.Start, curve.End), points);

        Assert.True(result.Ok);
        var found = CurveTables.Find(result.Text).Single();
        Assert.Equal(controlValue, found.Points[0].ControlValue);
        Assert.Equal(2230, found.Points[1].ControlValue);
    }

    [Fact]
    public void Find_MarksAComputedPointUneditable()
    {
        const string text = "local cpu_fan_curve = { { sensor_value = 30, control_value = base_speed }, { sensor_value = 80, control_value = 100 } }\n";
        var curves = CurveTables.Find(text);

        Assert.Single(curves);
        Assert.False(curves[0].Editable);
        Assert.Contains("numeric literal", curves[0].Reason);
    }

    [Fact]
    public void Find_ReturnsAioSamplePointCommentsIncludingTheLastLineComment()
    {
        var text = ReadSample("cooling_control_aio_sample.lua");
        var curve = CurveTables.Find(text).Single(item => item.Name == "cpu_fan_curve");

        Assert.Equal("Desktop idle / Light load", curve.Points[0].Comment);
        Assert.Equal("Normal load / Gaming", curve.Points[1].Comment);
        Assert.Equal("Critical temp, max RPM", curve.Points[^1].Comment);
        Assert.Contains("-- Desktop idle / Light load", text);
    }

    [Fact]
    public void Find_ReturnsEmptyCommentsForProfilesAndGpuTables()
    {
        var profiles = CurveTables.Find(ReadSample("cooling_control_profiles_sample.lua"))
            .Single(curve => curve.Name == "curves.silent.cpu_fan");
        Assert.All(profiles.Points, point => Assert.Equal("", point.Comment));

        var gpu = CurveTables.Find(ReadSample("cooling_control_gpu_sample.lua")).Single(curve => curve.Editable);
        Assert.All(gpu.Points, point => Assert.Equal("", point.Comment));
    }

    [Fact]
    public void Rewrite_ChangingOneCommentKeepsTheOtherCommentsAndTheRestOfTheFile()
    {
        var text = ReadSample("cooling_control_aio_sample.lua");
        var curve = CurveTables.Find(text).Single(item => item.Name == "cpu_fan_curve");
        var points = curve.Points.ToList();
        points[1] = points[1] with { Comment = "Gaming" };

        var result = CurveTables.Rewrite(text, new CurveIdentity(curve.Name, curve.Start, curve.End), points);

        Assert.True(result.Ok);
        Assert.Equal(text[..curve.Start], result.Text[..curve.Start]);
        var rewritten = CurveTables.Find(result.Text).Single(item => item.Name == "cpu_fan_curve");
        Assert.Equal("Gaming", rewritten.Points[1].Comment);
        Assert.Equal("Desktop idle / Light load", rewritten.Points[0].Comment);
        Assert.Equal("Critical temp, max RPM", rewritten.Points[^1].Comment);
        Assert.DoesNotContain("-- Normal load / Gaming", result.Text[rewritten.Start..rewritten.End]);
        Assert.Contains("-- Normal load / Gaming", result.Text);
        Assert.Contains("} } -- Critical temp, max RPM", result.Text);
        Assert.Equal(text[curve.End..], result.Text[rewritten.End..]);
    }

    [Fact]
    public void Rewrite_ClearingACommentRemovesItAndKeepsThePointNumbers()
    {
        var text = ReadSample("cooling_control_aio_sample.lua");
        var curve = CurveTables.Find(text).Single(item => item.Name == "cpu_fan_curve");
        var points = curve.Points.ToList();
        points[0] = points[0] with { Comment = "" };

        var result = CurveTables.Rewrite(text, new CurveIdentity(curve.Name, curve.Start, curve.End), points);

        Assert.True(result.Ok);
        Assert.DoesNotContain("-- Desktop idle / Light load", result.Text);
        var rewritten = CurveTables.Find(result.Text).Single(item => item.Name == "cpu_fan_curve");
        Assert.Equal("", rewritten.Points[0].Comment);
        Assert.Equal(60, rewritten.Points[0].SensorValue);
        Assert.Equal(20, rewritten.Points[0].ControlValue);
        Assert.Equal("Normal load / Gaming", rewritten.Points[1].Comment);
    }

    [Fact]
    public void Rewrite_AddingACommentToTheGpuTableWritesOnePointPerLine()
    {
        var text = ReadSample("cooling_control_gpu_sample.lua");
        var curve = CurveTables.Find(text).Single(item => item.Editable);
        var points = curve.Points.ToList();
        points[0] = points[0] with { Comment = "Fan off" };

        var result = CurveTables.Rewrite(text, new CurveIdentity(curve.Name, curve.Start, curve.End), points);

        Assert.True(result.Ok);
        var rewritten = CurveTables.Find(result.Text).Single(item => item.Name == "gpu_fan_curve");
        Assert.False(rewritten.SingleLine);
        Assert.Equal("Fan off", rewritten.Points[0].Comment);
        Assert.Equal(0, rewritten.Points[0].ControlValue);
        Assert.Contains("-- Fan off", result.Text);
        Assert.Equal(text[..curve.Start], result.Text[..curve.Start]);
        Assert.Equal(text[curve.End..], result.Text[rewritten.End..]);
    }

    [Fact]
    public void Rewrite_AddingAPointKeepsCommentsOnTheRowsThatRemain()
    {
        var text = ReadSample("cooling_control_aio_sample.lua");
        var curve = CurveTables.Find(text).Single(item => item.Name == "vrm_fan_cpu_curve");
        var points = curve.Points.ToList();
        points.Add(new CurvePoint(90, 100));

        var result = CurveTables.Rewrite(text, new CurveIdentity(curve.Name, curve.Start, curve.End), points);

        Assert.True(result.Ok);
        var found = CurveTables.Find(result.Text).Single(item => item.Name == "vrm_fan_cpu_curve");
        Assert.Equal(4, found.Points.Count);
        Assert.Equal("Desktop idle", found.Points[0].Comment);
        Assert.Equal(" High temp", found.Points[1].Comment);
        Assert.Equal("Critical high temp, max RPM", found.Points[2].Comment);
        Assert.Equal("", found.Points[3].Comment);
        Assert.DoesNotContain("} } -- Critical high temp, max RPM", result.Text);
    }

    [Fact]
    public void Rewrite_RefusesACommentThatContainsALineBreak()
    {
        var text = ReadSample("cooling_control_gpu_sample.lua");
        var curve = CurveTables.Find(text).Single(item => item.Editable);
        var points = curve.Points.ToList();
        points[0] = points[0] with { Comment = "Fan off\nstill off" };

        var result = CurveTables.Rewrite(text, new CurveIdentity(curve.Name, curve.Start, curve.End), points);

        Assert.False(result.Ok);
        Assert.Equal(text, result.Text);
        Assert.Contains("line break", result.Message);
    }

    [Fact]
    public void StarterCurve_IsOnlyTheLocalTable()
    {
        Assert.StartsWith("local starter_curve", CurveTables.StarterCurve);
        Assert.Contains("{ sensor_value = 30, control_value = 20 }", CurveTables.StarterCurve);
        Assert.Contains("{ sensor_value = 80, control_value = 100 }", CurveTables.StarterCurve);
        Assert.DoesNotContain("calculate_controls", CurveTables.StarterCurve);
        var found = CurveTables.Find(CurveTables.StarterCurve);
        Assert.Single(found);
        Assert.True(found[0].Editable);
        Assert.Equal("starter_curve", found[0].Name);
    }

    private static string ReadSample(string fileName)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            var candidate = Path.Combine(directory.FullName, "CoolingControl", "config", fileName);
            if (File.Exists(candidate))
                return File.ReadAllText(candidate);
            directory = directory.Parent;
        }

        throw new FileNotFoundException(fileName);
    }
}
