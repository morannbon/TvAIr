using static TvAIrPlugin.ExecutionIdentityContract;

namespace TvAIrPlugin;

public enum TvAirExecutionReceiverPhase { Unknown=0, Prepared=1, Authorized=2, LaunchCommitted=3, Recording=4, RejectedBeforeLaunch=5, CaptureFinished=6 }
public sealed record TvAirExecutionStartPermit(TvAirExecutionUnitIdentity Unit,string ExecutorId,long Generation,string StartNonce);
public sealed record TvAirExecutionReceiverState(TvAirExecutionUnitIdentity Unit,string ExecutorId,long Generation,
    TvAirExecutionReceiverPhase Phase,string StartNonce);
public sealed record TvAirExecutionReceiverTransition(bool Accepted,string Reason,TvAirExecutionReceiverState? State);

/// <summary>Receiving Host persists every accepted transition before launching or acknowledging.</summary>
public static class TvAirExecutionReceiverContract
{
    public static TvAirExecutionReceiverTransition Prepare(TvAirExecutionReceiverState? state,
        TvAirExecutionUnitIdentity unit,string executorId,long generation)
    {
        if(state is not null)Validate(state);
        if(!ValidUnit(unit)||!ValidExecutor(executorId)||generation<=0)return Reject(state,"invalid_preparation");
        if(state is not null){
            if(state.Unit!=unit||state.ExecutorId!=executorId)return Reject(state,"executor_identity_mismatch");
            if(generation<state.Generation)return Reject(state,"stale_generation");
            if(generation==state.Generation)return state.Phase==TvAirExecutionReceiverPhase.Prepared
                ?Accept(state):Reject(state,"generation_already_consumed");
            if(state.Phase is not (TvAirExecutionReceiverPhase.Prepared or TvAirExecutionReceiverPhase.RejectedBeforeLaunch))
                return Reject(state,"previous_execution_may_have_started");
        }
        return Accept(new(unit,executorId,generation,TvAirExecutionReceiverPhase.Prepared,""));
    }

    public static TvAirExecutionReceiverTransition AdmitStart(TvAirExecutionReceiverState? state,TvAirExecutionStartPermit permit)
    {
        if(state is not null)Validate(state);
        if(!Matches(state,permit))return Reject(state,"start_identity_mismatch");
        if(state!.Phase==TvAirExecutionReceiverPhase.RejectedBeforeLaunch)return Reject(state,"start_permanently_rejected");
        if(state.Phase!=TvAirExecutionReceiverPhase.Prepared)return Accept(state);
        return Accept(state with{Phase=TvAirExecutionReceiverPhase.Authorized,StartNonce=permit.StartNonce});
    }

    // Only the normal Host start path consumes this permission. Persist it with
    // the Scheduled -> Starting reservation CAS; an RPC reply never launches a worker.
    public static TvAirExecutionReceiverTransition TryClaimLaunch(TvAirExecutionReceiverState state,TvAirExecutionStartPermit permit)
    {
        Validate(state);
        if(!Matches(state,permit))return Reject(state,"start_identity_mismatch");
        return state.Phase==TvAirExecutionReceiverPhase.Authorized
            ?Accept(state with{Phase=TvAirExecutionReceiverPhase.LaunchCommitted}):Reject(state,"launch_not_authorized_or_already_claimed");
    }

    public static TvAirExecutionReceiverTransition RejectBeforeLaunch(TvAirExecutionReceiverState? state,TvAirExecutionStartPermit permit)
    {
        if(state is not null)Validate(state);
        if(!Matches(state,permit))return Reject(state,"start_identity_mismatch");
        if(state!.Phase==TvAirExecutionReceiverPhase.RejectedBeforeLaunch)return Accept(state);
        if(state.Phase is not (TvAirExecutionReceiverPhase.Prepared or TvAirExecutionReceiverPhase.Authorized))return Reject(state,"execution_may_have_started");
        return Accept(state with{Phase=TvAirExecutionReceiverPhase.RejectedBeforeLaunch,StartNonce=permit.StartNonce});
    }

    // The receiving Host must atomically fence the durable, unattempted launch
    // claim before using this transition. Silence, timeout and process absence
    // alone are not evidence that Process.Start was never attempted.
    public static TvAirExecutionReceiverTransition RejectFencedUnattemptedClaim(
        TvAirExecutionReceiverState state,TvAirExecutionStartPermit permit)
    {
        Validate(state);
        if(!Matches(state,permit))return Reject(state,"start_identity_mismatch");
        return state.Phase==TvAirExecutionReceiverPhase.LaunchCommitted
            ?Accept(state with{Phase=TvAirExecutionReceiverPhase.RejectedBeforeLaunch})
            :Reject(state,"claim_not_unconfirmed");
    }

    public static TvAirExecutionReceiverTransition ConfirmRecording(TvAirExecutionReceiverState state,TvAirExecutionStartPermit permit)
    {
        Validate(state);
        if(!Matches(state,permit))return Reject(state,"start_identity_mismatch");
        return state.Phase is TvAirExecutionReceiverPhase.LaunchCommitted or TvAirExecutionReceiverPhase.Recording
            ?Accept(state with{Phase=TvAirExecutionReceiverPhase.Recording}):Reject(state,"launch_not_committed");
    }

    public static TvAirExecutionReceiverTransition ConfirmCaptureFinished(TvAirExecutionReceiverState state,
        TvAirExecutionStartPermit permit,bool writerClosed)
    {
        Validate(state);
        if(!writerClosed||!Matches(state,permit))return Reject(state,"writer_not_closed_or_identity_mismatch");
        return state.Phase is TvAirExecutionReceiverPhase.LaunchCommitted or TvAirExecutionReceiverPhase.Recording or TvAirExecutionReceiverPhase.CaptureFinished
            ?Accept(state with{Phase=TvAirExecutionReceiverPhase.CaptureFinished}):Reject(state,"launch_not_committed");
    }

    public static TvAirExecutionStartProof GetStartProof(TvAirExecutionReceiverState state)
    {
        Validate(state);
        var outcome=state.Phase switch{
            TvAirExecutionReceiverPhase.RejectedBeforeLaunch=>TvAirExecutionStartOutcome.RejectedBeforeStart,
            TvAirExecutionReceiverPhase.Recording or TvAirExecutionReceiverPhase.CaptureFinished=>TvAirExecutionStartOutcome.Started,
            _=>TvAirExecutionStartOutcome.Unknown};
        return new(state.Unit,state.ExecutorId,state.Generation,state.StartNonce,outcome);
    }

    public static void Validate(TvAirExecutionReceiverState state)
    {
        if(state is null||!ValidUnit(state.Unit)||!ValidExecutor(state.ExecutorId)||state.Generation<=0)
            throw new InvalidDataException("Invalid execution receiver identity.");
        if(state.Phase==TvAirExecutionReceiverPhase.Prepared){
            if(state.StartNonce!="")throw new InvalidDataException("Preparation contains start permission.");
            return;
        }
        if(state.Phase is not (TvAirExecutionReceiverPhase.Authorized or TvAirExecutionReceiverPhase.LaunchCommitted or TvAirExecutionReceiverPhase.Recording
            or TvAirExecutionReceiverPhase.RejectedBeforeLaunch or TvAirExecutionReceiverPhase.CaptureFinished)||!ValidGuid(state.StartNonce))
            throw new InvalidDataException("Invalid execution receiver state.");
    }

    private static bool Matches(TvAirExecutionReceiverState? state,TvAirExecutionStartPermit permit)
        =>state is not null&&permit is not null&&state.Unit==permit.Unit&&state.ExecutorId==permit.ExecutorId
            &&state.Generation==permit.Generation&&ValidGuid(permit.StartNonce)
            &&(state.Phase==TvAirExecutionReceiverPhase.Prepared||state.StartNonce==permit.StartNonce);
    private static TvAirExecutionReceiverTransition Accept(TvAirExecutionReceiverState state)=>new(true,"accepted",state);
    private static TvAirExecutionReceiverTransition Reject(TvAirExecutionReceiverState? state,string reason)=>new(false,reason,state);
}
