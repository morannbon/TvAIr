using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using TvAIrPlugin;
using TvAIr.Schedule;

namespace TvAIr.Plugin;

internal sealed partial class PluginCapabilityContext
{
    private sealed partial class IncomingExecutionApi
    {
        private ExecutionFileScope FileScope(TvAirExecutionStartPermit permit,string epoch)
        {
            Require(PluginPermission.ReadReservations);permissions.Require(nameof(IncomingExecutionApi),PluginPermission.ReadRecordingHistory);
            ArgumentNullException.ThrowIfNull(permit);
            if(permit.Unit is null||!Guid.TryParseExact(epoch,"D",out _)||!Guid.TryParseExact(permit.StartNonce,"D",out var nonce)||nonce==Guid.Empty)
                throw new ArgumentException("Invalid execution file scope.");
            return store.ExecutionFileMembers(owner,epoch,permit);
        }
        private IReadOnlyDictionary<int,int> FileMembers(TvAirExecutionStartPermit permit,string epoch)=>FileScope(permit,epoch).Members;
        public TvAirExecutionFilePage ListFiles(TvAirExecutionStartPermit permit,string destinationDatabaseEpoch,TvAirFinalizedRecordingFileQueryDto? query=null)
        {
            var members=FileMembers(permit,destinationDatabaseEpoch);query??=new();
            var page=files.FindReleased(members.Keys.Select(x=>"R"+x.ToString(CultureInfo.InvariantCulture)).ToArray(),query);
            var items=page.Items.Select(x=>Describe(x,permit,members)).ToArray();
            return new(page.JournalId,items,page.NextSequence,page.NextRecordingFileId,page.HasMore);
        }
        public TvAirExecutionFileChunk ReadFile(TvAirExecutionStartPermit permit,string destinationDatabaseEpoch,string fileId,string version,long offset,int count)
        {
            var members=FileMembers(permit,destinationDatabaseEpoch);
            if(string.IsNullOrEmpty(fileId)||fileId.Length>128||string.IsNullOrEmpty(version)||version.Length!=64
                ||offset<0||count<1||count>TvAirExecutionFileContract.MaximumChunkBytes)throw new ArgumentOutOfRangeException(nameof(count));
            var file=files.FindReleasedById(fileId)??throw new InvalidOperationException("execution_file_not_found");
            if(file.RecordingFileId!=fileId)throw new InvalidDataException("Execution file identity changed.");
            var descriptor=Describe(file,permit,members);
            if(descriptor.Version!=version||offset>descriptor.Length)throw new IOException("Execution file version or offset changed.");
            using var stream=new FileStream(file.FilePath,FileMode.Open,FileAccess.Read,FileShare.Read,64*1024,FileOptions.RandomAccess);
            if(stream.Length!=descriptor.Length)throw new IOException("Execution file length changed.");
            stream.Position=offset;var bytes=new byte[(int)Math.Min(count,descriptor.Length-offset)];stream.ReadExactly(bytes);
            if(Describe(file,permit,members).Version!=version)throw new IOException("Execution file changed during read.");
            return new(descriptor,offset,bytes,Convert.ToHexString(SHA256.HashData(bytes)));
        }
        private static TvAirExecutionFile Describe(TvAirFinalizedRecordingFileDto file,TvAirExecutionStartPermit permit,IReadOnlyDictionary<int,int> members)
        {
            if(!file.ReservationId.StartsWith("R",StringComparison.Ordinal)||!int.TryParse(file.ReservationId.AsSpan(1),NumberStyles.None,CultureInfo.InvariantCulture,out int local)
                ||!members.TryGetValue(local,out var origin))throw new UnauthorizedAccessException("File is outside this execution unit.");
            if(!file.FileReleased)throw new InvalidOperationException("execution_file_not_released");
            var info=new FileInfo(file.FilePath);info.Refresh();
            if(!info.Exists||file.SizeBytes.HasValue&&file.SizeBytes.Value!=info.Length)throw new IOException("Execution file is missing or changed.");
            var version=Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new{permit.Unit,permit.ExecutorId,permit.Generation,
                permit.StartNonce,file.RecordingFileId,file.Sequence,Path=info.FullName,info.Length,WriteTicks=info.LastWriteTimeUtc.Ticks})));
            return new(file.Sequence,file.RecordingFileId,origin,info.Name,info.Length,version);
        }
    }
}

