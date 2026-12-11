namespace TvAIrPlugin;

public static class TvAirExecutionFileContract { public const int MaximumChunkBytes=1024*1024; }
public sealed record TvAirExecutionFile(long Sequence,string FileId,int OriginReservationId,string FileName,long Length,string Version);
/// <summary>A catalog snapshot page. HasMore=false is not proof that the entire execution has been delivered.</summary>
public sealed record TvAirExecutionFilePage(string JournalId,IReadOnlyList<TvAirExecutionFile> Items,long NextSequence,string? NextFileId,bool HasMore);
public sealed record TvAirExecutionFileChunk(TvAirExecutionFile File,long Offset,byte[] Data,string Sha256);
public sealed record TvAirExecutionReleaseReceipt(string ManifestId,bool Completed);
