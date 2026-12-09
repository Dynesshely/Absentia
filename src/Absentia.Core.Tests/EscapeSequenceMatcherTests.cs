using Absentia.Core;

namespace Absentia.Core.Tests;

public class EscapeSequenceMatcherTests
{
    private const int RShift = 0xA1;
    private const int Esc = 0x1B;

    private static EscapeSequenceMatcher Default()
        => new(VkNames.ParseSequence(["RightShift", "RightShift", "Esc", "Esc", "Esc"], out _));

    private static bool Press(EscapeSequenceMatcher m, int vk)
    {
        var input = EscapeInput.Key(vk);
        var result = m.OnDown(input);
        m.OnUp(input);
        return result;
    }

    [Fact]
    public void Default_sequence_triggers_on_last_key_only()
    {
        var m = Default();

        Assert.False(Press(m, RShift));
        Assert.False(Press(m, RShift));
        Assert.False(Press(m, Esc));
        Assert.False(Press(m, Esc));
        Assert.True(Press(m, Esc));
    }

    [Fact]
    public void Wrong_key_resets_progress()
    {
        var m = Default();

        Press(m, RShift);
        Press(m, RShift);
        Assert.Equal(2, m.Progress);

        Press(m, 0x41); // 'A'
        Assert.Equal(0, m.Progress);
    }

    [Fact]
    public void Duplicate_of_first_item_restarts_progress()
    {
        var m = Default();

        Press(m, RShift);
        Press(m, RShift);
        Press(m, RShift); // 期望 Esc，但收到 RShift

        Assert.Equal(1, m.Progress);
    }

    [Fact]
    public void Held_key_auto_repeat_is_ignored()
    {
        var m = Default();
        var input = EscapeInput.Key(RShift);

        Assert.False(m.OnDown(input));
        Assert.False(m.OnDown(input)); // 按住不放的重复
        Assert.Equal(1, m.Progress);
    }

    [Fact]
    public void KeyUp_does_not_advance_progress()
    {
        var m = Default();
        m.OnUp(EscapeInput.Key(RShift));
        Assert.Equal(0, m.Progress);
    }

    [Fact]
    public void Empty_sequence_throws()
    {
        Assert.Throws<ArgumentException>(() => new EscapeSequenceMatcher([]));
    }

    [Fact]
    public void Mouse_events_are_supported_in_sequence()
    {
        var m = new EscapeSequenceMatcher([EscapeInput.Key(RShift), EscapeInput.Mouse(1)]);

        Assert.False(m.OnDown(EscapeInput.Key(RShift)));
        m.OnUp(EscapeInput.Key(RShift));
        Assert.True(m.OnDown(EscapeInput.Mouse(1)));
    }
}
