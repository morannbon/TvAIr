using Microsoft.Data.Sqlite;
using TvAIrPlugin;
namespace TvAIr.Schedule;

internal sealed partial class ReservationExecutionJournal
{
    private sealed record IncomingControlMember(long Version,string Status,bool Enabled,bool IsChain,int? Previous,int? Root,bool Started,bool Finished);
    private static IncomingControlMember ReadIncomingControlMember(SqliteConnection c,SqliteTransaction t,string owner,
        TvAirExecutionReceiverState state,TvAirIncomingExecutionMapping mapping,int ordinal)
    {
        var bound=Bound<TvAirExecutionReceiverState>(c,t,"receiver",mapping.LocalId);
        if(bound is null||bound.Value.Owner!=owner||bound.Value.State!=state||bound.Value.Ordinal!=ordinal)
            throw new InvalidDataException("Incoming target binding changed.");
        using var q=Command(c,t,"SELECT data_version,status,is_enabled,is_user_chain,user_chain_previous_id,user_chain_root_id,recording_started_at,recording_finished_at FROM reservations WHERE id=$id;");
        q.Parameters.AddWithValue("$id",mapping.LocalId);using var r=q.ExecuteReader();
        if(!r.Read()||r.GetInt64(0)<mapping.LocalVersion)throw new InvalidOperationException("incoming_target_missing_or_replaced");
        return new(r.GetInt64(0),r.GetString(1),r.GetInt32(2)!=0,r.GetInt32(3)!=0,
            r.IsDBNull(4)?null:r.GetInt32(4),r.IsDBNull(5)?null:r.GetInt32(5),
            !r.IsDBNull(6)&&!string.IsNullOrWhiteSpace(r.GetString(6)),!r.IsDBNull(7)&&!string.IsNullOrWhiteSpace(r.GetString(7)));
    }
    internal TvAirIncomingExecutionUnitSnapshot InspectIncomingUnit(string owner,TvAirExecutionStartPermit permit,string epoch)
        =>Transaction((c,t)=>ReadIncomingUnit(c,t,owner,permit,epoch,out _));
    internal TvAirIncomingExecutionUnitSnapshot ReadIncomingUnit(SqliteConnection c,SqliteTransaction t,string owner,TvAirExecutionStartPermit permit,string epoch,out IReadOnlyList<TvAirIncomingExecutionMapping> savedMappings)
    {
            TvAirIncomingExecutionTargetContract.Validate(new(permit,epoch,permit?.Unit?.RootReservationId??0));
            var scope=ReadIncomingReceiverScope(c,t,owner,epoch,permit!,false);
            var mappings=scope.Receipt.Reservations; savedMappings=mappings;
            if(mappings[0].OriginId!=permit!.Unit.RootReservationId)throw new InvalidDataException("Incoming root mapping changed.");
            var originByLocal=mappings.ToDictionary(m=>m.LocalId,m=>m.OriginId);
            using var query=UnitCommand(c,t,"SELECT shared_capture FROM reservation_execution_units WHERE role=$role AND owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root;","receiver",owner,permit.Unit);
            var shared=query.ExecuteScalar();if(shared is null)throw new InvalidOperationException("incoming_receiver_owner_missing");
            var members=mappings.Select((mapping,ordinal)=>{
                var value=ReadIncomingControlMember(c,t,owner,scope.State,mapping,ordinal);
                int? Origin(int? local)=>local is null?null:originByLocal.TryGetValue(local.Value,out var origin)?origin:throw new InvalidDataException("Incoming topology refers outside its execution.");
                return new TvAirIncomingExecutionMemberSnapshot(mapping.OriginId,mapping.OriginVersion,value.Version,value.Status,value.Enabled,
                    value.IsChain,Origin(value.Previous),Origin(value.Root),value.Started,value.Finished);
            }).ToArray();
            string witness;
            using(var launch=LaunchCommand(c,t,"SELECT state FROM reservation_execution_launches WHERE owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root AND generation=$generation AND nonce=$nonce;",
                new(owner,permit.Unit,permit.ExecutorId,permit.Generation,permit.StartNonce,0,0)))witness=launch.ExecuteScalar() as string??"none";
            bool topology=true;
            try{CheckTopology(c,t,"receiver",mappings[0].LocalId,requireCompleteSingle:true);}
            catch(InvalidOperationException e)when(e.Message=="execution_chain_changed"){topology=false;}
            var snapshot=new TvAirIncomingExecutionUnitSnapshot(permit,epoch,scope.State,Convert.ToInt32(shared)!=0,topology,witness,members);
            TvAirIncomingExecutionUnitSnapshotContract.Validate(snapshot);return snapshot;
        }
}
public sealed partial class ReservationStore
{
    internal TvAirIncomingExecutionUnitSnapshot InspectIncomingExecutionUnit(string owner,TvAirExecutionStartPermit permit,string epoch)
        =>executionJournal.InspectIncomingUnit(owner,permit,epoch);
}
