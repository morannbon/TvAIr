using Microsoft.Data.Sqlite;
using TvAIrPlugin;

namespace TvAIr.Schedule;

public sealed partial class ReservationStore
{
    internal void ValidateIncomingCommand(string owner,TvAirReservationCommandRequestDto request)
        =>commandJournal.ValidateNext(owner,request.Actor,request.Sequence,request.DatabaseEpoch,request.CommandJson);
    // Only Host command handlers receive the transaction callback. Plugins never
    // receive a database connection or execute their own SQL through this entry.
    internal TvAirReservationCommandReceiptDto ExecuteReservationCommand(string owner,string actor,long sequence,
        string databaseEpoch,string body,Func<SqliteConnection,SqliteTransaction,string> apply)
        =>commandJournal.Execute(owner,actor,sequence,databaseEpoch,body,apply);

    internal TvAirReservationCommandReceiptDto LookupReservationCommand(string owner,string actor,long sequence,
        string databaseEpoch,string body)
        =>commandJournal.Lookup(owner,actor,sequence,databaseEpoch,body);

    internal TvAirReservationCommandReceiptDto AcknowledgeReservationCommand(string owner,string actor,long sequence,
        string databaseEpoch,string body)
        =>commandJournal.Acknowledge(owner,actor,sequence,databaseEpoch,body);
}
