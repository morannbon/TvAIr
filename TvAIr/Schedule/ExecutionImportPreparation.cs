using System.Text.Json;
using TvAIrPlugin;

namespace TvAIr.Schedule;

internal sealed record ExecutionImportFile(string FileId,string DestinationPath,string Sha256,bool Moved=false);
internal sealed record ExecutionImportPlan(TvAirExecutionManifest Manifest,string StagingDirectory,IReadOnlyList<TvAirExecutionMember> ParentMembers,
    IReadOnlyList<ExecutionImportFile>? Files=null,TvAirExecutionImportPhase Phase=TvAirExecutionImportPhase.Prepared,bool ResultsStored=false,bool CatalogStored=false,bool NotificationsStaged=false)
{
    internal const string Field="host_import";
    internal const string JsonPath="$."+Field;
    internal TvAirExecutionImportState State=>new(Manifest.ManifestId,Phase);
}

internal sealed partial class ReservationExecutionJournal
{
    private readonly SemaphoreSlim importWork=new(0,1);
    internal void SignalImport(){try{importWork.Release();}catch(SemaphoreFullException){}}
    internal Task WaitForImport(CancellationToken token)=>importWork.WaitAsync(token);
    private static void ValidateImportFiles(ExecutionImportPlan plan)
    {
        if(!Enum.IsDefined(plan.Phase))
            throw new InvalidDataException("Unsupported execution import phase.");
        var files=plan.Files??[];
        if(files.Count>plan.Manifest.Files.Count||files.Select(f=>f.FileId).Distinct(StringComparer.Ordinal).Count()!=files.Count)
            throw new InvalidDataException("Invalid import file checkpoints.");
        foreach(var file in files){
            var descriptor=plan.Manifest.Files.SingleOrDefault(f=>f.FileId==file.FileId);
            if(descriptor is null||file.DestinationPath!=ExecutionImportFiles.Destination(plan,descriptor)
                ||file.Sha256.Length!=64||file.Sha256.Any(c=>!Uri.IsHexDigit(c)))
                throw new InvalidDataException("Invalid import file checkpoint.");
        }
        if(plan.Phase!=TvAirExecutionImportPhase.Prepared&&(files.Count!=plan.Manifest.Files.Count||files.Any(f=>!f.Moved)))
            throw new InvalidDataException("Incomplete stored files.");
        if(plan.ResultsStored&&plan.Phase==TvAirExecutionImportPhase.Prepared)
            throw new InvalidDataException("Results require stored files.");
        if(plan.CatalogStored&&!plan.ResultsStored)throw new InvalidDataException("Catalog requires stored results.");
        if(plan.Phase==TvAirExecutionImportPhase.Imported&&!plan.CatalogStored)throw new InvalidDataException("Import completion requires catalog registration.");
        if(plan.NotificationsStaged&&plan.Phase!=TvAirExecutionImportPhase.Imported)throw new InvalidDataException("Notifications require completed import.");
    }
    internal IReadOnlyList<(long Cursor,string Owner,TvAirExecutionStartPermit Permit)> PendingImports(long after)=>Transaction((c,t)=>{
        using var q=Command(c,t,"SELECT rowid,owner,json_extract(state_json,'$.host_import.Manifest.Permit') FROM reservation_execution_units WHERE role='source' AND json_type(state_json,'$.host_import')='object' AND coalesce(json_extract(state_json,'$.host_import.NotificationsStaged'),0)=0 AND rowid>$after ORDER BY rowid LIMIT 16;");
        q.Parameters.AddWithValue("$after",after);using var r=q.ExecuteReader();var items=new List<(long,string,TvAirExecutionStartPermit)>();
        while(r.Read())items.Add((r.GetInt64(0),r.GetString(1),JsonSerializer.Deserialize<TvAirExecutionStartPermit>(r.GetString(2))!));return (IReadOnlyList<(long,string,TvAirExecutionStartPermit)>)items;
    });
    internal ExecutionImportPlan AdvanceImport(string owner,ExecutionImportPlan expected,ExecutionImportPlan next)=>Transaction((c,t)=>{
        var current=ReadImportPlan(c,t,owner,expected.Manifest.Permit)??throw new InvalidDataException("Missing import plan.");
        if(JsonSerializer.Serialize(current)!=JsonSerializer.Serialize(expected))throw new InvalidOperationException("execution_import_changed");
        if(expected.Phase==TvAirExecutionImportPhase.Imported)throw new InvalidOperationException("execution_import_already_complete");
        if(next.Manifest!=expected.Manifest||next.StagingDirectory!=expected.StagingDirectory||next.ParentMembers!=expected.ParentMembers)
            throw new InvalidDataException("Import identity changed.");
        if(expected.ResultsStored&&!next.ResultsStored)throw new InvalidDataException("Import result checkpoint cannot regress.");
        if(expected.CatalogStored&&!next.CatalogStored)throw new InvalidDataException("Import catalog checkpoint cannot regress.");
        CheckImportMembers(c,t,owner,expected.Manifest.Permit,expected.ParentMembers);
        SaveImportPlan(c,t,owner,next);return next;
    });
    private static void CheckImportOwner(Microsoft.Data.Sqlite.SqliteConnection c,Microsoft.Data.Sqlite.SqliteTransaction t,string owner,TvAirExecutionStartPermit permit)
    {
        CheckScope(c,t,"source",owner,permit.Unit.DatabaseEpoch,permit.Unit);
        var current=Read<TvAirExecutionOwnership>(c,t,"source",owner,permit.Unit);
        if(current.Phase!=TvAirExecutionOwnershipPhase.CaptureFinished||current.ExecutorId!=permit.ExecutorId||current.Generation!=permit.Generation||current.StartNonce!=permit.StartNonce)
            throw new InvalidOperationException("execution_import_not_owned_or_capture_open");
    }
    internal static ExecutionImportPlan? ReadImportPlan(Microsoft.Data.Sqlite.SqliteConnection c,Microsoft.Data.Sqlite.SqliteTransaction t,string owner,TvAirExecutionStartPermit permit)
    {
        CheckImportOwner(c,t,owner,permit);
        using var q=UnitCommand(c,t,"SELECT state_json FROM reservation_execution_units WHERE role=$role AND owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root;","source",owner,permit.Unit);
        using var json=JsonDocument.Parse((string)q.ExecuteScalar()!);
        if(!json.RootElement.TryGetProperty(ExecutionImportPlan.Field,out var plan))return null;
        var parsed=plan.Deserialize<ExecutionImportPlan>()??throw new InvalidDataException("Missing execution import plan.");
        TvAirExecutionManifestContract.Validate(parsed.Manifest);
        if(parsed.Manifest.Permit!=permit||!Path.IsPathFullyQualified(parsed.StagingDirectory))throw new InvalidDataException("Execution import plan identity changed.");
        ValidateImportFiles(parsed);
        return parsed;
    }
    internal ExecutionImportPlan? ReadImport(string owner,TvAirExecutionStartPermit permit)=>Transaction((c,t)=>ReadImportPlan(c,t,owner,permit));
    internal bool IsImportComplete(string manifestId)=>Transaction((c,t)=>{
        using var q=Command(c,t,"SELECT EXISTS(SELECT 1 FROM reservation_execution_units WHERE role='source' AND json_extract(state_json,'$.host_import.Manifest.ManifestId')=$id AND json_extract(state_json,'$.host_import.Phase')=$phase);");
        q.Parameters.AddWithValue("$id",manifestId);q.Parameters.AddWithValue("$phase",(int)TvAirExecutionImportPhase.Imported);
        return Convert.ToInt64(q.ExecuteScalar())!=0;
    });
    internal static void SaveImportPlan(Microsoft.Data.Sqlite.SqliteConnection c,Microsoft.Data.Sqlite.SqliteTransaction t,string owner,ExecutionImportPlan plan)
    {
        ValidateImportFiles(plan);
        using var q=UnitCommand(c,t,"UPDATE reservation_execution_units SET state_json=json_set(state_json,$path,json($plan)) WHERE role=$role AND owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root;","source",owner,plan.Manifest.Permit.Unit);
        q.Parameters.AddWithValue("$path",ExecutionImportPlan.JsonPath);q.Parameters.AddWithValue("$plan",JsonSerializer.Serialize(plan));
        if(q.ExecuteNonQuery()!=1)throw new InvalidDataException("Missing import owner.");
    }
    internal void MarkImportNotifications(string owner,TvAirExecutionStartPermit permit)=>Transaction((c,t)=>{
        var plan=ReadImportPlan(c,t,owner,permit)??throw new InvalidDataException("Missing execution import.");
        if(plan.Phase!=TvAirExecutionImportPhase.Imported)throw new InvalidOperationException("execution_import_not_complete");
        SaveImportPlan(c,t,owner,plan with{NotificationsStaged=true});return true;
    });
    internal static void CheckImportMembers(Microsoft.Data.Sqlite.SqliteConnection c,Microsoft.Data.Sqlite.SqliteTransaction t,string owner,TvAirExecutionStartPermit permit,IReadOnlyList<TvAirExecutionMember> members)
    {
        CheckImportOwner(c,t,owner,permit);
        CheckMembers(c,t,"source",owner,permit.Unit,members.ToDictionary(m=>m.ReservationId,m=>m.Version),false);
    }
    internal void ValidateImportMembers(string owner,TvAirExecutionStartPermit permit,IReadOnlyList<TvAirExecutionMember> members)
        =>Transaction((c,t)=>{CheckImportMembers(c,t,owner,permit,members);return true;});
    internal ExecutionImportPlan PrepareImport(string owner,ExecutionImportPlan plan)=>Transaction((c,t)=>{
        var permit=plan.Manifest.Permit;var existing=ReadImportPlan(c,t,owner,permit);
        if(existing is not null){
            if(existing.Manifest.ManifestId!=plan.Manifest.ManifestId||!string.Equals(existing.StagingDirectory,plan.StagingDirectory,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("execution_import_plan_already_owned");
            return existing;
        }
        using(var q=UnitCommand(c,t,"SELECT reservation_id FROM reservation_execution_bindings WHERE role=$role AND owner=$owner AND authority=$authority AND epoch=$epoch AND root=$root;","source",owner,permit.Unit)){
            using var r=q.ExecuteReader();var ids=new HashSet<int>();while(r.Read())ids.Add(r.GetInt32(0));
            if(!ids.SetEquals(plan.Manifest.Programs.Select(p=>p.OriginReservationId))||!ids.SetEquals(plan.ParentMembers.Select(p=>p.ReservationId)))
                throw new InvalidOperationException("execution_import_members_changed");
        }
        CheckImportMembers(c,t,owner,permit,plan.ParentMembers);
        SaveImportPlan(c,t,owner,plan);return plan;
    });
}
public sealed partial class ReservationStore
{
    internal bool IsExecutionImportComplete(string manifestId)=>executionJournal.IsImportComplete(manifestId);
    internal void MarkExecutionImportNotifications(string owner,TvAirExecutionStartPermit permit)=>executionJournal.MarkImportNotifications(owner,permit);
    internal ExecutionImportPlan? ReadExecutionImport(string owner,TvAirExecutionStartPermit permit)=>executionJournal.ReadImport(owner,permit);
    internal ExecutionImportPlan PrepareExecutionImport(string owner,ExecutionImportPlan plan){var result=executionJournal.PrepareImport(owner,plan);executionJournal.SignalImport();return result;}
    internal ExecutionImportPlan AdvanceExecutionImport(string owner,ExecutionImportPlan expected,ExecutionImportPlan next)=>executionJournal.AdvanceImport(owner,expected,next);
    internal IReadOnlyList<(long Cursor,string Owner,TvAirExecutionStartPermit Permit)> PendingExecutionImports(long after)=>executionJournal.PendingImports(after);
    internal Task WaitForExecutionImport(CancellationToken token)=>executionJournal.WaitForImport(token);
    internal void ValidateExecutionImportMembers(string owner,TvAirExecutionStartPermit permit,IReadOnlyList<TvAirExecutionMember> members)=>executionJournal.ValidateImportMembers(owner,permit,members);
}
