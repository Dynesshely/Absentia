namespace Absentia.Core;

/// <summary>escape 序列中的一次输入。键盘用虚拟键码，鼠标用按钮编号。</summary>
public enum EscapeInputKind
{
    Key,
    Mouse,
}

public readonly record struct EscapeInput(EscapeInputKind Kind, int Code)
{
    public static EscapeInput Key(int virtualKey) => new(EscapeInputKind.Key, virtualKey);
    public static EscapeInput Mouse(int button) => new(EscapeInputKind.Mouse, button);
}

/// <summary>
/// escape 序列匹配器 —— 纯状态机，O(1)、无分配，可直接在低级钩子回调里调用。
/// 规则见 .meta 决策记录 Q9 与技术方案 v1.0 §7.3：
///   - 只有 KeyDown 参与计数，KeyUp 忽略；
///   - 按住不放的自动重复只算一次；
///   - 任何不符合期望的输入立刻把进度重置（若该输入正是序列首项，则进度为 1）；
///   - 不做时长判定、不做二次确认。
/// </summary>
public sealed class EscapeSequenceMatcher
{
    private readonly EscapeInput[] _sequence;
    private readonly HashSet<EscapeInput> _held = new();
    private int _index;

    public EscapeSequenceMatcher(IEnumerable<EscapeInput> sequence)
    {
        ArgumentNullException.ThrowIfNull(sequence);
        _sequence = sequence.ToArray();
        if (_sequence.Length == 0)
            throw new ArgumentException("escape sequence must not be empty", nameof(sequence));
    }

    public int Length => _sequence.Length;
    public int Progress => _index;
    public IReadOnlyList<EscapeInput> Sequence => _sequence;

    /// <summary>收到一次按下。返回 true 表示序列在这一次输入上完成。</summary>
    public bool OnDown(EscapeInput input)
    {
        if (!_held.Add(input))
            return false; // 自动重复

        if (_index < _sequence.Length && _sequence[_index] == input)
        {
            _index++;
            if (_index == _sequence.Length)
            {
                _index = 0;
                return true;
            }
            return false;
        }

        _index = _sequence[0] == input ? 1 : 0;
        return false;
    }

    /// <summary>收到一次抬起（仅用于解除自动重复抑制）。</summary>
    public void OnUp(EscapeInput input) => _held.Remove(input);

    public void Reset()
    {
        _index = 0;
        _held.Clear();
    }
}
