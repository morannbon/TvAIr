using TvAIrPlugin;

namespace TvAIr.Plugin;
internal sealed partial class PluginCapabilityContext
{
    private sealed partial class ExecutionAuthorityApi
    {
        public TvAirExecutionCancellationPlan InspectCancellation(TvAirExecutionStartPermit permit,int selectedReservationId)
        {
            permissions.Require(nameof(ExecutionAuthorityApi),PluginPermission.ReadReservations);
            permissions.Require(nameof(ExecutionAuthorityApi),PluginPermission.UseLocalNetwork);
            TvAirExecutionManifestContract.ValidatePermit(permit);
            if(selectedReservationId<=0)throw new ArgumentException("Invalid selected reservation.");
            bool single=(CancellationSingleMode??throw new InvalidOperationException("Cancellation policy is unavailable."))();
            return store.InspectExecutionCancellation(owner,permit,selectedReservationId,single);
        }
    }
}
