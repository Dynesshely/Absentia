namespace Absentia.Core;

public enum PresenceState
{
    Present,
    Suspect,
    Absent,
    SafeLocked,
    Paused,
    Degraded,
}

public sealed record FaceObservation(bool HasAnyFace, bool IsOwner, double OwnerSimilarity, int FaceCount);

/// <summary>
/// 在场状态机。规则见技术方案 v1.0 §6 与决策记录 D3：
/// 在/不在只由人脸结果决定；键鼠活动最多推迟一次判定，且有绝对上限。
/// </summary>
public sealed class PresenceStateMachine
{
    private readonly Settings _settings;

    private DateTime _lastAnyFaceUtc;
    private DateTime _lastOwnerUtc;
    private DateTime _absentSinceUtc;
    private DateTime _pausedUntilUtc;
    private DateTime _ownerReturnSinceUtc;
    private int _ownerMissStreak;
    private DateTime _lastFailCountedUtc;
    private int _failStreak;
    private bool _lastWasOwner;
    private bool _powerSuspended;

    public PresenceStateMachine(Settings settings)
    {
        _settings = settings;
    }

    public PresenceState State { get; private set; } = PresenceState.Present;
    public DateTime AbsentSinceUtc => _absentSinceUtc;
    public int FailStreak => _failStreak;

    /// <summary>是否已因系统睡眠 / 会话断开而挂起。挂起期间 <see cref="Update"/> 直接返回。</summary>
    public bool IsPowerSuspended => _powerSuspended;

    public event EventHandler<PresenceState>? StateChanged;

    /// <summary>连续识别失败达到阈值，调用方应转系统锁屏。</summary>
    public event Action? FaceFailLimitReached;

    public void Start(DateTime now)
    {
        _lastAnyFaceUtc = now;
        _lastOwnerUtc = now;
        _lastWasOwner = true;
        Transition(PresenceState.Present);
    }

    public void Update(FaceObservation obs, double inputIdleSeconds, DateTime now)
    {
        // 睡眠 / 会话断开期间不判定：醒来瞬间抓帧器可能还没重建好，旧时间戳会把用户直接判缺席。
        if (_powerSuspended)
            return;

        if (State == PresenceState.SafeLocked || State == PresenceState.Degraded)
            return;

        if (State == PresenceState.Paused)
        {
            if (now < _pausedUntilUtc)
                return;

            _lastAnyFaceUtc = now;
            _lastOwnerUtc = now;
            Transition(PresenceState.Present);
            return;
        }

        if (obs.HasAnyFace)
        {
            // 只有「主人」的脸才算在场证据；陌生人的脸不刷新离开计时（Q3 身份判定）
            if (obs.IsOwner)
            {
                _lastAnyFaceUtc = now;
            }

            if (obs.IsOwner)
            {
                _lastOwnerUtc = now;
                _failStreak = 0;
                _lastWasOwner = true;
                _ownerMissStreak = 0;

                if (State is PresenceState.Absent or PresenceState.Suspect)
                {
                    if (_ownerReturnSinceUtc == default)
                    {
                        _ownerReturnSinceUtc = now;
                    }
                    else if ((now - _ownerReturnSinceUtc).TotalSeconds >= _settings.Detection.ReturnGraceSec)
                    {
                        _ownerReturnSinceUtc = default;
                        _absentSinceUtc = default;
                        Transition(PresenceState.Present);
                    }
                }

                return;
            }

            // 有脸但不是主人
            _ownerMissStreak++;
            if (_ownerMissStreak >= 3)
                _ownerReturnSinceUtc = default;
            if (_lastWasOwner && (now - _lastFailCountedUtc).TotalSeconds >= 5)
            {
                _lastFailCountedUtc = now;
                _failStreak++;
                _lastWasOwner = false;
                Log.Warn($"检测到非主人，连续失败 {_failStreak} 次");

                if (_settings.Lock.OnFaceFailTimes > 0 && _failStreak >= _settings.Lock.OnFaceFailTimes)
                {
                    _failStreak = 0;
                    FaceFailLimitReached?.Invoke();
                }
            }
            else if (!_lastWasOwner && _failStreak == 0)
            {
                _lastWasOwner = false;
            }
        }
        else
        {
            // 检测抖动容忍：相机/网络丢帧时不要一帧就清空恢复计时
            _ownerMissStreak++;
            if (_ownerMissStreak >= 3)
                _ownerReturnSinceUtc = default;
        }

        if (State is PresenceState.Present or PresenceState.Suspect)
        {
            var noFaceSec = (now - _lastAnyFaceUtc).TotalSeconds;
            if (noFaceSec < _settings.Detection.LeaveTimeoutSec)
                return;

            // 键鼠活动只能推迟一次，且受 InputGraceMaxSec 封顶（D3）
            var graceAllowed = inputIdleSeconds < 3 && noFaceSec < _settings.Detection.InputGraceMaxSec;
            if (graceAllowed)
            {
                if (State != PresenceState.Suspect)
                    Transition(PresenceState.Suspect);
                return;
            }

            _absentSinceUtc = now;
            Transition(PresenceState.Absent);
        }
    }

    /// <summary>
    /// 系统即将睡眠（或会话断开）时调用：先撤下 present。
    /// 只有 Present 会降为 Suspect（SupervisorClient 会把它写成 unknown），其它状态保持原样；
    /// 之后的 <see cref="Update"/> 在被 <see cref="OnPowerResume"/> 唤醒前一律直接返回。
    /// </summary>
    public void OnPowerSuspend(DateTime now)
    {
        _powerSuspended = true;

        // 不能把「睡着」算作「人离开了」：先撤掉 present（Present→Suspect），但不启动缺席计时。
        if (State == PresenceState.Present)
            Transition(PresenceState.Suspect);
    }

    /// <summary>
    /// 系统恢复（或检测到观测间隔异常大）时调用：把所有时间基准重置到 now。
    /// 不直接回到 Present —— Present 会降为 Suspect，必须等新鲜的主人脸持续 ReturnGraceSec 才恢复；
    /// Absent 保持 Absent、Paused 保留墙钟到期时间、SafeLocked / Degraded 不动。
    /// </summary>
    public void OnPowerResume(DateTime now)
    {
        _powerSuspended = false;

        // 睡眠期间 DateTime.UtcNow 照走；不重置这些基准的话，醒来第一次 Update 的 noFaceSec
        // 已经是几十分钟，会立刻判 Absent → 把刚回家的用户锁在门外。
        _lastAnyFaceUtc = now;
        _lastOwnerUtc = now;
        _absentSinceUtc = default;
        _ownerReturnSinceUtc = default;
        _ownerMissStreak = 0;
        _lastFailCountedUtc = default;
        _failStreak = 0;
        // 恢复后第一个陌生人要能被正常计数，所以把「上一帧是主人」置回 true。
        _lastWasOwner = true;

        if (State == PresenceState.Present)
            Transition(PresenceState.Suspect);
    }

    public void Pause(DateTime now)
    {
        _pausedUntilUtc = now.AddMinutes(Math.Max(1, _settings.Pause.DefaultMinutes));
        Transition(PresenceState.Paused);
        Log.Info($"暂停判定直到 {_pausedUntilUtc:HH:mm:ss}");
    }

    public void Resume(DateTime now)
    {
        _lastAnyFaceUtc = now;
        _lastOwnerUtc = now;
        Transition(PresenceState.Present);
    }

    public void MarkDegraded()
    {
        Transition(PresenceState.Degraded);
    }

    public void MarkHealthy(DateTime now)
    {
        _lastAnyFaceUtc = now;
        _lastOwnerUtc = now;
        if (State == PresenceState.Degraded)
            Transition(PresenceState.Present);
    }

    public void MarkSystemLocked()
    {
        Transition(PresenceState.SafeLocked);
    }

    public void MarkSystemUnlocked(DateTime now)
    {
        _lastAnyFaceUtc = now;
        _lastOwnerUtc = now;
        _absentSinceUtc = default;
        _ownerReturnSinceUtc = default;
        Transition(PresenceState.Present);
    }

    private void Transition(PresenceState next)
    {
        if (next == State)
            return;

        Log.Info($"状态 {State} -> {next}");
        State = next;
        StateChanged?.Invoke(this, next);
    }
}
