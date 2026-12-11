using Microsoft.Data.Sqlite;
using TvAIrPlugin;

namespace TvAIr.Schedule;

public sealed partial class ReservationStore
{
    internal string? TryMarkExecutionLaunchAttempt(int reservationId,ExecutionLaunchClaim? claim)
        =>executionJournal.TryMarkLaunchAttempt(reservationId,claim);
    internal void BindExecutionAuthority(string owner,string epoch,TvAirExecutionUnitIdentity unit,IReadOnlyList<KeyValuePair<int,long>> members,bool sharedCapture)
        =>executionJournal.BindAuthority(owner,epoch,unit,members,sharedCapture);
    internal void BindExecutionReceiver(string owner,string epoch,TvAirExecutionUnitIdentity unit,IReadOnlyList<KeyValuePair<int,long>> members,string executor,long generation,bool sharedCapture)
        =>executionJournal.BindReceiver(owner,epoch,unit,members,executor,generation,sharedCapture);
    internal TvAirExecutionTransition ApplyExecutionAuthority(string owner,string epoch,TvAirExecutionUnitIdentity unit,IReadOnlyDictionary<int,long> versions,Func<TvAirExecutionOwnership,TvAirExecutionTransition> apply)
        =>executionJournal.ApplyAuthority(owner,epoch,unit,versions,apply);
    internal TvAirExecutionTransition ApplyExecutionAuthorityInCommand(SqliteConnection c,SqliteTransaction t,string owner,string epoch,TvAirExecutionUnitIdentity unit,IReadOnlyDictionary<int,long> versions,Func<TvAirExecutionOwnership,TvAirExecutionTransition> apply)
        =>executionJournal.ApplyAuthority(c,t,owner,epoch,unit,versions,apply);
    internal TvAirExecutionReceiverTransition ApplyExecutionReceiver(string owner,string epoch,TvAirExecutionUnitIdentity unit,Func<TvAirExecutionReceiverState,TvAirExecutionReceiverTransition> apply)
        =>executionJournal.ApplyReceiver(owner,epoch,unit,apply);
    internal TvAirExecutionOwnership ReadExecutionAuthority(string owner,string epoch,TvAirExecutionUnitIdentity unit)
        =>executionJournal.ReadAuthority(owner,epoch,unit);
    internal TvAirExecutionReceiverState ReadExecutionReceiver(string owner,string epoch,TvAirExecutionUnitIdentity unit)
        =>executionJournal.Get<TvAirExecutionReceiverState>("receiver",owner,epoch,unit);

    // The caller has an active shared capture and is opening a logical successor sink.
    // It cannot claim permission to create another physical worker.
    internal ReservationLifecycleTransitionResult TryBeginContinuousChainSegmentStart(int id,long version,int predecessorId)
        =>TryTransitionLifecycleCore(id,TvAIr.Core.ReservationStatus.Scheduled,version,TvAIr.Core.ReservationStatus.Starting,true,null,null,predecessorId);
}
