using TvAIr.Channel;
using TvAIr.Core;
using TvAIrPlugin;
using System.Text.Json;

namespace TvAIr.Schedule;

public sealed partial class ReservationAllocationRouteService
{
    internal TvAirReservationCommandReceiptDto CommandIncomingExecution(string owner,TvAirIncomingExecutionOffer offer,
        Reservation[] rows,string hash,ChannelServiceAccessPolicy services,bool withdraw,TvAirReservationCommandRequestDto request,string kind,TvAirExecutionStartPermit? permit=null)
    {
        var command=new IncomingExecutionCommand(this,owner,offer,rows,hash,services,false,withdraw,permit){WireRequest=request,WireKind=kind};
        var result=RunIncoming(command);
        if(command.CompletionFailure is {} failure)global::System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return command.CommandReceipt??throw new IOException("incoming_command_not_accepted:"+result.Reason);
    }
    internal TvAirIncomingExecutionPreview PreviewIncomingExecution(string owner,TvAirIncomingExecutionOffer offer,
        Reservation[] rows,string hash,ChannelServiceAccessPolicy services)
    {
        var command=new IncomingExecutionCommand(this,owner,offer,rows,hash,services,true,false);
        var result=RunIncoming(command);
        return command.Preview??new(false,true,result.Reason);
    }
    internal TvAirIncomingExecutionReceipt ChangeIncomingExecution(string owner,TvAirIncomingExecutionOffer offer,
        Reservation[] rows,string hash,ChannelServiceAccessPolicy services,bool withdraw,TvAirExecutionStartPermit? permit=null)
    {
        var command=new IncomingExecutionCommand(this,owner,offer,rows,hash,services,false,withdraw,permit);
        var result=RunIncoming(command);
        return command.Receipt??new(false,false,result.Reason,offer.Unit,offer.ExecutorId,offer.Generation,[]){RetryRequired=true};
    }
    private ReservationAllocationRouteResult RunIncoming(IncomingExecutionCommand command)
        =>Run(new("IncomingExecution",command.Operation,SyncProgramRuleReservations:false,ReevaluateAllocations:false,
            TopologyCommands:new[]{command},RejectDeferredTopologyCommands:true));

    private sealed class IncomingExecutionCommand(ReservationAllocationRouteService route,string owner,
        TvAirIncomingExecutionOffer offer,Reservation[] rows,string hash,ChannelServiceAccessPolicy services,
        bool preview,bool withdraw,TvAirExecutionStartPermit? permit=null) : ReservationTopologyCommand
    {
        public string Operation=>preview?"Preview":permit is not null?"Authorize":withdraw?"Withdraw":"Accept";
        public TvAirIncomingExecutionPreview? Preview {get;private set;}
        public TvAirIncomingExecutionReceipt? Receipt {get;private set;}
        public TvAirReservationCommandRequestDto? WireRequest {get;init;}
        public string WireKind {get;init;}="";
        public TvAirReservationCommandReceiptDto? CommandReceipt {get;private set;}
        public Exception? CompletionFailure {get;private set;}
        private bool changed;
        internal override bool RequiresProjectionMetadata=>false;
        internal override bool IsRejected=>preview||Receipt is not {Accepted:true};
        internal override bool RequiresAllocationAfterCommit=>changed&&withdraw;
        internal override bool RequiresDerivedProjectionAfterCommit=>changed&&!withdraw;
        internal override void Apply(ReservationStore store,bool featureEnabled,ReservationProjectionMetadataStore? metadataStore=null)
        {
            if(WireRequest is not {} request){ApplyOffer(store,featureEnabled);return;}
            if(CommandReceipt is not null)return;
            CommandReceipt=store.DispatchIncomingCommand(owner,request,WireKind,()=>{
                ApplyOffer(store,featureEnabled);
                return JsonSerializer.Serialize(Receipt??throw new InvalidOperationException("incoming_command_outcome_missing"));
            },e=>CompletionFailure=e);
        }
        private void ApplyOffer(ReservationStore store,bool featureEnabled)
        {
            if(Preview is not null||Receipt is not null)return;
            // Replay is a durable receipt lookup, independent of subsequent channel/configuration changes.
            var existing=store.ReadIncomingExecution(owner,offer.DestinationDatabaseEpoch,offer.Unit,offer.Generation,hash);
            if(!preview&&existing is not null){
                if(existing.ExecutorId!=offer.ExecutorId)throw new InvalidOperationException("incoming_executor_changed");
                if(permit is not null){
                    var authorized=store.ApplyExecutionReceiver(owner,offer.DestinationDatabaseEpoch,offer.Unit,
                        state=>TvAirExecutionReceiverContract.AdmitStart(state,permit));
                    Receipt=new(authorized.Accepted,false,authorized.Reason,offer.Unit,offer.ExecutorId,offer.Generation,existing.Reservations){StartState=authorized.State};
                    return;
                }
                Receipt=withdraw?store.WithdrawIncomingExecution(owner,offer.DestinationDatabaseEpoch,offer.Unit,offer.Generation,hash):existing;
                changed=withdraw&&!existing.Withdrawn&&Receipt.Withdrawn;
                return;
            }
            if(withdraw||permit is not null)throw new InvalidOperationException("incoming_not_accepted");
            var access=services.Capture();
            foreach(var row in rows){
                if(!access.TryResolveRecordingAdmission(row.NetworkId,row.TransportStreamId,row.ServiceId,out var name,out _)){
                    Preview=new(false,false,"incoming_service_unavailable");
                    if(!preview)Receipt=new(false,false,Preview.Reason,offer.Unit,offer.ExecutorId,offer.Generation,[]);
                    return;
                }
                row.ServiceName=name;
            }
            var roots=route.GetActiveSharedCaptureChainRootIds();
            var continuous=ChainReservationContract.ShouldPlanContinuousCapture(featureEnabled,roots);
            if(preview){
                var plan=store.PreviewIncomingReservationAdmission(owner,rows,offer.SharedCapture,route._tunerProfiles,
                    route._ini.LaterProgramPriority,continuous,featureEnabled,route._ini.PostEndMarginSeconds,
                    route._tunerPool,route._ini.PreStartMarginSeconds,roots);
                Preview=new(plan.CanAdmit,plan.RetryRequired,plan.Reason);return;
            }
            var accepted=store.AcceptIncomingReservationIdempotent(owner,offer.DestinationDatabaseEpoch,offer.Unit,
                offer.ExecutorId,offer.Generation,rows,offer.SharedCapture,route._tunerProfiles,route._ini.LaterProgramPriority,
                continuous,featureEnabled,route._ini.PostEndMarginSeconds,route._tunerPool,route._ini.PreStartMarginSeconds,roots,hash);
            Receipt=accepted.Accepted?store.ReadIncomingExecution(owner,offer.DestinationDatabaseEpoch,offer.Unit,offer.Generation,hash)
                ??throw new InvalidOperationException("incoming_committed_receipt_missing")
                :new(false,false,accepted.Reason,offer.Unit,offer.ExecutorId,offer.Generation,[]){RetryRequired=accepted.RetryRequired};
            changed=accepted.Accepted;
        }
    }
}
