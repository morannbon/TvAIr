using TvAIrPlugin;
namespace TvAIr.Plugin;

public sealed partial class PluginRegistry
{
    private ITvAirReservationChoiceProvider ChoiceProvider(string pluginId)
    {
        var plugin=GetRuntimePlugins().SingleOrDefault(p=>p.Descriptor.PluginId==pluginId);
        if(plugin is not ITvAirReservationChoiceProvider provider
            ||!plugin.Descriptor.RequiredPermissions.Contains(PluginPermission.ShowUi)
            ||!plugin.Descriptor.RequiredPermissions.Contains(PluginPermission.ManageReservations))
            throw new InvalidOperationException("Reservation choice provider unavailable.");
        return provider;
    }
    public IReadOnlyList<TvAirReservationChoiceColumn> CaptureReservationChoices()
    {
        var columns=new List<TvAirReservationChoiceColumn>();
        foreach(var plugin in GetRuntimePlugins().Where(p=>p is ITvAirReservationChoiceProvider)){
            var id=plugin.Descriptor.PluginId;var value=ChoiceProvider(id).CaptureReservationChoices();
            if(value is null)continue;
            TvAirReservationChoiceContract.Validate(value);columns.Add(new(id,value));
        }
        return columns;
    }
    public TvAirReservationChoiceResult ApplyReservationChoice(string pluginId,TvAirReservationChoiceRequest request)
    {
        TvAirReservationChoiceContract.Validate(request);
        return ChoiceProvider(pluginId).ApplyReservationChoice(request);
    }
}
