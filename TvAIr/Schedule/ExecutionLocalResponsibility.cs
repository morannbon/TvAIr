using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using TvAIr.Core;
using TvAIrPlugin;

namespace TvAIr.Schedule;

internal sealed partial class ReservationExecutionJournal
{
    private static bool MayRunLocally(TvAirExecutionOwnership? source,TvAirExecutionReceiverState? receiver)
        =>MayUseLocally(source,receiver,false);
    private static bool MayUseLocally(TvAirExecutionOwnership? source,TvAirExecutionReceiverState? receiver,bool forAllocation)
    {
        if(receiver is not null&&receiver.Phase is not (TvAirExecutionReceiverPhase.Authorized or TvAirExecutionReceiverPhase.LaunchCommitted or TvAirExecutionReceiverPhase.Recording)
            &&!(forAllocation&&receiver.Phase==TvAirExecutionReceiverPhase.Prepared))return false;
        if(source is null||source.Phase==TvAirExecutionOwnershipPhase.Available)return true;
        return receiver is not null&&source.Unit==receiver.Unit&&source.ExecutorId==receiver.ExecutorId
            &&source.Generation==receiver.Generation&&source.StartNonce==receiver.StartNonce
            &&source.Phase is TvAirExecutionOwnershipPhase.StartCommitted or TvAirExecutionOwnershipPhase.Recording;
    }
    internal bool MayRunLocally(SqliteConnection c,SqliteTransaction t,int id)
        =>MayRunLocally(Bound<TvAirExecutionOwnership>(c,t,"source",id)?.State,Bound<TvAirExecutionReceiverState>(c,t,"receiver",id)?.State);
    // Cancellation and remote start commitment serialize on the reservation transaction.
    internal bool AllowsLocalCancellation(SqliteConnection c,SqliteTransaction t,int id)
    {
        var source=Bound<TvAirExecutionOwnership>(c,t,"source",id)?.State;
        return source is null||source.Phase is TvAirExecutionOwnershipPhase.Available or TvAirExecutionOwnershipPhase.Prepared
            ||MayRunLocally(source,Bound<TvAirExecutionReceiverState>(c,t,"receiver",id)?.State);
    }

    internal IReadOnlyList<Reservation> LocalReservations(IReadOnlyList<Reservation> candidates,bool forAllocation=false)
    {
        using var c=database.Open();using var t=c.BeginTransaction(deferred:true);
        var sources=new Dictionary<int,TvAirExecutionOwnership>();var receivers=new Dictionary<int,TvAirExecutionReceiverState>();
        foreach(var chunk in candidates.Select(r=>r.Id).Distinct().Chunk(500)){
            using var q=Command(c,t,"SELECT b.reservation_id,b.role,b.owner,b.authority,b.epoch,b.root,u.state_json FROM reservation_execution_bindings b JOIN reservation_execution_units u ON u.role=b.role AND u.owner=b.owner AND u.authority=b.authority AND u.epoch=b.epoch AND u.root=b.root WHERE b.reservation_id IN ("+string.Join(',',chunk.Select((_,i)=>"$p"+i))+");");
            for(int i=0;i<chunk.Length;i++)q.Parameters.AddWithValue("$p"+i,chunk[i]);
            var cache=new Dictionary<(string,string,string,string,int),object>();using var r=q.ExecuteReader();
            while(r.Read()){
                string role=r.GetString(1);var key=(role,r.GetString(2),r.GetString(3),r.GetString(4),r.GetInt32(5));
                if(!cache.TryGetValue(key,out var value)){
                    value=role=="source"?(object)JsonSerializer.Deserialize<TvAirExecutionOwnership>(r.GetString(6))!:JsonSerializer.Deserialize<TvAirExecutionReceiverState>(r.GetString(6))!;
                    cache[key]=value;
                }
                if(role=="source")sources[r.GetInt32(0)]=(TvAirExecutionOwnership)value;else receivers[r.GetInt32(0)]=(TvAirExecutionReceiverState)value;
            }
        }
        return (IReadOnlyList<Reservation>)candidates.Where(r=>MayUseLocally(sources.GetValueOrDefault(r.Id),receivers.GetValueOrDefault(r.Id),forAllocation)).ToArray();
    }
    internal void AppendAllocationOwnershipSnapshot(SqliteConnection c,SqliteTransaction? t,IncrementalHash hash)
    {
        using var q=Command(c,t!,"SELECT b.reservation_id,b.role,b.owner,b.authority,b.epoch,b.root,b.ordinal,u.state_json FROM reservation_execution_bindings b JOIN reservation_execution_units u ON u.role=b.role AND u.owner=b.owner AND u.authority=b.authority AND u.epoch=b.epoch AND u.root=b.root JOIN reservations r ON r.id=b.reservation_id WHERE r.status='scheduled' ORDER BY b.reservation_id,b.role;");
        using var r=q.ExecuteReader();var states=new Dictionary<(string,string,string,string,int),string>();
        while(r.Read()){
            var key=(r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetInt32(5));
            if(!states.TryGetValue(key,out var state)){
                // Typed public ownership excludes private import/release progress from allocation CAS.
                state=key.Item1=="source"?JsonSerializer.Serialize(JsonSerializer.Deserialize<TvAirExecutionOwnership>(r.GetString(7))!)
                    :JsonSerializer.Serialize(JsonSerializer.Deserialize<TvAirExecutionReceiverState>(r.GetString(7))!);
                states.Add(key,state);
            }
            hash.AppendData(Encoding.UTF8.GetBytes("execution:"+JsonSerializer.Serialize(new object[]{r.GetInt32(0),key.Item1,key.Item2,key.Item3,key.Item4,key.Item5,r.GetInt32(6),state})+"\n"));
        }
    }
}
public sealed partial class ReservationStore
{
    internal IReadOnlyList<Reservation> ForLocalExecution(IReadOnlyList<Reservation> candidates)=>executionJournal.LocalReservations(candidates);
    internal IReadOnlyList<Reservation> GetLocalScheduledReservations()=>ForLocalExecution(GetByStatus(ReservationStatus.Scheduled));
    internal IReadOnlyList<Reservation> ForLocalAllocation(IReadOnlyList<Reservation> candidates)=>executionJournal.LocalReservations(candidates,true);
    internal bool IsIncomingExecutionReservation(int id)
    {
        using var c=db.Open();using var q=c.CreateCommand();
        q.CommandText="SELECT EXISTS(SELECT 1 FROM reservation_execution_bindings WHERE role='receiver' AND reservation_id=$id);";
        q.Parameters.AddWithValue("$id",id);return Convert.ToInt64(q.ExecuteScalar())!=0;
    }
}
