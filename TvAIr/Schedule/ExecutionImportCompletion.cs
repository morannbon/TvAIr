using System.Text.Json;
using TvAIr.Core;
using TvAIr.Plugin;
using TvAIrPlugin;

namespace TvAIr.Schedule;

public sealed partial class ReservationStore
{
    internal ExecutionImportPlan CompleteExecutionImport(string owner,ExecutionImportPlan expected)
    {
        var changes=new List<(Reservation Before,Reservation After)>();ExecutionImportPlan completed;
        using(var c=db.Open())using(var t=c.BeginTransaction(deferred:false)){
            var plan=ReservationExecutionJournal.ReadImportPlan(c,t,owner,expected.Manifest.Permit)??throw new InvalidDataException("Missing execution import.");
            if(plan.Phase==TvAirExecutionImportPhase.Imported)return plan;
            if(JsonSerializer.Serialize(plan)!=JsonSerializer.Serialize(expected)||!plan.CatalogStored)
                throw new InvalidOperationException("execution_import_not_ready_or_changed");
            ReservationExecutionJournal.CheckImportMembers(c,t,owner,plan.Manifest.Permit,plan.ParentMembers);
            var members=new List<TvAirExecutionMember>();
            foreach(var program in plan.Manifest.Programs){
                var before=GetByIdPersisted(program.OriginReservationId,c,t)??throw new InvalidOperationException("execution_import_reservation_missing");
                var target=program.Disposition!=TvAirExecutionProgramDisposition.Recorded?ReservationStatus.Cancelled:program.Result!.Result.ToLowerInvariant() switch{
                    "completed"=>ReservationStatus.Completed,"failed"=>ReservationStatus.Failed,"stopped" or "cancelled"=>ReservationStatus.Cancelled,
                    _=>throw new InvalidDataException("Unsupported recording terminal result.")};
                if(before.Status==ReservationStatus.Cancelled&&program.Disposition!=TvAirExecutionProgramDisposition.Recorded){members.Add(new(before.Id,before.DataVersion));continue;}
                if(before.Status!=ReservationStatus.Scheduled||before.RecordingStartedAt is not null)
                    throw new InvalidOperationException("execution_import_local_lifecycle_exists");
                if(!TryWriteLifecycleStatusCas(c,t,before.Id,before.DataVersion,ReservationStatus.Scheduled,target,false,null,DateTime.Now))
                    throw new InvalidOperationException("execution_import_terminal_cas_failed");
                if(program.Result is {} result){
                    using var timing=c.CreateCommand();timing.Transaction=t;
                    timing.CommandText="UPDATE reservations SET recording_started_at=$start,recording_finished_at=$end WHERE id=$id AND data_version=$version";
                    timing.Parameters.AddWithValue("$start",result.ActualStartTime?.LocalDateTime.ToString("O")??"");
                    timing.Parameters.AddWithValue("$end",result.ActualEndTime?.LocalDateTime.ToString("O")??"");
                    timing.Parameters.AddWithValue("$id",before.Id);timing.Parameters.AddWithValue("$version",before.DataVersion+1);
                    if(timing.ExecuteNonQuery()!=1)throw new InvalidOperationException("execution_import_timing_changed");
                }
                var after=GetByIdPersisted(before.Id,c,t)!;members.Add(new(after.Id,after.DataVersion));changes.Add((before,after));
            }
            completed=plan with{ParentMembers=members,Phase=TvAirExecutionImportPhase.Imported};
            ReservationExecutionJournal.SaveImportPlan(c,t,owner,completed);t.Commit();
        }
        using var batch=mutationJournal.BeginWakeRefreshBatch("execution_import","finalize");
        foreach(var (before,after) in changes)
            mutationJournal.Record(after.Status==ReservationStatus.Completed?ReservationMutationKind.RecordingCompleted:after.Status==ReservationStatus.Failed?ReservationMutationKind.RecordingFailed:ReservationMutationKind.Updated,
                before,after,new Dictionary<string,string?>{["source"]="execution_import",["terminalCas"]="true",
                    ["reason"]=completed.Manifest.Programs.Single(p=>p.OriginReservationId==after.Id).Result?.EndReason},nameof(Reservation.Status),nameof(Reservation.DataVersion));
        return completed;
    }
}

internal sealed class ExecutionImportCompletion(ReservationStore store,RecordingResultStore results)
{
    internal async Task ProcessAsync(string owner,TvAirExecutionStartPermit permit,CancellationToken token)
    {
        var plan=store.ReadExecutionImport(owner,permit)??throw new InvalidDataException("Missing execution import.");
        if(plan.NotificationsStaged)return;
        if(plan.Phase!=TvAirExecutionImportPhase.Imported){
            if(!plan.CatalogStored)throw new InvalidOperationException("execution_import_not_ready");
            await ExecutionImportFiles.VerifyStoredAsync(plan,token).ConfigureAwait(false);
            foreach(var program in plan.Manifest.Programs.Where(p=>p.Disposition==TvAirExecutionProgramDisposition.Recorded))
                if(JsonSerializer.Serialize(results.Get("R"+program.OriginReservationId))!=JsonSerializer.Serialize(ExecutionImportResults.Project(plan,program)))
                    throw new InvalidDataException("Execution import recording result changed.");
            results.Files.VerifyImport(plan);
            token.ThrowIfCancellationRequested();plan=store.CompleteExecutionImport(owner,plan);
        }
        foreach(var descriptor in plan.Manifest.Files){
            token.ThrowIfCancellationRequested();
            var id=ExecutionImportResults.LocalFileId(plan,descriptor.FileId);
            var file=results.Files.FindReleasedById(id)??throw new InvalidDataException("Missing imported catalog file.");
            var manifest=results.Files.ReleasedManifest(id)??throw new InvalidDataException("Missing imported file evidence.");
            var reservation=store.GetById(descriptor.OriginReservationId)??throw new InvalidOperationException("execution_import_reservation_missing");
            results.Files.StageFinalizedEvent(RecordingFileResultProjection.BuildEvent(file,manifest,reservation,null));
        }
        foreach(var p in plan.Manifest.Programs.Where(p=>p.Disposition==TvAirExecutionProgramDisposition.Recorded&&p.PrimaryFileId is null)){
            token.ThrowIfCancellationRequested();
            var reservation=store.GetById(p.OriginReservationId)??throw new InvalidOperationException("execution_import_reservation_missing");
            var result=results.Get("R"+p.OriginReservationId)??throw new InvalidDataException("Missing imported recording result.");
            results.Files.StageFinalizedEvent(RecordingResultPublicationService.CreateEvent(reservation,result,store.GetReservationPluginBindings(reservation.Id)));
        }
        token.ThrowIfCancellationRequested();store.MarkExecutionImportNotifications(owner,permit);
    }
}
