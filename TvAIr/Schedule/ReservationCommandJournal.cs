using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TvAIr.Core;
using TvAIr.Plugin;
using TvAIrPlugin;

namespace TvAIr.Schedule;

/// <summary>Commit a command result with its reservation mutation in one SQLite transaction.</summary>
internal sealed class ReservationCommandJournal(Database database)
{
    private const int MaxActorsPerOwner=256;

    public TvAirReservationCommandReceiptDto Execute(string owner,string actor,long sequence,string expectedEpoch,
        string commandJson,Func<SqliteConnection,SqliteTransaction,string> apply)
    {
        using var connection=database.Open();using var transaction=connection.BeginTransaction(deferred:false);
        var result=ExecuteInTransaction(connection,transaction,owner,actor,sequence,expectedEpoch,commandJson,apply);
        transaction.Commit();return result;
    }

    // The reservation owner can commit lifecycle changes and their receipt together; this path never commits the caller's transaction.
    internal TvAirReservationCommandReceiptDto ExecuteInTransaction(SqliteConnection connection,SqliteTransaction transaction,
        string owner,string actor,long sequence,string expectedEpoch,string commandJson,Func<SqliteConnection,SqliteTransaction,string> apply)
    {
        if(!ReferenceEquals(transaction.Connection,connection))throw new ArgumentException("Transaction connection mismatch.");
        ValidateIdentity(owner,actor,sequence,expectedEpoch);
        string hash=Hash(commandJson);
        string epoch=Open(connection,transaction,expectedEpoch);
        var previous=Read(connection,transaction,owner,actor);
        if(previous is not null){
            if(sequence<=previous.Acknowledged)return Receipt("Acknowledged",epoch,actor,sequence,hash,null,true);
            if(sequence==previous.Sequence){
                if(previous.BodyHash!=hash)throw new InvalidOperationException("command_identity_reused_with_different_body");
                return Receipt("Completed",epoch,actor,sequence,hash,previous.ResultJson,true);
            }
        }
        ValidateNext(connection,transaction,owner,actor,sequence,previous);
        string result=apply(connection,transaction);
        ValidateJson(result);
        using var save=Command(connection,transaction,"""
            INSERT INTO reservation_command_receipts(owner,actor,sequence,acknowledged,body_hash,result_json)
            VALUES($owner,$actor,$sequence,0,$hash,$result)
            ON CONFLICT(owner,actor) DO UPDATE SET sequence=$sequence,body_hash=$hash,result_json=$result;
            """,owner,actor);
        save.Parameters.AddWithValue("$sequence",sequence);save.Parameters.AddWithValue("$hash",hash);save.Parameters.AddWithValue("$result",result);
        save.ExecuteNonQuery();
        return Receipt("Completed",epoch,actor,sequence,hash,result);
    }

    // Incoming admission commits in its existing allocation transaction. The common route
    // owns this preflight through result persistence, so another incoming command cannot race it.
    internal void ValidateNext(string owner,string actor,long sequence,string expectedEpoch,string commandJson)
    {
        ValidateIdentity(owner,actor,sequence,expectedEpoch);string hash=Hash(commandJson);
        using var c=database.Open();using var t=c.BeginTransaction(deferred:false);
        Open(c,t,expectedEpoch);var previous=Read(c,t,owner,actor);
        if(previous is not null&&sequence<=previous.Sequence){
            if(sequence>previous.Acknowledged&&previous.BodyHash!=hash)throw new InvalidOperationException("command_identity_reused_with_different_body");
        }else ValidateNext(c,t,owner,actor,sequence,previous);
        t.Commit();
    }
    private static void ValidateNext(SqliteConnection c,SqliteTransaction t,string owner,string actor,long sequence,Row? previous)
    {
        if(previous is not null){
            if(previous.Sequence!=previous.Acknowledged||sequence!=checked(previous.Sequence+1))
                throw new InvalidOperationException("previous_command_not_acknowledged_or_sequence_gap");
        }else{
            if(sequence!=1)throw new InvalidOperationException("first_command_sequence_must_be_one");
            using var count=Command(c,t,"SELECT COUNT(*) FROM reservation_command_receipts WHERE owner=$owner;",owner,actor);
            if(Convert.ToInt32(count.ExecuteScalar())>=MaxActorsPerOwner)throw new InvalidOperationException("command_actor_limit");
        }
    }

    public TvAirReservationCommandReceiptDto Lookup(string owner,string actor,long sequence,string expectedEpoch,string commandJson)
    {
        ValidateIdentity(owner,actor,sequence,expectedEpoch);string hash=Hash(commandJson);
        using var connection=database.Open();using var transaction=connection.BeginTransaction(deferred:false);
        string epoch=Open(connection,transaction,expectedEpoch);var previous=Read(connection,transaction,owner,actor);
        TvAirReservationCommandReceiptDto result;
        if(previous is null||sequence>previous.Sequence)result=Receipt("NotSubmitted",epoch,actor,sequence,hash,null);
        else if(sequence<=previous.Acknowledged)result=Receipt("Acknowledged",epoch,actor,sequence,hash,null,true);
        else{
            if(sequence!=previous.Sequence||hash!=previous.BodyHash)throw new InvalidOperationException("command_identity_reused_with_different_body");
            result=Receipt("Completed",epoch,actor,sequence,hash,previous.ResultJson,true);
        }
        transaction.Commit();return result;
    }

    public TvAirReservationCommandReceiptDto Acknowledge(string owner,string actor,long sequence,string expectedEpoch,string commandJson)
    {
        ValidateIdentity(owner,actor,sequence,expectedEpoch);string hash=Hash(commandJson);
        using var connection=database.Open();using var transaction=connection.BeginTransaction(deferred:false);
        string epoch=Open(connection,transaction,expectedEpoch);var previous=Read(connection,transaction,owner,actor);
        if(previous is null||sequence>previous.Sequence)throw new InvalidOperationException("command_not_submitted");
        if(sequence>previous.Acknowledged){
            if(sequence!=previous.Sequence||hash!=previous.BodyHash)throw new InvalidOperationException("command_identity_reused_with_different_body");
            using var update=Command(connection,transaction,"UPDATE reservation_command_receipts SET acknowledged=sequence,result_json=NULL,body_hash='' WHERE owner=$owner AND actor=$actor;",owner,actor);
            update.ExecuteNonQuery();
        }
        transaction.Commit();return Receipt("Acknowledged",epoch,actor,sequence,hash,null,true);
    }

    private static TvAirReservationCommandReceiptDto Receipt(string state,string epoch,string actor,long sequence,string hash,string? result,bool replayed=false)
        =>new(state,epoch,actor,sequence,hash,result,replayed);
    private sealed record Row(long Sequence,long Acknowledged,string BodyHash,string? ResultJson);
    private static Row? Read(SqliteConnection connection,SqliteTransaction transaction,string owner,string actor)
    {
        using var read=Command(connection,transaction,"SELECT sequence,acknowledged,body_hash,result_json FROM reservation_command_receipts WHERE owner=$owner AND actor=$actor;",owner,actor);
        using var row=read.ExecuteReader();
        if(!row.Read())return null;
        var value=new Row(row.GetInt64(0),row.GetInt64(1),row.GetString(2),row.IsDBNull(3)?null:row.GetString(3));
        if(value.Acknowledged!=value.Sequence){
            if(value.Acknowledged!=value.Sequence-1||value.BodyHash.Length!=64||value.ResultJson is null)
                throw new InvalidDataException("Command receipt is incomplete.");
            ValidateJson(value.ResultJson);
        }
        return value;
    }
    private static SqliteCommand Command(SqliteConnection connection,SqliteTransaction transaction,string sql,string owner,string actor)
    {
        var command=connection.CreateCommand();command.Transaction=transaction;command.CommandText=sql;
        command.Parameters.AddWithValue("$owner",owner);command.Parameters.AddWithValue("$actor",actor);return command;
    }
    private static string Open(SqliteConnection connection,SqliteTransaction transaction,string expectedEpoch)
    {
        string epoch=HostDatabaseIdentity.ReadOrCreate(connection,transaction);
        if(epoch!=expectedEpoch)throw new InvalidOperationException("host_database_epoch_changed");
        using var schema=connection.CreateCommand();schema.Transaction=transaction;
        schema.CommandText="""
            CREATE TABLE IF NOT EXISTS reservation_command_receipts(
                owner TEXT NOT NULL,actor TEXT NOT NULL,sequence INTEGER NOT NULL CHECK(sequence>0),
                acknowledged INTEGER NOT NULL CHECK(acknowledged>=0 AND acknowledged<=sequence),
                body_hash TEXT NOT NULL,result_json TEXT,PRIMARY KEY(owner,actor));
            """;
        schema.ExecuteNonQuery();return epoch;
    }
    private static void ValidateIdentity(string owner,string actor,long sequence,string epoch)
    {
        if(owner.Length>128||PluginIdentity.RequireOwnerId(owner)!=owner||!Guid.TryParseExact(actor,"D",out _)
            ||!Guid.TryParseExact(epoch,"D",out _)||sequence<=0)throw new ArgumentException("Invalid command identity.");
    }
    private static string Hash(string json){ValidateJson(json);return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));}
    private static void ValidateJson(string json)
    {
        if(Encoding.UTF8.GetByteCount(json)>TvAirReservationCommandContract.MaxJsonBytes)throw new InvalidDataException("Command JSON exceeds limit.");
        using var parsed=JsonDocument.Parse(json);
        if(parsed.RootElement.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("Command JSON must be an object.");
    }
}
