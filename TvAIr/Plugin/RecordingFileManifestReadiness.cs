using System.Globalization;
using System.Text.Json;

namespace TvAIr.Plugin;

public sealed partial class RecordingFileCatalog
{
    internal string? ExecutionFilesPending(IReadOnlyCollection<int> members,IReadOnlyCollection<int> requiredFiles)
    {
        if(members.Count is <1 or >1000)throw new ArgumentException("Invalid execution members.");
        // A control directory disappears only after every generation and relay declaration
        // has settled through the existing catalog close/recovery boundary.
        string[] controls;
        try{controls=Directory.GetDirectories(PendingControlDirectory);}catch(DirectoryNotFoundException){controls=[];}
        {
            var ids=members.ToHashSet();const string prefix="record_chain_control_R";
            foreach(string path in controls){
                string name=Path.GetFileName(path);if(!name.StartsWith(prefix,StringComparison.Ordinal))continue;
                var tail=name.AsSpan(prefix.Length);int end=tail.IndexOf('_');
                if(end>0&&int.TryParse(tail[..end],NumberStyles.None,CultureInfo.InvariantCulture,out int id)&&ids.Contains(id))return "files_pending";
            }
        }
        using var c=Open();
        using(var index=c.CreateCommand()){
            index.CommandText="CREATE INDEX IF NOT EXISTS control_reservation_state ON control_inputs(json_extract(declaration,'$.ReservationId'),state); CREATE INDEX IF NOT EXISTS missing_declaration_reservation ON released_declarations(json_extract(declaration,'$.ReservationId')) WHERE json_extract(declaration,'$.MissingOutput')=1";index.ExecuteNonQuery();
        }
        foreach(var batch in members.Chunk(500)){
            using var q=c.CreateCommand();var names=batch.Select((_,i)=>"$r"+i).ToArray();
            q.CommandText="SELECT EXISTS(SELECT 1 FROM control_inputs WHERE state=0 AND json_extract(declaration,'$.ReservationId') IN ("+string.Join(',',names)+"))";
            for(int i=0;i<batch.Length;i++)q.Parameters.AddWithValue(names[i],"R"+batch[i].ToString(CultureInfo.InvariantCulture));
            if(Convert.ToInt64(q.ExecuteScalar())!=0)return "files_pending";
        }
        foreach(var batch in requiredFiles.Chunk(500)){
            using var q=c.CreateCommand();var names=batch.Select((_,i)=>"$r"+i).ToArray();
            q.CommandText="SELECT EXISTS(SELECT 1 FROM released_declarations d WHERE json_extract(declaration,'$.MissingOutput')=1 AND json_extract(declaration,'$.ReservationId') IN ("+string.Join(',',names)+") AND NOT EXISTS(SELECT 1 FROM released_files f WHERE f.file_id=d.file_id))";
            for(int i=0;i<batch.Length;i++)q.Parameters.AddWithValue(names[i],"R"+batch[i].ToString(CultureInfo.InvariantCulture));
            if(Convert.ToInt64(q.ExecuteScalar())!=0)return "missing_files";
        }
        return null;
    }
    internal void PreserveMissingOutput(RecordingFileManifest manifest)
    {
        using var c=Open();using var q=c.CreateCommand();
        q.CommandText="INSERT OR IGNORE INTO released_declarations(file_id,declaration) VALUES($id,$json)";
        q.Parameters.AddWithValue("$id",manifest.FileId);q.Parameters.AddWithValue("$json",JsonSerializer.Serialize(manifest with{MissingOutput=true},Json));q.ExecuteNonQuery();
    }
}
