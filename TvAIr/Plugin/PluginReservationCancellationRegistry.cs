using Microsoft.AspNetCore.Http;
using TvAIrPlugin;
using TvAIr.Schedule;
using TvAIr.Core;
namespace TvAIr.Plugin;

public sealed partial class PluginRegistry
{
    public TvAirReservationCancellationReply? RequestReservationCancellation(TvAirReservationCancellationRequest request)
    {
        TvAirReservationCancellationProviderContract.Validate(request);
        var candidates=GetRuntimePlugins().Where(p=>p is ITvAirReservationCancellationProvider).ToArray();
        var owners=new List<ITvAirReservationCancellationProvider>();
        foreach(var plugin in candidates){
            if(!plugin.Descriptor.RequiredPermissions.Contains(PluginPermission.ManageReservations)
                ||!plugin.Descriptor.RequiredPermissions.Contains(PluginPermission.ReadReservations))
                continue;
            var provider=(ITvAirReservationCancellationProvider)plugin;
            if(provider.OwnsReservationCancellation(request))owners.Add(provider);
        }
        if(owners.Count>1)throw new InvalidOperationException("Multiple cancellation owners.");
        if(owners.Count==0)return null;
        var reply=owners[0].RequestReservationCancellation(request);
        TvAirReservationCancellationProviderContract.Validate(reply,request.ReservationId);return reply;
    }
}

public static class PluginReservationCancellationResponse
{
    public static IResult? TryHandle(HttpContext context,int id,ReservationStore store,PluginRegistry registry)
    {
        var row=store.GetById(id);if(row is null)return null;
        if(ReservationIntentContract.IsPreRecordEpg(row)&&row.SourceRuleId is {} parentId){
            var parent=store.GetById(parentId);
            if(parent is not null&&(context.Request.Headers.ContainsKey("X-TvAIr-Reservation-Operation")
                ||parent.Status is not (ReservationStatus.Completed or ReservationStatus.Failed or ReservationStatus.Cancelled))){row=parent;id=parent.Id;}
        }
        var raw=context.Request.Headers["X-TvAIr-Reservation-Operation"].ToString();
        var action=context.Request.Headers["X-TvAIr-Reservation-Action"].ToString();
        if((raw.Length>0&&(!Guid.TryParseExact(raw,"N",out var operation)||operation==Guid.Empty))||(action.Length>0&&action!="cancel"))
            return Results.BadRequest(new{message="予約操作を確認できません。",changed=false});
        if(row.Status!=ReservationStatus.Scheduled&&raw.Length==0)return null;
        var request=new TvAirReservationCancellationRequest(id,raw.Length>0?raw:Guid.NewGuid().ToString("N"));
        try{
            var reply=registry.RequestReservationCancellation(request);if(reply is null)return null;
            context.Response.Headers["X-TvAIr-Reservation-Operation"]=request.OperationId;
            return Create(reply,id);
        }catch(Exception e)when(e is IOException or UnauthorizedAccessException){
            // A failed storage reply may follow a committed request. Preserve the same operation ID.
            return Create(new("Pending","取消処理の結果を確認中です。",[]),id);
        }catch(Exception){
            // A provider failure must not fall through to a local-only cancellation or history deletion.
            return Results.Conflict(new{message="連携先の取消状態を確認できません。予約一覧を更新してください。",changed=false,pending=false});
        }
    }
    public static IResult Create(TvAirReservationCancellationReply reply,int selected)
    {
        TvAirReservationCancellationProviderContract.Validate(reply,selected);
        return reply.State switch{
            "Completed"=>Results.Json(new{message=reply.Message,changed=(bool?)true,pending=false,mutation="cancel",affectedReservationIds=reply.CancelledIds,cancelledIds=reply.CancelledIds},statusCode:200),
            "Pending"=>Results.Json(new{message=reply.Message,changed=(bool?)null,pending=true},statusCode:503),
            _=>Results.Json(new{message=reply.Message,changed=(bool?)false,pending=false,cancelledIds=Array.Empty<int>()},statusCode:409)};
    }
}
