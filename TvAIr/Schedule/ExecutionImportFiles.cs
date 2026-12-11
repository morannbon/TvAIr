using System.Globalization;
using System.Security.Cryptography;
using TvAIr.Core;
using TvAIr.Plugin;
using TvAIrPlugin;

namespace TvAIr.Schedule;

// File placement is a durable stage, not reservation/result completion.
internal sealed class ExecutionImportFiles(ReservationStore store)
{
    internal static string Destination(ExecutionImportPlan plan,TvAirExecutionFile file)
    {
        if(file.FileName.IndexOfAny(Path.GetInvalidFileNameChars())>=0||file.FileName.EndsWith('.')||file.FileName.EndsWith(' '))
            throw new InvalidDataException("Invalid recording filename.");
        string prefix=file.Sequence.ToString("D4",CultureInfo.InvariantCulture)+"_";
        string name=file.FileName;
        if(prefix.Length+name.Length>255){
            name=Path.GetFileNameWithoutExtension(name);int length=Math.Min(name.Length,Math.Min(240,252-prefix.Length));
            if(length>0&&char.IsHighSurrogate(name[length-1]))length--;
            name=name[..length]+".ts";
        }
        return Path.Combine(plan.StagingDirectory,"recordings",plan.Manifest.ManifestId,prefix+name);
    }
    private static void CheckPath(string path)
    {
        for(string? current=Path.GetFullPath(path);current is not null;current=Path.GetDirectoryName(current))
            if((File.Exists(current)||Directory.Exists(current))&&(File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0)
                throw new IOException("Import path contains a reparse point.");
    }
    private static async Task<string> Hash(string path,long length,CancellationToken token)
    {
        CheckPath(path);
        await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,128*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
        if(stream.Length!=length)throw new IOException("Import file length changed.");
        return Convert.ToHexString(await SHA256.HashDataAsync(stream,token).ConfigureAwait(false));
    }
    internal static async Task VerifyStoredAsync(ExecutionImportPlan plan,CancellationToken token)
    {
        if(plan.Phase!=TvAirExecutionImportPhase.FilesStored)throw new InvalidDataException("Execution files are not stored.");
        foreach(var file in plan.Manifest.Files){
            var saved=plan.Files?.SingleOrDefault(f=>f.FileId==file.FileId);
            if(saved is null||!saved.Moved||saved.DestinationPath!=Destination(plan,file)
                ||await Hash(saved.DestinationPath,file.Length,token).ConfigureAwait(false)!=saved.Sha256)
                throw new IOException("Stored recording content changed.");
        }
    }
    internal async Task ProcessAsync(string owner,TvAirExecutionStartPermit permit,CancellationToken token)
    {
        var plan=store.ReadExecutionImport(owner,permit)??throw new InvalidDataException("Missing execution import.");
        if(plan.Phase!=TvAirExecutionImportPhase.Prepared)return;
        foreach(var descriptor in plan.Manifest.Files){
            token.ThrowIfCancellationRequested();
            store.ValidateExecutionImportMembers(owner,permit,plan.ParentMembers);
            string source=Path.Combine(plan.StagingDirectory,TvAirExecutionTransferPaths.StagedFileName(permit,plan.Manifest.DatabaseEpoch,descriptor));
            string destination=Destination(plan,descriptor);CheckPath(source);CheckPath(destination);
            var checkpoint=plan.Files?.SingleOrDefault(f=>f.FileId==descriptor.FileId);
            if(checkpoint is null){
                if(File.Exists(destination))throw new IOException("Import destination already exists.");
                checkpoint=new(descriptor.FileId,destination,await Hash(source,descriptor.Length,token).ConfigureAwait(false));
                plan=store.AdvanceExecutionImport(owner,plan,plan with{Files=[..plan.Files??[],checkpoint]});
            }
            if(File.Exists(source)){
                if(checkpoint.Moved||File.Exists(destination))throw new IOException("Conflicting import files.");
                if(await Hash(source,descriptor.Length,token).ConfigureAwait(false)!=checkpoint.Sha256)throw new IOException("Staged recording content changed.");
                token.ThrowIfCancellationRequested();store.ValidateExecutionImportMembers(owner,permit,plan.ParentMembers);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);CheckPath(destination);
                File.Move(source,destination,false);
            }
            if(await Hash(destination,descriptor.Length,token).ConfigureAwait(false)!=checkpoint.Sha256)
                throw new IOException("Stored recording content changed.");
            if(!checkpoint.Moved)
                plan=store.AdvanceExecutionImport(owner,plan,plan with{Files=plan.Files!.Select(f=>f.FileId==checkpoint.FileId?f with{Moved=true}:f).ToArray()});
        }
        token.ThrowIfCancellationRequested();
        store.AdvanceExecutionImport(owner,plan,plan with{Phase=TvAirExecutionImportPhase.FilesStored});
    }
}

internal sealed class ExecutionImportService(ReservationStore store,RecordingResultStore recordingResults,SystemSleepInhibitionService power,
    IHostApplicationLifetime lifetime,LogRepository log):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration=lifetime.ApplicationStarted.Register(()=>started.TrySetResult());
        var failures=new Dictionary<string,string>();
        try{
            await started.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
            var processor=new ExecutionImportFiles(store);var results=new ExecutionImportResults(store,recordingResults);var catalog=new ExecutionImportCatalog(store,recordingResults.Files);var completion=new ExecutionImportCompletion(store,recordingResults);long cursor=0;bool sweepFailed=false;
            while(!stoppingToken.IsCancellationRequested){
                bool retry=false;
                try{
                    var pending=store.PendingExecutionImports(cursor);
                    foreach(var item in pending){
                        string key=item.Owner+"/"+item.Permit.Unit.RootReservationId;
                        try{
                            if(!power.TryAcquire("ExecutionImport",key,0,out var lease,out var error))throw new IOException(error);
                            using(lease){
                                await processor.ProcessAsync(item.Owner,item.Permit,stoppingToken).ConfigureAwait(false);
                                await results.ProcessAsync(item.Owner,item.Permit,stoppingToken).ConfigureAwait(false);
                                await catalog.ProcessAsync(item.Owner,item.Permit,stoppingToken).ConfigureAwait(false);
                                await completion.ProcessAsync(item.Owner,item.Permit,stoppingToken).ConfigureAwait(false);
                            }
                            failures.Remove(key);
                        }catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){throw;}
                        catch(Exception ex){
                            retry=true;string type=ex.GetType().Name;
                            if(!failures.TryGetValue(key,out var previous)||previous!=type){
                                if(failures.Count>=128)failures.Remove(failures.Keys.First());
                                failures[key]=type;log.Add("EXECUTION_IMPORT","Retry",$"result=PENDING errorType={type}");
                            }
                        }
                    }
                    sweepFailed|=retry; if(pending.Count>0){cursor=pending[^1].Cursor;continue;} cursor=0;retry=sweepFailed;sweepFailed=false;
                }catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){throw;}
                catch(Exception ex){retry=true;if(!failures.ContainsKey("journal")){failures["journal"]=ex.GetType().Name;log.Add("EXECUTION_IMPORT","Retry",$"result=PENDING errorType={ex.GetType().Name}");}}
                if(retry)await Task.Delay(TimeSpan.FromSeconds(5),stoppingToken).ConfigureAwait(false);
                else await store.WaitForExecutionImport(stoppingToken).ConfigureAwait(false);
            }
        }catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){}
    }
}
