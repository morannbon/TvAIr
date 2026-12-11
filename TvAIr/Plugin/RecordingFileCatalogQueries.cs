using Microsoft.Data.Sqlite;
using System.Text.Json;
using TvAIrPlugin;

namespace TvAIr.Plugin;

public sealed partial class RecordingFileCatalog
{
    internal bool AreExclusiveExecutionPaths(IReadOnlyCollection<string> paths,IReadOnlyCollection<int> members)
    {
        using var c=Open();using var q=c.CreateCommand();q.CommandText="SELECT json_extract(payload,'$.ReservationId'),json_extract(payload,'$.FilePath') FROM released_files;";
        using var r=q.ExecuteReader();
        var targets=paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allowed=members.Select(id=>"R"+id.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToHashSet(StringComparer.Ordinal);
        // Match Windows path case rules, including non-ASCII names. Scan once per release batch, not once per TS.
        while(r.Read())if(!r.IsDBNull(1)&&targets.Contains(Path.GetFullPath(r.GetString(1)))&&!allowed.Contains(r.GetString(0)))return false;
        return true;
    }
    internal TvAirFinalizedRecordingFileDto? FindReleasedById(string fileId)
    {
        using var c=Open();using var q=c.CreateCommand();q.CommandText="SELECT sequence,payload FROM released_files WHERE file_id=$id";q.Parameters.AddWithValue("$id",fileId);
        using var r=q.ExecuteReader();return r.Read()?JsonSerializer.Deserialize<TvAirFinalizedRecordingFileDto>(r.GetString(1),Json)! with{Sequence=r.GetInt64(0)}:null;
    }
    internal TvAirFinalizedRecordingFilePageDto FindReleased(IReadOnlyCollection<string> reservations,TvAirFinalizedRecordingFileQueryDto query)
    {
        if(reservations.Count is <1 or >1000)throw new ArgumentException("Invalid finalized-file query.");
        ValidateFileQuery(query);
        using var c=Open();
        // The canonical payload remains the only data source; the index adds no parallel ledger.
        using(var index=c.CreateCommand()){index.CommandText="CREATE INDEX IF NOT EXISTS released_reservation ON released_files(json_extract(payload,'$.ReservationId'));";index.ExecuteNonQuery();}
        string journal=ReadReleasedCursor(c,query);
        var rows=new List<TvAirFinalizedRecordingFileDto>();
        foreach(var batch in reservations.Distinct(StringComparer.Ordinal).Chunk(500)){
            using var q=c.CreateCommand();var names=batch.Select((_,i)=>"$r"+i).ToArray();
            q.CommandText="SELECT sequence,payload FROM released_files WHERE sequence>$after AND json_extract(payload,'$.ReservationId') IN ("+string.Join(',',names)+") ORDER BY sequence LIMIT $limit";
            q.Parameters.AddWithValue("$after",query.AfterSequence);q.Parameters.AddWithValue("$limit",query.Limit+1);
            for(int i=0;i<batch.Length;i++)q.Parameters.AddWithValue(names[i],batch[i]);
            using var r=q.ExecuteReader();while(r.Read())rows.Add(JsonSerializer.Deserialize<TvAirFinalizedRecordingFileDto>(r.GetString(1),Json)! with{Sequence=r.GetInt64(0)});
        }
        var ordered=rows.OrderBy(x=>x.Sequence).Take(query.Limit+1).ToList();bool more=ordered.Count>query.Limit;if(more)ordered.RemoveAt(ordered.Count-1);
        return new(){JournalId=journal,Items=ordered,NextSequence=ordered.Count==0?query.AfterSequence:ordered[^1].Sequence,
            NextRecordingFileId=ordered.Count==0?query.AfterRecordingFileId:ordered[^1].RecordingFileId,HasMore=more};
    }
    private static void ValidateFileQuery(TvAirFinalizedRecordingFileQueryDto query)
    {
        if(query.AfterSequence<0||query.Limit is <1 or >500)throw new ArgumentOutOfRangeException(nameof(query),"Sequence >= 0; limit 1..500.");
    }
    private static string ReadReleasedCursor(SqliteConnection c,TvAirFinalizedRecordingFileQueryDto query)
    {
        string journal;using(var q=c.CreateCommand()){q.CommandText="SELECT value FROM catalog_meta WHERE key='journal_id'";journal=(string)q.ExecuteScalar()!;}
        if(query.JournalId is not null&&query.JournalId!=journal)throw new InvalidOperationException("Recording-file journal changed; explicit cursor reconciliation is required.");
        if(query.AfterSequence>0){
            if(query.JournalId is null||string.IsNullOrWhiteSpace(query.AfterRecordingFileId))
                throw new ArgumentException("A nonzero cursor requires JournalId and AfterRecordingFileId.",nameof(query));
            using var q=c.CreateCommand();q.CommandText="SELECT file_id FROM released_files WHERE sequence=$seq";q.Parameters.AddWithValue("$seq",query.AfterSequence);
            if(!string.Equals(q.ExecuteScalar() as string,query.AfterRecordingFileId,StringComparison.Ordinal))
                throw new InvalidOperationException("Recording-file cursor anchor changed; explicit cursor reconciliation is required.");
        }
        return journal;
    }
}


