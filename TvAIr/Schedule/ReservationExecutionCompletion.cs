using TvAIrPlugin;
using R=TvAIrPlugin.TvAirExecutionReceiverContract;
using A=TvAIrPlugin.TvAirExecutionOwnershipContract;

namespace TvAIr.Schedule;

internal sealed partial class ReservationExecutionJournal
{
    internal void ConfirmCaptureClosed(int reservationId,bool writerClosed)
        =>Transaction((c,t)=>{
            if(!writerClosed)return false;
            var binding=Bound<TvAirExecutionReceiverState>(c,t,"receiver",reservationId);
            if(binding is null)return false;
            var b=binding.Value;var state=b.State;
            if(state.Phase==TvAirExecutionReceiverPhase.CaptureFinished)return true;
            // An attempted launch alone is not proof that recording actually began.
            if(state.Phase!=TvAirExecutionReceiverPhase.Recording||!LaunchWasAttempted(c,t,b.Owner,state))return false;
            var permit=new TvAirExecutionStartPermit(state.Unit,state.ExecutorId,state.Generation,state.StartNonce);
            var finished=R.ConfirmCaptureFinished(state,permit,true);
            if(!finished.Accepted)throw new InvalidDataException("Execution capture closure rejected.");
            Save(c,t,"receiver",b.Owner,state.Unit,finished.State!);
            var source=Bound<TvAirExecutionOwnership>(c,t,"source",reservationId);
            if(source is not null){
                var applied=A.ConfirmCaptureFinished(source.Value.State,new(state.Unit,state.ExecutorId,state.Generation,state.StartNonce,true));
                if(!applied.Accepted)throw new InvalidDataException("Local execution capture closure rejected.");
                Save(c,t,"source",source.Value.Owner,state.Unit,applied.State);
            }
            return true;
        });
}

public sealed partial class ReservationStore
{
    internal void ConfirmExecutionCaptureClosed(int reservationId,bool writerClosed)
        =>executionJournal.ConfirmCaptureClosed(reservationId,writerClosed);
}
