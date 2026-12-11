using static TvAIrPlugin.ExecutionIdentityContract;

namespace TvAIrPlugin;

public enum TvAirExecutionOwnershipPhase { Available=0, Prepared=1, StartCommitted=2, Recording=3, CaptureFinished=4 }
public enum TvAirExecutionStartOutcome { Unknown=0, Started=1, RejectedBeforeStart=2 }

public sealed record TvAirExecutionUnitIdentity(string AuthorityId,string DatabaseEpoch,int RootReservationId);
public sealed record TvAirExecutionStartProof(TvAirExecutionUnitIdentity Unit,string ExecutorId,long Generation,
    string StartNonce,TvAirExecutionStartOutcome Outcome);
public sealed record TvAirExecutionFinishProof(TvAirExecutionUnitIdentity Unit,string ExecutorId,long Generation,
    string StartNonce,bool WriterClosed);

/// <summary>Host-owned state. Peers submit intents and proofs, never a replacement state.</summary>
public sealed record TvAirExecutionOwnership(TvAirExecutionUnitIdentity Unit,long Generation,
    TvAirExecutionOwnershipPhase Phase,string ExecutorId,string PreparationSession,long PreparationObservedAt,long PreparationDeadline,string StartNonce);
public sealed record TvAirExecutionTransition(bool Accepted,string Reason,TvAirExecutionOwnership State);

/// <summary>Preparation cannot authorize recording. Start commitment is irreversible without a matching no-start proof.</summary>
public static class TvAirExecutionOwnershipContract
{
    public const int MaximumPreparationLeaseMilliseconds=30_000;

    public static TvAirExecutionOwnership Create(TvAirExecutionUnitIdentity unit)
    {
        if(!ValidUnit(unit))throw new ArgumentException("Invalid execution unit.",nameof(unit));
        return new(unit,0,TvAirExecutionOwnershipPhase.Available,"","",0,0,"");
    }

    public static bool MayHaveStarted(TvAirExecutionOwnership state)
    {
        Validate(state);
        return state.Phase is TvAirExecutionOwnershipPhase.StartCommitted or TvAirExecutionOwnershipPhase.Recording or TvAirExecutionOwnershipPhase.CaptureFinished;
    }

    public static bool PreparationExpired(TvAirExecutionOwnership state,string session,long now)
    {
        Validate(state);
        return state.Phase==TvAirExecutionOwnershipPhase.Prepared
            &&(session!=state.PreparationSession||now<state.PreparationObservedAt||now>=state.PreparationDeadline);
    }

    public static TvAirExecutionTransition Prepare(TvAirExecutionOwnership state,long expectedGeneration,
        string executorId,string session,long now,int durationMilliseconds)
    {
        Validate(state);
        if(expectedGeneration!=state.Generation)return Reject(state,"stale_generation");
        if(state.Phase!=TvAirExecutionOwnershipPhase.Available)return Reject(state,"execution_already_owned");
        if(!ValidExecutor(executorId)||!ValidGuid(session)||now<0
            ||durationMilliseconds<=0||durationMilliseconds>MaximumPreparationLeaseMilliseconds)return Reject(state,"invalid_preparation");
        return Accept(state with{Generation=checked(state.Generation+1),Phase=TvAirExecutionOwnershipPhase.Prepared,
            ExecutorId=executorId,PreparationSession=session,PreparationObservedAt=now,PreparationDeadline=checked(now+durationMilliseconds),StartNonce=""});
    }

    public static TvAirExecutionTransition RenewPreparation(TvAirExecutionOwnership state,long expectedGeneration,
        string executorId,string session,long now,int durationMilliseconds)
    {
        Validate(state);
        if(expectedGeneration!=state.Generation)return Reject(state,"stale_generation");
        if(state.Phase!=TvAirExecutionOwnershipPhase.Prepared||executorId!=state.ExecutorId)return Reject(state,"preparation_not_owned");
        if(PreparationExpired(state,session,now))return Reject(state,"preparation_expired");
        if(now<0||durationMilliseconds<=0||durationMilliseconds>MaximumPreparationLeaseMilliseconds)return Reject(state,"invalid_preparation");
        return Accept(state with{PreparationObservedAt=now,PreparationDeadline=Math.Max(state.PreparationDeadline,checked(now+durationMilliseconds))});
    }

    public static TvAirExecutionTransition RevokePreparation(TvAirExecutionOwnership state,long expectedGeneration)
    {
        Validate(state);
        if(expectedGeneration!=state.Generation)return Reject(state,"stale_generation");
        if(state.Phase!=TvAirExecutionOwnershipPhase.Prepared)return Reject(state,"start_may_have_been_authorized");
        return Accept(Available(state));
    }

    // The Host persists this transition before publishing any start permission.
    public static TvAirExecutionTransition CommitStart(TvAirExecutionOwnership state,long expectedGeneration,
        string executorId,string session,long now,string startNonce)
    {
        Validate(state);
        if(expectedGeneration!=state.Generation)return Reject(state,"stale_generation");
        if(state.Phase!=TvAirExecutionOwnershipPhase.Prepared||state.ExecutorId!=executorId)return Reject(state,"preparation_not_owned");
        if(now<0||PreparationExpired(state,session,now))return Reject(state,"preparation_expired");
        if(!ValidGuid(startNonce))return Reject(state,"invalid_start_nonce");
        return Accept(state with{Phase=TvAirExecutionOwnershipPhase.StartCommitted,PreparationObservedAt=0,PreparationDeadline=0,StartNonce=startNonce});
    }

    public static TvAirExecutionStartPermit? GetStartPermit(TvAirExecutionOwnership state)
    {
        Validate(state);
        return state.Phase is TvAirExecutionOwnershipPhase.StartCommitted or TvAirExecutionOwnershipPhase.Recording
            ?new(state.Unit,state.ExecutorId,state.Generation,state.StartNonce):null;
    }

    public static TvAirExecutionTransition ApplyStartProof(TvAirExecutionOwnership state,TvAirExecutionStartProof proof)
    {
        Validate(state);
        if(proof is null||!Matches(state,proof.Unit,proof.ExecutorId,proof.Generation,proof.StartNonce))return Reject(state,"start_identity_mismatch");
        if(proof.Outcome==TvAirExecutionStartOutcome.Started){
            if(state.Phase==TvAirExecutionOwnershipPhase.Recording)return Accept(state);
            return state.Phase==TvAirExecutionOwnershipPhase.StartCommitted
                ?Accept(state with{Phase=TvAirExecutionOwnershipPhase.Recording}):Reject(state,"start_not_committed");
        }
        if(proof.Outcome==TvAirExecutionStartOutcome.RejectedBeforeStart)
            return state.Phase==TvAirExecutionOwnershipPhase.StartCommitted
                ?Accept(Available(state)):Reject(state,"recording_already_confirmed_or_finished");
        return Reject(state,"unknown_start_outcome");
    }

    // Capture completion does not imply TS delivery or final result publication.
    public static TvAirExecutionTransition ConfirmCaptureFinished(TvAirExecutionOwnership state,TvAirExecutionFinishProof proof)
    {
        Validate(state);
        if(proof is null||!proof.WriterClosed||!Matches(state,proof.Unit,proof.ExecutorId,proof.Generation,proof.StartNonce))return Reject(state,"finish_identity_mismatch");
        if(state.Phase==TvAirExecutionOwnershipPhase.CaptureFinished)return Accept(state);
        return state.Phase is TvAirExecutionOwnershipPhase.StartCommitted or TvAirExecutionOwnershipPhase.Recording
            ?Accept(state with{Phase=TvAirExecutionOwnershipPhase.CaptureFinished}):Reject(state,"start_not_committed");
    }

    private static TvAirExecutionOwnership Available(TvAirExecutionOwnership state)
        =>state with{Generation=checked(state.Generation+1),Phase=TvAirExecutionOwnershipPhase.Available,
            ExecutorId="",PreparationSession="",PreparationObservedAt=0,PreparationDeadline=0,StartNonce=""};
    private static bool Matches(TvAirExecutionOwnership state,TvAirExecutionUnitIdentity unit,string executorId,long generation,string nonce)
        =>unit==state.Unit&&generation==state.Generation&&executorId==state.ExecutorId
            &&nonce==state.StartNonce&&ValidGuid(nonce);
    public static void Validate(TvAirExecutionOwnership state)
    {
        if(state is null||!ValidUnit(state.Unit)||state.Generation<0)throw new InvalidDataException("Invalid execution ownership.");
        if(state.Phase==TvAirExecutionOwnershipPhase.Available){
            if(state.ExecutorId!=""||state.PreparationSession!=""||state.PreparationObservedAt!=0||state.PreparationDeadline!=0||state.StartNonce!="")
                throw new InvalidDataException("Available execution retains an owner.");
            return;
        }
        if(state.Generation<=0||!ValidExecutor(state.ExecutorId)||!ValidGuid(state.PreparationSession))
            throw new InvalidDataException("Execution owner is missing.");
        if(state.Phase==TvAirExecutionOwnershipPhase.Prepared){
            if(state.StartNonce!=""||state.PreparationObservedAt<0||state.PreparationDeadline<=state.PreparationObservedAt
                ||state.PreparationDeadline-state.PreparationObservedAt>MaximumPreparationLeaseMilliseconds)
                throw new InvalidDataException("Invalid preparation lease.");
            return;
        }
        if(state.Phase is not (TvAirExecutionOwnershipPhase.StartCommitted or TvAirExecutionOwnershipPhase.Recording or TvAirExecutionOwnershipPhase.CaptureFinished)
            ||!ValidGuid(state.StartNonce)||state.PreparationObservedAt!=0||state.PreparationDeadline!=0)
            throw new InvalidDataException("Invalid committed execution.");
    }
    private static TvAirExecutionTransition Accept(TvAirExecutionOwnership state)=>new(true,"accepted",state);
    private static TvAirExecutionTransition Reject(TvAirExecutionOwnership state,string reason)=>new(false,reason,state);
}

internal static class ExecutionIdentityContract
{
    internal static bool ValidUnit(TvAirExecutionUnitIdentity unit)
        =>unit is not null&&ValidGuid(unit.AuthorityId)&&ValidGuid(unit.DatabaseEpoch)&&unit.RootReservationId>0;
    internal static bool ValidGuid(string value)=>Guid.TryParseExact(value,"D",out var parsed)&&parsed!=Guid.Empty;
    internal static bool ValidExecutor(string value)=>!string.IsNullOrWhiteSpace(value)&&value.Length<=128;
}
