using System.Text;
using System.Text.Json;
using TvAIrPlugin;

namespace TvAIr.Plugin;
internal sealed partial class PluginCapabilityContext
{
    private sealed partial class ExecutionAuthorityApi
    {
        private static object CancellationBody(TvAirReservationCommandRequestDto request)
        {
            if(request is null||request.CommandJson is null||Encoding.UTF8.GetByteCount(request.CommandJson)>TvAirReservationCommandContract.MaxJsonBytes)
                throw new ArgumentException("Invalid cancellation envelope.");
            using var parsed=JsonDocument.Parse(request.CommandJson);
            if(parsed.RootElement.TryGetProperty("Control",out var control)&&control.GetString()==TvAirSourceSuccessorCancellationContract.Operation){
                var successor=JsonSerializer.Deserialize<TvAirSourceSuccessorCancellationCommand>(request.CommandJson)!;
                TvAirSourceSuccessorCancellationContract.Validate(successor);
                var permit=successor.Plan.Snapshot.Permit;
                if(request.Actor!=permit.Unit.AuthorityId||request.DatabaseEpoch!=permit.Unit.DatabaseEpoch)throw new ArgumentException("Source cancellation actor or epoch mismatch.");
                return successor;
            }
            var body=JsonSerializer.Deserialize<TvAirSourceCancellationCommand>(request.CommandJson);
            TvAirSourceCancellationContract.Validate(body!);
            if(request.Actor!=body!.Plan.Permit.Unit.AuthorityId||request.DatabaseEpoch!=body.Plan.Permit.Unit.DatabaseEpoch)
                throw new ArgumentException("Cancellation actor or epoch mismatch.");
            return body;
        }
        public TvAirReservationCommandReceiptDto LookupCancellationCommand(TvAirReservationCommandRequestDto request)
        {
            permissions.Require(nameof(ExecutionAuthorityApi),PluginPermission.ReadReservations);permissions.Require(nameof(ExecutionAuthorityApi),PluginPermission.UseLocalNetwork);
            CancellationBody(request);
            return store.LookupReservationCommand(owner,request.Actor,request.Sequence,request.DatabaseEpoch,request.CommandJson);
        }
        public TvAirReservationCommandReceiptDto ExecuteCancellationCommand(TvAirReservationCommandRequestDto request)
        {
            RequireMutation();var body=CancellationBody(request);
            var route=CancellationRoute??throw new InvalidOperationException("Cancellation route unavailable.");
            return body is TvAirSourceSuccessorCancellationCommand successor?route.ConfirmSourceSuccessorCancellation(owner,successor,request)
                :route.FinalizeSourceCancellation(owner,(TvAirSourceCancellationCommand)body,request);
        }
        public TvAirReservationCommandReceiptDto RejectChangedCancellationCommand(TvAirReservationCommandRequestDto request)
        {
            RequireMutation();var body=CancellationBody(request) as TvAirSourceCancellationCommand
                ??throw new ArgumentException("Committed successor cancellation cannot be rejected as a no-start cancellation.");
            return (CancellationRoute??throw new InvalidOperationException("Cancellation route unavailable.")).RejectChangedSourceCancellation(owner,body,request);
        }
        public TvAirReservationCommandReceiptDto AcknowledgeCancellationCommand(TvAirReservationCommandRequestDto request)
        {
            RequireMutation();CancellationBody(request);
            return store.AcknowledgeReservationCommand(owner,request.Actor,request.Sequence,request.DatabaseEpoch,request.CommandJson);
        }
    }
}
