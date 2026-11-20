namespace FactoryBuilder.Core.PackMl;

public enum PackMlState
{
    Stopped,
    Resetting,
    Idle,
    Starting,
    Execute,
    Holding,
    Held,
    Unholding,
    Completing,
    Complete,
    Aborting,
    Aborted,
    Clearing
}

public enum PackMlCommand
{
    Reset,
    Start,
    Hold,
    Unhold,
    Stop,
    Abort,
    Clear
}

public enum EquipmentMode
{
    Auto,
    Manual,
    DryRun
}

public sealed class PackMlStateMachine
{
    public PackMlState CurrentState { get; private set; } = PackMlState.Stopped;
    public EquipmentMode CurrentMode { get; set; } = EquipmentMode.Auto;
    public DateTime LastTransitionUtc { get; private set; } = DateTime.UtcNow;

    public event Action<PackMlState, PackMlState>? StateChanged;

    public bool TryApplyCommand(PackMlCommand cmd, out string? rejectReason)
    {
        rejectReason = null;
        var next = (CurrentState, cmd) switch
        {
            (_, PackMlCommand.Abort) => PackMlState.Aborting,
            (PackMlState.Aborted, PackMlCommand.Clear) => PackMlState.Clearing,
            (PackMlState.Stopped or PackMlState.Complete, PackMlCommand.Reset) => PackMlState.Resetting,
            (PackMlState.Idle, PackMlCommand.Start) => PackMlState.Starting,
            (PackMlState.Execute, PackMlCommand.Hold) => PackMlState.Holding,
            (PackMlState.Held, PackMlCommand.Unhold) => PackMlState.Unholding,
            (PackMlState.Idle or PackMlState.Execute or PackMlState.Held or PackMlState.Starting or PackMlState.Resetting, PackMlCommand.Stop) => PackMlState.Stopped,
            _ => (PackMlState?)null
        };

        if (next is null)
        {
            rejectReason = $"Invalid PackML command '{cmd}' while in '{CurrentState}' state.";
            return false;
        }

        TransitionTo(next.Value);
        return true;
    }

    /// <summary>원점 초기화를 진행할 수 없을 때(예: 실장비 축 원점 미완료) 정지 상태로 되돌린다.</summary>
    public void RevertResetToStopped()
    {
        if (CurrentState == PackMlState.Resetting) TransitionTo(PackMlState.Stopped);
    }

    public void CompleteTransientState()
    {
        var next = CurrentState switch
        {
            PackMlState.Resetting => PackMlState.Idle,
            PackMlState.Starting => PackMlState.Execute,
            PackMlState.Holding => PackMlState.Held,
            PackMlState.Unholding => PackMlState.Execute,
            PackMlState.Completing => PackMlState.Complete,
            PackMlState.Aborting => PackMlState.Aborted,
            PackMlState.Clearing => PackMlState.Stopped,
            _ => CurrentState
        };

        if (next != CurrentState)
        {
            TransitionTo(next);
        }
    }

    public void NotifyLotCompleted()
    {
        if (CurrentState == PackMlState.Execute)
        {
            TransitionTo(PackMlState.Completing);
            TransitionTo(PackMlState.Complete);
        }
    }

    private void TransitionTo(PackMlState next)
    {
        if (CurrentState == next) return;
        var prev = CurrentState;
        CurrentState = next;
        LastTransitionUtc = DateTime.UtcNow;
        StateChanged?.Invoke(prev, next);
    }
}
