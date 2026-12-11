using TvAIr.Plugin;
using TvAIrPlugin;

namespace TvAIr.Schedule;

internal sealed class ExecutionImportCatalog(ReservationStore store,RecordingFileCatalog catalog)
{
    internal async Task ProcessAsync(string owner,TvAirExecutionStartPermit permit,CancellationToken token)
    {
        var plan=store.ReadExecutionImport(owner,permit)??throw new InvalidDataException("Missing execution import.");
        if(plan.CatalogStored)return;
        if(!plan.ResultsStored)throw new InvalidDataException("Import results are not stored.");
        store.ValidateExecutionImportMembers(owner,permit,plan.ParentMembers);
        await ExecutionImportFiles.VerifyStoredAsync(plan,token).ConfigureAwait(false);
        catalog.RegisterImport(owner,plan,store,token);
        token.ThrowIfCancellationRequested();
        store.AdvanceExecutionImport(owner,plan,plan with{CatalogStored=true});
    }
}
