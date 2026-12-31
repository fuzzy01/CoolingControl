namespace CoolingControl;

public enum ReloadKind
{
    Config,
    Script
}

public readonly record struct ConfigReloadStatus(bool Running, string Message);

/// <summary>
/// One pending config or script reload. The config page records it. The control loop takes it.
/// </summary>
public sealed class ConfigReload
{
    private readonly object _gate = new();
    private bool _pending;
    private bool _running;
    private ReloadKind _kind = ReloadKind.Config;
    private string _message = "";

    public ReloadKind Kind
    {
        get
        {
            lock (_gate)
                return _kind;
        }
    }

    public bool TryBegin(bool calibrationBusy, out int statusCode, out string message) =>
        TryBegin(ReloadKind.Config, calibrationBusy, out statusCode, out message);

    public bool TryBeginScript(bool calibrationBusy, out int statusCode, out string message) =>
        TryBegin(ReloadKind.Script, calibrationBusy, out statusCode, out message);

    public bool TryTake()
    {
        lock (_gate)
        {
            if (!_pending)
                return false;

            _pending = false;
            _running = true;
            return true;
        }
    }

    public void Finish(bool saved)
    {
        Finish(saved, null);
    }

    public void Finish(bool saved, string? message)
    {
        lock (_gate)
        {
            _pending = false;
            _running = false;
            if (!string.IsNullOrEmpty(message))
            {
                _message = message;
                return;
            }

            if (_kind == ReloadKind.Script)
                _message = saved ? "Script reloaded." : "Script reload failed.";
            else
                _message = saved ? "Config reloaded." : "Config reload failed.";
        }
    }

    public ConfigReloadStatus Status()
    {
        lock (_gate)
            return new ConfigReloadStatus(_pending || _running, _message);
    }

    private bool TryBegin(ReloadKind kind, bool calibrationBusy, out int statusCode, out string message)
    {
        lock (_gate)
        {
            if (calibrationBusy)
            {
                statusCode = 409;
                message = "Calibration is already running.";
                return false;
            }

            if (_pending || _running)
            {
                statusCode = 409;
                message = "Config reload is already running.";
                return false;
            }

            _pending = true;
            _kind = kind;
            _message = kind == ReloadKind.Script
                ? "Reloading script. Control pauses while the saved script loads."
                : "Reloading config. Control pauses while the saved config and script load.";
            statusCode = 202;
            message = _message;
            return true;
        }
    }
}
