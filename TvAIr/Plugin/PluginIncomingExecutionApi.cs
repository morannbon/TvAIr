using System.Security.Cryptography;
using System.Text.Json;
using TvAIr.Channel;
using TvAIr.Core;
using TvAIr.Schedule;
using TvAIrPlugin;

namespace TvAIr.Plugin;

internal sealed partial class PluginCapabilityContext
{
    private sealed partial class IncomingExecutionApi : ITvAirIncomingExecutionApi
    {
        private readonly ReservationStore store;
        private readonly ReservationAllocationRouteService route;
        private readonly ChannelServiceAccessPolicy serviceAccess;
        private readonly RecordingFileCatalog files;
        private readonly RecordingResultStore results;
        private readonly string owner;
        private readonly CapabilityPermissionGate permissions;
        public IncomingExecutionApi(ReservationStore store,ReservationAllocationRouteService route,ChannelServiceAccessPolicy serviceAccess,
            RecordingResultStore results,string owner,CapabilityPermissionGate permissions)
        {this.store=store;this.route=route;this.serviceAccess=serviceAccess;this.results=results;this.files=results.Files;this.owner=owner;this.permissions=permissions;}
        private void Require(PluginPermission permission){permissions.Require(nameof(IncomingExecutionApi),permission);permissions.Require(nameof(IncomingExecutionApi),PluginPermission.UseLocalNetwork);}
        public TvAirIncomingExecutionPreview Preview(TvAirIncomingExecutionOffer offer){
            Require(PluginPermission.PreviewAllocation);var prepared=Detach(offer);
            return route.PreviewIncomingExecution(owner,prepared.Offer,prepared.Rows,prepared.Hash,serviceAccess);
        }
        public TvAirIncomingExecutionReceipt Accept(TvAirIncomingExecutionOffer offer){
            Require(PluginPermission.ManageReservations);var prepared=Detach(offer);
            return route.ChangeIncomingExecution(owner,prepared.Offer,prepared.Rows,prepared.Hash,serviceAccess,false);
        }
        public TvAirIncomingExecutionReceipt? Read(TvAirIncomingExecutionOffer offer){
            Require(PluginPermission.ReadReservations);var prepared=Detach(offer);
            return store.ReadIncomingExecution(owner,prepared.Offer.DestinationDatabaseEpoch,prepared.Offer.Unit,prepared.Offer.Generation,prepared.Hash);
        }
        public TvAirIncomingExecutionReceipt Withdraw(TvAirIncomingExecutionOffer offer){
            Require(PluginPermission.ManageReservations);var prepared=Detach(offer);
            return route.ChangeIncomingExecution(owner,prepared.Offer,prepared.Rows,prepared.Hash,serviceAccess,true);
        }
        public TvAirIncomingExecutionReceipt Authorize(TvAirIncomingExecutionOffer offer,TvAirExecutionStartPermit permit){
            Require(PluginPermission.ManageReservations);var prepared=Detach(offer);ValidatePermit(prepared.Offer,permit);
            return route.ChangeIncomingExecution(owner,prepared.Offer,prepared.Rows,prepared.Hash,serviceAccess,false,permit);
        }
        private static void ValidatePermit(TvAirIncomingExecutionOffer offer,TvAirExecutionStartPermit permit){
            if(permit is null||permit.Unit!=offer.Unit||permit.ExecutorId!=offer.ExecutorId||permit.Generation!=offer.Generation
                ||!Guid.TryParseExact(permit.StartNonce,"D",out var nonce)||nonce==Guid.Empty)
                throw new ArgumentException("Incoming start permit identity mismatch.");
        }
        public TvAirExecutionReceiverState ReadState(TvAirExecutionStartPermit permit,string destinationDatabaseEpoch){
            Require(PluginPermission.ReadReservations);ArgumentNullException.ThrowIfNull(permit);
            if(!Guid.TryParseExact(destinationDatabaseEpoch,"D",out _)||permit.Unit is null
                ||!Guid.TryParseExact(permit.StartNonce,"D",out var nonce)||nonce==Guid.Empty)
                throw new ArgumentException("Invalid incoming state query.");
            var state=store.ReadExecutionReceiver(owner,destinationDatabaseEpoch,permit.Unit);
            if(state.Unit!=permit.Unit||state.ExecutorId!=permit.ExecutorId||state.Generation!=permit.Generation
                ||state.Phase!=TvAirExecutionReceiverPhase.Prepared&&state.StartNonce!=permit.StartNonce)
                throw new InvalidOperationException("incoming_execution_identity_changed");
            return state;
        }
        public TvAirReservationCommandReceiptDto LookupCommand(TvAirReservationCommandRequestDto request)
            =>Command(request,"Lookup",PluginPermission.ReadReservations);
        public TvAirReservationCommandReceiptDto ExecuteCommand(TvAirReservationCommandRequestDto request)
            =>Command(request,"Execute",PluginPermission.ManageReservations);
        public TvAirReservationCommandReceiptDto AcknowledgeCommand(TvAirReservationCommandRequestDto request)
            =>Command(request,"Acknowledge",PluginPermission.ManageReservations);
        private TvAirReservationCommandReceiptDto Command(TvAirReservationCommandRequestDto request,string kind,PluginPermission permission)
        {
            Require(permission);ArgumentNullException.ThrowIfNull(request);
            if(!Guid.TryParseExact(request.Actor,"D",out _)||request.Sequence<=0||request.CommandJson is null
                ||global::System.Text.Encoding.UTF8.GetByteCount(request.CommandJson)>TvAirReservationCommandContract.MaxJsonBytes)
                throw new ArgumentException("Invalid incoming command envelope.");
            using(var json=JsonDocument.Parse(request.CommandJson)){
                if(json.RootElement.TryGetProperty("Control",out var operation)&&operation.GetString()==TvAirIncomingCancellationCommandContract.Operation){
                    if(json.RootElement.TryGetProperty("Offer",out _)||json.RootElement.TryGetProperty("Operation",out _)||json.RootElement.TryGetProperty("StartPermit",out _))
                        throw new ArgumentException("Ambiguous incoming cancellation command.");
                    var cancellation=JsonSerializer.Deserialize<TvAirIncomingCancellationCommand>(request.CommandJson)
                        ??throw new ArgumentException("Missing incoming cancellation command.");
                    TvAirIncomingCancellationCommandContract.Validate(cancellation);
                    if(request.Actor!=cancellation.Plan.Snapshot.Permit.Unit.AuthorityId||request.DatabaseEpoch!=cancellation.Plan.Snapshot.DestinationDatabaseEpoch)
                        throw new ArgumentException("Incoming cancellation actor or epoch mismatch.");
                    return route.CommandIncomingCancellation(owner,cancellation,request,kind);
                }
                if(json.RootElement.TryGetProperty("Control",out _)){
                    var control=JsonSerializer.Deserialize<TvAirIncomingExecutionWithdrawalCommand>(request.CommandJson)
                        ??throw new ArgumentException("Missing incoming withdrawal command.");
                    TvAirIncomingExecutionWithdrawalContract.Validate(control);
                    if(request.Actor!=control.Permit.Unit.AuthorityId||request.DatabaseEpoch!=control.DestinationDatabaseEpoch)
                        throw new ArgumentException("Incoming withdrawal actor or epoch mismatch.");
                    return route.CommandIncomingWithdrawal(owner,control,request,kind);
                }
            }
            var body=JsonSerializer.Deserialize<TvAirIncomingExecutionCommand>(request.CommandJson)
                ??throw new ArgumentException("Missing incoming command.");
            if(body.Operation is not ("Accept" or "Withdraw" or "Authorize"))throw new ArgumentException("Unsupported incoming command.");
            var prepared=Detach(body.Offer);
            if(body.Operation=="Authorize")ValidatePermit(prepared.Offer,body.StartPermit!);
            else if(body.StartPermit is not null)throw new ArgumentException("Unexpected incoming start permit.");
            if(request.Actor!=prepared.Offer.Unit.AuthorityId||request.DatabaseEpoch!=prepared.Offer.DestinationDatabaseEpoch)
                throw new ArgumentException("Incoming command identity mismatch.");
            return route.CommandIncomingExecution(owner,prepared.Offer,prepared.Rows,prepared.Hash,serviceAccess,body.Operation=="Withdraw",request,kind,body.StartPermit);
        }
        private static (TvAirIncomingExecutionOffer Offer,Reservation[] Rows,string Hash) Detach(TvAirIncomingExecutionOffer offer)
        {
            ArgumentNullException.ThrowIfNull(offer);
            if(!TvAirExecutionReceiverContract.Prepare(null,offer.Unit,offer.ExecutorId,offer.Generation).Accepted
                ||!Guid.TryParse(offer.DestinationDatabaseEpoch,out var epoch)||epoch==Guid.Empty
                ||offer.Reservations is null||offer.Reservations.Count is <1 or >1000)
                throw new ArgumentException("Invalid incoming execution offer.");
            var members=offer.Reservations.ToArray();
            if(members.Any(r=>r is null||r.Id<=0||r.Version<0||r.End<=r.Start||r.ServiceId==0
                ||r.Title is null||r.Title.Length>4096||r.ServiceName is null||r.ServiceName.Length>256
                ||r.SourceRuleName is null||r.SourceRuleName.Length>512||!Enum.IsDefined(r.Intent)||r.Intent==TvAirReservationIntent.System
                ||!Enum.TryParse<ReservationSource>(r.Source,false,out var source)||!Enum.IsDefined(source)||source==ReservationSource.Epg)
                ||members.Select(r=>r.Id).Distinct().Count()!=members.Length||members[0].Id!=offer.Unit.RootReservationId
                ||(!offer.SharedCapture&&(members.Length!=1||members.Any(r=>r.IsUserChain||r.PreviousId.HasValue||r.RootId.HasValue))))
                throw new ArgumentException("Invalid incoming execution members.");
            members=members.Select(r=>r with{Start=r.Start.ToUniversalTime(),End=r.End.ToUniversalTime(),
                CreatedAt=r.CreatedAt.ToUniversalTime(),ScheduledStart=r.ScheduledStart?.ToUniversalTime()}).ToArray();
            var detached=offer with{Reservations=members};
            var bytes=JsonSerializer.SerializeToUtf8Bytes(detached);
            if(bytes.Length>262144)throw new ArgumentException("Incoming execution offer exceeds size limit.");
            var rows=members.Select(r=>new Reservation{Id=r.Id,DataVersion=r.Version,NetworkId=r.NetworkId,
                TransportStreamId=r.TransportStreamId,ServiceId=r.ServiceId,EventId=r.EventId,Title=r.Title,
                ServiceName=r.ServiceName,StartTime=r.Start.LocalDateTime,EndTime=r.End.LocalDateTime,
                Source=Enum.Parse<ReservationSource>(r.Source),Intent=(ReservationIntent)r.Intent,Status=ReservationStatus.Scheduled,
                IsEnabled=true,IsUserChain=r.IsUserChain,UserChainPreviousId=r.PreviousId,UserChainRootId=r.RootId,
                SourceRuleName=r.SourceRuleName,ScheduledStartTime=r.ScheduledStart?.LocalDateTime,CreatedAt=r.CreatedAt.LocalDateTime}).ToArray();
            return(detached,rows,Convert.ToHexString(SHA256.HashData(bytes)));
        }
    }
}
