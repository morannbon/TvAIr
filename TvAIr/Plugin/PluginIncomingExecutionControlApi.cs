using TvAIrPlugin;
namespace TvAIr.Plugin;
internal sealed partial class PluginCapabilityContext
{
    private sealed partial class IncomingExecutionApi
    {
        public TvAirIncomingCancellationPlan InspectCancellation(TvAirExecutionStartPermit permit,string destinationDatabaseEpoch,int selectedOriginReservationId,bool cancelSingle)
        {
            Require(PluginPermission.ReadReservations);
            TvAirIncomingExecutionTargetContract.Validate(new(permit,destinationDatabaseEpoch,selectedOriginReservationId));
            return store.InspectIncomingCancellation(owner,permit,destinationDatabaseEpoch,selectedOriginReservationId,cancelSingle);
        }
        public TvAirIncomingExecutionUnitSnapshot InspectControlUnit(TvAirExecutionStartPermit permit,string destinationDatabaseEpoch)
        {
            Require(PluginPermission.ReadReservations);
            TvAirIncomingExecutionTargetContract.Validate(new(permit,destinationDatabaseEpoch,permit?.Unit?.RootReservationId??0));
            return store.InspectIncomingExecutionUnit(owner,permit!,destinationDatabaseEpoch);
        }
        public TvAirIncomingExecutionReceipt WithdrawBeforeLaunch(TvAirExecutionStartPermit permit,string destinationDatabaseEpoch)
        {
            Require(PluginPermission.ManageReservations);
            TvAirIncomingExecutionWithdrawalContract.Validate(new(TvAirIncomingExecutionWithdrawalContract.Operation,permit,destinationDatabaseEpoch));
            return route.WithdrawIncomingBeforeLaunch(owner,permit,destinationDatabaseEpoch);
        }
        public TvAirIncomingExecutionTargetSnapshot InspectControlTarget(TvAirIncomingExecutionTargetQuery query)
        {
            Require(PluginPermission.ReadReservations);TvAirIncomingExecutionTargetContract.Validate(query);
            return store.InspectIncomingExecutionTarget(owner,query);
        }
    }
}
