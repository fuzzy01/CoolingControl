namespace CoolingControl;

/// <summary>
/// Hash of the script the service last loaded, and the last load failure, if any.
/// </summary>
public sealed class LoadedScriptState
{
    private readonly object _gate = new();
    private string _loadedHash = "";
    private string _failureMessage = "";

    public string LoadedHash
    {
        get
        {
            lock (_gate)
                return _loadedHash;
        }
    }

    public string FailureMessage
    {
        get
        {
            lock (_gate)
                return _failureMessage;
        }
    }

    public void MarkLoaded(string hash)
    {
        lock (_gate)
        {
            _loadedHash = hash;
            _failureMessage = "";
        }
    }

    public void MarkFailed(string message)
    {
        lock (_gate)
            _failureMessage = message ?? "";
    }
}
