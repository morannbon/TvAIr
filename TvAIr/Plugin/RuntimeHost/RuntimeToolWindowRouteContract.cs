using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace TvAIr.Plugin;

internal static class RuntimeToolWindowRouteContract
{
    private static readonly string[] ContextKeys=["__tvairWindowId","__tvairHostWindow","__tvairToolHostContent","_tvairWindowRevision","__tvairToolHost"];
    internal static string Build(string? route,string windowId,int revision,bool direct=false)
        =>Rewrite(route,ContextKeys,
            new[]{new KeyValuePair<string,string?>("__tvairWindowId",windowId),new("__tvairHostWindow","1"),new("__tvairToolHostContent","1"),
                new("_tvairWindowRevision",revision.ToString(System.Globalization.CultureInfo.InvariantCulture))}
            .Concat(direct?[new("__tvairToolHost","1")]:Array.Empty<KeyValuePair<string,string?>>()));

    internal static string Direct(string? route)
        =>Rewrite(route,["__tvairToolHost","__tvairToolHostContent"],[new("__tvairToolHost","1"),new("__tvairToolHostContent","1")]);

    private static string Rewrite(string? route,string[] replaced,IEnumerable<KeyValuePair<string,string?>> added)
    {
        var target=string.IsNullOrWhiteSpace(route)?"/plugin":route.Trim();
        int hash=target.IndexOf('#');string fragment=hash<0?"":target[hash..];if(hash>=0)target=target[..hash];
        int separator=target.IndexOf('?');string path=separator<0?target:target[..separator];
        var values=QueryHelpers.ParseQuery(separator<0?"":target[separator..])
            .Where(p=>!replaced.Contains(p.Key,StringComparer.OrdinalIgnoreCase))
            .SelectMany(p=>p.Value.Select(value=>new KeyValuePair<string,string?>(p.Key,value))).Concat(added);
        return path+QueryString.Create(values).Value+fragment;
    }
}
