namespace TvAIrPlugin;
/// <summary>Withdraw the entire accepted execution before any launch. This is not a selected-programme cancellation or a running-recording stop.</summary>
public sealed record TvAirIncomingExecutionWithdrawalCommand(string Control,TvAirExecutionStartPermit Permit,string DestinationDatabaseEpoch);
public static class TvAirIncomingExecutionWithdrawalContract
{
    public const string Operation="WithdrawBeforeLaunch";
    public static void Validate(TvAirIncomingExecutionWithdrawalCommand command)
    {
        if(command is null||command.Control!=Operation||command.Permit?.Unit is null)throw new ArgumentException("Invalid incoming withdrawal command.");
        TvAirIncomingExecutionTargetContract.Validate(new(command.Permit,command.DestinationDatabaseEpoch,command.Permit.Unit.RootReservationId));
    }
}
