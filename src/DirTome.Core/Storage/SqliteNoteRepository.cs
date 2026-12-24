using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using DirTome.Core.Rules;
using DirTome.Core.Win32;
using Microsoft.Data.Sqlite;
using static DirTome.Core.Win32.WindowsPathHelper;

namespace DirTome.Core.Storage;

public sealed class SqliteNoteRepository : INoteRepository, IAiRecordRepository, IOperationLogRepository
{
    private const string SelectNotes = """
        SELECT i.id, i.normalized_path, i.path_key, i.item_type, i.display_name,
               n.note_text, n.tags_json, n.updated_at, i.ntfs_volume_serial, i.ntfs_file_id
        FROM items AS i JOIN user_notes AS n ON i.id = n.item_id
        """;
    private static readonly JsonSerializerOptions TagJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly string _connectionString;

    public string DatabasePath { get; }
    public string DataDirectory => Path.GetDirectoryName(DatabasePath)!;

    public SqliteNoteRepository(string? databasePath = null)
    {
        if (databasePath is null)
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!Path.IsPathFullyQualified(local)) throw new IOException("找不到本機應用程式資料夾。");
            databasePath = Path.Combine(local, "DirTome", "user.db");
        }
        DatabasePath = Path.GetFullPath(databasePath);
        Win32FileMetadata.EnsureNoReparseOrCloud(DatabasePath);
        Directory.CreateDirectory(DataDirectory);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath, ForeignKeys = true, Pooling = false
        }.ToString();
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL";
        if (!string.Equals(cmd.ExecuteScalar() as string, "wal", StringComparison.OrdinalIgnoreCase))
            throw new IOException("無法啟用備註資料庫的 WAL 模式。");
        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        cmd.CommandText = "PRAGMA user_version";
        var version = (long)cmd.ExecuteScalar()!;
        if (version > 5) throw new InvalidDataException("備註資料庫版本較新，請更新程式。");
        if (version == 0)
        {
            cmd.CommandText = """
                CREATE TABLE items (
                    id INTEGER PRIMARY KEY,
                    normalized_path TEXT NOT NULL,
                    path_key TEXT NOT NULL UNIQUE,
                    item_type TEXT NOT NULL CHECK(item_type IN ('File','Folder')),
                    display_name TEXT NOT NULL,
                    ntfs_volume_serial INTEGER,
                    ntfs_file_id INTEGER,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                CREATE TABLE user_notes (
                    item_id INTEGER PRIMARY KEY REFERENCES items(id) ON DELETE CASCADE,
                    note_text TEXT NOT NULL,
                    tags_json TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                PRAGMA user_version=1;
                """;
            cmd.ExecuteNonQuery();
        }
        if (version < 2)
        {
            cmd.CommandText = """
                CREATE TABLE ai_records (
                    item_id INTEGER PRIMARY KEY REFERENCES items(id) ON DELETE CASCADE,
                    source_mode TEXT NOT NULL CHECK(source_mode IN ('ManualPaste','OpenAiCompatible','Ollama')),
                    provider_label TEXT NOT NULL DEFAULT '',
                    model_name TEXT NOT NULL DEFAULT '',
                    prompt_text TEXT NOT NULL DEFAULT '',
                    response_text TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                PRAGMA user_version=2;
                """;
            cmd.ExecuteNonQuery();
        }
        if (version < 3)
        {
            // Keep the path as it was at confirmation, even after a note is rebound or removed.
            cmd.CommandText = """
                CREATE TABLE operation_logs (
                    id INTEGER PRIMARY KEY,
                    operation_type TEXT NOT NULL,
                    target_path TEXT NOT NULL,
                    item_type TEXT NOT NULL CHECK(item_type IN ('File','Folder')),
                    safety_light TEXT NOT NULL CHECK(safety_light IN ('Green','Yellow','White','Red')),
                    had_user_note INTEGER NOT NULL CHECK(had_user_note IN (0,1)),
                    status TEXT NOT NULL CHECK(status IN ('started','succeeded','aborted','failed')),
                    error_code TEXT,
                    message TEXT,
                    created_at TEXT NOT NULL,
                    completed_at TEXT
                );
                CREATE INDEX operation_logs_recent ON operation_logs(created_at DESC, id DESC);
                PRAGMA user_version=3;
                """;
            cmd.ExecuteNonQuery();
        }
        if (version < 4)
        {
            cmd.CommandText = """
                CREATE TABLE ai_records_v4 (
                    item_id INTEGER PRIMARY KEY REFERENCES items(id) ON DELETE CASCADE,
                    source_mode TEXT NOT NULL CHECK(source_mode IN ('ManualPaste','OpenAiCompatible','Ollama','LocalAgent')),
                    provider_label TEXT NOT NULL DEFAULT '',
                    model_name TEXT NOT NULL DEFAULT '',
                    prompt_text TEXT NOT NULL DEFAULT '',
                    response_text TEXT NOT NULL,
                    updated_at TEXT NOT NULL
                );
                INSERT INTO ai_records_v4(item_id,source_mode,provider_label,model_name,prompt_text,response_text,updated_at)
                  SELECT item_id,source_mode,provider_label,model_name,prompt_text,response_text,updated_at FROM ai_records;
                DROP TABLE ai_records;
                ALTER TABLE ai_records_v4 RENAME TO ai_records;
                PRAGMA user_version=4;
                """;
            cmd.ExecuteNonQuery();
        }
        if (version < 5)
        {
            cmd.CommandText = """
                ALTER TABLE ai_records ADD COLUMN suggested_light TEXT CHECK(suggested_light IS NULL OR suggested_light IN ('Green','Yellow','White','Red'));
                ALTER TABLE ai_records ADD COLUMN prefer_ai_purpose INTEGER NOT NULL DEFAULT 0 CHECK(prefer_ai_purpose IN (0,1));
                ALTER TABLE ai_records ADD COLUMN prefer_ai_light INTEGER NOT NULL DEFAULT 0 CHECK(prefer_ai_light IN (0,1));
                PRAGMA user_version=5;
                """;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    // Microsoft.Data.Sqlite performs synchronous I/O. Keep the whole unit off the WPF thread.
    private Task<T> Run<T>(Func<SqliteCommand, T> work, bool write = false) => Task.Run(() =>
    {
        using var db = Open();
        using var tx = write ? db.BeginTransaction() : null;
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        var result = work(cmd);
        tx?.Commit();
        return result;
    });

    private static string Normalize(string raw) => NormalizePath(raw) is { Length: > 0 } path
        && !string.IsNullOrWhiteSpace(raw) ? path : throw new ArgumentException("無效路徑。", nameof(raw));

    public Task<long> LogOperationStartedAsync(string operationType, string rawPath, AtlasItemType itemType,
        SafetyLight safetyLight, bool hadUserNote) => Run(cmd =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationType);
        cmd.CommandText = """
            INSERT INTO operation_logs(operation_type,target_path,item_type,safety_light,had_user_note,status,created_at)
            VALUES($op,$path,$type,$light,$note,'started',$now) RETURNING id;
            """;
        cmd.Parameters.AddWithValue("$op", operationType);
        cmd.Parameters.AddWithValue("$path", Normalize(rawPath));
        cmd.Parameters.AddWithValue("$type", itemType.ToString());
        cmd.Parameters.AddWithValue("$light", safetyLight.ToString());
        cmd.Parameters.AddWithValue("$note", hadUserNote);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        return (long)cmd.ExecuteScalar()!;
    }, write: true);

    public Task CompleteOperationLogAsync(long logId, OperationLogStatus status, string? errorCode = null,
        string? message = null) => Run(cmd =>
    {
        if (status == OperationLogStatus.Started || !Enum.IsDefined(status))
            throw new ArgumentOutOfRangeException(nameof(status));
        cmd.CommandText = """
            UPDATE operation_logs SET status=$status, error_code=$code, message=$message, completed_at=$now
            WHERE id=$id AND status='started';
            """;
        cmd.Parameters.AddWithValue("$id", logId);
        cmd.Parameters.AddWithValue("$status", status.ToString().ToLowerInvariant());
        cmd.Parameters.AddWithValue("$code", (object?)errorCode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$message", (object?)message ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("找不到待完成的操作紀錄。");
        return true;
    }, write: true);

    public Task<IReadOnlyList<OperationLogEntry>> GetRecentOperationLogsAsync(int limit = 50) =>
        Run<IReadOnlyList<OperationLogEntry>>(cmd =>
        {
            ArgumentOutOfRangeException.ThrowIfNegative(limit);
            cmd.CommandText = """
                SELECT id,operation_type,target_path,item_type,safety_light,had_user_note,status,error_code,message,
                       created_at,completed_at FROM operation_logs ORDER BY created_at DESC, id DESC LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$limit", limit);
            using var reader = cmd.ExecuteReader();
            var logs = new List<OperationLogEntry>();
            while (reader.Read())
                logs.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                    Enum.Parse<AtlasItemType>(reader.GetString(3)), Enum.Parse<SafetyLight>(reader.GetString(4)),
                    reader.GetBoolean(5), Enum.Parse<OperationLogStatus>(reader.GetString(6), ignoreCase: true),
                    reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                    DateTimeOffset.Parse(reader.GetString(9), CultureInfo.InvariantCulture),
                    reader.IsDBNull(10) ? null : DateTimeOffset.Parse(reader.GetString(10), CultureInfo.InvariantCulture)));
            return logs;
        });

    private static void BindItem(SqliteCommand cmd, string path, AtlasItemType type, FolderIdentity? identity)
    {
        cmd.Parameters.AddWithValue("$path", path);
        cmd.Parameters.AddWithValue("$key", PathKey(path));
        cmd.Parameters.AddWithValue("$type", type.ToString());
        cmd.Parameters.AddWithValue("$name", DisplayName(path));
        cmd.Parameters.AddWithValue("$serial", identity is { } id ? (long)id.VolumeSerial : DBNull.Value);
        cmd.Parameters.AddWithValue("$file", identity is { } folder ? unchecked((long)folder.FileId) : DBNull.Value);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
    }

    public Task<NotedItem?> UpsertNoteAsync(string rawPath, AtlasItemType itemType, string noteText, IEnumerable<string> tags)
    {
        var path = Normalize(rawPath);
        var cleanTags = tags.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (string.IsNullOrWhiteSpace(noteText) && cleanTags.Length == 0)
            return Run<NotedItem?>(cmd =>
            {
                DeleteAndPrune(cmd, path, deleteAi: false);
                return null;
            }, true);

        return SaveAsync(path, itemType, noteText, cleanTags);
    }

    private async Task<NotedItem?> SaveAsync(string path, AtlasItemType type, string text, string[] tags)
    {
        var identity = type == AtlasItemType.Folder
            ? await Task.Run(() => Win32FileMetadata.TryGetFolderIdentity(path)).ConfigureAwait(false) : null;
        return await Run(cmd =>
        {
            BindItem(cmd, path, type, identity);
            cmd.Parameters.AddWithValue("$note", text);
            cmd.Parameters.AddWithValue("$tags", JsonSerializer.Serialize(tags, TagJson));
            cmd.CommandText = """
                INSERT INTO items(normalized_path,path_key,item_type,display_name,ntfs_volume_serial,ntfs_file_id,created_at,updated_at)
                  VALUES($path,$key,$type,$name,$serial,$file,$now,$now)
                ON CONFLICT(path_key) DO UPDATE SET normalized_path=$path, item_type=$type, display_name=$name,
                  ntfs_volume_serial=$serial, ntfs_file_id=$file, updated_at=$now;
                INSERT INTO user_notes(item_id,note_text,tags_json,updated_at)
                  VALUES((SELECT id FROM items WHERE path_key=$key),$note,$tags,$now)
                ON CONFLICT(item_id) DO UPDATE SET note_text=$note, tags_json=$tags, updated_at=$now;
                """;
            cmd.ExecuteNonQuery();
            return ReadNotes(cmd, "WHERE i.path_key=$key").Single();
        }, true).ConfigureAwait(false);
    }

    private static List<NotedItem> ReadNotes(SqliteCommand cmd, string criteria)
    {
        cmd.CommandText = SelectNotes + " " + criteria;
        using var reader = cmd.ExecuteReader();
        var notes = new List<NotedItem>();
        while (reader.Read())
        {
            notes.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                Enum.Parse<AtlasItemType>(reader.GetString(3)), reader.GetString(4), reader.GetString(5),
                JsonSerializer.Deserialize<string[]>(reader.GetString(6)) ?? [],
                DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture),
                reader.IsDBNull(8) ? null : (uint)reader.GetInt64(8),
                reader.IsDBNull(9) ? null : unchecked((ulong)reader.GetInt64(9))));
        }
        return notes;
    }

    public Task<NotedItem?> GetNoteByPathAsync(string rawPath) => Run(cmd =>
    {
        cmd.Parameters.AddWithValue("$key", PathKey(Normalize(rawPath)));
        return ReadNotes(cmd, "WHERE i.path_key=$key").SingleOrDefault();
    });

    public Task<IReadOnlyDictionary<string, NotedItem>> GetNotesByPathsAsync(IEnumerable<string> paths) =>
        Run<IReadOnlyDictionary<string, NotedItem>>(cmd =>
        {
            var keys = paths.Select(p => PathKey(Normalize(p))).Distinct();
            cmd.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(keys));
            return ReadNotes(cmd, "WHERE i.path_key IN (SELECT value FROM json_each($keys))")
                .ToDictionary(n => n.PathKey, StringComparer.OrdinalIgnoreCase);
        });

    public Task<IReadOnlyList<NotedItem>> SearchNotesAsync(string? query, string? tagFilter) =>
        Run<IReadOnlyList<NotedItem>>(cmd =>
        {
            var escaped = query?.Trim().Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
            cmd.Parameters.AddWithValue("$q", string.IsNullOrEmpty(escaped) ? DBNull.Value : $"%{escaped}%");
            cmd.Parameters.AddWithValue("$tag", string.IsNullOrWhiteSpace(tagFilter) ? DBNull.Value : tagFilter.Trim());
            return ReadNotes(cmd, """
                WHERE ($q IS NULL OR i.display_name LIKE $q ESCAPE '\' OR i.normalized_path LIKE $q ESCAPE '\'
                       OR n.note_text LIKE $q ESCAPE '\' OR n.tags_json LIKE $q ESCAPE '\'
                       OR EXISTS(SELECT 1 FROM json_each(n.tags_json) WHERE value LIKE $q ESCAPE '\'))
                  AND ($tag IS NULL OR EXISTS(SELECT 1 FROM json_each(n.tags_json) WHERE value = $tag COLLATE NOCASE))
                ORDER BY n.updated_at DESC, i.path_key
                """);
        });

    public Task<IReadOnlyList<TagCount>> GetAllTagsWithCountsAsync() => Run<IReadOnlyList<TagCount>>(cmd =>
    {
        cmd.CommandText = """
            SELECT value, COUNT(*) FROM user_notes, json_each(tags_json)
            GROUP BY value COLLATE NOCASE ORDER BY COUNT(*) DESC, value COLLATE NOCASE
            """;
        using var reader = cmd.ExecuteReader();
        var tags = new List<TagCount>();
        while (reader.Read()) tags.Add(new(reader.GetString(0), reader.GetInt32(1)));
        return tags;
    });

    public Task<IReadOnlyList<NotedItem>> GetAllNotedItemsAsync() => SearchNotesAsync(null, null);

    public async Task<IReadOnlyList<NotedItem>> GetMissingNotedItemsAsync(Func<string, bool> pathExists)
    {
        var notes = await GetAllNotedItemsAsync().ConfigureAwait(false);
        return notes.Where(note => !pathExists(note.NormalizedPath)).ToArray();
    }

    public async Task<RebindResult> RebindItemPathAsync(long itemId, string newRawPath, AtlasItemType newItemType)
    {
        var path = Normalize(newRawPath);
        var identity = newItemType == AtlasItemType.Folder
            ? await Task.Run(() => Win32FileMetadata.TryGetFolderIdentity(path)).ConfigureAwait(false) : null;
        return await Run(cmd =>
        {
            BindItem(cmd, path, newItemType, identity);
            cmd.Parameters.AddWithValue("$id", itemId);
            cmd.CommandText = """
                UPDATE items SET normalized_path=$path, path_key=$key, display_name=$name, item_type=$type,
                    ntfs_volume_serial=$serial, ntfs_file_id=$file, updated_at=$now
                WHERE id=$id
                """;
            try { return cmd.ExecuteNonQuery() == 1 ? RebindResult.Success : RebindResult.NotFound; }
            catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 2067) { return RebindResult.Conflict; }
        }, true).ConfigureAwait(false);
    }

    private static void DeleteAndPrune(SqliteCommand cmd, string path, bool deleteAi)
    {
        cmd.Parameters.AddWithValue("$key", PathKey(path));
        cmd.CommandText = (deleteAi
            ? "DELETE FROM ai_records WHERE item_id=(SELECT id FROM items WHERE path_key=$key);"
            : "DELETE FROM user_notes WHERE item_id=(SELECT id FROM items WHERE path_key=$key);") + """
            DELETE FROM items WHERE path_key=$key
              AND NOT EXISTS (SELECT 1 FROM user_notes WHERE item_id=items.id)
              AND NOT EXISTS (SELECT 1 FROM ai_records WHERE item_id=items.id);
            """;
        cmd.ExecuteNonQuery();
    }

    public Task DeleteAiRecordAsync(string rawPath) => Run(cmd =>
    {
        DeleteAndPrune(cmd, Normalize(rawPath), deleteAi: true);
        return true;
    }, true);

    public Task<AiRecord> SaveAiRecordAsync(string rawPath, AtlasItemType itemType, AiSourceMode sourceMode,
        string providerLabel, string modelName, string promptText, string responseText,
        SafetyLight? suggestedLight = null) => Run(cmd =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(responseText);
        // An AI write never changes an existing item's path, identity or timestamps.
        BindItem(cmd, Normalize(rawPath), itemType, null);
        cmd.Parameters.AddWithValue("$source", sourceMode.ToString());
        cmd.Parameters.AddWithValue("$provider", providerLabel);
        cmd.Parameters.AddWithValue("$model", modelName);
        cmd.Parameters.AddWithValue("$prompt", promptText);
        cmd.Parameters.AddWithValue("$response", responseText);
        cmd.Parameters.AddWithValue("$light", suggestedLight is { } sl ? sl.ToString() : DBNull.Value);
        cmd.CommandText = """
            INSERT INTO items(normalized_path,path_key,item_type,display_name,created_at,updated_at)
              VALUES($path,$key,$type,$name,$now,$now) ON CONFLICT(path_key) DO NOTHING;
            INSERT INTO ai_records(item_id,source_mode,provider_label,model_name,prompt_text,response_text,updated_at,suggested_light)
              VALUES((SELECT id FROM items WHERE path_key=$key),$source,$provider,$model,$prompt,$response,$now,$light)
            ON CONFLICT(item_id) DO UPDATE SET source_mode=$source, provider_label=$provider, model_name=$model,
                prompt_text=$prompt, response_text=$response, updated_at=$now, suggested_light=$light,
                prefer_ai_light=CASE WHEN $light IS NULL THEN 0 ELSE prefer_ai_light END;
            """;
        cmd.ExecuteNonQuery();
        return ReadAiRecords(cmd, "i.path_key=$key").Single();
    }, true);

    public Task<AiRecord?> UpdateAiDisplayPreferencesAsync(string rawPath, bool preferAiPurpose, bool preferAiLight) => Run(cmd =>
    {
        var key = PathKey(Normalize(rawPath));
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$purpose", preferAiPurpose ? 1 : 0);
        cmd.Parameters.AddWithValue("$light", preferAiLight ? 1 : 0);
        cmd.CommandText = """
            UPDATE ai_records SET prefer_ai_purpose=$purpose,
                prefer_ai_light=CASE WHEN suggested_light IS NULL THEN 0 ELSE $light END
            WHERE item_id=(SELECT id FROM items WHERE path_key=$key);
            """;
        if (cmd.ExecuteNonQuery() == 0) return null;
        return ReadAiRecords(cmd, "i.path_key=$key").SingleOrDefault();
    }, true);

    public async Task<IReadOnlyList<AiRecord>> SaveAiRecordsBatchAsync(IEnumerable<AiRecordBatchEntry> entries,
        AiSourceMode sourceMode, string providerLabel, string modelName, string promptText) =>
        await SaveAiRecordsBatchAsync(entries, sourceMode, providerLabel, modelName, promptText, overwriteExisting: true)
            .ConfigureAwait(false);

    public Task<AiRecordBatchResult> SaveAiRecordsBatchAsync(IEnumerable<AiRecordBatchEntry> entries,
        AiSourceMode sourceMode, string providerLabel, string modelName, string promptText, bool overwriteExisting = true) =>
        Run<AiRecordBatchResult>(cmd =>
        {
            // Preserve existing item identity and metadata, including items shared with personal notes.
            const string insert = """
                INSERT INTO items(normalized_path,path_key,item_type,display_name,created_at,updated_at)
                  VALUES($path,$key,$type,$name,$now,$now) ON CONFLICT(path_key) DO NOTHING;
                INSERT INTO ai_records(item_id,source_mode,provider_label,model_name,prompt_text,response_text,updated_at,suggested_light)
                  VALUES((SELECT id FROM items WHERE path_key=$key),$source,$provider,$model,$prompt,$response,$now,$light)
                ON CONFLICT(item_id) DO NOTHING;
                SELECT id FROM items WHERE path_key=$key AND changes()=1;
                """;
            const string update = """
                UPDATE ai_records SET source_mode=$source, provider_label=$provider, model_name=$model,
                  prompt_text=$prompt, response_text=$response, updated_at=$now, suggested_light=$light,
                  prefer_ai_light=CASE WHEN $light IS NULL THEN 0 ELSE prefer_ai_light END
                WHERE item_id=(SELECT id FROM items WHERE path_key=$key) RETURNING item_id;
                """;
            cmd.Parameters.AddWithValue("$source", sourceMode.ToString());
            cmd.Parameters.AddWithValue("$provider", providerLabel);
            cmd.Parameters.AddWithValue("$model", modelName);
            var prompt = cmd.Parameters.Add("$prompt", SqliteType.Text);
            var now = DateTimeOffset.UtcNow;
            cmd.Parameters.AddWithValue("$now", now.ToString("O"));
            var path = cmd.Parameters.Add("$path", SqliteType.Text);
            var key = cmd.Parameters.Add("$key", SqliteType.Text);
            var type = cmd.Parameters.Add("$type", SqliteType.Text);
            var name = cmd.Parameters.Add("$name", SqliteType.Text);
            var response = cmd.Parameters.Add("$response", SqliteType.Text);
            var light = cmd.Parameters.Add("$light", SqliteType.Text);
            var saved = new List<AiRecord>();
            int overwritten = 0;
            foreach (var entry in entries)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(entry.ResponseText);
                var normalized = Normalize(entry.RawPath);
                var pathKey = PathKey(normalized);
                path.Value = normalized;
                key.Value = pathKey;
                type.Value = entry.ItemType.ToString();
                name.Value = DisplayName(normalized);
                response.Value = entry.ResponseText;
                light.Value = entry.SuggestedLight is { } sl ? sl.ToString() : DBNull.Value;
                var context = entry.PromptText ?? promptText;
                prompt.Value = context;
                cmd.CommandText = insert;
                if (cmd.ExecuteScalar() is not long id)
                {
                    if (!overwriteExisting || !entry.AllowOverwrite) continue;
                    cmd.CommandText = update;
                    if (cmd.ExecuteScalar() is not long updatedId) continue;
                    id = updatedId;
                    overwritten++;
                }
                saved.Add(new(id, pathKey, sourceMode, providerLabel, modelName, context, entry.ResponseText, now, entry.SuggestedLight));
            }
            return new(saved, overwritten);
        }, true);

    private static List<AiRecord> ReadAiRecords(SqliteCommand cmd, string criteria)
    {
        cmd.CommandText = """
            SELECT i.id,i.path_key,a.source_mode,a.provider_label,a.model_name,a.prompt_text,a.response_text,a.updated_at,
                   a.suggested_light,a.prefer_ai_purpose,a.prefer_ai_light
            FROM items i JOIN ai_records a ON i.id=a.item_id WHERE
            """ + " " + criteria;
        using var reader = cmd.ExecuteReader();
        var records = new List<AiRecord>();
        while (reader.Read())
            records.Add(new(reader.GetInt64(0), reader.GetString(1), Enum.Parse<AiSourceMode>(reader.GetString(2)),
                reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6),
                DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture),
                reader.IsDBNull(8) ? null : Enum.Parse<SafetyLight>(reader.GetString(8)),
                reader.GetInt64(9) != 0,
                reader.GetInt64(10) != 0));
        return records;
    }

    public Task<IReadOnlySet<string>> GetAiRecordPathKeysUnderFolderAsync(string rootPath) =>
        Run<IReadOnlySet<string>>(cmd =>
        {
            // In SQLite binary order '0' immediately follows '/'. This range uses the path index
            // and treats wildcard characters in folder names literally.
            var root = PathKey(Normalize(rootPath)).TrimEnd('/');
            cmd.CommandText = """
                SELECT i.path_key FROM items i JOIN ai_records a ON a.item_id=i.id
                WHERE i.path_key >= $start AND i.path_key < $end
                """;
            cmd.Parameters.AddWithValue("$start", root + "/");
            cmd.Parameters.AddWithValue("$end", root + "0");
            using var reader = cmd.ExecuteReader();
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read()) keys.Add(reader.GetString(0));
            return keys;
        });

    public Task<AiRecord?> GetAiRecordByPathAsync(string rawPath) => Run(cmd =>
    {
        cmd.Parameters.AddWithValue("$key", PathKey(Normalize(rawPath)));
        return ReadAiRecords(cmd, "i.path_key=$key").SingleOrDefault();
    });

    public Task<IReadOnlyDictionary<string, AiRecord>> GetAiRecordsByPathsAsync(IEnumerable<string> paths) =>
        Run<IReadOnlyDictionary<string, AiRecord>>(cmd =>
        {
            var keys = paths.Select(p => PathKey(Normalize(p))).Distinct();
            cmd.Parameters.AddWithValue("$keys", JsonSerializer.Serialize(keys));
            return ReadAiRecords(cmd, "i.path_key IN (SELECT value FROM json_each($keys))")
                .ToDictionary(record => record.PathKey, StringComparer.OrdinalIgnoreCase);
        });
}
