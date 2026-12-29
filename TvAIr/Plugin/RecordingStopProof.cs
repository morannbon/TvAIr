using System.Text.Json;
using TvAIr.Schedule;
using TvAIr.Core;
using TvAIrPlugin;

namespace TvAIr.Plugin;

public sealed partial class RecordingFileCatalog
{
    internal TvAirRecordingResultDto? ReadSingleStopProof(Reservation r)
    {
        var id = $"R{r.Id}";
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = """
            SELECT f.payload,d.declaration FROM released_files f
            JOIN released_declarations d ON d.file_id=f.file_id
            WHERE json_extract(d.declaration,'$.ReservationId')=$id LIMIT 2
            """;
        cmd.Parameters.AddWithValue("$id",id);
        using var rows = cmd.ExecuteReader();
        if (!rows.Read()) return null;
        var file = JsonSerializer.Deserialize<TvAirFinalizedRecordingFileDto>(rows.GetString(0),Json)!;
        var m = JsonSerializer.Deserialize<RecordingFileManifest>(rows.GetString(1),Json)!;
        if (rows.Read() || !file.FileReleased || file.Result!="Released" || file.EndReason!="recording_sink_disposed"
            || file.ReservationId!=id || m.FileId!=file.RecordingFileId || m.Import!=null || m.DiskRelayPart
            || m.MissingOutput || m.PhysicalResultJson is null || m.ScheduledStartTime!=(r.ScheduledStartTime??r.StartTime)
            || m.ScheduledEndTime!=r.EndTime || m.ServiceName!=r.ServiceName || m.Title!=r.Title
            || !string.Equals(m.OutputPath,file.FilePath,StringComparison.OrdinalIgnoreCase)
            || r.RecordingStartedAt is not DateTime started || r.RecordingFinishedAt.HasValue) return null;
        using var proof = JsonDocument.Parse(m.PhysicalResultJson);
        var body = proof.RootElement;
        if (!body.GetProperty("success").GetBoolean() || file.SizeBytes is not > 0
            || body.GetProperty("bytesWritten").GetInt64()!=file.SizeBytes
            || !string.Equals(body.GetProperty("outputPath").GetString(),file.FilePath,StringComparison.OrdinalIgnoreCase)
            || (body.GetProperty("startedAt").GetDateTimeOffset().LocalDateTime-started).Duration()>TimeSpan.FromSeconds(5)
            || body.GetProperty("endedAt").GetDateTimeOffset().LocalDateTime<r.EndTime
            || WorkerAlive(m.JobPath)!=false) return null;
        var dto = RecordingFileResultProjection.BuildEvent(file,m,r,null).RecordingResult!;
        return new TvAirRecordingResultDto
        {
            RecordingId=id, ReservationId=id, EventTitle=r.Title, ServiceName=r.ServiceName,
            NetworkId=r.NetworkId,TransportStreamId=r.TransportStreamId,ServiceId=r.ServiceId,EventId=r.EventId,
            ScheduledStartTime=dto.ScheduledStartTime, ActualStartTime=new DateTimeOffset(started), ActualEndTime=dto.ActualEndTime,
            Result="Completed", EndReason="Completed", FilePath=file.FilePath, FileCreated=true,
            Drop=dto.Drop, Error=dto.Error, Scramble=dto.Scramble, TargetServiceScramble=dto.TargetServiceScramble,
            QualityDataAvailable=dto.QualityDataAvailable, QualityCompleteness=dto.QualityCompleteness,
            QualitySource=dto.QualitySource, ResourceReleaseState=dto.ResourceReleaseState,
            ResultFinalized=true, Succeeded=true
        };
    }
}
