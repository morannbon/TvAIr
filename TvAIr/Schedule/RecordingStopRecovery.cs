using System.Text.Json;
using TvAIr.Core;
using TvAIr.Plugin;
using TvAIrPlugin;

namespace TvAIr.Schedule;

public sealed partial class ReservationStore
{
    internal Reservation? ReadStopLifecycle(int id) => GetByIdPersisted(id);

    // Recovery is restricted to single local recordings. A chain boundary owns its own receipts.
    internal bool RecoverReleasedStops(RecordingResultPublicationService publisher,
        Action<TvAirRecordingResultDto, RecordingTerminationEvidence> enrich, Func<int,bool> busy)
    {
        var retry = false;
        var ids = new List<int>();
        using (var con = db.Open())
        using (var read = con.CreateCommand())
        {
            read.CommandText = """
                SELECT id FROM reservations WHERE status='stopping' AND recording_finished_at=''
                AND is_user_chain=0 AND user_chain_previous_id IS NULL AND user_chain_root_id IS NULL
                AND chain_stop_receipt='' AND chain_finalization_receipt=''
                """;
            using var rows = read.ExecuteReader();
            while (rows.Read()) ids.Add(rows.GetInt32(0));
        }
        foreach (var id in ids)
        {
            try
            {
                var r = ReadStopLifecycle(id);
                if (r is null || r.Status != ReservationStatus.Stopping || r.Source == ReservationSource.Epg
                    || busy(id) || IsIncomingExecutionReservation(id) || recordingResults.Get($"R{id}")?.ResultFinalized == true) continue;
                var result = recordingResults.Files.ReadSingleStopProof(r);
                if (result is null) { retry = true; continue; }
                var commit = TryCompleteRecordingStopCore(id, r.DataVersion, ReservationStatus.Completed,
                    null, null, null, RecordingFailureCause.Unspecified, result);
                if (!commit.Applied) retry = true;
                log.Add("REC_STOP_RECOVERY", $"R{id}", $"applied={commit.Applied} reason={commit.Reason} source=closed_worker_file");
            }
            catch (Exception ex)
            {
                retry = true;
                log.Add("REC_STOP_RECOVERY", $"R{id}", $"result=PENDING error={ex.GetType().Name}");
            }
        }

        // The CAS and replay payload commit together. A second interruption cannot lose the archive.
        using var connection = db.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='recording_stop_projection'";
        if (cmd.ExecuteScalar() is null) return retry;
        cmd.CommandText = "SELECT reservation_id,version,payload FROM recording_stop_projection";
        var pending = new List<(int Id,long Version,string Payload)>();
        using (var rows = cmd.ExecuteReader())
            while (rows.Read()) pending.Add((rows.GetInt32(0),rows.GetInt64(1),rows.GetString(2)));
        foreach (var item in pending)
        {
            var r = ReadStopLifecycle(item.Id);
            if (r?.Status != ReservationStatus.Completed || r.DataVersion != item.Version) continue;
            var result = JsonSerializer.Deserialize<TvAirRecordingResultDto>(item.Payload)!;
            var evidence = new RecordingTerminationEvidence { TerminationReason="completed",
                ResultFileState="present_success", LeaseReleaseResult=result.ResourceReleaseState,
                WorkerIdentityResult="released_catalog_exact_job_exited" };
            publisher.StageAndStore(r,result,evidence);
            if (recordingResults.GetFinalizedForFile(result.ReservationId,result.FilePath!) is null) { retry=true; continue; }
            enrich(result,evidence);
            cmd.CommandText = "DELETE FROM recording_stop_projection WHERE reservation_id=$id AND version=$v";
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("$id",item.Id);
            cmd.Parameters.AddWithValue("$v",item.Version);
            cmd.ExecuteNonQuery();
        }
        return retry;
    }
}
