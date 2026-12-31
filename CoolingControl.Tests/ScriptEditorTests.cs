using System.Text.Json;
using CoolingControl;
using Xunit;

namespace CoolingControl.Tests;

public class ScriptEditorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _scriptPath;
    private readonly string _configPath;
    private readonly string _otherPath;

    public ScriptEditorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(_tempDir);
        _scriptPath = Path.Combine(_tempDir, "cooling_control.lua");
        _otherPath = Path.Combine(_tempDir, "other.lua");
        _configPath = Path.Combine(_tempDir, "config.json");
        File.WriteAllText(_scriptPath, ValidScript(40));
        File.WriteAllText(_otherPath, ValidScript(10));
        WriteConfig(_scriptPath);
    }

    public void Dispose() => Directory.Delete(_tempDir, recursive: true);

    [Fact]
    public void Save_WritesOnlyTheResolvedScriptPath()
    {
        var editor = CreateEditor(out _, out _);
        var otherBefore = File.ReadAllBytes(_otherPath);

        Assert.True(editor.TrySave(ValidScript(55), out var status, out _));

        Assert.Equal(200, status);
        Assert.Equal(ValidScript(55), File.ReadAllText(_scriptPath));
        Assert.Equal(otherBefore, File.ReadAllBytes(_otherPath));
    }

    [Theory]
    [InlineData("cooling_functions.lua")]
    [InlineData("cooling_control_aio_sample.lua")]
    [InlineData("cooling_control_aio_with_sensor_sample.lua")]
    [InlineData("cooling_control_aircooling_sample.lua")]
    [InlineData("cooling_control_cfg_access_sample.lua")]
    [InlineData("cooling_control_gpu_sample.lua")]
    [InlineData("cooling_control_profiles_sample.lua")]
    public void Save_RefusesInstallerOwnedScripts(string fileName)
    {
        var path = Path.Combine(_tempDir, fileName);
        File.WriteAllText(path, ValidScript(40));
        WriteConfig(path);
        var before = File.ReadAllBytes(path);
        var editor = CreateEditor(out _, out _);

        var saved = editor.TrySave(ValidScript(55), out var status, out var message);

        Assert.False(saved);
        Assert.Equal(400, status);
        Assert.Contains("refused", message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.False(editor.Get().Writable);
    }

    [Fact]
    public void Save_AllowsScriptPathOutsideTheApplicationDirectory()
    {
        var outside = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName(), "custom.lua");
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        File.WriteAllText(outside, ValidScript(40));
        WriteConfig(outside);
        var editor = CreateEditor(out _, out _);

        try
        {
            Assert.True(editor.Get().Writable);
            Assert.True(editor.TrySave(ValidScript(61), out var status, out _));
            Assert.Equal(200, status);
            Assert.Equal(ValidScript(61), File.ReadAllText(outside));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(outside)!, recursive: true);
        }
    }

    [Fact]
    public void FailedValidation_DoesNotChangeTheFileBytes()
    {
        var editor = CreateEditor(out _, out _);
        var before = File.ReadAllBytes(_scriptPath);

        var saved = editor.TrySave("function calculate_controls(", out var status, out _);

        Assert.False(saved);
        Assert.Equal(400, status);
        Assert.Equal(before, File.ReadAllBytes(_scriptPath));
        Assert.False(File.Exists(_scriptPath + ".bak"));
    }

    [Fact]
    public void Save_WritesBackupOfThePreviousBytes()
    {
        var editor = CreateEditor(out _, out _);
        var previous = File.ReadAllBytes(_scriptPath);

        Assert.True(editor.TrySave(ValidScript(55), out _, out _));

        Assert.Equal(previous, File.ReadAllBytes(_scriptPath + ".bak"));
        Assert.Equal(ValidScript(55), File.ReadAllText(_scriptPath));
    }

    [Fact]
    public void Revert_RestoresTheBackupBytes()
    {
        var editor = CreateEditor(out _, out _);
        var previous = File.ReadAllBytes(_scriptPath);
        Assert.True(editor.TrySave(ValidScript(55), out _, out _));

        Assert.True(editor.TryRevert(out var status, out _));

        Assert.Equal(200, status);
        Assert.Equal(previous, File.ReadAllBytes(_scriptPath));
    }

    [Fact]
    public void LoadedHash_DiffersAfterSaveAndMatchesAfterSuccessfulReload()
    {
        var editor = CreateEditor(out var loaded, out var config);
        using (var script = new ControlScript(config))
            loaded.MarkLoaded(script.LoadedHash);

        var before = editor.Get();
        Assert.True(before.Loaded);
        Assert.Equal(before.SavedHash, before.LoadedHash);

        Assert.True(editor.TrySave(ValidScript(55), out _, out _));
        var saved = editor.Get();
        Assert.False(saved.Loaded);
        Assert.NotEqual(saved.SavedHash, saved.LoadedHash);

        using (var script = new ControlScript(config))
            loaded.MarkLoaded(script.LoadedHash);

        var reloaded = editor.Get();
        Assert.True(reloaded.Loaded);
        Assert.Equal(reloaded.SavedHash, reloaded.LoadedHash);
    }

    [Fact]
    public void Save_BodyOver64KiB_IsRejected()
    {
        var editor = CreateEditor(out _, out _);
        var before = File.ReadAllBytes(_scriptPath);
        var oversized = ValidScript(40) + new string('x', ScriptFile.MaxBytes);

        Assert.False(editor.TrySave(oversized, out var status, out var message));
        Assert.Equal(400, status);
        Assert.Contains("64 KiB", message);
        Assert.Equal(before, File.ReadAllBytes(_scriptPath));
    }

    [Fact]
    public void Save_EmptyBody_IsRejected()
    {
        var editor = CreateEditor(out _, out _);
        var before = File.ReadAllBytes(_scriptPath);

        Assert.False(editor.TrySave("", out var status, out var message));
        Assert.Equal(400, status);
        Assert.Contains("empty", message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, File.ReadAllBytes(_scriptPath));
    }

    [Fact]
    public void Save_WhileReloadBusy_Is409()
    {
        var editor = CreateEditor(out _, out _, out var reload, out _);
        Assert.True(reload.TryBegin(false, out _, out _));

        Assert.False(editor.TrySave(ValidScript(55), out var status, out var message));
        Assert.Equal(409, status);
        Assert.Equal("Config reload is already running.", message);
    }

    [Fact]
    public void AllowLocal_RejectsARemoteRequest()
    {
        Assert.True(ScriptEditor.AllowLocal(true));
        Assert.False(ScriptEditor.AllowLocal(false));
    }

    private ScriptEditor CreateEditor(out LoadedScriptState loaded, out ConfigHelper config) =>
        CreateEditor(out loaded, out config, out _, out _);

    private ScriptEditor CreateEditor(
        out LoadedScriptState loaded,
        out ConfigHelper config,
        out ConfigReload reload,
        out CalibrationRequest calibration)
    {
        config = new ConfigHelper(_configPath);
        loaded = new LoadedScriptState();
        reload = new ConfigReload();
        calibration = new CalibrationRequest();
        return new ScriptEditor(config, loaded, reload, calibration);
    }

    private void WriteConfig(string scriptPath)
    {
        File.WriteAllText(_configPath, JsonSerializer.Serialize(new Config
        {
            ScriptPath = scriptPath,
            Controls = [new() { Alias = "Fan", Identifier = "/fan/0" }],
            Sensors = []
        }));
    }

    private static string ValidScript(int value) =>
        $"function calculate_controls(sensors)\n    return {{ {{ alias = \"Fan\", value = {value} }} }}\nend\n";
}
