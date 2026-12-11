using System.Text.Json;
using TvAIr.Schedule;
using TvAIrPlugin;

namespace TvAIr.Plugin;

public sealed partial class RecordingFileCatalog
{
    internal void VerifyImport(ExecutionImportPlan plan)
    {
        foreach(var descriptor in plan.Manifest.Files){
            var expected=ExecutionImportResults.ProjectFile(plan,descriptor);
            var saved=FindReleasedById(expected.RecordingId);var proof=ReleasedManifest(expected.RecordingId)?.Import;
            if(saved is null||!saved.FileReleased||saved.SizeBytes!=descriptor.Length||saved.FilePath!=expected.FilePath
                ||proof?.ManifestId!=plan.Manifest.ManifestId||JsonSerializer.Serialize(proof.Result)!=JsonSerializer.Serialize(expected))
                throw new InvalidDataException("Execution import catalog evidence changed.");
        }
    }
    internal void RegisterImport(string owner,ExecutionImportPlan plan,ReservationStore store,CancellationToken token)
    {
        if(!plan.ResultsStored)throw new InvalidDataException("Import results are not stored.");
        using var c=Open();using var t=c.BeginTransaction();
        foreach(var descriptor in plan.Manifest.Files){
            token.ThrowIfCancellationRequested();
            var reservation=store.GetById(descriptor.OriginReservationId)??throw new InvalidDataException("Missing import reservation.");
            var result=ExecutionImportResults.ProjectFile(plan,descriptor);
            var bindings=store.GetReservationPluginBindings(reservation.Id);
            string job=Path.Combine(plan.StagingDirectory,"recordings",plan.Manifest.ManifestId);
            var declaration=new RecordingFileManifest(result.RecordingId,result.ReservationId,
                reservation.RecoveryParentReservationId is int parent?"R"+parent:null,reservation.RecordingRecoveryChainId??"",
                reservation.Source.ToString(),reservation.Title??"",reservation.ServiceName??"",result.FilePath!,"","",job,0,0,bindings,
                reservation.ScheduledStartTime??reservation.StartTime,reservation.EndTime,
                Import:new(plan.Manifest.ManifestId,result));
            var file=new TvAirFinalizedRecordingFileDto{
                RecordingFileId=result.RecordingId,ReservationId=result.ReservationId,
                RecoveryParentReservationId=declaration.RecoveryParentReservationId,RecoveryChainId=declaration.RecoveryChainId,
                ReservationSource=declaration.Source,ProgramTitle=declaration.Title,ServiceName=declaration.ServiceName,
                FilePath=result.FilePath!,SizeBytes=descriptor.Length,FileReleased=true,Result="Released",EndReason=result.EndReason,
                ReleasedAt=DateTimeOffset.UtcNow,PluginBindings=bindings};
            using(var read=c.CreateCommand()){
                read.Transaction=t;read.CommandText="SELECT r.job_path,r.payload,d.declaration FROM released_files r LEFT JOIN released_declarations d ON d.file_id=r.file_id WHERE r.file_id=$id";
                read.Parameters.AddWithValue("$id",file.RecordingFileId);using var row=read.ExecuteReader();
                if(row.Read()){
                    var saved=JsonSerializer.Deserialize<TvAirFinalizedRecordingFileDto>(row.GetString(1),Json)!;
                    if(row.GetString(0)!=job||row.IsDBNull(2)||row.GetString(2)!=JsonSerializer.Serialize(declaration,Json)
                        ||JsonSerializer.Serialize(saved with{Sequence=0,ReleasedAt=default},Json)!=JsonSerializer.Serialize(file with{Sequence=0,ReleasedAt=default},Json))
                        throw new InvalidOperationException("execution_import_catalog_conflict");
                    continue;
                }
            }
            using var save=c.CreateCommand();save.Transaction=t;
            save.CommandText="INSERT INTO released_files(file_id,job_path,payload) VALUES($id,$job,$payload); INSERT INTO released_declarations(file_id,declaration) VALUES($id,$declaration);";
            save.Parameters.AddWithValue("$id",file.RecordingFileId);save.Parameters.AddWithValue("$job",job);
            save.Parameters.AddWithValue("$payload",JsonSerializer.Serialize(file,Json));save.Parameters.AddWithValue("$declaration",JsonSerializer.Serialize(declaration,Json));save.ExecuteNonQuery();
        }
        token.ThrowIfCancellationRequested();store.ValidateExecutionImportMembers(owner,plan.Manifest.Permit,plan.ParentMembers);
        t.Commit();
    }
}
