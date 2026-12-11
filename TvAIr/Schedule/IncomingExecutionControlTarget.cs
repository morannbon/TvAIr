using System.Text.Json;
using Microsoft.Data.Sqlite;
using TvAIrPlugin;
namespace TvAIr.Schedule;

internal sealed partial class ReservationExecutionJournal
{
    private static bool MatchesIncomingPermit(TvAirExecutionReceiverState state,TvAirExecutionStartPermit permit)
        =>state.Unit==permit.Unit&&state.ExecutorId==permit.ExecutorId&&state.Generation==permit.Generation&&state.StartNonce==permit.StartNonce;
    private static (TvAirIncomingExecutionReceipt Receipt,string Json,string Hash) ReadIncomingPermitReceipt(
        SqliteConnection c,SqliteTransaction t,string owner,string epoch,TvAirExecutionStartPermit permit,bool allowWithdrawn=false)
    {
        CheckScope(c,t,"receiver",owner,epoch,permit.Unit);
        using var q=IncomingCommand(c,t,"SELECT receipt_json,withdrawn,body_hash,local_epoch FROM reservation_incoming_receipts WHERE owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root AND generation=$generation;",owner,permit.Unit,permit.Generation);
        using var r=q.ExecuteReader();if(!r.Read()||r.GetString(3)!=epoch||r.GetInt32(1)!=0&&!allowWithdrawn)throw new InvalidOperationException("incoming_receiver_owner_missing");
        var json=r.GetString(0);var receipt=JsonSerializer.Deserialize<TvAirIncomingExecutionReceipt>(json)??throw new InvalidDataException("Incoming receipt missing.");
        if(!receipt.Accepted||receipt.Unit!=permit.Unit||receipt.ExecutorId!=permit.ExecutorId||receipt.Generation!=permit.Generation
            ||receipt.Reservations is null||receipt.Reservations.Count is <1 or >1000
            ||receipt.Reservations.Any(x=>x is null||x.OriginId<=0||x.LocalId<=0||x.OriginVersion<0||x.LocalVersion<=0)
            ||receipt.Reservations.Select(x=>x.OriginId).Distinct().Count()!=receipt.Reservations.Count
            ||receipt.Reservations.Select(x=>x.LocalId).Distinct().Count()!=receipt.Reservations.Count)
            throw new InvalidDataException("Incoming receiver ownership changed.");
        return(receipt with{Withdrawn=r.GetInt32(1)!=0},json,r.GetString(2));
    }
    // File export, control inspection and withdrawal share the original receiving identity.
    private static (TvAirExecutionReceiverState State,TvAirIncomingExecutionReceipt Receipt,string Json) ReadIncomingReceiverScope(
        SqliteConnection c,SqliteTransaction t,string owner,string epoch,TvAirExecutionStartPermit permit,bool requireClosed)
    {
        var saved=ReadIncomingPermitReceipt(c,t,owner,epoch,permit);
        var state=Read<TvAirExecutionReceiverState>(c,t,"receiver",owner,permit.Unit);
        if(!MatchesIncomingPermit(state,permit)||state.Phase is TvAirExecutionReceiverPhase.Unknown or TvAirExecutionReceiverPhase.Prepared
            ||requireClosed&&state.Phase!=TvAirExecutionReceiverPhase.CaptureFinished)
            throw new InvalidOperationException(requireClosed?"execution_capture_not_closed_or_changed":"incoming_target_not_authorized_or_changed");
        return(state,saved.Receipt,saved.Json);
    }
    private static void ValidateIncomingWithdrawalProof(TvAirIncomingExecutionReceipt receipt,TvAirExecutionStartPermit permit)
    {
        if(!receipt.Withdrawn||receipt.StartState is not {} proof||!MatchesIncomingPermit(proof,permit)
            ||proof.Phase!=TvAirExecutionReceiverPhase.RejectedBeforeLaunch)
            throw new InvalidOperationException("incoming_withdrawal_proof_missing_or_changed");
    }
    internal (TvAirIncomingExecutionReceipt Receipt,string Hash) ReadBeforeLaunchWithdrawal(string owner,string epoch,TvAirExecutionStartPermit permit)
        =>Transaction((c,t)=>{
            var saved=ReadIncomingPermitReceipt(c,t,owner,epoch,permit,true);
            if(saved.Receipt.Withdrawn){ValidateIncomingWithdrawalProof(saved.Receipt,permit);return(saved.Receipt,saved.Hash);}
            var state=Read<TvAirExecutionReceiverState>(c,t,"receiver",owner,permit.Unit);
            if(!MatchesIncomingPermit(state,permit)||state.Phase is not (TvAirExecutionReceiverPhase.Authorized or TvAirExecutionReceiverPhase.RejectedBeforeLaunch))
                throw new InvalidOperationException("incoming_start_may_have_begun");
            return(saved.Receipt,saved.Hash);
        });
    internal TvAirIncomingExecutionTargetSnapshot InspectIncomingTarget(string owner,TvAirIncomingExecutionTargetQuery query)
        =>Transaction((c,t)=>{
            TvAirIncomingExecutionTargetContract.Validate(query);var permit=query.Permit;
            var scope=ReadIncomingReceiverScope(c,t,owner,query.DestinationDatabaseEpoch,permit,false);
            var mapping=scope.Receipt.Reservations.SingleOrDefault(x=>x.OriginId==query.OriginReservationId)
                ??throw new InvalidOperationException("incoming_target_not_in_execution");
            var member=ReadIncomingControlMember(c,t,owner,scope.State,mapping,scope.Receipt.Reservations.ToList().IndexOf(mapping));
            return new TvAirIncomingExecutionTargetSnapshot(query,member.Version,member.Status,member.Enabled,scope.State.Phase);
        });
    internal TvAirIncomingExecutionReceipt ReadIncomingWithdrawalRefusal(string owner,string epoch,TvAirExecutionStartPermit permit)
        =>Transaction((c,t)=>{
            var scope=ReadIncomingReceiverScope(c,t,owner,epoch,permit,false);
            if(scope.State.Phase is not (TvAirExecutionReceiverPhase.LaunchCommitted or TvAirExecutionReceiverPhase.Recording or TvAirExecutionReceiverPhase.CaptureFinished))
                throw new InvalidOperationException("incoming_withdrawal_snapshot_changed");
            return scope.Receipt with{Accepted=false,Withdrawn=false,Reason="incoming_start_may_have_begun",StartState=scope.State};
        });
}
public sealed partial class ReservationStore
{
    internal TvAirIncomingExecutionReceipt ReadIncomingWithdrawalRefusal(string owner,string epoch,TvAirExecutionStartPermit permit)
        =>executionJournal.ReadIncomingWithdrawalRefusal(owner,epoch,permit);
    internal TvAirIncomingExecutionTargetSnapshot InspectIncomingExecutionTarget(string owner,TvAirIncomingExecutionTargetQuery query)
        =>executionJournal.InspectIncomingTarget(owner,query);
}
