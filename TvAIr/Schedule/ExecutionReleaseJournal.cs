using System.Text.Json;
using TvAIrPlugin;

namespace TvAIr.Schedule;

internal sealed record ExecutionReleaseFile(TvAirExecutionFile File,string Path,string Identity,bool Deleted=false);
internal sealed record ExecutionReleasePlan(TvAirExecutionManifest Manifest,IReadOnlyList<ExecutionReleaseFile> Files)
{
    internal const string JsonPath="$.host_release";
    internal bool Completed=>Files.All(f=>f.Deleted);
}
internal sealed partial class ReservationExecutionJournal
{
    private readonly object releaseGate=new();
    internal T WithReleaseLock<T>(Func<T> work){lock(releaseGate)return work();}
    private static void CheckReleaseOwner(Microsoft.Data.Sqlite.SqliteConnection c,Microsoft.Data.Sqlite.SqliteTransaction t,string owner,TvAirExecutionManifest manifest)
    {
        var p=manifest.Permit;CheckScope(c,t,"receiver",owner,manifest.DatabaseEpoch,p.Unit);
        var s=Read<TvAirExecutionReceiverState>(c,t,"receiver",owner,p.Unit);
        if(s.Phase!=TvAirExecutionReceiverPhase.CaptureFinished||s.ExecutorId!=p.ExecutorId||s.Generation!=p.Generation||s.StartNonce!=p.StartNonce)
            throw new InvalidOperationException("execution_release_not_owned_or_capture_open");
    }
    internal ExecutionReleasePlan? ReadRelease(string owner,TvAirExecutionManifest manifest)=>Transaction((c,t)=>{
        CheckReleaseOwner(c,t,owner,manifest);
        using var q=UnitCommand(c,t,"SELECT json_extract(state_json,$path) FROM reservation_execution_units WHERE role=$role AND owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root;","receiver",owner,manifest.Permit.Unit);
        q.Parameters.AddWithValue("$path",ExecutionReleasePlan.JsonPath);
        var json=q.ExecuteScalar() as string;if(json is null)return null;
        var plan=JsonSerializer.Deserialize<ExecutionReleasePlan>(json)??throw new InvalidDataException("Missing release plan.");
        if(plan.Manifest.ManifestId!=manifest.ManifestId||plan.Manifest.Permit!=manifest.Permit||plan.Manifest.DatabaseEpoch!=manifest.DatabaseEpoch)
            throw new InvalidOperationException("execution_release_manifest_changed");
        TvAirExecutionManifestContract.Validate(plan.Manifest);
        if(plan.Files.Count!=manifest.Files.Count||plan.Files.Select(f=>f.File.FileId).Distinct().Count()!=plan.Files.Count
            ||plan.Files.Any(f=>!manifest.Files.Contains(f.File)||!Path.IsPathFullyQualified(f.Path)||f.Identity.Length!=48||f.Identity.Any(c=>!Uri.IsHexDigit(c))))throw new InvalidDataException("Invalid release files.");
        return plan;
    });
    internal void SaveRelease(string owner,ExecutionReleasePlan plan,ExecutionReleasePlan? expected)=>Transaction((c,t)=>{
        CheckReleaseOwner(c,t,owner,plan.Manifest);
        using var q=UnitCommand(c,t,"UPDATE reservation_execution_units SET state_json=json_set(state_json,$path,json($plan)) WHERE role=$role AND owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root AND json_extract(state_json,$path) IS $expected;","receiver",owner,plan.Manifest.Permit.Unit);
        q.Parameters.AddWithValue("$expected",expected is null?DBNull.Value:JsonSerializer.Serialize(expected));
        q.Parameters.AddWithValue("$path",ExecutionReleasePlan.JsonPath);q.Parameters.AddWithValue("$plan",JsonSerializer.Serialize(plan));
        if(q.ExecuteNonQuery()!=1)throw new InvalidDataException("Release owner disappeared.");return true;
    });
}
public sealed partial class ReservationStore
{
    internal T WithExecutionReleaseLock<T>(Func<T> work)=>executionJournal.WithReleaseLock(work);
    internal ExecutionReleasePlan? ReadExecutionRelease(string owner,TvAirExecutionManifest manifest)=>executionJournal.ReadRelease(owner,manifest);
    internal void SaveExecutionRelease(string owner,ExecutionReleasePlan plan,ExecutionReleasePlan? expected)=>executionJournal.SaveRelease(owner,plan,expected);
}
