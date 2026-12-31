using CoolingControl;
using Xunit;

namespace CoolingControl.Tests;

public class ScriptErrorTests
{
    [Theory]
    [InlineData("[string \"script.lua\"]:4: unexpected symbol near '<'", 4)]
    [InlineData("cooling_control.lua:12: '=' expected near 'end'", 12)]
    [InlineData("Failed to load Lua script 'x': [string \"tmp.lua\"]:3: unfinished string", 3)]
    public void TryParseLine_ReturnsTheLuaLine(string message, int line)
    {
        Assert.Equal(line, ScriptError.TryParseLine(message));
    }

    [Fact]
    public void TryParseLine_WhenTheMessageHasNoLine_ReturnsNull()
    {
        Assert.Null(ScriptError.TryParseLine("Lua script 'x' must define a 'calculate_controls' function"));
        Assert.Null(ScriptError.TryParseLine(null));
    }
}
