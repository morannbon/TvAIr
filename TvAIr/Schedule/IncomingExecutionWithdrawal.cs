using TvAIr.Core;
using TvAIrPlugin;

namespace TvAIr.Schedule;

public sealed partial class ReservationStore
{
    internal TvAirIncomingExecutionReceipt? ReadIncomingExecution(string owner,string localEpoch,
        TvAirExecutionUnitIdentity unit,long generation,string bodyHash)
        =>executionJournal.ReadIncoming(owner,localEpoch,unit,generation,bodyHash);

    internal TvAirIncomingExecutionReceipt WithdrawIncomingExecution(string owner,string localEpoch,
        TvAirExecutionUnitIdentity unit,long generation,string bodyHash)
    {
        return WithdrawIncomingExecutionCore(owner,localEpoch,unit,generation,bodyHash,null);
    }
    internal (TvAirIncomingExecutionReceipt Receipt,bool Changed) WithdrawIncomingBeforeLaunch(string owner,string epoch,TvAirExecutionStartPermit permit)
    {
        var saved=executionJournal.ReadBeforeLaunchWithdrawal(owner,epoch,permit);
        if(saved.Receipt.Withdrawn)return(saved.Receipt,false);
        return(WithdrawIncomingExecutionCore(owner,epoch,permit.Unit,permit.Generation,saved.Hash,permit),true);
    }
    private TvAirIncomingExecutionReceipt WithdrawIncomingExecutionCore(string owner,string localEpoch,
        TvAirExecutionUnitIdentity unit,long generation,string bodyHash,TvAirExecutionStartPermit? permit)
    {
        var receipt=executionJournal.ReadIncoming(owner,localEpoch,unit,generation,bodyHash)
            ??throw new InvalidOperationException("incoming_not_accepted");
        if(receipt.Withdrawn)return receipt;
        var members=receipt.Reservations.Select(x=>GetById(x.LocalId)
            ??throw new InvalidOperationException("incoming_member_missing")).ToArray();
        if(members.Any(r=>r.Status is not (ReservationStatus.Scheduled or ReservationStatus.Cancelled)
            ||r.RecordingStartedAt.HasValue||r.RecordingFinishedAt.HasValue))
            throw new InvalidOperationException("incoming_start_may_have_begun");
        var targets=members.Where(r=>r.Status==ReservationStatus.Scheduled).ToArray();
        if(targets.Length==0)return executionJournal.WithdrawIncoming(owner,localEpoch,unit,generation,bodyHash,permit);
        TvAirIncomingExecutionReceipt? withdrawn=null;
        if(!TryCancelReservationsAtomicCasCore(targets,null,out _,null,null,commitTransition:(c,t)=>{
            CancelScheduledPreRecordEpgChildrenForParents(c,t,members.Select(r=>r.Id));
            withdrawn=executionJournal.WithdrawIncoming(c,t,owner,localEpoch,unit,generation,bodyHash,permit);
        }))throw new InvalidOperationException("incoming_withdrawal_snapshot_changed");
        return withdrawn??throw new InvalidOperationException("incoming_withdrawal_not_committed");
    }
}
