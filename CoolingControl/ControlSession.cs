using CoolingControl.Platform;
using Serilog;

namespace CoolingControl;

internal readonly record struct RestartResult(bool Succeeded, string Message);

/// <summary>
/// Owns the running monitor and script, and swaps them on reload or calibration resume.
/// </summary>
internal sealed class ControlSession
{
    private readonly ConfigHelper _config;
    private readonly Func<IMonitoringPlatform> _createMonitor;
    private readonly Func<string, ControlScript> _createScript;

    public ControlSession(
        ConfigHelper config,
        Func<IMonitoringPlatform>? createMonitor = null,
        Func<string, ControlScript>? createScript = null)
    {
        _config = config;
        _createMonitor = createMonitor ?? (() => new DefaultMonitorPlatform(config, PlatformAdapterFactory.Create(config)));
        _createScript = createScript ?? (path => new ControlScript(config, path));
        Monitor = _createMonitor();
        Script = _createScript(config.Config.ScriptPath);
    }

    public IMonitoringPlatform Monitor { get; private set; }
    public ControlScript Script { get; private set; }

    public RestartResult ReloadConfig(Func<bool> reloadConfig)
    {
        StopAndRelease();
        var configOk = false;
        string? configError = null;
        try
        {
            configOk = reloadConfig();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Config reload failed");
            configError = ex.Message;
        }

        var monitorError = RecreateMonitor();
        if (!configOk)
        {
            ResumePrevious();
            return Fail(configError ?? "Config reload failed.");
        }

        if (monitorError != null)
        {
            ResumePrevious();
            return Fail("Config reload failed. " + monitorError);
        }

        return SwapLoadedScript(keepPreviousRunning: false, "Config reload failed.");
    }

    public RestartResult ReloadScript()
    {
        return SwapLoadedScript(keepPreviousRunning: true, "Script reload failed.");
    }

    public RestartResult ResumeAfterCalibration(Func<bool> calibrate)
    {
        StopAndRelease();
        var saved = false;
        string? calibrationError = null;
        try
        {
            saved = calibrate();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Calibration failed");
            calibrationError = ex.Message;
        }

        var monitorError = RecreateMonitor();
        if (monitorError != null)
        {
            ResumePrevious();
            return Fail((saved ? "Calibration saved, but control did not resume. " : "Calibration failed. ") + monitorError);
        }

        var swap = SwapLoadedScript(keepPreviousRunning: false, saved ? "Calibration saved, but the script did not resume." : "Calibration failed.");
        if (!saved)
            return Fail(calibrationError ?? "Calibration failed.");
        if (!swap.Succeeded)
            return Fail("Calibration saved, but the script did not resume. " + swap.Message);
        return new RestartResult(true, "Calibration saved.");
    }

    private RestartResult SwapLoadedScript(bool keepPreviousRunning, string failurePrefix)
    {
        ControlScript candidate;
        try
        {
            candidate = _createScript(_config.Config.ScriptPath);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to load Lua script");
            if (!keepPreviousRunning)
                ResumePrevious();
            return Fail(failurePrefix + " The previous script is still running. " + ex.Message);
        }

        if (keepPreviousRunning)
        {
            try
            {
                Script.OnStop();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error in Lua on_stop");
            }
        }

        try
        {
            Script.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error disposing script");
        }

        Script = candidate;
        try
        {
            Script.OnStart();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error in Lua on_start");
        }

        return new RestartResult(true, "");
    }

    private void StopAndRelease()
    {
        try
        {
            Script.OnStop();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error in Lua on_stop");
        }

        try
        {
            Monitor.ReleaseControls();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error releasing controls");
        }

        try
        {
            Monitor.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error disposing monitor");
        }
    }

    private string? RecreateMonitor()
    {
        try
        {
            Monitor = _createMonitor();
            return null;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to resume control");
            return ex.Message;
        }
    }

    private void ResumePrevious()
    {
        try
        {
            Script.OnStart();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error in Lua on_start");
        }
    }

    private static RestartResult Fail(string message) => new(false, message);
}
