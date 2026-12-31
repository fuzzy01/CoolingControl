using CoolingControl;
using Xunit;

namespace CoolingControl.Tests;

public class ConfigReloadTests
{
    [Fact]
    public void TryBegin_SecondRequestWhilePending_Is409()
    {
        var reload = new ConfigReload();

        Assert.True(reload.TryBegin(false, out var firstStatus, out _));
        Assert.Equal(202, firstStatus);

        var started = reload.TryBegin(false, out var status, out var message);

        Assert.False(started);
        Assert.Equal(409, status);
        Assert.Equal("Config reload is already running.", message);
        Assert.True(reload.Status().Running);
    }

    [Fact]
    public void TryBegin_WhileCalibrationBusy_Is409()
    {
        var reload = new ConfigReload();

        var started = reload.TryBegin(true, out var status, out var message);

        Assert.False(started);
        Assert.Equal(409, status);
        Assert.Equal("Calibration is already running.", message);
        Assert.False(reload.Status().Running);
    }

    [Fact]
    public void TryBeginScript_WhileConfigReloadPending_Is409()
    {
        var reload = new ConfigReload();
        Assert.True(reload.TryBegin(false, out _, out _));

        var started = reload.TryBeginScript(false, out var status, out var message);

        Assert.False(started);
        Assert.Equal(409, status);
        Assert.Equal("Config reload is already running.", message);
        Assert.Equal(ReloadKind.Config, reload.Kind);
    }

    [Fact]
    public void Finish_False_SetsFailureMessage()
    {
        var reload = new ConfigReload();
        Assert.True(reload.TryBegin(false, out _, out _));
        Assert.True(reload.TryTake());

        reload.Finish(false);

        Assert.False(reload.Status().Running);
        Assert.Equal("Config reload failed.", reload.Status().Message);
    }

    [Fact]
    public void Finish_True_IsUsedOnlyForSuccessfulSwap()
    {
        var reload = new ConfigReload();
        Assert.True(reload.TryBeginScript(false, out _, out _));
        Assert.True(reload.TryTake());

        reload.Finish(true);

        Assert.False(reload.Status().Running);
        Assert.Equal("Script reloaded.", reload.Status().Message);
    }

    [Fact]
    public void Finish_ScriptFailure_NamesTheFailure()
    {
        var reload = new ConfigReload();
        Assert.True(reload.TryBeginScript(false, out _, out _));
        Assert.True(reload.TryTake());

        reload.Finish(false, "Script reload failed. The previous script is still running. syntax error");

        Assert.Equal(
            "Script reload failed. The previous script is still running. syntax error",
            reload.Status().Message);
    }
}
