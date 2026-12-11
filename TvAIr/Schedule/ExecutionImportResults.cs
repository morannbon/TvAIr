using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TvAIr.Plugin;
using TvAIrPlugin;

namespace TvAIr.Schedule;

// Uses the normal result ledger. Reservation termination and publication are later stages.
internal sealed class ExecutionImportResults(ReservationStore store,RecordingResultStore results)
{
    internal static string LocalFileId(ExecutionImportPlan plan,string fileId)
        =>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plan.Manifest.ManifestId+"\n"+fileId)));

    internal static TvAirRecordingResultDto Project(ExecutionImportPlan plan,TvAirExecutionProgramResult program)
    {
        var source=program.Result??throw new InvalidDataException("Missing recorded program result.");
        var primary=program.PrimaryFileId is null?null:plan.Manifest.Files.Single(f=>f.FileId==program.PrimaryFileId);
        return ProjectResult(plan,source,primary,"program:"+program.OriginReservationId);
    }
    internal static TvAirRecordingResultDto ProjectFile(ExecutionImportPlan plan,TvAirExecutionFile file)
        =>ProjectResult(plan,plan.Manifest.FileResults!.Single(r=>r.FileId==file.FileId).Result,file,"");
    private static TvAirRecordingResultDto ProjectResult(ExecutionImportPlan plan,TvAirRecordingResultDto source,TvAirExecutionFile? primary,string noFileId)
    {
        // Preserve every result/quality field; only Host-local file identity and path change.
        var node=JsonSerializer.SerializeToNode(source)!.AsObject();
        node[nameof(source.RecordingId)]=LocalFileId(plan,primary?.FileId??noFileId);
        node[nameof(source.FilePath)]=primary is null?null:ExecutionImportFiles.Destination(plan,primary);
        return node.Deserialize<TvAirRecordingResultDto>()!;
    }

    private static bool Same(TvAirRecordingResultDto a,TvAirRecordingResultDto b)
        =>JsonSerializer.Serialize(a)==JsonSerializer.Serialize(b);

    internal async Task ProcessAsync(string owner,TvAirExecutionStartPermit permit,CancellationToken token)
    {
        var plan=store.ReadExecutionImport(owner,permit)??throw new InvalidDataException("Missing execution import.");
        if(plan.ResultsStored)return;
        store.ValidateExecutionImportMembers(owner,permit,plan.ParentMembers);
        await ExecutionImportFiles.VerifyStoredAsync(plan,token).ConfigureAwait(false);
        var projected=plan.Manifest.Programs.Where(p=>p.Disposition==TvAirExecutionProgramDisposition.Recorded)
            .Select(p=>Project(plan,p)).ToArray();
        foreach(var result in projected){
            var existing=results.Get(result.ReservationId);
            if(existing?.ResultFinalized==true&&RecordingResultStore.IsSameRecordingOccurrence(existing,result)&&!Same(existing,result))
                throw new InvalidOperationException("execution_import_finalized_result_conflict");
        }
        foreach(var result in projected){
            token.ThrowIfCancellationRequested();
            store.ValidateExecutionImportMembers(owner,permit,plan.ParentMembers);
            results.Upsert(result);
            if(results.Get(result.ReservationId) is not {} saved||!Same(saved,result))
                throw new InvalidOperationException("execution_import_result_not_stored");
        }
        token.ThrowIfCancellationRequested();
        store.AdvanceExecutionImport(owner,plan,plan with{ResultsStored=true});
    }
}
