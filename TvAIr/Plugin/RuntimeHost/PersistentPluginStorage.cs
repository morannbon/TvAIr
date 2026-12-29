using System.Text.Json;
using TvAIr.Core;
using TvAIrPlugin.Runtime;
using TvAIrPlugin.Storage;

namespace TvAIr.Plugin.RuntimeHost;

internal sealed class PersistentPluginStorage : ITvAirPluginStorageApi
{
    private sealed class StoredEntry
    {
        public JsonElement Value { get; set; }
        public long Revision { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
    }
    private sealed class StoreDocument
    {
        public int FormatVersion { get; set; } = 1;
        public Dictionary<string, Dictionary<string, StoredEntry>> Namespaces { get; set; } = new(StringComparer.Ordinal);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _gate = new();
    private readonly string _pluginId;
    private readonly string _dataDirectory;
    private readonly string _filePath;
    private readonly LogRepository _log;

    public PersistentPluginStorage(string pluginId, string dataDirectory, LogRepository log)
    {
        _pluginId = pluginId;
        _dataDirectory = Path.GetFullPath(dataDirectory);
        _log = log;
        var directory = Path.Combine(dataDirectory, "PluginStorage");
        Directory.CreateDirectory(directory);
        _filePath = Path.Combine(directory, _pluginId + ".json");
    }

    // Scope tokens to this owner instance. No persisted revision is a cache identity.
    private readonly Dictionary<(string Namespace, string Key), string> _tokens = new();
    private FileStamp? _stamp;
    private ((string Namespace, string Key) Key, StoredEntry Entry)? _lastSmallWrite;

    private readonly record struct FileStamp(ulong Volume, Guid Id, long Changed, long Written, long Length);
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct FileId { public ulong Volume; public Guid Id; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct BasicInfo { public long Created, Accessed, Written, Changed; public uint Attributes, Padding; }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool ReadFileId(Microsoft.Win32.SafeHandles.SafeFileHandle h, int kind, out FileId id, int size);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool ReadBasicInfo(Microsoft.Win32.SafeHandles.SafeFileHandle h, int kind, out BasicInfo info, int size);

    private static FileStamp? Stamp(Microsoft.Win32.SafeHandles.SafeFileHandle h)
    {
        // FileIdInfo and FileBasicInfo. Unavailable metadata forces a full read.
        if (!ReadFileId(h, 18, out var id, 24) || id.Id == Guid.Empty ||
            !ReadBasicInfo(h, 0, out var info, 40) || info.Changed <= 0) return null;
        return new(id.Volume, id.Id, info.Changed, info.Written, RandomAccess.GetLength(h));
    }

    private static Microsoft.Win32.SafeHandles.SafeFileHandle? TrackPrepared(string path)
    {
        try { return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private void Observe(FileStamp? stamp)
    {
        if (stamp is null || stamp != _stamp)
        {
            _tokens.Clear();
            _lastSmallWrite = null;
            _stamp = stamp;
        }
    }

    public StorageReadResult<PluginStorageEntry> GetIfChanged(string @namespace, string key, string? token)
    {
        if (!TryValidate(@namespace, key, out _))
            return new(StorageReadStatus.Failed, ErrorCode: TvAirErrorCode.InvalidRequest);
        lock (_gate)
        {
            var address = (@namespace, key);
            try
            {
                using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                Observe(Stamp(stream.SafeFileHandle));
                if (token is not null && _tokens.TryGetValue(address, out var known) && known == token)
                    return new(StorageReadStatus.Unchanged);

                StoredEntry entry;
                if (_lastSmallWrite is { } recent && recent.Key == address)
                    entry = recent.Entry;
                else
                {
                    var loaded = Parse(stream);
                    if (!loaded.Succeeded)
                        return new(StorageReadStatus.Failed, ErrorCode: TvAirErrorCode.InternalError);
                    if (!loaded.Value!.Namespaces.TryGetValue(@namespace, out var section) ||
                        !section.TryGetValue(key, out var found))
                        return new(StorageReadStatus.NotFound);
                    if (found is null || found.Value.ValueKind == JsonValueKind.Undefined)
                        return new(StorageReadStatus.Failed, ErrorCode: TvAirErrorCode.InternalError);
                    entry = found;
                }
                var value = ToPublic(@namespace, key, entry);
                if (!_tokens.TryGetValue(address, out var current))
                    _tokens[address] = current = Guid.NewGuid().ToString("N");
                return new(StorageReadStatus.Changed, value, current);
            }
            catch (FileNotFoundException)
            {
                Observe(null);
                return new(StorageReadStatus.NotFound);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Observe(null);
                return new(StorageReadStatus.Failed, ErrorCode: TvAirErrorCode.InternalError);
            }
        }
    }

    public TvAirOperationResult<PluginStorageEntry> Get(string @namespace, string key)
    {
        if (!TryValidate(@namespace, key, out var error)) return TvAirOperationResult<PluginStorageEntry>.Fail(TvAirErrorCode.InvalidRequest, error);
        lock (_gate)
        {
            var loaded = Load();
            if (!loaded.Succeeded) return TvAirOperationResult<PluginStorageEntry>.Fail(loaded.Error?.Code ?? TvAirErrorCode.InternalError, loaded.Error?.Message ?? "Storage operation failed.");
            if (!loaded.Value!.Namespaces.TryGetValue(@namespace, out var section) || !section.TryGetValue(key, out var entry))
                return TvAirOperationResult<PluginStorageEntry>.Fail(TvAirErrorCode.EntityNotFound, "Storage value was not found.");
            return TvAirOperationResult<PluginStorageEntry>.Ok(ToPublic(@namespace, key, entry));
        }
    }

    public TvAirOperationResult<PluginStorageEntry> Set(string @namespace, string key, object? value, long? expectedRevision = null)
    {
        if (!TryValidate(@namespace, key, out var error)) return TvAirOperationResult<PluginStorageEntry>.Fail(TvAirErrorCode.InvalidRequest, error);
        lock (_gate)
        {
            var loaded = Load();
            if (!loaded.Succeeded) return TvAirOperationResult<PluginStorageEntry>.Fail(loaded.Error?.Code ?? TvAirErrorCode.InternalError, loaded.Error?.Message ?? "Storage operation failed.");
            var document = loaded.Value!;
            if (!document.Namespaces.TryGetValue(@namespace, out var section)) document.Namespaces[@namespace] = section = new Dictionary<string, StoredEntry>(StringComparer.Ordinal);
            var currentRevision = section.TryGetValue(key, out var current) ? current.Revision : 0;
            if (expectedRevision.HasValue && expectedRevision.Value != currentRevision)
                return TvAirOperationResult<PluginStorageEntry>.Fail(TvAirErrorCode.RevisionConflict, "Storage revision did not match.");
            JsonElement serialized;
            try { serialized = JsonSerializer.SerializeToElement(value, JsonOptions); }
            catch (Exception ex) { return TvAirOperationResult<PluginStorageEntry>.Fail(TvAirErrorCode.InvalidRequest, "Storage value could not be serialized: " + ex.Message); }
            var entry = new StoredEntry { Value = serialized, Revision = checked(currentRevision + 1), UpdatedAt = DateTimeOffset.UtcNow };
            section[key] = entry;
            var saved = Save(document, (@namespace, key), value is string { Length: <= 2048 });
            if (!saved.Succeeded) return TvAirOperationResult<PluginStorageEntry>.Fail(saved.Error?.Code ?? TvAirErrorCode.InternalError, saved.Error?.Message ?? "Storage operation failed.");
            return TvAirOperationResult<PluginStorageEntry>.Ok(ToPublic(@namespace, key, entry));
        }
    }


    public TvAirOperationResult<PluginStorageImportResult> ImportJsonFileOnce(string @namespace, string key, string legacyFileName)
    {
        if (!TryValidate(@namespace, key, out var error))
            return TvAirOperationResult<PluginStorageImportResult>.Fail(TvAirErrorCode.InvalidRequest, error);
        if (!TryResolveLegacyJsonFile(legacyFileName, out var legacyPath, out error))
            return TvAirOperationResult<PluginStorageImportResult>.Fail(TvAirErrorCode.InvalidRequest, error);

        lock (_gate)
        {
            var loaded = Load();
            if (!loaded.Succeeded)
                return TvAirOperationResult<PluginStorageImportResult>.Fail(loaded.Error?.Code ?? TvAirErrorCode.InternalError, loaded.Error?.Message ?? "Storage operation failed.");

            var document = loaded.Value!;
            if (document.Namespaces.TryGetValue(@namespace, out var existingSection) && existingSection.TryGetValue(key, out var existing))
            {
                return TvAirOperationResult<PluginStorageImportResult>.Ok(new PluginStorageImportResult(
                    "targetAlreadyExists", false, File.Exists(legacyPath), true, ToPublic(@namespace, key, existing)));
            }

            if (!File.Exists(legacyPath))
            {
                return TvAirOperationResult<PluginStorageImportResult>.Ok(new PluginStorageImportResult(
                    "sourceNotFound", false, false, false, null));
            }

            JsonElement importedValue;
            try
            {
                using var stream = new FileStream(legacyPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var json = JsonDocument.Parse(stream);
                importedValue = json.RootElement.Clone();
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                _log.Add("PLUGIN_STORAGE", _pluginId, $"result=LEGACY_JSON_INVALID file={Path.GetFileName(legacyPath)} error={ex.GetType().Name} rule=plugin_storage_import_once");
                return TvAirOperationResult<PluginStorageImportResult>.Ok(new PluginStorageImportResult(
                    "sourceInvalid", false, true, false, null));
            }

            if (!document.Namespaces.TryGetValue(@namespace, out var section))
                document.Namespaces[@namespace] = section = new Dictionary<string, StoredEntry>(StringComparer.Ordinal);

            var entry = new StoredEntry
            {
                Value = importedValue,
                Revision = 1,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            section[key] = entry;

            var saved = Save(document, (@namespace, key));
            if (!saved.Succeeded)
                return TvAirOperationResult<PluginStorageImportResult>.Fail(saved.Error?.Code ?? TvAirErrorCode.InternalError, saved.Error?.Message ?? "Storage operation failed.");

            _log.Add("PLUGIN_STORAGE", _pluginId, $"result=LEGACY_JSON_IMPORTED file={Path.GetFileName(legacyPath)} namespace={@namespace} key={key} rule=plugin_storage_import_once");
            return TvAirOperationResult<PluginStorageImportResult>.Ok(new PluginStorageImportResult(
                "imported", true, true, false, ToPublic(@namespace, key, entry)));
        }
    }


    public TvAirOperationResult Delete(string @namespace, string key, long? expectedRevision = null)
    {
        if (!TryValidate(@namespace, key, out var error)) return TvAirOperationResult.Fail(TvAirErrorCode.InvalidRequest, error);
        lock (_gate)
        {
            var loaded = Load();
            if (!loaded.Succeeded) return TvAirOperationResult.Fail(loaded.Error?.Code ?? TvAirErrorCode.InternalError, loaded.Error?.Message ?? "Storage operation failed.");
            var document = loaded.Value!;
            if (!document.Namespaces.TryGetValue(@namespace, out var section) || !section.TryGetValue(key, out var current))
                return TvAirOperationResult.Fail(TvAirErrorCode.EntityNotFound, "Storage value was not found.");
            if (expectedRevision.HasValue && expectedRevision.Value != current.Revision)
                return TvAirOperationResult.Fail(TvAirErrorCode.RevisionConflict, "Storage revision did not match.");
            section.Remove(key);
            if (section.Count == 0) document.Namespaces.Remove(@namespace);
            return Save(document, (@namespace, key));
        }
    }

    public bool Exists(string @namespace, string key) => Get(@namespace, key).Succeeded;

    public IReadOnlyList<string> ListKeys(string @namespace)
    {
        if (string.IsNullOrWhiteSpace(@namespace)) return Array.Empty<string>();
        lock (_gate)
        {
            var loaded = Load();
            if (!loaded.Succeeded || !loaded.Value!.Namespaces.TryGetValue(@namespace, out var section)) return Array.Empty<string>();
            return section.Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }
    }

    private TvAirOperationResult<StoreDocument> Load()
    {
        if (!File.Exists(_filePath)) { Observe(null); return TvAirOperationResult<StoreDocument>.Ok(new StoreDocument()); }
        try
        {
            using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (_stamp is not null) Observe(Stamp(stream.SafeFileHandle));
            return Parse(stream);
        }
        catch (Exception ex)
        {
            return ReadError(ex);
        }
    }

    private TvAirOperationResult<StoreDocument> Parse(Stream stream)
    {
        try
        {
            var document = JsonSerializer.Deserialize<StoreDocument>(stream, JsonOptions);
            if (document is null || document.FormatVersion != 1 || document.Namespaces?.Values.Any(v => v is null) == true)
                return TvAirOperationResult<StoreDocument>.Fail(TvAirErrorCode.InternalError, "Plugin storage format is invalid.");
            document.Namespaces ??= new Dictionary<string, Dictionary<string, StoredEntry>>(StringComparer.Ordinal);
            return TvAirOperationResult<StoreDocument>.Ok(document);
        }
        catch (Exception ex)
        {
            return ReadError(ex);
        }
    }

    private TvAirOperationResult<StoreDocument> ReadError(Exception ex)
    {
        Observe(null);
        _log.Add("PLUGIN_STORAGE", _pluginId, $"result=CORRUPT_READ_BLOCKED file={Path.GetFileName(_filePath)} error={ex.GetType().Name} rule=plugin_storage_persistence_contract");
        return TvAirOperationResult<StoreDocument>.Fail(TvAirErrorCode.InternalError, "Plugin storage is unreadable; no data was overwritten.");
    }

    private TvAirOperationResult Save(StoreDocument document, (string Namespace, string Key) address, bool cacheSmall = false)
    {
        var temp = _filePath + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(stream, document, JsonOptions);
                stream.Flush(true);
            }
            // Follow the prepared file through the atomic rename. No external writer can
            // modify its contents before we associate the remaining tokens with it.
            using var prepared = _stamp is null ? null :
                TrackPrepared(temp);
            if (File.Exists(_filePath))
            {
                try
                {
                    File.Replace(temp, _filePath, null, true);
                }
                catch (IOException)
                {
                    // File.Replace can fail on valid Windows file systems or when the destination
                    // was created without replacement metadata. A same-directory overwrite move
                    // still keeps the prepared file on the same volume and replaces only after the
                    // JSON has been fully flushed.
                    File.Move(temp, _filePath, true);
                }
                catch (PlatformNotSupportedException)
                {
                    File.Move(temp, _filePath, true);
                }
            }
            else
            {
                File.Move(temp, _filePath);
            }
            _tokens.Remove(address);
            _lastSmallWrite = null;
            try
            {
                _stamp = prepared is null ? null : Stamp(prepared);
                if (_stamp is null) Observe(null);
                else if (document.Namespaces.TryGetValue(address.Namespace, out var section) &&
                    section.TryGetValue(address.Key, out var changed) && cacheSmall)
                    _lastSmallWrite = (address, changed);
            }
            catch (IOException) { Observe(null); }
            return TvAirOperationResult.Ok();
        }
        catch (Exception ex)
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            var detail = ex.Message.Replace('\r', ' ').Replace('\n', ' ');
            _log.Add("PLUGIN_STORAGE", _pluginId, $"result=WRITE_FAILED file={Path.GetFileName(_filePath)} error={ex.GetType().Name} message={detail} rule=plugin_storage_persistence_contract");
            return TvAirOperationResult.Fail(TvAirErrorCode.InternalError, "Plugin storage could not be written atomically.");
        }
    }

    private static PluginStorageEntry ToPublic(string ns, string key, StoredEntry entry)
        => new(ns, key, entry.Value.Clone(), entry.Revision, entry.UpdatedAt);



    private bool TryResolveLegacyJsonFile(string legacyFileName, out string path, out string error)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(legacyFileName) || legacyFileName.Length > 255)
        {
            error = "Legacy JSON file name is required and must be 255 characters or fewer.";
            return false;
        }
        if (Path.IsPathRooted(legacyFileName) || !string.Equals(Path.GetFileName(legacyFileName), legacyFileName, StringComparison.Ordinal) ||
            legacyFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !string.Equals(Path.GetExtension(legacyFileName), ".json", StringComparison.OrdinalIgnoreCase))
        {
            error = "Legacy JSON source must be a JSON file name directly under the TvAIr data directory.";
            return false;
        }
        path = Path.GetFullPath(Path.Combine(_dataDirectory, legacyFileName));
        var root = _dataDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            path = string.Empty;
            error = "Legacy JSON source is outside the TvAIr data directory.";
            return false;
        }
        error = string.Empty;
        return true;
    }

    private static bool TryValidate(string ns, string key, out string error)
    {
        if (string.IsNullOrWhiteSpace(ns) || ns.Length > 128) { error = "Storage namespace is required and must be 128 characters or fewer."; return false; }
        if (string.IsNullOrWhiteSpace(key) || key.Length > 256) { error = "Storage key is required and must be 256 characters or fewer."; return false; }
        error = string.Empty; return true;
    }

}
