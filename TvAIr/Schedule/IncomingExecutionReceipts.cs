using System.Text.Json;
using Microsoft.Data.Sqlite;
using TvAIr.Core;
using TvAIrPlugin;
using R=TvAIrPlugin.TvAirExecutionReceiverContract;

namespace TvAIr.Schedule;

internal sealed partial class ReservationExecutionJournal
{
    private static void CreateIncomingReceiptSchema(SqliteConnection c,SqliteTransaction t)
    {
        using var q=Command(c,t,"""
            CREATE TABLE IF NOT EXISTS reservation_incoming_receipts(
                owner TEXT NOT NULL,authority TEXT NOT NULL,epoch TEXT NOT NULL,root INTEGER NOT NULL,
                generation INTEGER NOT NULL,local_epoch TEXT NOT NULL,body_hash TEXT NOT NULL,
                receipt_json TEXT NOT NULL,withdrawn INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY(owner,authority,epoch,root,generation));
            """);q.ExecuteNonQuery();
    }
    private static SqliteCommand IncomingCommand(SqliteConnection c,SqliteTransaction t,string sql,string owner,
        TvAirExecutionUnitIdentity unit,long generation)
    {
        var q=UnitCommand(c,t,sql,"receiver",owner,unit);q.Parameters.AddWithValue("$generation",generation);return q;
    }
    private static bool IsIncomingWithdrawn(SqliteConnection c,SqliteTransaction t,string owner,TvAirExecutionUnitIdentity unit,long generation)
    {
        using var q=IncomingCommand(c,t,"SELECT withdrawn FROM reservation_incoming_receipts WHERE owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root AND generation=$generation;",owner,unit,generation);
        return Convert.ToInt64(q.ExecuteScalar())==1;
    }
    internal TvAirIncomingExecutionReceipt? ReadIncoming(string owner,string localEpoch,TvAirExecutionUnitIdentity unit,long generation,string hash)
        =>Transaction((c,t)=>ReadIncoming(c,t,owner,localEpoch,unit,generation,hash));
    internal static TvAirIncomingExecutionReceipt? ReadIncoming(SqliteConnection c,SqliteTransaction t,string owner,string localEpoch,TvAirExecutionUnitIdentity unit,long generation,string hash)
    {
        RequireOwner(owner);
        if(HostDatabaseIdentity.ReadOrCreate(c,t)!=localEpoch)throw new InvalidOperationException("incoming_destination_database_changed");
        using var q=IncomingCommand(c,t,"SELECT local_epoch,body_hash,receipt_json,withdrawn FROM reservation_incoming_receipts WHERE owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root AND generation=$generation;",owner,unit,generation);
        using var row=q.ExecuteReader();if(!row.Read())return null;
        if(row.GetString(0)!=localEpoch||row.GetString(1)!=hash)throw new InvalidOperationException("incoming_identity_reused_with_different_body");
        var receipt=JsonSerializer.Deserialize<TvAirIncomingExecutionReceipt>(row.GetString(2))??throw new InvalidDataException("Incoming receipt missing.");
        if(receipt.Unit!=unit||receipt.Generation!=generation||!receipt.Accepted)throw new InvalidDataException("Incoming receipt identity changed.");
        return receipt with{Withdrawn=row.GetInt64(3)==1};
    }
    internal static void SaveIncoming(SqliteConnection c,SqliteTransaction t,string owner,string localEpoch,string hash,TvAirIncomingExecutionReceipt receipt)
    {
        using var q=IncomingCommand(c,t,"INSERT INTO reservation_incoming_receipts(owner,authority,epoch,root,generation,local_epoch,body_hash,receipt_json) VALUES($owner,$authority,$epoch,$root,$generation,$local,$hash,$json);",owner,receipt.Unit,receipt.Generation);
        var payload=JsonSerializer.SerializeToNode(receipt)!;payload[ExecutionFileScope.EvidenceKey]=ExecutionFileScope.CurrentEvidenceVersion;
        q.Parameters.AddWithValue("$local",localEpoch);q.Parameters.AddWithValue("$hash",hash);q.Parameters.AddWithValue("$json",payload.ToJsonString());q.ExecuteNonQuery();
    }
    internal void BindIncoming(SqliteConnection c,SqliteTransaction t,string owner,string localEpoch,TvAirExecutionUnitIdentity unit,
        IReadOnlyList<KeyValuePair<int,long>> members,string executor,long generation,bool sharedCapture)
    {
        using var q=UnitCommand(c,t,"SELECT COUNT(*) FROM reservation_execution_units WHERE role=$role AND owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root;","receiver",owner,unit);
        bool replace=Convert.ToInt64(q.ExecuteScalar())!=0;
        if(replace){
            CheckScope(c,t,"receiver",owner,localEpoch,unit);var current=Read<TvAirExecutionReceiverState>(c,t,"receiver",owner,unit);
            if(generation<=current.Generation||!IsIncomingWithdrawn(c,t,owner,unit,current.Generation)
                ||!R.Prepare(current,unit,executor,generation).Accepted)throw new InvalidOperationException("incoming_previous_generation_not_withdrawn");
            using var old=UnitCommand(c,t,"DELETE FROM reservation_execution_bindings WHERE role=$role AND owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root;","receiver",owner,unit);old.ExecuteNonQuery();
            using var remove=UnitCommand(c,t,"DELETE FROM reservation_execution_units WHERE role=$role AND owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root;","receiver",owner,unit);remove.ExecuteNonQuery();
        }
        BindReceiver(c,t,owner,localEpoch,unit,members,executor,generation,sharedCapture);
    }
    internal TvAirIncomingExecutionReceipt WithdrawIncoming(string owner,string localEpoch,TvAirExecutionUnitIdentity unit,long generation,string hash,TvAirExecutionStartPermit? permit=null)
        =>Transaction((c,t)=>WithdrawIncoming(c,t,owner,localEpoch,unit,generation,hash,permit));
    internal TvAirIncomingExecutionReceipt WithdrawIncoming(SqliteConnection c,SqliteTransaction t,string owner,string localEpoch,TvAirExecutionUnitIdentity unit,long generation,string hash,TvAirExecutionStartPermit? permit=null)
    {
        var receipt=ReadIncoming(c,t,owner,localEpoch,unit,generation,hash)??throw new InvalidOperationException("incoming_not_accepted");
        if(receipt.Withdrawn){if(permit is not null)ValidateIncomingWithdrawalProof(receipt,permit);return receipt;}
        CheckScope(c,t,"receiver",owner,localEpoch,unit);var state=Read<TvAirExecutionReceiverState>(c,t,"receiver",owner,unit);
        if(state.Generation!=generation||state.ExecutorId!=receipt.ExecutorId||(permit is null?state.Phase!=TvAirExecutionReceiverPhase.Prepared:state.Phase is not (TvAirExecutionReceiverPhase.Authorized or TvAirExecutionReceiverPhase.RejectedBeforeLaunch)||!MatchesIncomingPermit(state,permit)))
            throw new InvalidOperationException("incoming_start_may_have_been_authorized");
        using var q=UnitCommand(c,t,"SELECT b.reservation_id,r.status,r.recording_started_at,r.recording_finished_at FROM reservation_execution_bindings b LEFT JOIN reservations r ON r.id=b.reservation_id WHERE b.role=$role AND b.owner=$owner AND b.authority=$authority AND b.epoch=$epoch AND b.root=$root;","receiver",owner,unit);
        var ids=new HashSet<int>();using(var rows=q.ExecuteReader()){while(rows.Read()){
            if(rows.IsDBNull(1)||rows.GetString(1)!="cancelled"
                ||(!rows.IsDBNull(2)&&!string.IsNullOrEmpty(rows.GetString(2)))
                ||(!rows.IsDBNull(3)&&!string.IsNullOrEmpty(rows.GetString(3))))throw new InvalidOperationException("incoming_members_not_cancelled_before_start");
            ids.Add(rows.GetInt32(0));
        }}
        if(!ids.SetEquals(receipt.Reservations.Select(x=>x.LocalId)))throw new InvalidDataException("Incoming withdrawal membership changed.");
        TvAirExecutionReceiverState? proof=null;
        if(permit is not null){
            var rejected=R.RejectBeforeLaunch(state,permit);
            if(!rejected.Accepted)throw new InvalidOperationException("incoming_start_may_have_begun");
            proof=rejected.State!;Save(c,t,"receiver",owner,unit,proof);
        }
        using var save=IncomingCommand(c,t,"UPDATE reservation_incoming_receipts SET withdrawn=1,receipt_json=CASE WHEN $proof IS NULL THEN receipt_json ELSE json_set(receipt_json,'$.StartState',json($proof)) END WHERE owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root AND generation=$generation;",owner,unit,generation);
        save.Parameters.AddWithValue("$proof",proof is null?DBNull.Value:JsonSerializer.Serialize(proof));save.ExecuteNonQuery();
        return receipt with{Withdrawn=true,StartState=proof??receipt.StartState};
    }
}
