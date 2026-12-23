using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using FolderAtlas.Core.Win32;
using Microsoft.Data.Sqlite;
using static FolderAtlas.Core.Win32.WindowsPathHelper;

namespace FolderAtlas.Core.Storage;

public sealed class SqliteNoteRepository : INoteRepository, IAiRecordRepository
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
            databasePath = Path.Combine(local, "FolderAtlas", "user.db");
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
        if (version > 2) throw new InvalidDataException("備註資料庫版本較新，請更新程式。");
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
        string providerLabel, string modelName, string promptText, string responseText) => Run(cmd =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(responseText);
        // An AI write never changes an existing item's path, identity or timestamps.
        BindItem(cmd, Normalize(rawPath), itemType, null);
        cmd.Parameters.AddWithValue("$source", sourceMode.ToString());
        cmd.Parameters.AddWithValue("$provider", providerLabel);
        cmd.Parameters.AddWithValue("$model", modelName);
        cmd.Parameters.AddWithValue("$prompt", promptText);
        cmd.Parameters.AddWithValue("$response", responseText);
        cmd.CommandText = """
            INSERT INTO items(normalized_path,path_key,item_type,display_name,created_at,updated_at)
              VALUES($path,$key,$type,$name,$now,$now) ON CONFLICT(path_key) DO NOTHING;
            INSERT INTO ai_records(item_id,source_mode,provider_label,model_name,prompt_text,response_text,updated_at)
              VALUES((SELECT id FROM items WHERE path_key=$key),$source,$provider,$model,$prompt,$response,$now)
            ON CONFLICT(item_id) DO UPDATE SET source_mode=$source, provider_label=$provider, model_name=$model,
                prompt_text=$prompt, response_text=$response, updated_at=$now;
            """;
        cmd.ExecuteNonQuery();
        return ReadAiRecords(cmd, "i.path_key=$key").Single();
    }, true);

    private static List<AiRecord> ReadAiRecords(SqliteCommand cmd, string criteria)
    {
        cmd.CommandText = """
            SELECT i.id,i.path_key,a.source_mode,a.provider_label,a.model_name,a.prompt_text,a.response_text,a.updated_at
            FROM items i JOIN ai_records a ON i.id=a.item_id WHERE
            """ + " " + criteria;
        using var reader = cmd.ExecuteReader();
        var records = new List<AiRecord>();
        while (reader.Read())
            records.Add(new(reader.GetInt64(0), reader.GetString(1), Enum.Parse<AiSourceMode>(reader.GetString(2)),
                reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetString(6),
                DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture)));
        return records;
    }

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
