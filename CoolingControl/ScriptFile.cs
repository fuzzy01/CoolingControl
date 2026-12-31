using System.Text;

namespace CoolingControl;

internal readonly record struct ScriptReadResult(
    string Path,
    string Text,
    string Hash,
    bool Writable,
    bool HasBom,
    string Message);

internal static class ScriptFile
{
    public const int MaxBytes = 64 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static string Resolve(string scriptPath) => Path.GetFullPath(scriptPath);

    public static string BackupPath(string scriptPath) => Resolve(scriptPath) + ".bak";

    public static bool IsInstallerOwned(string scriptPath)
    {
        var name = Path.GetFileName(Resolve(scriptPath));
        if (name.Equals("cooling_functions.lua", StringComparison.OrdinalIgnoreCase))
            return true;

        return name.StartsWith("cooling_control_", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith("_sample.lua", StringComparison.OrdinalIgnoreCase);
    }

    public static string InstallerOwnedMessage(string scriptPath)
    {
        var name = Path.GetFileName(Resolve(scriptPath));
        if (name.Equals("cooling_functions.lua", StringComparison.OrdinalIgnoreCase))
            return "cooling_functions.lua is replaced on upgrade. Save is refused.";

        return "This sample script is replaced on upgrade. Copy it to cooling_control.lua and point ScriptPath at that file. Save is refused.";
    }

    public static bool CanWrite(string scriptPath)
    {
        if (IsInstallerOwned(scriptPath) || !File.Exists(Resolve(scriptPath)))
            return false;

        try
        {
            using var stream = File.Open(Resolve(scriptPath), FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            return stream.CanWrite;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static ScriptReadResult Read(string scriptPath)
    {
        var path = Resolve(scriptPath);
        if (!File.Exists(path))
            throw new InvalidOperationException($"ScriptPath '{scriptPath}' does not exist.");

        var bytes = File.ReadAllBytes(path);
        var (text, hasBom) = Decode(bytes);
        var writable = CanWrite(path);
        var message = IsInstallerOwned(path)
            ? InstallerOwnedMessage(path)
            : writable ? "" : "The service cannot write this script.";
        return new ScriptReadResult(path, text, ScriptHash.OfBytes(bytes), writable, hasBom, message);
    }

    public static void EnsureSavableText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            throw new InvalidOperationException("Script text is empty.");

        var bytes = StrictUtf8.GetBytes(text);
        if (bytes.Length > MaxBytes)
            throw new InvalidOperationException("Script is larger than 64 KiB.");
    }

    public static byte[] Encode(string text, bool withBom)
    {
        var body = StrictUtf8.GetBytes(text);
        if (!withBom)
            return body;

        var bytes = new byte[body.Length + 3];
        bytes[0] = 0xEF;
        bytes[1] = 0xBB;
        bytes[2] = 0xBF;
        Buffer.BlockCopy(body, 0, bytes, 3, body.Length);
        return bytes;
    }

    public static void Save(string scriptPath, string text)
    {
        EnsureSavableText(text);
        var path = Resolve(scriptPath);
        if (IsInstallerOwned(path))
            throw new InvalidOperationException(InstallerOwnedMessage(path));
        if (!File.Exists(path))
            throw new InvalidOperationException($"ScriptPath '{scriptPath}' does not exist.");
        if (!CanWrite(path))
            throw new InvalidOperationException("The service cannot write this script.");

        var current = File.ReadAllBytes(path);
        var (_, hasBom) = Decode(current);
        var backup = BackupPath(path);
        File.WriteAllBytes(backup, current);
        ReplaceAtomically(path, Encode(text, hasBom));
    }

    public static void Revert(string scriptPath)
    {
        var path = Resolve(scriptPath);
        if (IsInstallerOwned(path))
            throw new InvalidOperationException(InstallerOwnedMessage(path));

        var backup = BackupPath(path);
        if (!File.Exists(backup))
            throw new InvalidOperationException("No backup is available.");
        if (!File.Exists(path))
            throw new InvalidOperationException($"ScriptPath '{scriptPath}' does not exist.");
        if (!CanWrite(path))
            throw new InvalidOperationException("The service cannot write this script.");

        ReplaceAtomically(path, File.ReadAllBytes(backup));
    }

    public static string DecodeBody(byte[] body)
    {
        try
        {
            return StrictUtf8.GetString(body);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidOperationException("Script text must be UTF-8.");
        }
    }

    private static (string Text, bool HasBom) Decode(byte[] bytes)
    {
        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var payload = hasBom ? bytes.AsSpan(3) : bytes.AsSpan();
        try
        {
            return (StrictUtf8.GetString(payload), hasBom);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidOperationException("Script file must be UTF-8.");
        }
    }

    private static void ReplaceAtomically(string path, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(path) ?? ".";
        var temp = Path.Combine(directory, Path.GetFileName(path) + ".tmp");
        File.WriteAllBytes(temp, bytes);
        try
        {
            File.Replace(temp, path, destinationBackupFileName: null);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch
            {
            }

            throw;
        }
    }
}
