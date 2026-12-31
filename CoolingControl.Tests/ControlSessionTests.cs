using System.Text.Json;
using CoolingControl;
using CoolingControl.Platform;
using Xunit;

namespace CoolingControl.Tests;

public class ControlSessionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _scriptPath;
    private readonly string _configPath;

    public ControlSessionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(_tempDir);
        _scriptPath = Path.Combine(_tempDir, "script.lua");
        _configPath = Path.Combine(_tempDir, "config.json");
        File.WriteAllText(_scriptPath, ValidScript(40));
        WriteConfig(_scriptPath);
    }

    public void Dispose() => Directory.Delete(_tempDir, recursive: true);

    [Fact]
    public void ReloadScript_SyntaxError_KeepsPreviousScriptAndDuty()
    {
        var monitor = new FakeMonitor();
        var session = CreateSession(monitor);
        var previous = session.Script;
        Assert.Equal(40f, previous.CalculateControls([])["Fan"]);

        File.WriteAllText(_scriptPath, "function calculate_controls(");
        var result = session.ReloadScript();

        Assert.False(result.Succeeded);
        Assert.Contains("previous script is still running", result.Message);
        Assert.Same(previous, session.Script);
        Assert.Equal(40f, session.Script.CalculateControls([])["Fan"]);
        Assert.Equal(0, monitor.ReleaseCount);
        Assert.False(monitor.Disposed);
    }

    [Fact]
    public void ReloadScript_MissingCalculateControls_KeepsPreviousScript()
    {
        var monitor = new FakeMonitor();
        var session = CreateSession(monitor);
        var previous = session.Script;

        File.WriteAllText(_scriptPath, "function on_start() end");
        var result = session.ReloadScript();

        Assert.False(result.Succeeded);
        Assert.Contains("calculate_controls", result.Message);
        Assert.Same(previous, session.Script);
        Assert.Equal(40f, session.Script.CalculateControls([])["Fan"]);
        Assert.Equal(0, monitor.ReleaseCount);
    }

    [Fact]
    public void ReloadScript_ValidCandidate_ReplacesScriptWithoutReleasingControls()
    {
        var monitor = new FakeMonitor();
        var session = CreateSession(monitor);
        var previous = session.Script;

        File.WriteAllText(_scriptPath, ValidScript(55));
        var result = session.ReloadScript();

        Assert.True(result.Succeeded);
        Assert.NotSame(previous, session.Script);
        Assert.Equal(55f, session.Script.CalculateControls([])["Fan"]);
        Assert.Equal(0, monitor.ReleaseCount);
    }

    [Fact]
    public void ReloadConfig_ReleasesControlsBeforeTheNewScriptLoads()
    {
        var monitor = new FakeMonitor();
        var created = 0;
        var session = new ControlSession(
            new ConfigHelper(_configPath),
            () =>
            {
                created++;
                return created == 1 ? monitor : new FakeMonitor();
            });

        var result = session.ReloadConfig(() => true);

        Assert.True(result.Succeeded);
        Assert.Equal(1, monitor.ReleaseCount);
        Assert.True(monitor.Disposed);
    }

    [Fact]
    public void ReloadConfig_InvalidFile_LeavesPreviousConfigAndDoesNotLoadANewScript()
    {
        var config = new ConfigHelper(_configPath);
        var loads = 0;
        var session = new ControlSession(
            config,
            () => new FakeMonitor(),
            path =>
            {
                loads++;
                return new ControlScript(config, path);
            });
        var previous = session.Script;
        Assert.Equal(1, loads);

        File.WriteAllText(_scriptPath, ValidScript(70));
        File.WriteAllText(_configPath, JsonSerializer.Serialize(new Config
        {
            ScriptPath = "",
            Controls = [new() { Alias = "Rear", Identifier = "/fan/1" }]
        }));

        var result = session.ReloadConfig(() =>
        {
            config.Reload();
            return true;
        });

        Assert.False(result.Succeeded);
        Assert.Equal(1, loads);
        Assert.Same(previous, session.Script);
        Assert.Equal("/fan/0", config.ControlConfigsByAlias["Fan"].Identifier);
        Assert.False(config.ControlConfigsByAlias.ContainsKey("Rear"));
        Assert.Equal(40f, session.Script.CalculateControls([])["Fan"]);
    }

    [Fact]
    public void ReloadConfig_DisposesTheReleasedMonitorBeforeCreatingTheReplacement()
    {
        var original = new FakeMonitor();
        var started = false;
        var session = new ControlSession(
            new ConfigHelper(_configPath),
            () =>
            {
                if (!started)
                {
                    started = true;
                    return original;
                }

                Assert.True(original.Disposed);
                return new FakeMonitor();
            });

        var result = session.ReloadConfig(() => true);

        Assert.True(result.Succeeded);
        Assert.True(original.Disposed);
        Assert.NotSame(original, session.Monitor);
        Assert.Empty(session.Monitor!.GetSensorValues());
    }

    [Fact]
    public void ReloadConfig_MonitorFactoryFailsOnceThenSucceeds_UsesTheNewMonitor()
    {
        var original = new FakeMonitor();
        var calls = 0;
        FakeMonitor? replacement = null;
        var session = new ControlSession(
            new ConfigHelper(_configPath),
            () =>
            {
                calls++;
                if (calls == 1)
                    return original;
                Assert.True(original.Disposed);
                if (calls == 2)
                    throw new InvalidOperationException("monitor failed");
                replacement = new FakeMonitor();
                return replacement;
            });

        var result = session.ReloadConfig(() => true);

        Assert.True(result.Succeeded);
        Assert.Equal(3, calls);
        Assert.True(original.Disposed);
        Assert.Same(replacement, session.Monitor);
        Assert.False(replacement!.Disposed);
        Assert.Empty(session.Monitor!.GetSensorValues());
        Assert.Equal(40f, session.Script.CalculateControls([])["Fan"]);
    }

    [Fact]
    public void ReloadConfig_MonitorRecreationKeepsFailing_DoesNotLeaveADisposedMonitor()
    {
        var original = new FakeMonitor();
        var calls = 0;
        var allowCreate = false;
        FakeMonitor? replacement = null;
        var session = new ControlSession(
            new ConfigHelper(_configPath),
            () =>
            {
                calls++;
                if (calls == 1)
                    return original;
                if (!allowCreate)
                    throw new InvalidOperationException("monitor failed");
                replacement = new FakeMonitor();
                return replacement;
            });
        var previous = session.Script;

        var result = session.ReloadConfig(() => true);

        Assert.False(result.Succeeded);
        Assert.True(original.Disposed);
        Assert.NotSame(original, session.Monitor);
        Assert.Null(session.Monitor);
        Assert.Same(previous, session.Script);
        Assert.Equal(40f, session.Script.CalculateControls([])["Fan"]);

        allowCreate = true;
        Assert.True(session.TryRestoreMonitor());
        Assert.Same(replacement, session.Monitor);
        Assert.Empty(session.Monitor!.GetSensorValues());
    }

    [Fact]
    public void ResumeAfterCalibration_MonitorRecreationKeepsFailing_DoesNotLeaveADisposedMonitor()
    {
        var original = new FakeMonitor();
        var calls = 0;
        var allowCreate = false;
        FakeMonitor? replacement = null;
        var session = new ControlSession(
            new ConfigHelper(_configPath),
            () =>
            {
                calls++;
                if (calls == 1)
                    return original;
                if (!allowCreate)
                    throw new InvalidOperationException("monitor failed");
                replacement = new FakeMonitor();
                return replacement;
            });

        var result = session.ResumeAfterCalibration(() => true);

        Assert.False(result.Succeeded);
        Assert.True(original.Disposed);
        Assert.NotSame(original, session.Monitor);
        Assert.Null(session.Monitor);
        Assert.Equal(40f, session.Script.CalculateControls([])["Fan"]);

        allowCreate = true;
        Assert.True(session.TryRestoreMonitor());
        Assert.Same(replacement, session.Monitor);
        Assert.Empty(session.Monitor!.GetSensorValues());
    }

    [Fact]
    public void ReloadScript_OnStartThrows_KeepsPreviousScript()
    {
        var monitor = new FakeMonitor();
        var session = CreateSession(monitor);
        var previous = session.Script;

        File.WriteAllText(_scriptPath,
            """
            function on_start()
                error("start failed")
            end

            function calculate_controls(sensors)
                return { { alias = "Fan", value = 99 } }
            end
            """);
        var result = session.ReloadScript();

        Assert.False(result.Succeeded);
        Assert.Contains("previous script is still running", result.Message);
        Assert.Same(previous, session.Script);
        Assert.Equal(40f, session.Script.CalculateControls([])["Fan"]);
        Assert.Equal(0, monitor.ReleaseCount);
        Assert.False(monitor.Disposed);
    }

    [Fact]
    public void ReloadScript_Failure_DoesNotThrow()
    {
        var session = CreateSession(new FakeMonitor());
        File.WriteAllText(_scriptPath, "function calculate_controls(");

        var result = session.ReloadScript();

        Assert.False(result.Succeeded);
        Assert.Equal(40f, session.Script.CalculateControls([])["Fan"]);
    }

    [Fact]
    public void ResumeAfterCalibration_ScriptFailure_DoesNotReportSaved()
    {
        var session = CreateSession(new FakeMonitor());
        File.WriteAllText(_scriptPath, "function calculate_controls(");

        var result = session.ResumeAfterCalibration(() => true);

        Assert.False(result.Succeeded);
        Assert.Contains("did not resume", result.Message);
        Assert.Equal(40f, session.Script.CalculateControls([])["Fan"]);
    }

    private ControlSession CreateSession(FakeMonitor monitor) =>
        new(new ConfigHelper(_configPath), () => monitor);

    private void WriteConfig(string scriptPath)
    {
        var config = new Config
        {
            ScriptPath = scriptPath,
            Controls = [new() { Alias = "Fan", Identifier = "/fan/0" }],
            Sensors = []
        };
        File.WriteAllText(_configPath, JsonSerializer.Serialize(config));
    }

    private static string ValidScript(int value) =>
        $$"""
        function calculate_controls(sensors)
            return { { alias = "Fan", value = {{value}} } }
        end
        """;

    private sealed class FakeMonitor : IMonitoringPlatform
    {
        public int ReleaseCount { get; private set; }
        public bool Disposed { get; private set; }

        public Dictionary<string, float?> GetSensorValues()
        {
            if (Disposed)
                throw new ObjectDisposedException(nameof(FakeMonitor));
            return [];
        }
        public Dictionary<string, float?> GetControlRPMValues() => [];
        public Dictionary<string, float?> GetControlValues() => [];
        public Dictionary<string, bool> SetControls(Dictionary<string, float> controlValues, bool force = false)
        {
            if (Disposed)
                throw new ObjectDisposedException(nameof(FakeMonitor));
            return controlValues.ToDictionary(pair => pair.Key, _ => true);
        }

        public Dictionary<string, bool> ReleaseControls()
        {
            ReleaseCount++;
            return [];
        }

        public IReadOnlyList<HardwareChannel> GetHardwareCatalog() => [];
        public void Suspend() { }
        public void Resume() { }
        public void Dispose() => Disposed = true;
    }
}
