namespace CoolingControl;

using Microsoft.Extensions.Hosting;
using Serilog;
using Microsoft.Win32;
using System.Collections.Concurrent;

/// <summary>
/// A daemon that monitors hardware sensors and applies control settings
/// based on a user-defined script. The daemon operates in a continuous loop,
/// periodically updating the hardware controls.
/// </summary>
public class CoolingControlDaemon : BackgroundService
{
    private readonly ConfigHelper _config;
    private readonly ControlSession _session;
    private readonly CSVLogger _CSVLogger;
    private readonly HardwareCatalog _hardwareCatalog;
    private readonly IStatusSnapshot _statusSnapshot;
    private readonly CalibrationRequest _calibration;
    private readonly ConfigReload _reload;
    private readonly LoadedScriptState _loadedScript;
    private int _intervalMs;
    private readonly BlockingCollection<PowerEvent> _messageQueue;
    private readonly IHostApplicationLifetime _hostApplicationLifetime;

    public CoolingControlDaemon(
        ConfigHelper config,
        HardwareCatalog hardwareCatalog,
        IStatusSnapshot statusSnapshot,
        CalibrationRequest calibration,
        ConfigReload reload,
        LoadedScriptState loadedScript,
        IHostApplicationLifetime hostApplicationLifetime)
    {
        _config = config;
        _hardwareCatalog = hardwareCatalog;
        _calibration = calibration;
        _reload = reload;
        _loadedScript = loadedScript;
        _session = new ControlSession(_config);
        _loadedScript.MarkLoaded(_session.Script.LoadedHash);
        _CSVLogger = new CSVLogger(_config);
        _statusSnapshot = statusSnapshot;
        _intervalMs = _config.Config.UpdateIntervalMs;
        _messageQueue = new BlockingCollection<PowerEvent>();
        SystemEvents.PowerModeChanged += SystemEvents_PowerModeChanged;
        _hostApplicationLifetime = hostApplicationLifetime;
    }

    private void SystemEvents_PowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        switch (e.Mode)
        {
            case PowerModes.Suspend:
                _messageQueue.Add(new PowerEvent(PowerModes.Suspend));
                Log.Debug("PowerEvent: System is suspending");
                break;
            case PowerModes.Resume:
                _messageQueue.Add(new PowerEvent(PowerModes.Resume));
                Log.Debug("PowerEvent: System is resuming");
                break;
            case PowerModes.StatusChange:
                var isAcPowered = PowerSourceStatus.GetIsAcPowered();
                if (isAcPowered.HasValue)
                {
                    _messageQueue.Add(new PowerEvent(PowerModes.StatusChange, isAcPowered.Value));
                    Log.Information("PowerEvent: Power source changed to {PowerSource}", isAcPowered.Value ? "AC" : "battery");
                }
                else
                {
                    Log.Debug("PowerEvent: Power status changed, but its source is unavailable");
                }
                break;
        }
    }

    protected override Task ExecuteAsync(CancellationToken cancellationToken)
    {
        return Task.Run(() => ControlLoop(cancellationToken), cancellationToken);
    }

    public override void Dispose()
    {
        SystemEvents.PowerModeChanged -= SystemEvents_PowerModeChanged;
        base.Dispose();
    }

    private void ControlLoop(CancellationToken cancellationToken)
    {
        try
        {
            _session.Script.OnStart();
            bool isSuspended = false;
            var recentErrors = new Queue<DateTime>();
            var activeAlerts = new Dictionary<string, string>();
            var lastSensors = new Dictionary<string, float?>();

            int PruneErrors()
            {
                var now = DateTime.UtcNow;
                while (recentErrors.Count > 0 && (now - recentErrors.Peek()).TotalSeconds > 60)
                    recentErrors.Dequeue();
                return recentErrors.Count;
            }

            void NoteError(Exception ex)
            {
                Log.Error(ex, "Error in control loop");
                recentErrors.Enqueue(DateTime.UtcNow);
                var errorCount = PruneErrors();
                try
                {
                    var alerts = PublishAlerts(lastSensors, errorCount, activeAlerts);
                    if (_config.Config.StatusServerEnabled)
                        _statusSnapshot.SetAlerts(alerts);
                }
                catch (Exception publishEx)
                {
                    Log.Error(publishEx, "Failed to publish alerts");
                }

                if (errorCount >= _config.Config.MaxControlLoopErrors)
                {
                    Log.Error("Too many errors in control loop, stopping service");
                    throw new InvalidOperationException("Too many errors in control loop, stopping service");
                }
            }

            List<Alert> PublishAlerts(
                Dictionary<string, float?> sensorData,
                int recentErrorCount,
                Dictionary<string, string> active)
            {
                var alerts = AlertEvaluator.Evaluate(
                    sensorData,
                    recentErrorCount,
                    _config.Config.MaxControlLoopErrors,
                    _config.Config.Sensors,
                    active.Keys);
                var diff = AlertEvaluator.Diff(active, alerts);
                foreach (var alert in diff.Raised)
                    Log.Warning("Alert: {Message}", alert.Message);
                foreach (var message in diff.Cleared)
                    Log.Information("Alert cleared: {Message}", message);

                active.Clear();
                foreach (var alert in alerts)
                    active[alert.Key] = alert.Message;
                return alerts.ToList();
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    if (!isSuspended)
                    {
                        if (_calibration.TryTake(out var calibrateAlias))
                        {
                            RunCalibration(calibrateAlias, cancellationToken);
                        }
                        else if (_reload.TryTake())
                        {
                            RunReload();
                        }
                        else if (_session.Monitor == null && !_session.TryRestoreMonitor())
                        {
                            Log.Error("Control monitor is unavailable");
                        }
                        else
                        {
                            var monitor = _session.Monitor!;
                            if (_hardwareCatalog.IsRefreshRequested)
                            {
                                try
                                {
                                    _hardwareCatalog.Publish(monitor.GetHardwareCatalog());
                                }
                                catch (Exception ex)
                                {
                                    Log.Error(ex, "Failed to read hardware catalog");
                                    _hardwareCatalog.Publish(_hardwareCatalog.Rows);
                                }
                            }

                            // Get sensor data
                            var sensorData = monitor.GetSensorValues();
                            lastSensors = new Dictionary<string, float?>(sensorData);

                            // Execute script to get control settings
                            _session.Script.SetActiveProfile(_config.GetActiveProfile());
                            var settings = _session.Script.CalculateControls(sensorData);

                            if (_config.Config.EnableCSVLogging)
                            {
                                // Log sensor data to CSV
                                _CSVLogger.LogData(sensorData, settings);
                            }

                            // Apply control settings
                            var res = monitor.SetControls(settings);

                            var alertMessages = PublishAlerts(sensorData, PruneErrors(), activeAlerts);
                            if (_config.Config.StatusServerEnabled)
                            {
                                // Update status snapshot for HTTP server
                                var controlRpmData = monitor.GetControlRPMValues();
                                _statusSnapshot.Update(sensorData, settings, controlRpmData, DateTime.UtcNow, alertMessages);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    NoteError(ex);
                }

                if (_messageQueue.TryTake(out var powerEvent, _intervalMs, cancellationToken))
                {
                    try
                    {
                        switch (powerEvent.Mode)
                        {
                            case PowerModes.Suspend:
                                _session.Script.OnSuspend();
                                _session.Monitor?.Suspend();
                                isSuspended = true;
                                break;
                            case PowerModes.Resume:
                                _session.Monitor?.Resume();
                                _session.Script.OnResume();
                                isSuspended = false;
                                break;
                            case PowerModes.StatusChange:
                                _session.Script.OnPowerSourceChanged(powerEvent.IsAcPowered!.Value);
                                break;
                        }
                    }
                    catch (Exception ex)
                    {
                        NoteError(ex);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when cancellation is requested
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Unexpected error in control loop");
            Environment.ExitCode = 1;
        }
        finally
        {
            try
            {
                _session.Script.OnStop();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error in Lua on_stop");
            }

            try
            {
                // Set controls to default values on exit
                _session.Monitor?.ReleaseControls();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error releasing controls");
            }

            try
            {
                _session.Monitor?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error disposing monitor");
            }

            try
            {
                _session.Script.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error disposing script");
            }

            try
            {
                _CSVLogger.Dispose();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error disposing CSV logger");
            }

           _hostApplicationLifetime.StopApplication();
        }

        Log.Information("CoolingControl service stopped");
    }

    private void RunCalibration(string alias, CancellationToken cancellationToken)
    {
        var result = _session.ResumeAfterCalibration(
            () => new ControlCalibration(_config, alias, _hostApplicationLifetime).Run(cancellationToken));
        RecordLoad(result);
        _calibration.Finish(result.Succeeded, alias, result.Succeeded ? null : result.Message);
        if (!result.Succeeded)
            Log.Error("Calibration resume failed: {Message}", result.Message);
    }

    private void RunReload()
    {
        var result = _reload.Kind == ReloadKind.Script
            ? _session.ReloadScript()
            : _session.ReloadConfig(ReloadAppliedConfig);
        RecordLoad(result);
        _reload.Finish(result.Succeeded, result.Succeeded ? null : result.Message);
        if (!result.Succeeded)
            Log.Error("Reload failed: {Message}", result.Message);
    }

    private void RecordLoad(RestartResult result)
    {
        _loadedScript.MarkLoaded(_session.Script.LoadedHash);
        if (!result.Succeeded)
            _loadedScript.MarkFailed(result.Message);
    }

    private bool ReloadAppliedConfig()
    {
        _config.Reload();
        _intervalMs = _config.Config.UpdateIntervalMs;
        ApplyLogLevel(_config.Config.LogLevel);
        return true;
    }

    private static void ApplyLogLevel(string logLevel)
    {
        Log.CloseAndFlush();
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Is(Enum.Parse<Serilog.Events.LogEventLevel>(logLevel))
            .Enrich.FromLogContext()
            .WriteTo.Console()
            .WriteTo.File("logs/cooling_control.log", rollingInterval: RollingInterval.Day)
            .CreateLogger();
    }

    private readonly record struct PowerEvent(PowerModes Mode, bool? IsAcPowered = null);
}