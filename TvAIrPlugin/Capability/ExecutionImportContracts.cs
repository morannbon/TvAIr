using System.Security.Cryptography;
using System.Text.Json;

namespace TvAIrPlugin;

public enum TvAirExecutionImportPhase { Prepared=0,Imported=1,FilesStored=2 }
/// <summary>Prepared is a durable plan. FilesStored confirms file placement only. Neither means results have been imported.</summary>
public sealed record TvAirExecutionImportState(string ManifestId,TvAirExecutionImportPhase Phase);

public static class TvAirExecutionTransferPaths
{
    public static string StagedFileName(TvAirExecutionStartPermit permit,string destinationDatabaseEpoch,TvAirExecutionFile file)
    {
        ArgumentNullException.ThrowIfNull(permit);ArgumentNullException.ThrowIfNull(file);
        var scope=new{Permit=permit,DatabaseEpoch=destinationDatabaseEpoch};
        string id=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new{scope,file.FileId,file.Version})));
        return id+".ts.part";
    }
}
