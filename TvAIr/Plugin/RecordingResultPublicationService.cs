using TvAIr.Core;
using TvAIr.Schedule;
using TvAIrPlugin;

namespace TvAIr.Plugin;

// Callers establish the physical file-close boundary before publishing a final result.
public sealed class RecordingResultPublicationService(
    RecordingResultStore recordingResults, ReservationStore store)
{
    internal IReadOnlyList<(string Key,string Path,TvAirEventDto Event)> TakeLocalPublications()
    {
        var pending=recordingResults.Files.PendingPublications();
        var local=new List<(string,string,TvAirEventDto)>();
        foreach(var item in pending){
            var id=item.Event.RecordingResult?.ReservationId;
            if(id is not null&&id.StartsWith("R",StringComparison.Ordinal)&&int.TryParse(id.AsSpan(1),out int number)
                &&store.IsIncomingExecutionReservation(number)){
                // Keep the result and TS catalog for export; this Host does not own post-recording delivery.
                recordingResults.Files.CompletePublication(item.Key);
            }else local.Add(item);
        }
        return local;
    }
    public RecordingResultUpsertOutcome StageAndStore(Reservation reservation,
        TvAirRecordingResultDto result,RecordingTerminationEvidence evidence,
        TvAIr.Epg.Projection.ProjectedProgramEvent? program = null)
    {
        // Commit termination evidence before the background publisher can observe this result.
        // A failed save still stages delivery; a crash between save and staging is recovered
        // from the file catalog and the persisted recording result.
        try { return recordingResults.Upsert(result,evidence,RecordedProgramText.Capture(reservation,result,program)); }
        finally
        {
        recordingResults.Files.StageFinalizedEvent(CreateEvent(reservation,result,store.GetReservationPluginBindings(reservation.Id)));
        }
    }
    internal static TvAirEventDto CreateEvent(Reservation reservation,TvAirRecordingResultDto result,IReadOnlyList<TvAirPluginSelectionBindingDto> bindings)
        =>new TvAirEventDto
        {
            EventType=TvAirEventType.RecordingResultFinalized,
            EntityId="recording:"+result.ReservationId,
            EntityVersion=reservation.DataVersion,DataRevision=reservation.DataVersion,
            ReservationId=result.ReservationId,ServiceName=reservation.ServiceName,
            ProgramTitle=reservation.Title,Reservation=PluginTypedEventHub.ToSnapshot(reservation),
            PluginBindings=bindings,RecordingResult=result
        };

}
