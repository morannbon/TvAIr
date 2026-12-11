using System.Text.Json;
using Microsoft.Data.Sqlite;
using TvAIr.Core;
using TvAIr.Plugin;
using TvAIrPlugin;
using A=TvAIrPlugin.TvAirExecutionOwnershipContract;
using R=TvAIrPlugin.TvAirExecutionReceiverContract;

namespace TvAIr.Schedule;

// The Host owns both this journal and reservation lifecycle transactions.
// This is not a Plugin database API and never starts a worker.
internal sealed partial class ReservationExecutionJournal
{
    private readonly Database database;
    internal ReservationExecutionJournal(Database database)
    {
        this.database=database;
        using var c=database.Open();using var t=c.BeginTransaction(deferred:false);
        using var cmd=Command(c,t,"""
            CREATE TABLE IF NOT EXISTS reservation_execution_units(
                role TEXT NOT NULL, owner TEXT NOT NULL, authority TEXT NOT NULL, epoch TEXT NOT NULL,
                root INTEGER NOT NULL, local_epoch TEXT NOT NULL, state_json TEXT NOT NULL, shared_capture INTEGER NOT NULL,
                PRIMARY KEY(role,owner,authority,epoch,root));
            CREATE TABLE IF NOT EXISTS reservation_execution_bindings(
                role TEXT NOT NULL, reservation_id INTEGER NOT NULL, owner TEXT NOT NULL,
                authority TEXT NOT NULL, epoch TEXT NOT NULL, root INTEGER NOT NULL, ordinal INTEGER NOT NULL,
                PRIMARY KEY(role,reservation_id),
                UNIQUE(role,owner,authority,epoch,root,ordinal),
                FOREIGN KEY(role,owner,authority,epoch,root)
                  REFERENCES reservation_execution_units(role,owner,authority,epoch,root));
            """);cmd.ExecuteNonQuery();CreateLaunchSchema(c,t);CreateIncomingReceiptSchema(c,t);t.Commit();
    }

    internal void BindAuthority(string owner,string localEpoch,TvAirExecutionUnitIdentity unit,IReadOnlyList<KeyValuePair<int,long>> members,bool sharedCapture)
        =>Transaction((c,t)=>{Bind(c,t,"source",owner,localEpoch,unit,members,sharedCapture,A.Create(unit));return true;});
    internal void BindReceiver(string owner,string localEpoch,TvAirExecutionUnitIdentity unit,
        IReadOnlyList<KeyValuePair<int,long>> members,string executor,long generation,bool sharedCapture)
        =>Transaction((c,t)=>{BindReceiver(c,t,owner,localEpoch,unit,members,executor,generation,sharedCapture);return true;});
    internal void BindReceiver(SqliteConnection c,SqliteTransaction t,string owner,string localEpoch,TvAirExecutionUnitIdentity unit,
        IReadOnlyList<KeyValuePair<int,long>> members,string executor,long generation,bool sharedCapture)
    {
        var prepared=R.Prepare(null,unit,executor,generation);
        if(!prepared.Accepted)throw new InvalidOperationException(prepared.Reason);
        Bind(c,t,"receiver",owner,localEpoch,unit,members,sharedCapture,prepared.State!);
    }

    internal TvAirExecutionTransition ApplyAuthority(string owner,string localEpoch,TvAirExecutionUnitIdentity unit,
        IReadOnlyDictionary<int,long> versions,Func<TvAirExecutionOwnership,TvAirExecutionTransition> apply)
        =>Transaction((c,t)=>ApplyAuthority(c,t,owner,localEpoch,unit,versions,apply));
    // A command handler uses this overload inside ReservationCommandJournal's transaction.
    internal TvAirExecutionTransition ApplyAuthority(SqliteConnection c,SqliteTransaction t,string owner,string localEpoch,
        TvAirExecutionUnitIdentity unit,IReadOnlyDictionary<int,long> versions,
        Func<TvAirExecutionOwnership,TvAirExecutionTransition> apply)
    {
        CheckScope(c,t,"source",owner,localEpoch,unit);
        var current=Read<TvAirExecutionOwnership>(c,t,"source",owner,unit);
        A.Validate(current);var result=apply(current);A.Validate(result.State);
        if(result.State.Unit!=unit)throw new InvalidDataException("Execution unit changed.");
        if(result.Accepted&&result.State.Phase!=TvAirExecutionOwnershipPhase.Available
            &&current.Phase is TvAirExecutionOwnershipPhase.Available or TvAirExecutionOwnershipPhase.Prepared){
            CheckTopology(c,t,"source",unit.RootReservationId);
            CheckMembers(c,t,"source",owner,unit,versions,true);
        }
        if(result.Accepted)Save(c,t,"source",owner,unit,result.State);
        return result;
    }
    internal TvAirExecutionReceiverTransition ApplyReceiver(string owner,string localEpoch,TvAirExecutionUnitIdentity unit,
        Func<TvAirExecutionReceiverState,TvAirExecutionReceiverTransition> apply)
        =>Transaction((c,t)=>{
            CheckScope(c,t,"receiver",owner,localEpoch,unit);
            var current=Read<TvAirExecutionReceiverState>(c,t,"receiver",owner,unit);R.Validate(current);
            var result=apply(current);
            if(result.Accepted&&result.State?.Phase==TvAirExecutionReceiverPhase.Authorized
                && IsIncomingWithdrawn(c,t,owner,unit,current.Generation))
                return new TvAirExecutionReceiverTransition(false,"incoming_preparation_withdrawn",current);
            if(result.Accepted){R.Validate(result.State!);if(result.State!.Unit!=unit)throw new InvalidDataException("Execution unit changed.");Save(c,t,"receiver",owner,unit,result.State);}
            return result;
        });
    internal TvAirExecutionOwnership ReadAuthority(string owner,string localEpoch,TvAirExecutionUnitIdentity unit)
        =>Transaction((c,t)=>{
            RequireOwner(owner);A.Validate(A.Create(unit));
            if(unit.DatabaseEpoch!=localEpoch||HostDatabaseIdentity.ReadOrCreate(c,t)!=localEpoch)
                throw new InvalidOperationException("execution_local_database_changed");
            var bound=Bound<TvAirExecutionOwnership>(c,t,"source",unit.RootReservationId);
            if(bound is not null&&(bound.Value.Owner!=owner
                ||bound.Value.State.Unit!=unit&&bound.Value.State.Phase!=TvAirExecutionOwnershipPhase.Available))
                throw new InvalidOperationException("execution_unit_not_owned");
            using var q=UnitCommand(c,t,"SELECT EXISTS(SELECT 1 FROM reservation_execution_units WHERE role=$role AND owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root);","source",owner,unit);
            if(Convert.ToInt64(q.ExecuteScalar())==0)return A.Create(unit);
            CheckScope(c,t,"source",owner,localEpoch,unit);
            return Read<TvAirExecutionOwnership>(c,t,"source",owner,unit);
        });
    internal T Get<T>(string role,string owner,string localEpoch,TvAirExecutionUnitIdentity unit)
        =>Transaction((c,t)=>{CheckScope(c,t,role,owner,localEpoch,unit);var value=Read<T>(c,t,role,owner,unit);Validate(value);return value;});

    // Called after reservation/version checks and before Scheduled -> Starting in the same transaction.
    internal string? TryClaimStart(SqliteConnection c,SqliteTransaction t,Reservation reservation,int? predecessorId,
        out ExecutionLaunchClaim? launchClaim)
    {
        launchClaim=null;
        var source=Bound<TvAirExecutionOwnership>(c,t,"source",reservation.Id);
        var receiver=Bound<TvAirExecutionReceiverState>(c,t,"receiver",reservation.Id);
        if(source is not null&&source.Value.State.Phase!=TvAirExecutionOwnershipPhase.Available)
            CheckTopology(c,t,"source",reservation.Id);
        if(receiver is not null)CheckTopology(c,t,"receiver",reservation.Id);
        if(source is not null&&source.Value.State.Phase!=TvAirExecutionOwnershipPhase.Available){
            var s=source.Value.State;
            if(!MayRunLocally(s,receiver?.State))
                return "execution_owned_elsewhere_or_not_authorized";
        }
        if(receiver is null)return null;
        var binding=receiver.Value;var state=binding.State;
        var permit=new TvAirExecutionStartPermit(state.Unit,state.ExecutorId,state.Generation,state.StartNonce);
        if(predecessorId.HasValue){
            var previous=Bound<TvAirExecutionReceiverState>(c,t,"receiver",predecessorId.Value);
            if(previous is null||previous.Value.Owner!=binding.Owner||previous.Value.State.Unit!=state.Unit
                ||previous.Value.Ordinal+1!=binding.Ordinal||reservation.UserChainPreviousId!=predecessorId
                ||state.Phase is not (TvAirExecutionReceiverPhase.LaunchCommitted or TvAirExecutionReceiverPhase.Recording))
                return "execution_chain_predecessor_mismatch";
            using var q=Command(c,t,"SELECT status FROM reservations WHERE id=$id;");q.Parameters.AddWithValue("$id",predecessorId.Value);
            if(q.ExecuteScalar() is not string status||status is not ("recording" or "stopping"))return "execution_chain_predecessor_not_active";
            return null;
        }
        if(binding.Ordinal!=0)return "execution_chain_requires_active_predecessor";
        var claim=R.TryClaimLaunch(state,permit);
        if(!claim.Accepted)return claim.Reason;
        launchClaim=SaveLaunchClaim(c,t,binding.Owner,state,reservation.Id,checked(reservation.DataVersion+1));
        Save(c,t,"receiver",binding.Owner,state.Unit,claim.State!);return null;
    }

    internal string? ConfirmStarted(SqliteConnection c,SqliteTransaction t,int reservationId)
    {
        var receiver=Bound<TvAirExecutionReceiverState>(c,t,"receiver",reservationId);
        var source=Bound<TvAirExecutionOwnership>(c,t,"source",reservationId);
        if(receiver is null)return source is null||source.Value.State.Phase==TvAirExecutionOwnershipPhase.Available
            ?null:"execution_receiver_missing";
        var b=receiver.Value;var s=b.State;
        if(s.Phase==TvAirExecutionReceiverPhase.LaunchCommitted&&!LaunchWasAttempted(c,t,b.Owner,s))
            return "execution_launch_not_attempted";
        var result=R.ConfirmRecording(s,new(s.Unit,s.ExecutorId,s.Generation,s.StartNonce));
        if(!result.Accepted)return result.Reason;
        Save(c,t,"receiver",b.Owner,s.Unit,result.State!);
        if(source is not null){
            var proof=R.GetStartProof(result.State!);
            var confirmed=A.ApplyStartProof(source.Value.State,proof);
            if(!confirmed.Accepted)return confirmed.Reason;
            Save(c,t,"source",source.Value.Owner,s.Unit,confirmed.State);
        }
        return null;
    }

    private void Bind<T>(SqliteConnection c,SqliteTransaction t,string role,string owner,string localEpoch,
        TvAirExecutionUnitIdentity unit,IReadOnlyList<KeyValuePair<int,long>> members,bool sharedCapture,T state)
    {
        RequireOwner(owner);Validate(state);
        if(HostDatabaseIdentity.ReadOrCreate(c,t)!=localEpoch)throw new InvalidOperationException("execution_local_database_changed");
        if(role=="source"&&unit.DatabaseEpoch!=localEpoch)throw new InvalidOperationException("execution_authority_database_mismatch");
        if(members.Count==0||members.Select(x=>x.Key).Distinct().Count()!=members.Count||(!sharedCapture&&members.Count!=1))throw new ArgumentException("Invalid execution members.");
        var ordered=members.ToArray();
        if(role=="source"&&ordered[0].Key!=unit.RootReservationId)throw new InvalidOperationException("execution_root_mismatch");
        for(int i=0;i<ordered.Length;i++){
            var pair=ordered[i];
            using var q=Command(c,t,"SELECT data_version,status,is_enabled,is_user_chain,user_chain_previous_id,user_chain_root_id FROM reservations WHERE id=$id;");
            q.Parameters.AddWithValue("$id",pair.Key);using var r=q.ExecuteReader();
            if(pair.Key<=0||pair.Value<0||!r.Read()||r.GetInt64(0)!=pair.Value||r.GetString(1)!="scheduled"||r.GetInt32(2)!=1)
                throw new InvalidOperationException("execution_member_changed_or_not_scheduled");
            if(!sharedCapture)continue;
            if(i==0){if(r.GetInt32(3)==1&&!r.IsDBNull(4))throw new InvalidOperationException("execution_root_has_predecessor");}
            else if(r.GetInt32(3)!=1||r.IsDBNull(4)||r.GetInt32(4)!=ordered[i-1].Key||r.IsDBNull(5)||r.GetInt32(5)!=ordered[0].Key)
                throw new InvalidOperationException("execution_members_not_one_chain");
        }
        if(sharedCapture)using(var q=Command(c,t,"SELECT id FROM reservations WHERE id=$root OR (is_user_chain=1 AND user_chain_root_id=$root);")){
            q.Parameters.AddWithValue("$root",ordered[0].Key);using var r=q.ExecuteReader();var actual=new HashSet<int>();
            while(r.Read())actual.Add(r.GetInt32(0));
            if(!actual.SetEquals(members.Select(x=>x.Key)))throw new InvalidOperationException("execution_chain_incomplete");
        }
        using(var insert=UnitCommand(c,t,"INSERT INTO reservation_execution_units(role,owner,authority,epoch,root,local_epoch,state_json,shared_capture) VALUES($role,$owner,$authority,$epoch,$root,$local,$state,$shared);",role,owner,unit)){
            insert.Parameters.AddWithValue("$shared",sharedCapture?1:0);insert.Parameters.AddWithValue("$local",localEpoch);insert.Parameters.AddWithValue("$state",JsonSerializer.Serialize(state));insert.ExecuteNonQuery();
        }
        for(int i=0;i<ordered.Length;i++){
            using var insert=UnitCommand(c,t,"INSERT INTO reservation_execution_bindings(role,reservation_id,owner,authority,epoch,root,ordinal) VALUES($role,$id,$owner,$authority,$epoch,$root,$ordinal);",role,owner,unit);
            insert.Parameters.AddWithValue("$id",ordered[i].Key);insert.Parameters.AddWithValue("$ordinal",i);insert.ExecuteNonQuery();
        }
    }
    private static void CheckTopology(SqliteConnection c,SqliteTransaction t,string role,int id,bool requireCompleteSingle=false)
    {
        using var scope=Command(c,t,"""
            SELECT b.owner,b.authority,b.epoch,b.root,u.shared_capture FROM reservation_execution_bindings b
            JOIN reservation_execution_units u ON u.role=b.role AND u.owner=b.owner AND u.authority=b.authority AND u.epoch=b.epoch AND u.root=b.root
            WHERE b.role=$role AND b.reservation_id=$id;
            """);scope.Parameters.AddWithValue("$role",role);scope.Parameters.AddWithValue("$id",id);
        string owner;TvAirExecutionUnitIdentity unit;
        using(var reader=scope.ExecuteReader()){
            if(!reader.Read()||reader.GetInt32(4)==0&&!requireCompleteSingle)return;
            owner=reader.GetString(0);unit=new(reader.GetString(1),reader.GetString(2),reader.GetInt32(3));
        }
        using var q=UnitCommand(c,t,"""
            SELECT b.reservation_id,b.ordinal,r.is_user_chain,r.user_chain_previous_id,r.user_chain_root_id
            FROM reservation_execution_bindings b LEFT JOIN reservations r ON r.id=b.reservation_id
            WHERE b.role=$role AND b.owner=$owner AND b.authority=$authority AND b.epoch=$epoch AND b.root=$root ORDER BY b.ordinal;
            """,role,owner,unit);
        var ids=new List<int>();
        using(var reader=q.ExecuteReader())while(reader.Read()){
            if(reader.IsDBNull(2)||reader.GetInt32(1)!=ids.Count)throw new InvalidOperationException("execution_chain_changed");
            if(ids.Count==0){if(!reader.IsDBNull(3))throw new InvalidOperationException("execution_chain_changed");}
            else if(reader.GetInt32(2)!=1||reader.IsDBNull(3)||reader.GetInt32(3)!=ids[^1]||reader.IsDBNull(4)||reader.GetInt32(4)!=ids[0])
                throw new InvalidOperationException("execution_chain_changed");
            ids.Add(reader.GetInt32(0));
        }
        if(ids.Count==0)throw new InvalidOperationException("execution_chain_changed");
        using var all=Command(c,t,"SELECT id FROM reservations WHERE id=$root OR (is_user_chain=1 AND user_chain_root_id=$root);");
        all.Parameters.AddWithValue("$root",ids[0]);using var rows=all.ExecuteReader();var actual=new HashSet<int>();while(rows.Read())actual.Add(rows.GetInt32(0));
        if(!actual.SetEquals(ids))throw new InvalidOperationException("execution_chain_changed");
    }
    private static void CheckMembers(SqliteConnection c,SqliteTransaction t,string role,string owner,TvAirExecutionUnitIdentity unit,IReadOnlyDictionary<int,long> versions,bool requireScheduled)
    {
        using var q=UnitCommand(c,t,"SELECT b.reservation_id,r.data_version,r.status,r.is_enabled FROM reservation_execution_bindings b LEFT JOIN reservations r ON r.id=b.reservation_id WHERE b.role=$role AND b.owner=$owner AND b.authority=$authority AND b.epoch=$epoch AND b.root=$root;",role,owner,unit);
        using var r=q.ExecuteReader();int count=0;
        while(r.Read()){
            count++;
            if(!versions.TryGetValue(r.GetInt32(0),out var v)||r.IsDBNull(1)||r.GetInt64(1)!=v||(requireScheduled&&(r.GetString(2)!="scheduled"||r.GetInt32(3)!=1)))
                throw new InvalidOperationException("execution_member_changed_or_started");
        }
        if(count==0||count!=versions.Count)throw new InvalidOperationException("execution_members_mismatch");
    }
    private static void CheckScope(SqliteConnection c,SqliteTransaction t,string role,string owner,string localEpoch,TvAirExecutionUnitIdentity unit)
    {
        RequireOwner(owner);
        if(HostDatabaseIdentity.ReadOrCreate(c,t)!=localEpoch)throw new InvalidOperationException("execution_local_database_changed");
        using var q=UnitCommand(c,t,"SELECT local_epoch FROM reservation_execution_units WHERE role=$role AND owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root;",role,owner,unit);
        if(q.ExecuteScalar() as string!=localEpoch)throw new InvalidOperationException("execution_unit_not_owned");
    }
    private static (string Owner,int Ordinal,T State)? Bound<T>(SqliteConnection c,SqliteTransaction t,string role,int id)
    {
        using var q=Command(c,t,"""
            SELECT b.owner,b.ordinal,u.local_epoch,u.state_json,u.authority,u.epoch,u.root FROM reservation_execution_bindings b
            LEFT JOIN reservation_execution_units u ON u.role=b.role AND u.owner=b.owner AND u.authority=b.authority AND u.epoch=b.epoch AND u.root=b.root
            WHERE b.role=$role AND b.reservation_id=$id;
            """);q.Parameters.AddWithValue("$role",role);q.Parameters.AddWithValue("$id",id);
        string? owner=null,epoch=null,json=null;int ordinal=0;TvAirExecutionUnitIdentity? unit=null;
        using(var r=q.ExecuteReader()){if(!r.Read())return null;if(r.IsDBNull(2))throw new InvalidDataException("Execution binding has no state.");owner=r.GetString(0);ordinal=r.GetInt32(1);epoch=r.GetString(2);json=r.GetString(3);unit=new(r.GetString(4),r.GetString(5),r.GetInt32(6));}
        if(epoch!=HostDatabaseIdentity.ReadOrCreate(c,t))throw new InvalidDataException("Execution binding belongs to another local database.");
        var state=JsonSerializer.Deserialize<T>(json!)??throw new InvalidDataException("Execution state missing.");Validate(state);
        if(state is TvAirExecutionOwnership a&&a.Unit!=unit||state is TvAirExecutionReceiverState receiverState&&receiverState.Unit!=unit)throw new InvalidDataException("Execution binding identity changed.");
        return (owner!,ordinal,state);
    }
    private static T Read<T>(SqliteConnection c,SqliteTransaction t,string role,string owner,TvAirExecutionUnitIdentity unit)
    {
        using var q=UnitCommand(c,t,"SELECT state_json FROM reservation_execution_units WHERE role=$role AND owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root;",role,owner,unit);
        var state=JsonSerializer.Deserialize<T>(q.ExecuteScalar() as string??throw new InvalidDataException("Execution state missing."))??throw new InvalidDataException("Execution state missing.");
        Validate(state);
        if(state is TvAirExecutionOwnership a&&a.Unit!=unit||state is TvAirExecutionReceiverState receiverState&&receiverState.Unit!=unit)throw new InvalidDataException("Execution identity changed.");
        return state;
    }
    private static void Save<T>(SqliteConnection c,SqliteTransaction t,string role,string owner,TvAirExecutionUnitIdentity unit,T state)
    {
        Validate(state);using var q=UnitCommand(c,t,"UPDATE reservation_execution_units SET state_json=CASE WHEN $role='source' AND json_type(state_json,$importPath) IS NOT NULL THEN json_set($state,$importPath,json_extract(state_json,$importPath)) WHEN $role='receiver' AND json_type(state_json,$releasePath) IS NOT NULL THEN json_set($state,$releasePath,json_extract(state_json,$releasePath)) ELSE $state END WHERE role=$role AND owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root;",role,owner,unit);
        q.Parameters.AddWithValue("$releasePath",ExecutionReleasePlan.JsonPath);
        q.Parameters.AddWithValue("$importPath",ExecutionImportPlan.JsonPath);
        q.Parameters.AddWithValue("$state",JsonSerializer.Serialize(state));if(q.ExecuteNonQuery()!=1)throw new InvalidDataException("Execution state disappeared.");
    }
    private static void Validate<T>(T state){if(state is TvAirExecutionOwnership a)A.Validate(a);else if(state is TvAirExecutionReceiverState r)R.Validate(r);else throw new InvalidDataException("Unknown execution state.");}
    private static void RequireOwner(string owner){if(owner.Length>128||PluginIdentity.RequireOwnerId(owner)!=owner)throw new ArgumentException("Invalid execution owner.");}
    private T Transaction<T>(Func<SqliteConnection,SqliteTransaction,T> action){using var c=database.Open();using var t=c.BeginTransaction(deferred:false);var result=action(c,t);t.Commit();return result;}
    private static SqliteCommand UnitCommand(SqliteConnection c,SqliteTransaction t,string sql,string role,string owner,TvAirExecutionUnitIdentity unit){var q=Command(c,t,sql);q.Parameters.AddWithValue("$role",role);q.Parameters.AddWithValue("$owner",owner);q.Parameters.AddWithValue("$authority",unit.AuthorityId);q.Parameters.AddWithValue("$epoch",unit.DatabaseEpoch);q.Parameters.AddWithValue("$root",unit.RootReservationId);return q;}
    private static SqliteCommand Command(SqliteConnection c,SqliteTransaction t,string sql){var q=c.CreateCommand();q.Transaction=t;q.CommandText=sql;return q;}
}
