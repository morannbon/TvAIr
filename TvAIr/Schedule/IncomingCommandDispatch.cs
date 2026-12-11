using System.Text.Json;
using TvAIrPlugin;
namespace TvAIr.Schedule;
public sealed partial class ReservationStore
{
    // The common allocation flight owns the operation until result persistence and notifications finish.
    internal TvAirReservationCommandReceiptDto DispatchIncomingCommand(string owner,TvAirReservationCommandRequestDto request,string kind,
        Func<string> apply,Action<Exception> completionFailure)
    {
        var previous=LookupReservationCommand(owner,request.Actor,request.Sequence,request.DatabaseEpoch,request.CommandJson);
        if(kind=="Acknowledge")return AcknowledgeReservationCommand(owner,request.Actor,request.Sequence,request.DatabaseEpoch,request.CommandJson);
        if(kind=="Lookup"||previous.State!="NotSubmitted")return previous;
        if(kind!="Execute")throw new ArgumentException("Unsupported incoming command stage.");
        ValidateIncomingCommand(owner,request);var json=apply();
        try{return ExecuteReservationCommand(owner,request.Actor,request.Sequence,request.DatabaseEpoch,request.CommandJson,(_,_)=>json);}
        catch(Exception e){completionFailure(e);return null!;}
    }
}
public sealed partial class ReservationAllocationRouteService
{
    internal TvAirIncomingExecutionReceipt WithdrawIncomingBeforeLaunch(string owner,TvAirExecutionStartPermit permit,string epoch)
    {
        var command=new BeforeLaunchWithdrawalCommand(owner,permit,epoch);
        var result=Run(new("IncomingExecution","WithdrawBeforeLaunch",SyncProgramRuleReservations:false,ReevaluateAllocations:false,
            TopologyCommands:[command],RejectDeferredTopologyCommands:true));
        return command.Receipt??throw new IOException("incoming_withdrawal_not_accepted:"+result.Reason);
    }
    internal TvAirReservationCommandReceiptDto CommandIncomingWithdrawal(string owner,TvAirIncomingExecutionWithdrawalCommand body,
        TvAirReservationCommandRequestDto request,string kind)
    {
        var command=new BeforeLaunchWithdrawalCommand(owner,body.Permit,body.DestinationDatabaseEpoch){WireRequest=request,WireKind=kind};
        var result=Run(new("IncomingExecution","WithdrawBeforeLaunch",SyncProgramRuleReservations:false,ReevaluateAllocations:false,
            TopologyCommands:[command],RejectDeferredTopologyCommands:true));
        if(command.CompletionFailure is {} error)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        return command.CommandReceipt??throw new IOException("incoming_withdrawal_command_not_accepted:"+result.Reason);
    }
    private sealed class BeforeLaunchWithdrawalCommand(string owner,TvAirExecutionStartPermit permit,string epoch):ReservationTopologyCommand
    {
        internal TvAirIncomingExecutionReceipt? Receipt;
        internal TvAirReservationCommandRequestDto? WireRequest;
        internal string WireKind="";
        internal TvAirReservationCommandReceiptDto? CommandReceipt;
        internal Exception? CompletionFailure;
        private bool changed;
        internal override bool RequiresProjectionMetadata=>false;
        internal override bool IsRejected=>Receipt is not {Accepted:true,Withdrawn:true};
        internal override bool RequiresAllocationAfterCommit=>changed||WireRequest is not null&&WireKind=="Execute"&&Receipt is {Accepted:true,Withdrawn:true};
        internal override void Apply(ReservationStore store,bool featureEnabled,ReservationProjectionMetadataStore? metadataStore=null)
        {
            if(CommandReceipt is not null||Receipt is not null)return;
            string ApplyWithdrawal(){
                try{var result=store.WithdrawIncomingBeforeLaunch(owner,epoch,permit);Receipt=result.Receipt;changed=result.Changed;}
                catch(InvalidOperationException e)when(WireRequest is not null&&e.Message is "incoming_start_may_have_begun" or "incoming_withdrawal_snapshot_changed"){
                    Receipt=store.ReadIncomingWithdrawalRefusal(owner,epoch,permit);
                }
                return JsonSerializer.Serialize(Receipt);
            }
            if(WireRequest is {} request)CommandReceipt=store.DispatchIncomingCommand(owner,request,WireKind,ApplyWithdrawal,e=>CompletionFailure=e);
            else ApplyWithdrawal();
        }
    }
}
