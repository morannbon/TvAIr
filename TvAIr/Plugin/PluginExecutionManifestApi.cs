using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TvAIrPlugin;
using TvAIr.Schedule;
using TvAIr.Core;

namespace TvAIr.Plugin;

internal sealed partial class PluginCapabilityContext
{
    private sealed partial class IncomingExecutionApi
    {
        public TvAirExecutionManifestState ReadManifest(TvAirExecutionStartPermit permit,string destinationDatabaseEpoch)
        {
            var scope=FileScope(permit,destinationDatabaseEpoch);
            if(scope.ManifestEvidenceVersion!=ExecutionFileScope.CurrentEvidenceVersion)return new(false,"evidence_unavailable");
            var members=scope.Members;
            var finalized=new Dictionary<int,TvAirRecordingResultDto>();
            var unrecorded=new Dictionary<int,TvAirExecutionProgramDisposition>();
            foreach(int id in members.Keys){
                var result=results.Get("R"+id.ToString(CultureInfo.InvariantCulture));
                var reservation=store.GetById(id);
                if(result?.ResultFinalized!=true){
                    if(result is null&&reservation is not null&&reservation.RecordingStartedAt is null){
                        if(reservation.Status==ReservationStatus.Cancelled){unrecorded.Add(id,TvAirExecutionProgramDisposition.CancelledBeforeRecording);continue;}
                        if(!reservation.IsEnabled&&reservation.Status==ReservationStatus.Scheduled){unrecorded.Add(id,TvAirExecutionProgramDisposition.DisabledBeforeRecording);continue;}
                    }
                    return new(false,"results_pending");
                }
                if(reservation is not null&&!RecordingResultStore.IsSameRecordingOccurrence(result,new(){ReservationId="R"+id.ToString(CultureInfo.InvariantCulture),
                    ScheduledStartTime=new DateTimeOffset(reservation.ScheduledStartTime??reservation.StartTime),NetworkId=reservation.NetworkId,
                    TransportStreamId=reservation.TransportStreamId,ServiceId=reservation.ServiceId,EventId=reservation.EventId,EventTitle=reservation.Title??""}))
                    return new(false,"results_pending");
                finalized.Add(id,result);
            }
            var requiredFiles=finalized.Where(x=>x.Value.FileCreated==true).Select(x=>x.Key).ToArray();
            if(files.ExecutionFilesPending(members.Keys.ToArray(),requiredFiles) is {} pending)return new(false,pending);
            var exported=new List<TvAirFinalizedRecordingFileDto>();var query=new TvAirFinalizedRecordingFileQueryDto{Limit=500};string journal;
            while(true){
                var page=files.FindReleased(members.Keys.Select(x=>"R"+x.ToString(CultureInfo.InvariantCulture)).ToArray(),query);journal=page.JournalId;
                exported.AddRange(page.Items);
                if(exported.Count>TvAirExecutionManifestContract.MaximumFiles)return new(false,"file_limit");
                if(!page.HasMore)break;
                query=new(){Limit=500,AfterSequence=page.NextSequence,AfterRecordingFileId=page.NextRecordingFileId,JournalId=journal};
            }
            var descriptors=exported.Select(x=>Describe(x,permit,members)).ToArray();
            var programs=new List<TvAirExecutionProgramResult>();
            foreach(var pair in members){
                if(unrecorded.TryGetValue(pair.Key,out var disposition)){
                    if(descriptors.Any(f=>f.OriginReservationId==pair.Value))return new(false,"unrecorded_file_conflict");
                    programs.Add(new(pair.Value,null,null,disposition));continue;
                }
                var result=finalized[pair.Key];string? primary=null;
                if(result.FileCreated==true){
                    var file=exported.SingleOrDefault(x=>x.ReservationId==result.ReservationId&&string.Equals(x.FilePath,result.FilePath,StringComparison.OrdinalIgnoreCase));
                    if(file is null)return new(false,"primary_file_pending");primary=file.RecordingFileId;
                }
                var copy=JsonSerializer.SerializeToNode(result)!.AsObject();
                copy[nameof(TvAirRecordingResultDto.ReservationId)]="R"+pair.Value.ToString(CultureInfo.InvariantCulture);
                copy[nameof(TvAirRecordingResultDto.RecordingId)]="R"+pair.Value.ToString(CultureInfo.InvariantCulture);
                copy[nameof(TvAirRecordingResultDto.FilePath)]=null;
                programs.Add(new(pair.Value,primary,copy.Deserialize<TvAirRecordingResultDto>()!));
            }
            var physical=new List<TvAirExecutionFileResult>();
            foreach(var file in exported){
                int local=int.Parse(file.ReservationId.AsSpan(1),CultureInfo.InvariantCulture);
                var declaration=files.ReleasedManifest(file.RecordingFileId);
                var singleFile=exported.Count(x=>x.ReservationId==file.ReservationId)==1;
                var finalizedForFile=singleFile?results.GetFinalizedForFile(file.ReservationId,file.FilePath):null;
                if(declaration?.PhysicalResultJson is null&&finalizedForFile is null)return new(false,"file_results_pending");
                TvAirRecordingResultDto result;
                try{result=RecordingFileResultProjection.BuildEvent(file,declaration,store.GetById(local),finalizedForFile).RecordingResult!;}
                catch(Exception ex)when(ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or OverflowException)
                {return new(false,"file_results_pending");}
                var copy=JsonSerializer.SerializeToNode(result)!.AsObject();
                copy[nameof(TvAirRecordingResultDto.ReservationId)]="R"+members[local].ToString(CultureInfo.InvariantCulture);
                copy[nameof(TvAirRecordingResultDto.RecordingId)]=file.RecordingFileId;
                copy[nameof(TvAirRecordingResultDto.FilePath)]=null;
                physical.Add(new(file.RecordingFileId,copy.Deserialize<TvAirRecordingResultDto>()!));
            }
            if(files.ExecutionFilesPending(members.Keys.ToArray(),requiredFiles) is {} remaining)return new(false,remaining);
            return new(true,"ready",TvAirExecutionManifestContract.Create(permit,destinationDatabaseEpoch,journal,descriptors,programs,physical));
        }
    }
}
