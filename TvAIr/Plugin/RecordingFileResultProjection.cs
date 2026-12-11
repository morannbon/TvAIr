using System.Text.Json;
using TvAIr.Core;
using TvAIr.Schedule;
using TvAIrPlugin;
namespace TvAIr.Plugin;
internal static class RecordingFileResultProjection
{
    internal static TvAirEventDto BuildEvent(TvAirFinalizedRecordingFileDto file,RecordingFileManifest? manifest,
        Reservation? reservation,TvAirRecordingResultDto? finalizedForFile)
    {
        var result=manifest?.Import?.Result ?? finalizedForFile ?? new TvAirRecordingResultDto
        {
            ReservationId=file.ReservationId,RecordingId=file.RecordingFileId,
            ServiceName=file.ServiceName,EventTitle=file.ProgramTitle,
            NetworkId=reservation?.NetworkId??0,TransportStreamId=reservation?.TransportStreamId??0,
            ServiceId=reservation?.ServiceId??0,EventId=reservation?.EventId??0,
            ScheduledStartTime=(manifest?.ScheduledStartTime ?? reservation?.ScheduledStartTime ?? reservation?.StartTime) is DateTime scheduled?new DateTimeOffset(scheduled):default,
            ActualStartTime=reservation?.RecordingStartedAt is DateTime start?new DateTimeOffset(start):null,
            Result="Failed",EndReason=file.EndReason,FilePath=file.FilePath,FileCreated=true,
            ResourceReleaseState="catalog_file_release_verified",QualityCompleteness="unavailable",
            QualitySource="Unavailable",ResultFinalized=true,Succeeded=false
        };
        if(manifest?.PhysicalResultJson is string physicalJson)
        {
            var canonical=manifest.Import?.Result ?? finalizedForFile;
            using var proof=JsonDocument.Parse(physicalJson);var body=proof.RootElement;
            var success=body.GetProperty("success").GetBoolean();
            var manualStop=file.EndReason=="manual_stop";
            result=new TvAirRecordingResultDto
            {
                ReservationId=file.ReservationId,RecordingId=file.RecordingFileId,
                ServiceName=file.ServiceName,EventTitle=file.ProgramTitle,
                NetworkId=reservation?.NetworkId??0,TransportStreamId=reservation?.TransportStreamId??0,
                ServiceId=reservation?.ServiceId??0,EventId=reservation?.EventId??0,
                ScheduledStartTime=manifest.ScheduledStartTime is DateTime scheduledStart ? new DateTimeOffset(scheduledStart) : default,
                ActualStartTime=body.GetProperty("startedAt").GetDateTimeOffset(),
                ActualEndTime=body.GetProperty("endedAt").GetDateTimeOffset(),
                Result=manualStop?"Stopped":success?"Completed":"Failed",EndReason=file.EndReason,
                FilePath=file.FilePath,FileCreated=file.SizeBytes>0,
                Drop=body.GetProperty("outputContinuityDrops").GetInt64(),
                Error=body.GetProperty("outputContinuityErrors").GetInt64(),
                Scramble=body.GetProperty("outputScrambledPackets").GetInt64(),
                TargetServiceScramble=canonical?.ResultFinalized==true?canonical.TargetServiceScramble:
                    body.TryGetProperty("outputTargetMediaScrambledPackets",out var targetScramble)&&targetScramble.TryGetInt64(out var targetCount)&&targetCount>=0?targetCount:null,
                QualityDataAvailable=true,QualityCompleteness="complete",QualitySource="WorkerPhysicalFile",
                ResourceReleaseState="catalog_file_release_verified",ResultFinalized=true,Succeeded=success&&!manualStop
            };
        }
        return new TvAirEventDto
        {
            EventType=TvAirEventType.RecordingResultFinalized,
            EntityId="recording-file:"+file.RecordingFileId,ReservationId=file.ReservationId,
            EntityVersion=reservation?.DataVersion??0,DataRevision=reservation?.DataVersion??0,
            ServiceName=file.ServiceName,ProgramTitle=file.ProgramTitle,
            Reservation=reservation is null?null:PluginTypedEventHub.ToSnapshot(reservation),
            PluginBindings=file.PluginBindings,RecordingResult=result
        };
    }

}
