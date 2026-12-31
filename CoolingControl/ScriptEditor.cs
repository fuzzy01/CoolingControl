namespace CoolingControl;

public readonly record struct ScriptSnapshot(
    string ScriptPath,
    string Text,
    string SavedHash,
    string LoadedHash,
    bool Loaded,
    bool Writable,
    string Message);

/// <summary>
/// Reads and writes the live ScriptPath file. HTTP handlers call these methods.
/// </summary>
public sealed class ScriptEditor
{
    private readonly ConfigHelper _config;
    private readonly LoadedScriptState _loaded;
    private readonly ConfigReload _reload;
    private readonly CalibrationRequest _calibration;

    public ScriptEditor(
        ConfigHelper config,
        LoadedScriptState loaded,
        ConfigReload reload,
        CalibrationRequest calibration)
    {
        _config = config;
        _loaded = loaded;
        _reload = reload;
        _calibration = calibration;
    }

    public static bool AllowLocal(bool isLocal) => isLocal;

    public ScriptSnapshot Get()
    {
        var read = ScriptFile.Read(_config.Config.ScriptPath);
        var loadedHash = _loaded.LoadedHash;
        var loaded = loadedHash.Length > 0 && loadedHash == read.Hash;
        return new ScriptSnapshot(
            read.Path,
            read.Text,
            read.Hash,
            loadedHash,
            loaded,
            read.Writable,
            StatusMessage(read, loaded));
    }

    public bool TryValidate(string? text, out int statusCode, out ScriptValidationResult result)
    {
        if (IsBusy(out statusCode, out var busyMessage))
        {
            result = new ScriptValidationResult(false, busyMessage, null);
            return false;
        }

        result = ScriptValidator.Validate(_config, text);
        statusCode = result.Ok ? 200 : 400;
        return result.Ok;
    }

    public bool TrySave(string? text, out int statusCode, out string message)
    {
        if (IsBusy(out statusCode, out message))
            return false;

        var validation = ScriptValidator.Validate(_config, text);
        if (!validation.Ok)
        {
            statusCode = 400;
            message = validation.Message;
            return false;
        }

        try
        {
            ScriptFile.Save(_config.Config.ScriptPath, text!);
            statusCode = 200;
            message = "Saved. The running service still has the previously loaded script until Reload succeeds.";
            return true;
        }
        catch (InvalidOperationException ex)
        {
            statusCode = 400;
            message = ex.Message;
            return false;
        }
    }

    public bool TryRevert(out int statusCode, out string message)
    {
        if (IsBusy(out statusCode, out message))
            return false;

        try
        {
            ScriptFile.Revert(_config.Config.ScriptPath);
            statusCode = 200;
            message = "Reverted. The running service still has the previously loaded script until Reload succeeds.";
            return true;
        }
        catch (InvalidOperationException ex)
        {
            statusCode = 400;
            message = ex.Message;
            return false;
        }
    }

    public bool TryBeginReload(out int statusCode, out string message) =>
        _reload.TryBeginScript(_calibration.Status().Running, out statusCode, out message);

    private bool IsBusy(out int statusCode, out string message)
    {
        if (_calibration.Status().Running)
        {
            statusCode = 409;
            message = "Calibration is already running.";
            return true;
        }

        if (_reload.Status().Running)
        {
            statusCode = 409;
            message = "Config reload is already running.";
            return true;
        }

        statusCode = 200;
        message = "";
        return false;
    }

    private string StatusMessage(ScriptReadResult read, bool loaded)
    {
        if (!string.IsNullOrEmpty(read.Message) && !read.Writable)
            return read.Message;

        var failure = _loaded.FailureMessage;
        if (!string.IsNullOrEmpty(failure))
            return failure;

        if (loaded)
            return "The running service has loaded this file.";

        return "The file on disk is newer than the script the service loaded. Reload to apply it.";
    }
}
