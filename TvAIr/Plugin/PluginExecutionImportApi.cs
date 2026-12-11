using System.Text.Json;
using TvAIr.Schedule;
using TvAIrPlugin;

namespace TvAIr.Plugin;

internal sealed partial class PluginCapabilityContext
{
    private sealed partial class ExecutionAuthorityApi
    {
        public TvAirExecutionImportState? ReadImport(TvAirExecutionStartPermit permit)
            =>ImportStorage(()=>ReadImportCore(permit));
        private static T ImportStorage<T>(Func<T> action)
        {
            try{return action();}catch(Microsoft.Data.Sqlite.SqliteException ex){throw new IOException("execution_import_storage_unavailable",ex);}
        }
        private TvAirExecutionImportState? ReadImportCore(TvAirExecutionStartPermit permit)
        {
            permissions.Require(nameof(ExecutionAuthorityApi),PluginPermission.ReadReservations);permissions.Require(nameof(ExecutionAuthorityApi),PluginPermission.UseLocalNetwork);
            TvAirExecutionManifestContract.ValidatePermit(permit);
            return store.ReadExecutionImport(owner,permit)?.State;
        }
        public TvAirExecutionImportState PrepareImport(TvAirExecutionManifest manifest,string stagingDirectory)
            =>ImportStorage(()=>PrepareImportCore(manifest,stagingDirectory));
        private TvAirExecutionImportState PrepareImportCore(TvAirExecutionManifest manifest,string stagingDirectory)
        {
            RequireMutation();permissions.Require(nameof(ExecutionAuthorityApi),PluginPermission.ReadRecordingHistory);permissions.Require(nameof(ExecutionAuthorityApi),PluginPermission.ReadSafePaths);
            byte[] json=JsonSerializer.SerializeToUtf8Bytes(manifest);
            if(json.Length>8*1024*1024)throw new ArgumentException("Execution import manifest exceeds limit.");
            var copy=JsonSerializer.Deserialize<TvAirExecutionManifest>(json)??throw new ArgumentException("Missing execution manifest.");
            TvAirExecutionManifestContract.Validate(copy);
            if(string.IsNullOrWhiteSpace(stagingDirectory)||!Path.IsPathFullyQualified(stagingDirectory))throw new ArgumentException("Explicit staging directory required.");
            string directory=Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingDirectory));
            var existing=store.ReadExecutionImport(owner,copy.Permit);
            if(existing is not null){
                if(existing.Manifest.ManifestId!=copy.ManifestId||!string.Equals(existing.StagingDirectory,directory,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("execution_import_plan_already_owned");
                return existing.State;
            }
            var members=new List<TvAirExecutionMember>();
            foreach(var p in copy.Programs){
                var r=store.GetById(p.OriginReservationId)??throw new InvalidOperationException("execution_import_reservation_missing");
                if(r.RecordingStartedAt is not null)throw new InvalidOperationException("execution_import_local_recording_exists");
                if(p.Result is {} result&&!RecordingResultStore.IsSameRecordingOccurrence(result,new(){ReservationId="R"+r.Id,
                    ScheduledStartTime=new DateTimeOffset(r.ScheduledStartTime??r.StartTime),NetworkId=r.NetworkId,TransportStreamId=r.TransportStreamId,
                    ServiceId=r.ServiceId,EventId=r.EventId,EventTitle=r.Title??""}))throw new InvalidOperationException("execution_import_occurrence_changed");
                members.Add(new(r.Id,r.DataVersion));
            }
            store.ValidateExecutionImportMembers(owner,copy.Permit,members);
            foreach(var file in copy.Files){
                string path=Path.Combine(directory,TvAirExecutionTransferPaths.StagedFileName(copy.Permit,copy.DatabaseEpoch,file));
                if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new IOException("Execution staging file is a reparse point.");
                using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                if(stream.Length!=file.Length)throw new IOException("Execution staging file length changed.");
            }
            return store.PrepareExecutionImport(owner,new(copy,directory,members)).State;
        }
    }
}
