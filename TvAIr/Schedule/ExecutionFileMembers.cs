using System.Text.Json;
using TvAIrPlugin;

namespace TvAIr.Schedule;
internal sealed record ExecutionFileScope(IReadOnlyDictionary<int,int> Members,int ManifestEvidenceVersion)
{
    internal const string EvidenceKey="ManifestEvidenceVersion";
    internal const int CurrentEvidenceVersion=1;
}

internal sealed partial class ReservationExecutionJournal
{
    internal ExecutionFileScope ExecutionFileMembers(string owner,string epoch,TvAirExecutionStartPermit permit)
        =>Transaction((c,t)=>{
            var scope=ReadIncomingReceiverScope(c,t,owner,epoch,permit,true);
            var receipt=scope.Receipt;
            using var payload=JsonDocument.Parse(scope.Json);
            int version=payload.RootElement.TryGetProperty(ExecutionFileScope.EvidenceKey,out var v)&&v.TryGetInt32(out int n)?n:0;
            return new ExecutionFileScope(receipt.Reservations.ToDictionary(x=>x.LocalId,x=>x.OriginId),version);
        });
}
public sealed partial class ReservationStore
{
    internal ExecutionFileScope ExecutionFileMembers(string owner,string epoch,TvAirExecutionStartPermit permit)
        =>executionJournal.ExecutionFileMembers(owner,epoch,permit);
}
