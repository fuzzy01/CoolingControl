using System.Text.Json;
using CoolingControl;
using Xunit;

namespace CoolingControl.Tests;

public class ControlScriptTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _scriptPath;
    private readonly string _configPath;

    public ControlScriptTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(_tempDir);
        _scriptPath = Path.Combine(_tempDir, "script.lua");
        _configPath = Path.Combine(_tempDir, "config.json");
    }

    public void Dispose() => Directory.Delete(_tempDir, recursive: true);

    [Fact]
    public void CalculateControls_UsesSensorsAndConfiguration_ReturnsPercentage()
    {
        using var script = CreateScript(
            """
            function calculate_controls(sensors)
                return {
                    {
                        alias = "Fan",
                        value = sensors["CPU Temp"] + control_config["Fan"].step_up
                            + (sensor_config["CPU Temp"].identifier == "/cpu/0/temp/0" and 1)
                    }
                }
            end
            """);

        var result = script.CalculateControls(new() { ["CPU Temp"] = 40f });

        Assert.Equal(49f, result["Fan"]);
    }

    [Fact]
    public void CalculateControls_RpmOutput_ConvertsUsingCalibration()
    {
        using var script = CreateScript(
            """
            function calculate_controls(sensors)
                return { { alias = "Fan", rpm = 1500 } }
            end
            """);

        var result = script.CalculateControls([]);

        Assert.Equal(60f, result["Fan"]);
    }

    [Fact]
    public void CalculateControls_BeatDetune_SpreadsCloseRpmTargets()
    {
        using var script = CreateScript(
            """
            function calculate_controls(sensors)
                return {
                    { alias = "FanA", rpm = 1000 },
                    { alias = "FanB", rpm = 1080 }
                }
            end
            """,
            [CalibratedFan("FanA", "/fan/0", beatDetune: true), CalibratedFan("FanB", "/fan/1", beatDetune: true)]);

        var result = script.CalculateControls([]);

        Assert.Equal(PercentForRpm(1000f), result["FanA"]);
        Assert.Equal(PercentForRpm(1150f), result["FanB"]);
    }

    [Fact]
    public void CalculateControls_BeatDetuneDisabled_KeepsScriptRpm()
    {
        using var script = CreateScript(
            """
            function calculate_controls(sensors)
                return {
                    { alias = "FanA", rpm = 1000 },
                    { alias = "FanB", rpm = 1080 }
                }
            end
            """,
            [CalibratedFan("FanA", "/fan/0", beatDetune: false), CalibratedFan("FanB", "/fan/1", beatDetune: false)]);

        var result = script.CalculateControls([]);

        Assert.Equal(PercentForRpm(1000f), result["FanA"]);
        Assert.Equal(PercentForRpm(1080f), result["FanB"]);
    }

    [Fact]
    public void CalculateControls_BeatDetune_IgnoresStoppedFan()
    {
        using var script = CreateScript(
            """
            function calculate_controls(sensors)
                return {
                    { alias = "FanA", rpm = 0 },
                    { alias = "FanB", rpm = 1000 }
                }
            end
            """,
            [CalibratedFan("FanA", "/fan/0", beatDetune: true), CalibratedFan("FanB", "/fan/1", beatDetune: true)]);

        var result = script.CalculateControls([]);

        Assert.Equal(20f, result["FanA"]);
        Assert.Equal(PercentForRpm(1000f), result["FanB"]);
    }

    [Fact]
    public void CalculateControls_BeatDetune_ZeroPercentStaysOff()
    {
        using var script = CreateScript(
            """
            function calculate_controls(sensors)
                return {
                    { alias = "FanA", value = 0 },
                    { alias = "FanB", rpm = 1000 }
                }
            end
            """,
            [CalibratedFan("FanA", "/fan/0", beatDetune: true), CalibratedFan("FanB", "/fan/1", beatDetune: true)]);

        var result = script.CalculateControls([]);

        Assert.Equal(0f, result["FanA"]);
        Assert.Equal(PercentForRpm(1000f), result["FanB"]);
    }

    [Fact]
    public void CalculateControls_BeatDetune_SamePercent_LocksDifferentCurves()
    {
        using var script = CreateScript(
            """
            function calculate_controls(sensors)
                return {
                    { alias = "Rear Fan", value = 50 },
                    { alias = "Front Fan", value = 50 }
                }
            end
            """,
            [
                CurveFan("Rear Fan", "/fan/rear", 1000f, 2600f),
                CurveFan("Front Fan", "/fan/front", 1010f, 2610f)
            ]);

        var result = script.CalculateControls([]);

        Assert.Equal(1600f, RpmOnCurve(result["Rear Fan"], 1000f, 2600f), 2);
        Assert.Equal(1600f, RpmOnCurve(result["Front Fan"], 1010f, 2610f), 2);
    }

    [Fact]
    public void CalculateControls_BeatDetune_UsesConfiguredMatchWindow()
    {
        using var script = CreateScript(
            """
            function calculate_controls(sensors)
                return {
                    { alias = "Rear Fan", rpm = 1504 },
                    { alias = "Front Fan", rpm = 1517 }
                }
            end
            """,
            [CalibratedFan("Rear Fan", "/fan/rear", beatDetune: true), CalibratedFan("Front Fan", "/fan/front", beatDetune: true)],
            matchWindowRpm: 0f);

        var result = script.CalculateControls([]);

        Assert.Equal(PercentForRpm(1504f), result["Rear Fan"]);
        Assert.Equal(PercentForRpm(1654f), result["Front Fan"]);
    }

    [Fact]
    public void CalculateControls_BeatDetune_SpreadsPercentTargets()
    {
        float lowPercent = PercentForRpm(1000f);
        float highPercent = PercentForRpm(1080f);
        using var script = CreateScript(
            $$"""
            function calculate_controls(sensors)
                return {
                    { alias = "FanA", value = {{lowPercent.ToString(System.Globalization.CultureInfo.InvariantCulture)}} },
                    { alias = "FanB", value = {{highPercent.ToString(System.Globalization.CultureInfo.InvariantCulture)}} }
                }
            end
            """,
            [CalibratedFan("FanA", "/fan/0", beatDetune: true), CalibratedFan("FanB", "/fan/1", beatDetune: true)]);

        var result = script.CalculateControls([]);

        Assert.Equal(PercentForRpm(1000f), result["FanA"]);
        Assert.Equal(PercentForRpm(1150f), result["FanB"]);
    }

    [Fact]
    public void LifecycleCallbacks_UpdateLuaState()
    {
        using var script = CreateScript(
            """
            local state = 0

            function initialize()
                state = state + 1
            end

            function on_start()
                state = state + 1
            end

            function on_suspend()
                state = state + 1
            end

            function on_resume()
                state = state + 1
            end

            function on_stop()
                state = state + 1
            end

            function calculate_controls(sensors)
                return { { alias = "Fan", value = state } }
            end
            """);

        Assert.Equal(1f, script.CalculateControls([])["Fan"]);

        script.OnStart();
        script.OnSuspend();
        script.OnResume();
        script.OnStop();

        Assert.Equal(5f, script.CalculateControls([])["Fan"]);
    }

    [Fact]
    public void OnPowerSourceChanged_PassesAcPowerStateToLua()
    {
        using var script = CreateScript(
            """
            local power_state = -1

            function on_power_source_changed(is_ac_powered)
                power_state = is_ac_powered and 1 or 0
            end

            function calculate_controls(sensors)
                return { { alias = "Fan", value = power_state } }
            end
            """);

        Assert.Equal(-1f, script.CalculateControls([])["Fan"]);

        script.OnPowerSourceChanged(true);
        Assert.Equal(1f, script.CalculateControls([])["Fan"]);

        script.OnPowerSourceChanged(false);
        Assert.Equal(0f, script.CalculateControls([])["Fan"]);
    }

    [Fact]
    public void OnPowerSourceChanged_CallbackNotDefined_DoesNotThrow()
    {
        using var script = CreateScript(
            """
            function calculate_controls(sensors)
                return { { alias = "Fan", value = 0 } }
            end
            """);

        script.OnPowerSourceChanged(true);
    }

    [Fact]
    public void CalculateControls_InvalidEntries_AreIgnoredAndLastDuplicateWins()
    {
        using var script = CreateScript(
            """
            function calculate_controls(sensors)
                return {
                    { alias = "Fan", value = 25 },
                    { alias = "Unknown Fan", value = 50 },
                    { value = 50 },
                    { alias = "Pump" },
                    { alias = "Pump", value = "invalid" },
                    { alias = "Fan", value = 30 }
                }
            end
            """,
            controls:
            [
                new() { Alias = "Fan", Identifier = "/fan/0" },
                new() { Alias = "Pump", Identifier = "/fan/1" }
            ]);

        var result = script.CalculateControls([]);

        Assert.Single(result);
        Assert.Equal(30f, result["Fan"]);
    }

    [Fact]
    public void Constructor_InvalidLua_ThrowsWithScriptPath()
    {
        File.WriteAllText(_scriptPath, "function calculate_controls(");
        var config = CreateConfig();

        var exception = Assert.Throws<InvalidOperationException>(() => new ControlScript(config));

        Assert.Contains(_scriptPath, exception.Message);
        Assert.Contains("Failed to load Lua script", exception.Message);
    }

    [Fact]
    public void CalculateControls_SeesActiveProfile()
    {
        using var script = CreateScript(
            """
            function calculate_controls(sensors)
                local value = 0
                if active_profile == "silent" then value = 1 end
                if active_profile == "performance" then value = 2 end
                return { { alias = "Fan", value = value } }
            end
            """,
            activeProfile: "silent",
            profiles: ["silent", "performance"]);

        Assert.Equal(1f, script.CalculateControls([])["Fan"]);
    }

    [Fact]
    public void SetActiveProfile_CallsOnProfileChangedOncePerChange()
    {
        using var script = CreateScript(
            """
            local changes = 0

            function on_profile_changed(name)
                changes = changes + 1
            end

            function calculate_controls(sensors)
                return { { alias = "Fan", value = changes } }
            end
            """);

        script.SetActiveProfile("silent");
        script.SetActiveProfile("silent");
        Assert.Equal(1f, script.CalculateControls([])["Fan"]);

        script.SetActiveProfile("balanced");
        Assert.Equal(2f, script.CalculateControls([])["Fan"]);
    }

    [Fact]
    public void SetActiveProfile_CallbackNotDefined_DoesNotThrow()
    {
        using var script = CreateScript(
            """
            function calculate_controls(sensors)
                return { { alias = "Fan", value = 0 } }
            end
            """);

        script.SetActiveProfile("silent");
    }

    [Fact]
    public void Constructor_EmptyActiveProfile_ExposesEmptyGlobal()
    {
        using var script = CreateScript(
            """
            function calculate_controls(sensors)
                local value = active_profile == "" and 1 or 0
                return { { alias = "Fan", value = value } }
            end
            """);

        Assert.Equal(1f, script.CalculateControls([])["Fan"]);
    }

    [Fact]
    public void Constructor_MissingCalculateControls_Throws()
    {
        File.WriteAllText(_scriptPath, "function on_start() end");
        var config = CreateConfig();

        var exception = Assert.Throws<InvalidOperationException>(() => new ControlScript(config));

        Assert.Contains("must define a 'calculate_controls' function", exception.Message);
    }

    [Fact]
    public void Validator_InvalidLua_UsesTheSameFailureAsControlScript()
    {
        const string source = "function calculate_controls(";
        File.WriteAllText(_scriptPath, source);
        var config = CreateConfig();

        var constructor = Assert.Throws<InvalidOperationException>(() => new ControlScript(config));
        var validation = ScriptValidator.Validate(config, source);

        Assert.False(validation.Ok);
        Assert.Contains("Failed to load Lua script", constructor.Message);
        Assert.Contains("Failed to load Lua script", validation.Message);
        var line = ScriptError.TryParseLine(constructor.Message);
        if (line != null)
            Assert.Equal(line, validation.Line);
    }

    [Fact]
    public void Validator_MissingCalculateControls_UsesTheSameFailureAsControlScript()
    {
        const string source = "function on_start() end";
        File.WriteAllText(_scriptPath, source);
        var config = CreateConfig();

        var constructor = Assert.Throws<InvalidOperationException>(() => new ControlScript(config));
        var validation = ScriptValidator.Validate(config, source);

        Assert.False(validation.Ok);
        Assert.Contains("must define a 'calculate_controls' function", constructor.Message);
        Assert.Contains("must define a 'calculate_controls' function", validation.Message);
    }

    [Fact]
    [Trait("Directory", "Current")]
    public void Validator_RequireCoolingFunctions_LoadsFromTheCurrentDirectory()
    {
        // Program.cs sets the current directory to the executable directory.
        // require("config/cooling_functions") resolves from that current directory.
        var configDir = Path.Combine(_tempDir, "config");
        Directory.CreateDirectory(configDir);
        File.WriteAllText(Path.Combine(configDir, "cooling_functions.lua"), "local M = {}\nreturn M\n");
        const string source =
            """
            local cf = require("config/cooling_functions")
            function calculate_controls(sensors)
                return { { alias = "Fan", value = 1 } }
            end
            """;
        File.WriteAllText(_scriptPath, source);
        var config = CreateConfig();
        var previous = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(_tempDir);
        try
        {
            var validation = ScriptValidator.Validate(config, source);
            Assert.True(validation.Ok, validation.Message);
            using var script = new ControlScript(config);
            Assert.Equal(1f, script.CalculateControls([])["Fan"]);
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
        }
    }

    [Fact]
    public void CalculateControls_NonTableResult_Throws()
    {
        using var script = CreateScript(
            """
            function calculate_controls(sensors)
                return 1
            end
            """);

        var exception = Assert.Throws<InvalidOperationException>(() => script.CalculateControls([]));

        Assert.Contains("did not return a valid table", exception.Message);
    }

    private ControlScript CreateScript(string source, List<ControlConfig>? controls = null, string activeProfile = "", List<string>? profiles = null, float matchWindowRpm = 50f)
    {
        File.WriteAllText(_scriptPath, source);
        return new ControlScript(CreateConfig(controls, activeProfile, profiles, matchWindowRpm));
    }

    private ConfigHelper CreateConfig(List<ControlConfig>? controls = null, string activeProfile = "", List<string>? profiles = null, float matchWindowRpm = 50f)
    {
        var config = new Config
        {
            ScriptPath = _scriptPath,
            ActiveProfile = activeProfile,
            Profiles = profiles ?? (string.IsNullOrEmpty(activeProfile) ? [] : [activeProfile]),
            BeatDetuneMatchWindowRpm = matchWindowRpm,
            Controls = controls ??
            [
                new()
                {
                    Alias = "Fan",
                    Identifier = "/fan/0",
                    StepUp = 8f,
                    RPMCalibration =
                    [
                        new() { Control = 20f, Rpm = 500f },
                        new() { Control = 100f, Rpm = 2500f }
                    ]
                }
            ],
            Sensors =
            [
                new() { Alias = "CPU Temp", Identifier = "/cpu/0/temp/0" }
            ]
        };

        File.WriteAllText(_configPath, JsonSerializer.Serialize(config));
        return new ConfigHelper(_configPath);
    }

    private static ControlConfig CurveFan(string alias, string identifier, float lowRpm, float highRpm) => new()
    {
        Alias = alias,
        Identifier = identifier,
        BeatDetune = true,
        RPMCalibration =
        [
            new() { Control = 20f, Rpm = lowRpm },
            new() { Control = 100f, Rpm = highRpm }
        ]
    };

    private static float RpmOnCurve(float percent, float lowRpm, float highRpm) =>
        lowRpm + (highRpm - lowRpm) * ((percent - 20f) / (100f - 20f));

    private static ControlConfig CalibratedFan(string alias, string identifier, bool beatDetune) => new()
    {
        Alias = alias,
        Identifier = identifier,
        BeatDetune = beatDetune,
        RPMCalibration =
        [
            new() { Control = 20f, Rpm = 500f },
            new() { Control = 100f, Rpm = 2500f }
        ]
    };

    private static float PercentForRpm(float rpm) =>
        20f + (100f - 20f) * ((rpm - 500f) / (2500f - 500f));
}
