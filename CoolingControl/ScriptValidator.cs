namespace CoolingControl;

public readonly record struct ScriptValidationResult(bool Ok, string Message, int? Line);

internal static class ScriptValidator
{
    public static ScriptValidationResult Validate(ConfigHelper config, string? text)
    {
        try
        {
            ScriptFile.EnsureSavableText(text);
        }
        catch (InvalidOperationException ex)
        {
            return new ScriptValidationResult(false, ex.Message, null);
        }

        var directory = Path.Combine(Path.GetTempPath(), "CoolingControl");
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".lua");
        File.WriteAllText(temp, text, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        try
        {
            using var script = new ControlScript(config, temp);
            return new ScriptValidationResult(true, "", null);
        }
        catch (Exception ex)
        {
            var message = ex.Message.Replace(temp, config.Config.ScriptPath, StringComparison.Ordinal);
            return new ScriptValidationResult(false, message, ScriptError.TryParseLine(ex.Message) ?? ScriptError.TryParseLine(message));
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch
            {
            }
        }
    }
}
