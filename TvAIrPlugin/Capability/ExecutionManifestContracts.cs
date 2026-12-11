using System.Security.Cryptography;
using System.Text.Json;

namespace TvAIrPlugin;

public enum TvAirExecutionProgramDisposition { Recorded=0,CancelledBeforeRecording=1,DisabledBeforeRecording=2 }
public sealed record TvAirExecutionProgramResult(int OriginReservationId,string? PrimaryFileId,TvAirRecordingResultDto? Result,
    TvAirExecutionProgramDisposition Disposition=TvAirExecutionProgramDisposition.Recorded);
public sealed record TvAirExecutionFileResult(string FileId,TvAirRecordingResultDto Result);
public sealed record TvAirExecutionManifest(TvAirExecutionStartPermit Permit,string DatabaseEpoch,string JournalId,string ManifestId,
    IReadOnlyList<TvAirExecutionFile> Files,IReadOnlyList<TvAirExecutionProgramResult> Programs)
{
    public IReadOnlyList<TvAirExecutionFileResult>? FileResults {get;init;}
}
public sealed record TvAirExecutionManifestState(bool Ready,string Reason,TvAirExecutionManifest? Manifest=null);

/// <summary>Host Contract 1.1.32. Completeness comes from the owning Host, never from an empty file page.</summary>
public static class TvAirExecutionManifestContract
{
    public static void ValidatePermit(TvAirExecutionStartPermit permit)
    {
        if(permit?.Unit is null||!ExecutionIdentityContract.ValidUnit(permit.Unit)||!ExecutionIdentityContract.ValidExecutor(permit.ExecutorId)
            ||permit.Generation<=0||!ExecutionIdentityContract.ValidGuid(permit.StartNonce))throw new InvalidDataException("Invalid execution start permit.");
    }
    public const int MaximumFiles=1000;
    public static bool IsPendingReason(string reason)=>reason is "results_pending" or "files_pending" or "file_results_pending" or "primary_file_pending" or "unrecorded_file_conflict" or "file_limit" or "missing_files" or "evidence_unavailable";
    public static TvAirExecutionManifest Create(TvAirExecutionStartPermit permit,string epoch,string journal,
        IReadOnlyList<TvAirExecutionFile> files,IReadOnlyList<TvAirExecutionProgramResult> programs)
        =>Create(permit,epoch,journal,files,programs,null);
    public static TvAirExecutionManifest Create(TvAirExecutionStartPermit permit,string epoch,string journal,
        IReadOnlyList<TvAirExecutionFile> files,IReadOnlyList<TvAirExecutionProgramResult> programs,IReadOnlyList<TvAirExecutionFileResult>? fileResults)
    {
        ValidatePermit(permit);
        if(!ExecutionIdentityContract.ValidGuid(epoch)
            ||string.IsNullOrWhiteSpace(journal)||journal.Length>128||files is null||files.Count>MaximumFiles
            ||programs is null||programs.Count is <1 or >1000||files.Any(f=>f is null)||programs.Any(p=>p is null))
            throw new InvalidDataException("Invalid execution manifest identity or size.");
        if(files.Select(f=>f.FileId).Distinct(StringComparer.Ordinal).Count()!=files.Count||files.Select(f=>f.Sequence).Distinct().Count()!=files.Count
            ||programs.Select(p=>p.OriginReservationId).Distinct().Count()!=programs.Count)throw new InvalidDataException("Duplicate execution manifest members.");
        if(!programs.Any(p=>p.OriginReservationId==permit.Unit.RootReservationId))throw new InvalidDataException("Execution manifest root is missing.");
        foreach(var f in files){
            if(f.Sequence<=0||string.IsNullOrWhiteSpace(f.FileId)||f.FileId.Length>128||f.OriginReservationId<=0||f.Length<0
                ||string.IsNullOrWhiteSpace(f.FileName)||f.FileName.Length>255||f.FileName.IndexOfAny(['/', '\\', ':'])>=0
                ||f.Version is null||f.Version.Length!=64||f.Version.Any(c=>!Uri.IsHexDigit(c))
                ||!programs.Any(p=>p.OriginReservationId==f.OriginReservationId))throw new InvalidDataException("Invalid execution manifest file.");
        }
        foreach(var p in programs){
            if(p.OriginReservationId<=0||!Enum.IsDefined(p.Disposition))throw new InvalidDataException("Invalid execution program disposition.");
            if(p.Disposition!=TvAirExecutionProgramDisposition.Recorded){
                if(p.Result is not null||p.PrimaryFileId is not null||files.Any(f=>f.OriginReservationId==p.OriginReservationId))
                    throw new InvalidDataException("An unrecorded program cannot carry files or fabricated recording results.");
                continue;
            }
            if(p.Result is null||p.Result.ReservationId!="R"+p.OriginReservationId||!p.Result.ResultFinalized||p.Result.FilePath is not null
                ||p.PrimaryFileId is not null&&!files.Any(f=>f.FileId==p.PrimaryFileId&&f.OriginReservationId==p.OriginReservationId)
                ||p.Result.FileCreated==true&&p.PrimaryFileId is null||p.Result.FileCreated!=true&&p.PrimaryFileId is not null)
                throw new InvalidDataException("Incomplete execution manifest program.");
        }
        var physical=fileResults??[];
        if(physical.Count!=files.Count||physical.Any(p=>p?.Result is null)
            ||physical.Select(p=>p.FileId).Distinct(StringComparer.Ordinal).Count()!=physical.Count)
            throw new InvalidDataException("Incomplete execution file results.");
        foreach(var p in physical){
            var file=files.SingleOrDefault(f=>f.FileId==p.FileId)??throw new InvalidDataException("Foreign execution file result.");
            var program=programs.Single(x=>x.OriginReservationId==file.OriginReservationId).Result!;var r=p.Result;
            if(!r.ResultFinalized||r.FilePath is not null||r.RecordingId!=file.FileId||r.ReservationId!="R"+file.OriginReservationId
                ||r.FileCreated!=(file.Length>0)||r.ScheduledStartTime!=program.ScheduledStartTime
                ||r.NetworkId!=program.NetworkId||r.TransportStreamId!=program.TransportStreamId||r.ServiceId!=program.ServiceId||r.EventId!=program.EventId)
                throw new InvalidDataException("Invalid execution file result identity.");
        }
        var orderedFiles=files.OrderBy(f=>f.Sequence).ToArray();var orderedPrograms=programs.OrderBy(p=>p.OriginReservationId).ToArray();
        var orderedResults=physical.OrderBy(p=>p.FileId,StringComparer.Ordinal).ToArray();
        string hash=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new{Permit=permit,DatabaseEpoch=epoch,JournalId=journal,Files=orderedFiles,Programs=orderedPrograms,FileResults=orderedResults})));
        return new(permit,epoch,journal,hash,orderedFiles,orderedPrograms){FileResults=orderedResults};
    }
    public static void Validate(TvAirExecutionManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var expected=Create(manifest.Permit,manifest.DatabaseEpoch,manifest.JournalId,manifest.Files,manifest.Programs,manifest.FileResults);
        if(expected.ManifestId!=manifest.ManifestId)throw new InvalidDataException("Execution manifest digest mismatch.");
    }
}
