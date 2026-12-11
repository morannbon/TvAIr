using TvAIrPlugin;
using A=TvAIrPlugin.TvAirExecutionOwnershipContract;

namespace TvAIr.Schedule;

internal sealed partial class ReservationExecutionJournal
{
    internal TvAirExecutionTransition PrepareAuthority(string owner,TvAirExecutionPreparationRequest request,string session,long now)
        =>Transaction((c,t)=>{
            var unit=request.Unit;
            foreach(var member in request.Members){
                using var eligibility=Command(c,t,"SELECT source, is_user_chain, user_chain_root_id, EXISTS(SELECT 1 FROM reservations child WHERE child.user_chain_previous_id=reservations.id) FROM reservations WHERE id=$id;");
                eligibility.Parameters.AddWithValue("$id",member.ReservationId);
                using var row=eligibility.ExecuteReader();
                if(!row.Read()||row.GetString(0)=="epg")throw new InvalidOperationException("execution_reservation_not_exportable");
                if(!request.SharedCapture&&(row.GetInt32(1)==1||!row.IsDBNull(2)||row.GetInt32(3)==1))
                    throw new InvalidOperationException("execution_chain_requires_complete_shared_unit");
            }
            using var query=UnitCommand(c,t,"SELECT COUNT(*) FROM reservation_execution_units WHERE role='source' AND owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root;","source",owner,unit);
            bool exists=Convert.ToInt64(query.ExecuteScalar())!=0;
            var initial=A.Create(unit);
            if(exists){CheckScope(c,t,"source",owner,unit.DatabaseEpoch,unit);initial=Read<TvAirExecutionOwnership>(c,t,"source",owner,unit);}
            var preparation=A.Prepare(initial,request.ExpectedGeneration,request.ExecutorId,session,now,A.MaximumPreparationLeaseMilliseconds);
            if(!preparation.Accepted)return preparation;
            // A released chain may now be several canonical units. Only this owner's Available
            // bindings can be replaced; keep their generation tombstones to reject old permits.
            var released=new HashSet<TvAirExecutionUnitIdentity>();
            foreach(var member in request.Members){
                var previous=Bound<TvAirExecutionOwnership>(c,t,"source",member.ReservationId);
                if(previous is null||previous.Value.Owner==owner&&previous.Value.State.Unit==unit)continue;
                A.Validate(previous.Value.State);
                if(previous.Value.Owner!=owner||previous.Value.State.Phase!=TvAirExecutionOwnershipPhase.Available)
                    throw new InvalidOperationException("execution_member_owned_elsewhere");
                released.Add(previous.Value.State.Unit);
            }
            foreach(var prior in released){
                using var unbind=UnitCommand(c,t,"DELETE FROM reservation_execution_bindings WHERE role=$role AND owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root;","source",owner,prior);
                unbind.ExecuteNonQuery();
            }
            // Only Available can reach here. Rebind its current canonical membership atomically,
            // retaining the generation so old chain plans cannot authorize another executor.
            if(exists){
                using var bindings=UnitCommand(c,t,"DELETE FROM reservation_execution_bindings WHERE role=$role AND owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root;","source",owner,unit);bindings.ExecuteNonQuery();
                using var state=UnitCommand(c,t,"DELETE FROM reservation_execution_units WHERE role=$role AND owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root;","source",owner,unit);state.ExecuteNonQuery();
            }
            Bind(c,t,"source",owner,unit.DatabaseEpoch,unit,request.Members.Select(m=>new KeyValuePair<int,long>(m.ReservationId,m.Version)).ToArray(),request.SharedCapture,initial);
            return ApplyAuthority(c,t,owner,unit.DatabaseEpoch,unit,request.Members.ToDictionary(m=>m.ReservationId,m=>m.Version),
                state=>A.Prepare(state,request.ExpectedGeneration,request.ExecutorId,session,now,A.MaximumPreparationLeaseMilliseconds));
        });
}

public sealed partial class ReservationStore
{
    internal TvAirExecutionTransition PrepareExecutionAuthority(string owner,TvAirExecutionPreparationRequest request,string session,long now)
        =>executionJournal.PrepareAuthority(owner,request,session,now);
}
