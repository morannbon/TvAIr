using System.Text.Json;
using TvAIrPlugin;
using TvAIr.Core;

namespace TvAIr.Plugin;

/// <summary>録画完了後も品質値と終了原因証跡を保持する本体側汎用録画結果台帳。</summary>
public enum RecordingResultUpsertOutcome
{
    AppliedNewFinalized,
    AppliedEvidenceOnly,
    SkippedAlreadyFinalized
}

public sealed class RecordingResultStore
{
    public RecordingFileCatalog Files { get; }
    private readonly object gate = new();
    private readonly string filePath;
    private readonly LogRepository log;
    // Published dictionaries are complete snapshots; updates replace, never mutate, them.
    private volatile Dictionary<string, StoredRecordingResult> rows;
    private bool loadFailed;

    public RecordingResultStore(Database database, LogRepository log)
    {
        this.log = log;
        Files = new RecordingFileCatalog(database, log, GetFinalizedForFile);
        Directory.CreateDirectory(database.DataDirectory);
        filePath = Path.Combine(database.DataDirectory, "recording-results.json");
        rows = Load();
    }

    internal bool HasResultOrUnavailable(string reservationId)
    {
        if (!Monitor.TryEnter(gate)) return true;
        try { return loadFailed || rows.ContainsKey(reservationId); }
        finally { Monitor.Exit(gate); }
    }

    internal bool HasKnownResult(string reservationId) => rows.ContainsKey(reservationId);

    internal TvAirRecordingResultDto? GetFinalizedForFile(string reservationId, string path)
    {
        var result = Get(reservationId);
        return result?.ResultFinalized == true
            && string.Equals(result.FilePath, path, StringComparison.OrdinalIgnoreCase)
            ? result
            : null;
    }

    public RecordingResultUpsertOutcome Upsert(TvAirRecordingResultDto result, RecordingTerminationEvidence? terminationEvidence = null, RecordedProgramText? programText = null)
    {
        lock (gate)
        {
            // An unreadable existing ledger is not an empty one. Retry its load before
            // accepting another projection, preserving both disk evidence and finalize-once.
            if (loadFailed)
            {
                rows = Load(allowMissing: false);
                if (loadFailed) throw new IOException("Recording result history is unreadable; projection was not saved.");
            }
            rows.TryGetValue(result.ReservationId, out var existing);

            // RECORDING_RESULT_FINALIZE_ONCE_INVARIANT:
            // A finalized public recording result is immutable. Stop-session normal completion and
            // exception fallback are separate physical exit routes, but neither may overwrite a
            // result that has already been finalized for the same ReservationId. This store-level
            // guard is the canonical last line of defense even if an upstream lifecycle race or
            // future caller accidentally attempts a late second projection. Missing termination
            // evidence may be completed without changing the finalized public result itself.
            if (existing?.PublicResult?.ResultFinalized == true)
            {
                // ReservationId is the live-reservation key, but recording-results.json can outlive a
                // reservations DB replacement/restore in developer and recovery workflows. Therefore
                // ReservationId alone is not sufficient to prove that an existing finalized row is the
                // same recording occurrence. Treat a different scheduled event/file identity as a new
                // occurrence and replace the stale row. The finalize-once guard remains strict only for
                // the same recording occurrence.
                if (!IsSameRecordingOccurrence(existing.PublicResult, result))
                {
                    var previous = existing.PublicResult;
                    SaveUnsafe(result.ReservationId, new StoredRecordingResult
                    {
                        PublicResult = result,
                ProgramText = programText,
                        TerminationEvidence = terminationEvidence
                    });
                    log.Add("RECORDING_RESULT_STORE_FINALIZE_ONCE", "RecordingResultStore",
                        $"result=APPLIED_NEW_OCCURRENCE reservation={result.ReservationId} " +
                        $"previousScheduled={previous.ScheduledStartTime:O} currentScheduled={result.ScheduledStartTime:O} " +
                        $"previousEvent={previous.NetworkId}:{previous.TransportStreamId}:{previous.ServiceId}:{previous.EventId} " +
                        $"currentEvent={result.NetworkId}:{result.TransportStreamId}:{result.ServiceId}:{result.EventId} " +
                        $"previousFile={SanitizePath(previous.FilePath)} currentFile={SanitizePath(result.FilePath)} " +
                        "publicResult=replaced_stale_occurrence rule=recording_result_finalize_once_contract");
                    return RecordingResultUpsertOutcome.AppliedNewFinalized;
                }

                if (existing.TerminationEvidence is null && terminationEvidence is not null)
                {
                    SaveUnsafe(result.ReservationId, new StoredRecordingResult
                    {
                        PublicResult = existing.PublicResult,
                        ProgramText = existing.ProgramText,
                        TerminationEvidence = terminationEvidence
                    });
                    log.Add("RECORDING_RESULT_STORE_FINALIZE_ONCE", "RecordingResultStore",
                        $"result=EVIDENCE_COMPLETED reservation={result.ReservationId} publicResult=preserved rule=recording_result_finalize_once_contract");
                    return RecordingResultUpsertOutcome.AppliedEvidenceOnly;
                }

                log.Add("RECORDING_RESULT_STORE_FINALIZE_ONCE", "RecordingResultStore",
                    $"result=SKIPPED_ALREADY_FINALIZED reservation={result.ReservationId} identity=same_recording_occurrence publicResult=preserved rule=recording_result_finalize_once_contract");
                return RecordingResultUpsertOutcome.SkippedAlreadyFinalized;
            }

            SaveUnsafe(result.ReservationId, new StoredRecordingResult
            {
                PublicResult = result,
                ProgramText = programText,
                TerminationEvidence = terminationEvidence ?? existing?.TerminationEvidence
            });
            return RecordingResultUpsertOutcome.AppliedNewFinalized;
        }
    }

    internal bool HasFinalizedOccurrence(TvAirRecordingResultDto identity)
    {
        lock (gate) return rows.TryGetValue(identity.ReservationId, out var existing)
            && existing.PublicResult.ResultFinalized && IsSameRecordingOccurrence(existing.PublicResult, identity);
    }

    public TvAirRecordingResultDto? Get(string reservationId)
    {
        lock (gate) return rows.TryGetValue(reservationId, out var value) ? value.PublicResult : null;
    }

    internal RecordedProgramText? GetProgramText(TvAirRecordingResultDto? result, Reservation row)
    {
        if (result is not { ResultFinalized: true } || result.EventId == 0 ||
            result.NetworkId != row.NetworkId || result.TransportStreamId != row.TransportStreamId ||
            result.ServiceId != row.ServiceId || result.EventId != row.EventId ||
            result.ScheduledStartTime != new DateTimeOffset(row.ScheduledStartTime ?? row.StartTime))
            return null;
        return rows.TryGetValue(result.ReservationId, out var stored) &&
            ReferenceEquals(stored.PublicResult, result) ? stored.ProgramText : null;
    }

    public RecordingTerminationEvidence? GetTerminationEvidence(string reservationId)
    {
        lock (gate) return rows.TryGetValue(reservationId, out var value) ? value.TerminationEvidence : null;
    }

    // RECORDING_RESULT_IMMUTABLE_AFTER_FINALIZE:
    // Upsert is the only public-result mutation route. Plugin/history reads may supplement missing
    // legacy program metadata in their own projection, but must not rewrite finalized store rows.

    public IReadOnlyList<TvAirRecordingResultDto> List()
    {
        lock (gate) return rows.Values.Select(x => x.PublicResult).ToList();
    }

    // Built on demand from a published immutable ledger. Never hash text under the writer lock.
    private readonly object archiveGate = new();
    private Dictionary<string, StoredRecordingResult>? indexedRows;
    private StoredRecordingResult[] archive = [];
    private string[] prefixes = ["empty"];

    private void IndexArchive(Dictionary<string, StoredRecordingResult> snapshot)
    {
        if (ReferenceEquals(snapshot, indexedRows)) return;
        var ordered = snapshot.Values.Where(x => x.PublicResult.ResultFinalized)
            .OrderBy(x => x.ArchiveSequence)
            .ThenBy(x => x.PublicResult.ReservationId, StringComparer.Ordinal).ToArray();
        var hashes = new string[ordered.Length + 1];
        hashes[0] = "empty";
        bool unchanged = true;
        for (int i = 0; i < ordered.Length; ++i)
        {
            var row = ordered[i];
            unchanged &= i < archive.Length && ReferenceEquals(row, archive[i]);
            hashes[i + 1] = unchanged ? prefixes[i + 1] : Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                    new { Previous = hashes[i], row.PublicResult, row.ProgramText })));
        }
        archive = ordered;
        prefixes = hashes;
        indexedRows = snapshot;
    }

    internal TvAirRecordingArchivePage ReadArchive(TvAirRecordingArchiveQuery query)
    {
        if (query.Limit is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(query));
        lock (archiveGate)
        {
            Dictionary<string, StoredRecordingResult> snapshot;
            lock (gate)
            {
                if (loadFailed) throw new IOException("Recording result history is unavailable.");
                snapshot = rows;
            }
            IndexArchive(snapshot);
            int offset = 0, upper = archive.Length;
            string scope = query.IncludeProgramDetails ? "d1" : "b1";
            string Token(int position, int bound) => FormattableString.Invariant(
                $"{scope}:{position}:{prefixes[position]}:{bound}:{prefixes[bound]}");
            if (query.Cursor is { } cursor)
            {
                // Validate the consumed prefix AND the unread part of the frozen generation.
                // Resetting to the latest count here would skip entries after a restore.
                var fields = cursor.Length <= 180 ? cursor.Split(':') : [];
                if (fields.Length != 5 || !int.TryParse(fields[1], out offset) ||
                    !int.TryParse(fields[3], out upper) || offset < 0 || offset > upper ||
                    upper > archive.Length || cursor != Token(offset, upper))
                    return new(null, null, false, true, Array.Empty<TvAirRecordingArchiveItem>());
                if (offset == upper) upper = archive.Length;
            }
            int count = Math.Min(query.Limit, upper - offset);
            var page = new TvAirRecordingArchiveItem[count];
            for (int i = 0; i < count; i++)
            {
                var entry = archive[offset + i];
                var text = query.IncludeProgramDetails ? entry.ProgramText : null;
                page[i] = new(entry.PublicResult, text?.Summary, text?.Detail, text?.ExtendedItems);
            }
            int next = offset + count;
            return new(prefixes[upper], Token(next, upper), next < upper, false, page);
        }
    }

    private void SaveUnsafe(string reservationId, StoredRecordingResult incoming)
    {
        // Publish only after the file replacement succeeds. An IO failure must leave
        // both the previous public result and the finalize-once retry decision intact.
        var candidate = new Dictionary<string, StoredRecordingResult>(rows, rows.Comparer)
        {
            [reservationId] = incoming
        };
        if (incoming.PublicResult.ResultFinalized)
        {
            // Evidence-only completion must not republish an existing recording.
            incoming.ArchiveSequence = rows.TryGetValue(reservationId, out var prior)
                && ReferenceEquals(prior.PublicResult, incoming.PublicResult)
                ? prior.ArchiveSequence
                : checked(rows.Values.Select(x => x.ArchiveSequence).DefaultIfEmpty().Max() + 1);
        }
        var temp = filePath + ".tmp";
        var payload = candidate.Values
            .OrderBy(x => x.PublicResult.ScheduledStartTime)
            .ToList();
        File.WriteAllText(temp, JsonSerializer.Serialize(payload, JsonOptions));
        File.Move(temp, filePath, true);
        rows = candidate;
    }

    private Dictionary<string, StoredRecordingResult> Load(bool allowMissing = true)
    {
        loadFailed = false;
        try
        {
            var json = File.ReadAllText(filePath);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new JsonException("recording-results root is not an array");

            var entries = document.RootElement.EnumerateArray().ToArray();
            if (entries.Length > 0 && entries.All(IsRetiredResultEntry))
            {
                var archivePath = filePath + ".retired-" + Guid.NewGuid().ToString("N");
                File.Move(filePath, archivePath);
                log.Add("RECORDING_RESULT_STORE_LOAD", "RecordingResultStore",
                    $"result=RETIRED_ARCHIVED archive={Path.GetFileName(archivePath)} count={entries.Length}");
                return new(StringComparer.OrdinalIgnoreCase);
            }

            if (entries.Any(entry => entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty(nameof(StoredRecordingResult.PublicResult), out var result)
                || result.ValueKind != JsonValueKind.Object))
                throw new JsonException("Invalid recording result ledger entry.");

            var list = document.RootElement.Deserialize<List<StoredRecordingResult>>(JsonOptions)
                ?? throw new JsonException("Invalid recording result ledger.");
            if (list.Any(row => string.IsNullOrWhiteSpace(row.PublicResult.ReservationId)))
                throw new JsonException("Recording result ledger entry has no reservation ID.");

            var loaded = list
                .GroupBy(row => row.PublicResult.ReservationId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);

            log.Add("RECORDING_RESULT_STORE_LOAD", "RecordingResultStore",
                $"result=OK count={loaded.Count} rule=recording_result_store_contract");
            return loaded;
        }
        catch (FileNotFoundException) when (allowMissing)
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
        catch (DirectoryNotFoundException) when (allowMissing)
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            loadFailed = true;
            log.Add("RECORDING_RESULT_STORE_LOAD", "RecordingResultStore",
                $"result=FAILED filePreserved=True action=do_not_overwrite reason={LogTextContract.SanitizePersistedError(ex.Message)} rule=recording_result_store_contract");
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }


    private static bool IsRetiredResultEntry(JsonElement entry)
        => entry.ValueKind == JsonValueKind.Object
            && !entry.TryGetProperty(nameof(StoredRecordingResult.PublicResult), out _)
            && entry.TryGetProperty(nameof(TvAirRecordingResultDto.ReservationId), out var reservationId)
            && reservationId.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(reservationId.GetString())
            && entry.TryGetProperty(nameof(TvAirRecordingResultDto.ResultFinalized), out var finalized)
            && finalized.ValueKind is JsonValueKind.True or JsonValueKind.False;

    internal static bool IsSameRecordingOccurrence(TvAirRecordingResultDto existing, TvAirRecordingResultDto incoming)
    {
        if (!string.Equals(existing.ReservationId, incoming.ReservationId, StringComparison.OrdinalIgnoreCase))
            return false;
        if (existing.ScheduledStartTime.ToUniversalTime() != incoming.ScheduledStartTime.ToUniversalTime())
            return false;
        if (existing.NetworkId != incoming.NetworkId
            || existing.TransportStreamId != incoming.TransportStreamId
            || existing.ServiceId != incoming.ServiceId
            || existing.EventId != incoming.EventId)
            return false;

        // EventId=0 reservations have no broadcast-event identity, so include the committed title as
        // the remaining occurrence discriminator. FilePath is deliberately not part of identity: the
        // same recording occurrence may only learn its final path late in the lifecycle, and a path
        // change must never weaken finalize-once protection.
        if (existing.EventId == 0
            && !string.Equals(existing.EventTitle, incoming.EventTitle, StringComparison.Ordinal))
            return false;

        return true;
    }

    private static string SanitizePath(string? value)
        => string.IsNullOrWhiteSpace(value) ? "-" : LogTextContract.SanitizePersistedError(value);


    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };
}

public sealed record RecordedProgramText(string? Summary, string? Detail, string? ExtendedItems)
{
    internal static RecordedProgramText? Capture(Reservation row, TvAirRecordingResultDto result,
        TvAIr.Epg.Projection.ProjectedProgramEvent? program)
    {
        // Compare the committed programme interval, never the physical file or its margins.
        if (program is null || program.IsTimelineFragment || !result.ResultFinalized ||
            row.EventId == 0 || row.ServiceId == 0 || row.NetworkId == 0 || row.TransportStreamId == 0 ||
            program.NetworkId != row.NetworkId || program.TransportStreamId != row.TransportStreamId ||
            program.ServiceId != row.ServiceId || program.EventId != row.EventId ||
            program.Start != row.StartTime || program.End != row.EndTime || program.End <= program.Start ||
            result.NetworkId != row.NetworkId || result.TransportStreamId != row.TransportStreamId ||
            result.ServiceId != row.ServiceId || result.EventId != row.EventId)
            return null;
        static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
        return new(Text(program.ShortText), Text(program.ExtendedText), Text(program.ExtendedItems));
    }
}

public sealed class StoredRecordingResult
{
    // Zero is reserved for pre-1.1.50 entries. The legacy chronological JSON order stays intact.
    public long ArchiveSequence { get; set; }
    public RecordedProgramText? ProgramText { get; set; }
    public TvAirRecordingResultDto PublicResult { get; set; } = new();
    public RecordingTerminationEvidence? TerminationEvidence { get; set; }
}

public sealed class RecordingTerminationEvidence
{
    public string RecordingRecoveryChainId { get; set; } = string.Empty;
    public string PowerResumeCycleId { get; set; } = string.Empty;
    public string TerminationReason { get; set; } = string.Empty;
    public int WorkerProcessId { get; set; }
    public DateTime? WorkerProcessStartedAt { get; set; }
    public DateTime? WorkerProcessObservedEndedAt { get; set; }
    public int? WorkerExitCode { get; set; }
    public string WorkerIdentityResult { get; set; } = string.Empty;
    public DateTime? LastFileGrowthAt { get; set; }
    public long LastObservedFileSize { get; set; } = -1;
    public DateTime? StopRequestedAt { get; set; }
    public string StopRequestResult { get; set; } = string.Empty;
    public string ResultFileState { get; set; } = string.Empty;
    public string TransportStreamValidation { get; set; } = string.Empty;
    public string LeaseReleaseResult { get; set; } = string.Empty;
    public string RegistryReleaseResult { get; set; } = string.Empty;
    public string TunerStateAfterRelease { get; set; } = string.Empty;
    public string RecoveryReservationResult { get; set; } = string.Empty;

    public IReadOnlyDictionary<string, string> ToDetails()
    {
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["recordingRecoveryChainId"] = RecordingRecoveryChainId,
            ["powerResumeCycleId"] = PowerResumeCycleId,
            ["interruptionReason"] = TerminationReason,
            ["workerIdentityResult"] = WorkerIdentityResult,
            ["workerProcessId"] = WorkerProcessId > 0 ? WorkerProcessId.ToString() : string.Empty,
            ["workerProcessStartedAt"] = WorkerProcessStartedAt?.ToString("O") ?? string.Empty,
            ["workerProcessObservedEndedAt"] = WorkerProcessObservedEndedAt?.ToString("O") ?? string.Empty,
            ["workerExitCode"] = WorkerExitCode?.ToString() ?? string.Empty,
            ["lastFileGrowthAt"] = LastFileGrowthAt?.ToString("O") ?? string.Empty,
            ["lastObservedFileSize"] = LastObservedFileSize >= 0 ? LastObservedFileSize.ToString() : string.Empty,
            ["stopRequestedAt"] = StopRequestedAt?.ToString("O") ?? string.Empty,
            ["stopRequestResult"] = StopRequestResult,
            ["resultFileState"] = ResultFileState,
            ["transportStreamValidation"] = TransportStreamValidation,
            ["leaseReleaseResult"] = LeaseReleaseResult,
            ["registryReleaseResult"] = RegistryReleaseResult,
            ["tunerStateAfterRelease"] = TunerStateAfterRelease,
            ["recoveryReservationResult"] = RecoveryReservationResult
        };
    }
}
