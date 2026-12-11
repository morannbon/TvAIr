using Microsoft.Data.Sqlite;
using TvAIr.Core;
using TvAIrPlugin;
using A=TvAIrPlugin.TvAirExecutionOwnershipContract;
using R=TvAIrPlugin.TvAirExecutionReceiverContract;

namespace TvAIr.Schedule;

internal sealed record ExecutionLaunchClaim(string Owner,TvAirExecutionUnitIdentity Unit,string ExecutorId,
    long Generation,string StartNonce,int ReservationId,long StartingVersion);

internal sealed partial class ReservationExecutionJournal
{
    private static void CreateLaunchSchema(SqliteConnection c,SqliteTransaction t)
    {
        using var q=Command(c,t,"""
            CREATE TABLE IF NOT EXISTS reservation_execution_launches(
                role TEXT NOT NULL DEFAULT 'receiver' CHECK(role='receiver'),owner TEXT NOT NULL,
                authority TEXT NOT NULL,epoch TEXT NOT NULL,root INTEGER NOT NULL,generation INTEGER NOT NULL,
                nonce TEXT NOT NULL,reservation_id INTEGER NOT NULL,starting_version INTEGER NOT NULL,
                state TEXT NOT NULL CHECK(state IN ('claimed','attempted','rejected')),
                PRIMARY KEY(owner,authority,epoch,root,generation,nonce),
                FOREIGN KEY(role,owner,authority,epoch,root)
                  REFERENCES reservation_execution_units(role,owner,authority,epoch,root));
            """);q.ExecuteNonQuery();
    }

    private static ExecutionLaunchClaim SaveLaunchClaim(SqliteConnection c,SqliteTransaction t,string owner,
        TvAirExecutionReceiverState state,int reservationId,long startingVersion)
    {
        var claim=new ExecutionLaunchClaim(owner,state.Unit,state.ExecutorId,state.Generation,state.StartNonce,reservationId,startingVersion);
        using var q=LaunchCommand(c,t,"""
            INSERT INTO reservation_execution_launches(owner,authority,epoch,root,generation,nonce,reservation_id,starting_version,state)
            VALUES($owner,$authority,$epoch,$root,$generation,$nonce,$id,$version,'claimed');
            """,claim);
        q.Parameters.AddWithValue("$id",reservationId);q.Parameters.AddWithValue("$version",startingVersion);q.ExecuteNonQuery();return claim;
    }

    // Persist before Process.Start. Replays and stale in-flight tasks cannot use another claim.
    internal string? TryMarkLaunchAttempt(int reservationId,ExecutionLaunchClaim? claim)
        =>Transaction((c,t)=>{
            var receiver=Bound<TvAirExecutionReceiverState>(c,t,"receiver",reservationId);
            if(receiver is null){
                if(claim is not null)return "execution_launch_binding_missing";
                var source=Bound<TvAirExecutionOwnership>(c,t,"source",reservationId);
                return source is null||source.Value.State.Phase==TvAirExecutionOwnershipPhase.Available
                    ?null:"execution_owned_elsewhere_or_not_authorized";
            }
            var b=receiver.Value;var s=b.State;
            if(claim is null||claim.ReservationId!=reservationId||b.Ordinal!=0||b.Owner!=claim.Owner||s.Unit!=claim.Unit
                ||s.ExecutorId!=claim.ExecutorId||s.Generation!=claim.Generation||s.StartNonce!=claim.StartNonce
                ||s.Phase!=TvAirExecutionReceiverPhase.LaunchCommitted)return "execution_launch_claim_mismatch";
            using(var read=Command(c,t,"SELECT status FROM reservations WHERE id=$id;")){
                read.Parameters.AddWithValue("$id",reservationId);
                if(read.ExecuteScalar() as string!="starting")return "execution_launch_reservation_changed";
            }
            using var q=LaunchCommand(c,t,"""
                UPDATE reservation_execution_launches SET state='attempted'
                WHERE owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root
                  AND generation=$generation AND nonce=$nonce AND reservation_id=$id AND starting_version=$version AND state='claimed';
                """,claim);
            q.Parameters.AddWithValue("$id",reservationId);q.Parameters.AddWithValue("$version",claim.StartingVersion);
            return q.ExecuteNonQuery()==1?null:"execution_launch_already_attempted_or_fenced";
        });

    // Shares the lifecycle rollback transaction. A missing witness remains unknown.
    internal void FenceUnattemptedLaunch(SqliteConnection c,SqliteTransaction t,int reservationId)
    {
        var receiver=Bound<TvAirExecutionReceiverState>(c,t,"receiver",reservationId);
        if(receiver is null||receiver.Value.Ordinal!=0)return;
        var b=receiver.Value;var s=b.State;
        if(s.Phase!=TvAirExecutionReceiverPhase.LaunchCommitted)return;
        var claim=new ExecutionLaunchClaim(b.Owner,s.Unit,s.ExecutorId,s.Generation,s.StartNonce,reservationId,0);
        using var q=LaunchCommand(c,t,"""
            UPDATE reservation_execution_launches SET state='rejected'
            WHERE owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root
              AND generation=$generation AND nonce=$nonce AND reservation_id=$id AND state='claimed';
            """,claim);
        q.Parameters.AddWithValue("$id",reservationId);
        if(q.ExecuteNonQuery()!=1)return;
        var result=R.RejectFencedUnattemptedClaim(s,new(s.Unit,s.ExecutorId,s.Generation,s.StartNonce));
        if(!result.Accepted)throw new InvalidDataException("Fenced launch could not be rejected.");
        Save(c,t,"receiver",b.Owner,s.Unit,result.State!);
        var source=Bound<TvAirExecutionOwnership>(c,t,"source",reservationId);
        if(source is not null&&source.Value.State.Phase!=TvAirExecutionOwnershipPhase.Available){
            var released=A.ApplyStartProof(source.Value.State,R.GetStartProof(result.State!));
            if(!released.Accepted)throw new InvalidDataException("Local source could not accept its no-start proof.");
            Save(c,t,"source",source.Value.Owner,s.Unit,released.State);
        }
    }

    private static bool LaunchWasAttempted(SqliteConnection c,SqliteTransaction t,string owner,TvAirExecutionReceiverState state)
    {
        var claim=new ExecutionLaunchClaim(owner,state.Unit,state.ExecutorId,state.Generation,state.StartNonce,0,0);
        using var q=LaunchCommand(c,t,"SELECT state FROM reservation_execution_launches WHERE owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root AND generation=$generation AND nonce=$nonce;",claim);
        return q.ExecuteScalar() as string=="attempted";
    }
    private static SqliteCommand LaunchCommand(SqliteConnection c,SqliteTransaction t,string sql,ExecutionLaunchClaim claim)
    {
        var q=UnitCommand(c,t,sql,"receiver",claim.Owner,claim.Unit);
        q.Parameters.AddWithValue("$generation",claim.Generation);q.Parameters.AddWithValue("$nonce",claim.StartNonce);return q;
    }
}
