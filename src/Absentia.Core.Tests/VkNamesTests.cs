using Absentia.Core;

namespace Absentia.Core.Tests;

public class VkNamesTests
{
    [Theory]
    [InlineData("RightShift", 0xA1)]
    [InlineData("LeftShift", 0xA0)]
    [InlineData("Esc", 0x1B)]
    [InlineData("Escape", 0x1B)]
    [InlineData("A", 0x41)]
    [InlineData("a", 0x41)]
    [InlineData("7", 0x37)]
    [InlineData("F12", 0x7B)]
    public void Known_keys_parse(string name, int vk)
    {
        Assert.True(VkNames.TryParse(name, out var input));
        Assert.Equal(EscapeInputKind.Key, input.Kind);
        Assert.Equal(vk, input.Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("NotAKey")]
    [InlineData("F13")]
    public void Unknown_keys_fail(string name)
    {
        Assert.False(VkNames.TryParse(name, out _));
    }

    [Fact]
    public void Default_sequence_parses_to_five_inputs()
    {
        var seq = VkNames.ParseSequence(["RightShift", "RightShift", "Esc", "Esc", "Esc"], out var error);

        Assert.Null(error);
        Assert.Equal(5, seq.Count);
        Assert.Equal(0xA1, seq[0].Code);
        Assert.Equal(0x1B, seq[4].Code);
    }

    [Fact]
    public void Invalid_sequence_reports_error()
    {
        VkNames.ParseSequence(["RightShift", "Nope"], out var error);
        Assert.NotNull(error);
    }
}
