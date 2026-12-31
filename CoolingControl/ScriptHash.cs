using System.Security.Cryptography;

namespace CoolingControl;

internal static class ScriptHash
{
    public static string OfBytes(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string OfFile(string path) => OfBytes(File.ReadAllBytes(path));
}
