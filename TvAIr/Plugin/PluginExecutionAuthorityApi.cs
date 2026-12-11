using System.Diagnostics;
using TvAIr.Schedule;
using TvAIrPlugin;
using A=TvAIrPlugin.TvAirExecutionOwnershipContract;

namespace TvAIr.Plugin;

/// <summary>Only this Host supplies preparation session/time. Peers cannot renew a lease with a remote clock.</summary>
internal sealed partial class PluginCapabilityContext
{
private sealed partial class ExecutionAuthorityApi : ITvAirExecutionAuthorityApi
{
    private readonly ReservationStore store;
    private readonly string owner;
    private readonly CapabilityPermissionGate permissions;
    internal Func<bool>? CancellationSingleMode {get;init;}
    internal ReservationAllocationRouteService? CancellationRoute {get;init;}
    public ExecutionAuthorityApi(ReservationStore store,string owner,CapabilityPermissionGate permissions){this.store=store;this.owner=owner;this.permissions=permissions;}
    private readonly string session=Guid.NewGuid().ToString("D");
    private readonly Stopwatch clock=Stopwatch.StartNew();
    public TvAirExecutionOwnership Read(TvAirExecutionUnitIdentity unit){permissions.Require(nameof(ExecutionAuthorityApi),PluginPermission.ReadReservations);return store.ReadExecutionAuthority(owner,unit.DatabaseEpoch,unit);}
    private void RequireMutation(){permissions.Require(nameof(ExecutionAuthorityApi),PluginPermission.ManageReservations);permissions.Require(nameof(ExecutionAuthorityApi),PluginPermission.UseLocalNetwork);}
    private static IReadOnlyDictionary<int,long> Members(IReadOnlyList<TvAirExecutionMember> members){
        if(members is null||members.Count==0||members.Count>1000||members.Any(m=>m is null||m.ReservationId<=0||m.Version<0)||members.Select(m=>m.ReservationId).Distinct().Count()!=members.Count)
            throw new ArgumentException("Invalid execution members.");
        return members.ToDictionary(m=>m.ReservationId,m=>m.Version);
    }
    public TvAirExecutionTransition Prepare(TvAirExecutionPreparationRequest request){RequireMutation();var members=request.Members.ToArray();Members(members);return store.PrepareExecutionAuthority(owner,request with{Members=members},session,clock.ElapsedMilliseconds);}
    public TvAirExecutionTransition Commit(TvAirExecutionCommitRequest request){RequireMutation();return store.ApplyExecutionAuthority(owner,request.Unit.DatabaseEpoch,request.Unit,Members(request.Members),state=>A.CommitStart(state,request.ExpectedGeneration,request.ExecutorId,session,clock.ElapsedMilliseconds,request.StartNonce));}
    public TvAirExecutionTransition Revoke(TvAirExecutionUnitIdentity unit,long expectedGeneration){RequireMutation();return store.ApplyExecutionAuthority(owner,unit.DatabaseEpoch,unit,new Dictionary<int,long>(),state=>A.RevokePreparation(state,expectedGeneration));}
    public TvAirExecutionTransition ObserveStart(TvAirExecutionStartProof proof){RequireMutation();return store.ApplyExecutionAuthority(owner,proof.Unit.DatabaseEpoch,proof.Unit,new Dictionary<int,long>(),state=>A.ApplyStartProof(state,proof));}
    public TvAirExecutionTransition ObserveFinish(TvAirExecutionFinishProof proof){RequireMutation();return store.ApplyExecutionAuthority(owner,proof.Unit.DatabaseEpoch,proof.Unit,new Dictionary<int,long>(),state=>A.ConfirmCaptureFinished(state,proof));}
}
}
