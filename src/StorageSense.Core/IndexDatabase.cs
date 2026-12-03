using Microsoft.Data.Sqlite;
using System.Globalization;

namespace StorageSense.Core;

public sealed record RootIndexState(
    string Root,
    DateTime ScannedUtc,
    long Files,
    long Bytes,
    long Directories,
    long Errors);

public sealed record CategoryStat(FileCategory Category, long Bytes, long Files);

public sealed record DuplicateCandidateRow(long Size, long Count);

public sealed class IndexDatabase : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly object _gate = new();
    private readonly string _path;

    public IndexDatabase(string? path = null)
    {
        _path = path ?? AppPaths.IndexPath;
        AppPaths.EnsureCreated();
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true
        };
        _connection = new SqliteConnection(builder.ToString());
        _connection.Open();
        Initialize();
    }

    private void Initialize()
    {
        lock (_gate)
        {
            using (var cmd = _connection.CreateCommand())
            {
                cmd.CommandText = """
                    PRAGMA journal_mode=WAL;
                    PRAGMA synchronous=NORMAL;
                    PRAGMA busy_timeout=5000;
                    PRAGMA cache_size=-32768;
                    PRAGMA temp_store=MEMORY;

                    CREATE TABLE IF NOT EXISTS files (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        root TEXT NOT NULL,
                        path TEXT NOT NULL COLLATE NOCASE,
                        dir TEXT NOT NULL COLLATE NOCASE,
                        name TEXT NOT NULL COLLATE NOCASE,
                        ext TEXT COLLATE NOCASE,
                        size INTEGER NOT NULL,
                        ctime INTEGER NOT NULL,
                        mtime INTEGER NOT NULL,
                        attrs INTEGER NOT NULL
                    );
                    CREATE UNIQUE INDEX IF NOT EXISTS ux_files_path ON files(path);
                    CREATE INDEX IF NOT EXISTS ix_files_root ON files(root);
                    CREATE INDEX IF NOT EXISTS ix_files_dir ON files(dir);
                    CREATE INDEX IF NOT EXISTS ix_files_size ON files(size DESC);
                    CREATE INDEX IF NOT EXISTS ix_files_mtime ON files(mtime DESC);

                    CREATE TABLE IF NOT EXISTS dirs (
                        path TEXT PRIMARY KEY COLLATE NOCASE,
                        parent TEXT COLLATE NOCASE,
                        root TEXT NOT NULL COLLATE NOCASE,
                        size INTEGER NOT NULL,
                        files INTEGER NOT NULL,
                        subdirs INTEGER NOT NULL,
                        accessible INTEGER NOT NULL,
                        mtime INTEGER NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS ix_dirs_parent ON dirs(parent);
                    CREATE INDEX IF NOT EXISTS ix_dirs_root ON dirs(root);
                    CREATE INDEX IF NOT EXISTS ix_dirs_size ON dirs(size DESC);

                    CREATE TABLE IF NOT EXISTS roots (
                        root TEXT PRIMARY KEY COLLATE NOCASE,
                        scanned_at INTEGER NOT NULL,
                        files INTEGER NOT NULL,
                        bytes INTEGER NOT NULL,
                        directories INTEGER NOT NULL,
                        errors INTEGER NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS hashes (
                        path TEXT PRIMARY KEY COLLATE NOCASE,
                        size INTEGER NOT NULL,
                        mtime INTEGER NOT NULL,
                        hash TEXT NOT NULL,
                        checked_at INTEGER NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS recovery (
                        id TEXT PRIMARY KEY,
                        archive_path TEXT NOT NULL,
                        archive_name TEXT NOT NULL,
                        volumes TEXT NOT NULL,
                        destination TEXT NOT NULL,
                        archive_bytes INTEGER NOT NULL,
                        created INTEGER NOT NULL,
                        decided INTEGER,
                        state TEXT NOT NULL,
                        mode TEXT NOT NULL,
                        verification TEXT NOT NULL,
                        recovered_bytes INTEGER NOT NULL,
                        engine TEXT NOT NULL,
                        message TEXT NOT NULL,
                        undo INTEGER NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS ix_recovery_created ON recovery(created DESC);
                    CREATE INDEX IF NOT EXISTS ix_recovery_state ON recovery(state);
                    """;
                cmd.ExecuteNonQuery();
            }
        }
    }

    public string DatabasePath => _path;

    public RootWriteSession BeginRootWrite(string root) => new(this, root);

    internal SqliteConnection CreateWriterConnection()
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=10000;";
        cmd.ExecuteNonQuery();
        return connection;
    }

    public IReadOnlyList<RootIndexState> GetRoots()
    {
        lock (_gate)
        {
            var list = new List<RootIndexState>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT root, scanned_at, files, bytes, directories, errors FROM roots ORDER BY root";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new RootIndexState(
                    reader.GetString(0),
                    DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(1)).UtcDateTime,
                    reader.GetInt64(2),
                    reader.GetInt64(3),
                    reader.GetInt64(4),
                    reader.GetInt64(5)));
            }
            return list;
        }
    }

    public RootIndexState? GetRoot(string root)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT root, scanned_at, files, bytes, directories, errors FROM roots WHERE root=$root";
            cmd.Parameters.AddWithValue("$root", PathPolicy.Normalize(root));
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            return new RootIndexState(
                reader.GetString(0),
                DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(1)).UtcDateTime,
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetInt64(4),
                reader.GetInt64(5));
        }
    }

    public long GetTotalFiles()
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(SUM(files),0) FROM roots";
            return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
        }
    }

    public long GetIndexedBytes()
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(SUM(bytes),0) FROM roots";
            return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
        }
    }

    public IReadOnlyList<CategoryStat> GetCategoryTotals()
    {
        lock (_gate)
        {
            var accumulator = new Dictionary<FileCategory, (long Bytes, long Files)>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT ext, SUM(size), COUNT(*) FROM files GROUP BY ext";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var ext = reader.IsDBNull(0) ? "" : reader.GetString(0);
                var bytes = reader.GetInt64(1);
                var count = reader.GetInt64(2);
                var category = FileCategories.Classify(ext);
                accumulator.TryGetValue(category, out var current);
                accumulator[category] = (current.Bytes + bytes, current.Files + count);
            }
            return accumulator
                .Select(kv => new CategoryStat(kv.Key, kv.Value.Bytes, kv.Value.Files))
                .OrderByDescending(s => s.Bytes)
                .ToList();
        }
    }

    public IReadOnlyList<FileEntry> GetLargestFiles(int limit, long minSize = 0)
    {
        lock (_gate)
        {
            var list = new List<FileEntry>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT path, dir, name, ext, size, ctime, mtime, attrs
                FROM files WHERE size >= $min ORDER BY size DESC LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$min", minSize);
            cmd.Parameters.AddWithValue("$limit", limit);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) list.Add(ReadFile(reader));
            return list;
        }
    }

    public IReadOnlyList<FileEntry> GetRecentFiles(int limit)
    {
        lock (_gate)
        {
            var list = new List<FileEntry>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT path, dir, name, ext, size, ctime, mtime, attrs
                FROM files WHERE size > 0 ORDER BY mtime DESC LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$limit", limit);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) list.Add(ReadFile(reader));
            return list;
        }
    }

    public IReadOnlyList<DirectoryRow> GetLargestDirectories(int limit)
    {
        lock (_gate)
        {
            var list = new List<DirectoryRow>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT path, parent, root, size, files, subdirs, accessible, mtime
                FROM dirs WHERE path <> root AND size > 0
                ORDER BY size DESC LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$limit", limit);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) list.Add(ReadDirectory(reader));
            return list;
        }
    }

    public IReadOnlyList<DirectoryRow> GetTopLevelDirectories(int limit)
    {
        lock (_gate)
        {
            var list = new List<DirectoryRow>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT d.path, d.parent, d.root, d.size, d.files, d.subdirs, d.accessible, d.mtime
                FROM dirs d
                WHERE d.parent = d.root AND d.path <> d.root
                ORDER BY d.size DESC LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$limit", limit);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) list.Add(ReadDirectory(reader));
            return list;
        }
    }

    public IReadOnlyList<FileEntry> GetFilesInDirectory(string directory)
    {
        lock (_gate)
        {
            var list = new List<FileEntry>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT path, dir, name, ext, size, ctime, mtime, attrs
                FROM files WHERE dir=$dir ORDER BY name
                """;
            cmd.Parameters.AddWithValue("$dir", PathPolicy.Normalize(directory));
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) list.Add(ReadFile(reader));
            return list;
        }
    }

    public IReadOnlyList<DirectoryRow> GetSubdirectories(string parent)
    {
        lock (_gate)
        {
            var list = new List<DirectoryRow>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT path, parent, root, size, files, subdirs, accessible, mtime
                FROM dirs WHERE parent=$parent ORDER BY size DESC
                """;
            cmd.Parameters.AddWithValue("$parent", PathPolicy.Normalize(parent));
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) list.Add(ReadDirectory(reader));
            return list;
        }
    }

    public DirectoryRow? GetDirectory(string path)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT path, parent, root, size, files, subdirs, accessible, mtime
                FROM dirs WHERE path=$path
                """;
            cmd.Parameters.AddWithValue("$path", PathPolicy.Normalize(path));
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadDirectory(reader) : null;
        }
    }

    public bool IsDirectoryIndexed(string path)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM dirs WHERE path=$path LIMIT 1";
            cmd.Parameters.AddWithValue("$path", PathPolicy.Normalize(path));
            return cmd.ExecuteScalar() is not null;
        }
    }

    public long GetFileCountUnder(string prefix)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM files WHERE path LIKE $prefix ESCAPE '\\'";
            cmd.Parameters.AddWithValue("$prefix", EscapeLike(PathPolicy.Normalize(prefix)) + "%");
            return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
        }
    }

    public IReadOnlyList<FileEntry> SearchFiles(
        string query,
        string? rootPrefix,
        string? extension,
        long minSize,
        DateTime? modifiedAfter,
        DateTime? modifiedBefore,
        string sort,
        bool descending,
        int limit = 1500)
    {
        lock (_gate)
        {
            var list = new List<FileEntry>();
            var sql = new System.Text.StringBuilder("""
                SELECT path, dir, name, ext, size, ctime, mtime, attrs FROM files WHERE 1=1
                """);
            using var cmd = _connection.CreateCommand();
            if (!string.IsNullOrWhiteSpace(query))
            {
                sql.Append(" AND name LIKE $q ESCAPE '\\'");
                cmd.Parameters.AddWithValue("$q", "%" + EscapeLike(query.Trim()) + "%");
            }
            if (!string.IsNullOrWhiteSpace(rootPrefix))
            {
                sql.Append(" AND path LIKE $root ESCAPE '\\'");
                cmd.Parameters.AddWithValue("$root", EscapeLike(PathPolicy.Normalize(rootPrefix)) + "%");
            }
            if (!string.IsNullOrWhiteSpace(extension) && extension != "*")
            {
                sql.Append(" AND ext=$ext");
                cmd.Parameters.AddWithValue("$ext", extension.ToLowerInvariant());
            }
            if (minSize > 0)
            {
                sql.Append(" AND size >= $min");
                cmd.Parameters.AddWithValue("$min", minSize);
            }
            if (modifiedAfter.HasValue)
            {
                sql.Append(" AND mtime >= $after");
                cmd.Parameters.AddWithValue("$after", new DateTimeOffset(modifiedAfter.Value.ToUniversalTime()).ToUnixTimeSeconds());
            }
            if (modifiedBefore.HasValue)
            {
                sql.Append(" AND mtime <= $before");
                cmd.Parameters.AddWithValue("$before", new DateTimeOffset(modifiedBefore.Value.ToUniversalTime()).ToUnixTimeSeconds());
            }
            var column = sort switch
            {
                "size" => "size",
                "modified" => "mtime",
                "created" => "ctime",
                "type" => "ext",
                _ => "name"
            };
            sql.Append($" ORDER BY {column} ").Append(descending ? "DESC" : "ASC").Append(" LIMIT $limit");
            cmd.Parameters.AddWithValue("$limit", limit);
            cmd.CommandText = sql.ToString();
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) list.Add(ReadFile(reader));
            return list;
        }
    }

    public IReadOnlyList<FileEntry> GetArchiveFiles(IEnumerable<string> extensions)
    {
        lock (_gate)
        {
            var list = new List<FileEntry>();
            var exts = extensions.Select(e => e.ToLowerInvariant()).Distinct().ToList();
            if (exts.Count == 0) return list;
            using var cmd = _connection.CreateCommand();
            var names = new List<string>();
            for (var i = 0; i < exts.Count; i++)
            {
                var name = "$e" + i;
                names.Add(name);
                cmd.Parameters.AddWithValue(name, exts[i]);
            }
            cmd.CommandText = $"""
                SELECT path, dir, name, ext, size, ctime, mtime, attrs
                FROM files WHERE ext IN ({string.Join(",", names)}) ORDER BY size DESC
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) list.Add(ReadFile(reader));
            return list;
        }
    }

    public Dictionary<string, (long Size, long Modified, string Hash)> LoadHashCache()
    {
        lock (_gate)
        {
            var dict = new Dictionary<string, (long, long, string)>(StringComparer.OrdinalIgnoreCase);
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT path, size, mtime, hash FROM hashes";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                dict[reader.GetString(0)] = (reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3));
            }
            return dict;
        }
    }

    public void SaveHashCache(IReadOnlyList<(string Path, long Size, long Modified, string Hash)> entries)
    {
        if (entries.Count == 0) return;
        lock (_gate)
        {
            using var tx = _connection.BeginTransaction();
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO hashes(path, size, mtime, hash, checked_at) VALUES($p,$s,$m,$h,$c)
                ON CONFLICT(path) DO UPDATE SET size=$s, mtime=$m, hash=$h, checked_at=$c
                """;
            var p = cmd.Parameters.Add("$p", SqliteType.Text);
            var s = cmd.Parameters.Add("$s", SqliteType.Integer);
            var m = cmd.Parameters.Add("$m", SqliteType.Integer);
            var h = cmd.Parameters.Add("$h", SqliteType.Text);
            var c = cmd.Parameters.Add("$c", SqliteType.Integer);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var entry in entries)
            {
                p.Value = entry.Path;
                s.Value = entry.Size;
                m.Value = entry.Modified;
                h.Value = entry.Hash;
                c.Value = now;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>
    /// Drops rows for files that no longer exist (for example after a verified duplicate
    /// removal) so the index does not keep advertising deleted bytes.
    /// </summary>
    public int RemoveFiles(IEnumerable<string> paths)
    {
        var removed = 0;
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            using var fileCmd = _connection.CreateCommand();
            fileCmd.Transaction = transaction;
            fileCmd.CommandText = "DELETE FROM files WHERE path=$path";
            var pathParam = fileCmd.Parameters.Add("$path", SqliteType.Text);
            using var hashCmd = _connection.CreateCommand();
            hashCmd.Transaction = transaction;
            hashCmd.CommandText = "DELETE FROM hashes WHERE path=$path";
            var hashParam = hashCmd.Parameters.Add("$path", SqliteType.Text);
            foreach (var path in paths)
            {
                var normalized = PathPolicy.Normalize(path);
                pathParam.Value = normalized;
                removed += fileCmd.ExecuteNonQuery();
                hashParam.Value = normalized;
                hashCmd.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        return removed;
    }

    public void RemoveRoot(string root)
    {
        var normalized = PathPolicy.Normalize(root);
        lock (_gate)
        {
            using var tx = _connection.BeginTransaction();
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM files WHERE root=$r; DELETE FROM dirs WHERE root=$r; DELETE FROM roots WHERE root=$r;";
            cmd.Parameters.AddWithValue("$r", normalized);
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    public void ClearIndex()
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM files; DELETE FROM dirs; DELETE FROM roots;";
            cmd.ExecuteNonQuery();
            using var checkpoint = _connection.CreateCommand();
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            checkpoint.ExecuteNonQuery();
        }
    }

    public void UpsertRecovery(RecoveryRecord record)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO recovery(id, archive_path, archive_name, volumes, destination, archive_bytes,
                    created, decided, state, mode, verification, recovered_bytes, engine, message, undo)
                VALUES($id,$ap,$an,$v,$d,$ab,$c,$dec,$st,$m,$ver,$rb,$e,$msg,$u)
                ON CONFLICT(id) DO UPDATE SET
                    archive_path=$ap, archive_name=$an, volumes=$v, destination=$d, archive_bytes=$ab,
                    decided=$dec, state=$st, mode=$m, verification=$ver, recovered_bytes=$rb,
                    engine=$e, message=$msg, undo=$u
                """;
            cmd.Parameters.AddWithValue("$id", record.Id);
            cmd.Parameters.AddWithValue("$ap", record.ArchivePath);
            cmd.Parameters.AddWithValue("$an", record.ArchiveName);
            cmd.Parameters.AddWithValue("$v", record.VolumesEncoded);
            cmd.Parameters.AddWithValue("$d", record.Destination);
            cmd.Parameters.AddWithValue("$ab", record.ArchiveBytes);
            cmd.Parameters.AddWithValue("$c", record.CreatedUnix);
            cmd.Parameters.AddWithValue("$dec", (object?)record.DecidedUnix ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$st", record.State);
            cmd.Parameters.AddWithValue("$m", record.Mode);
            cmd.Parameters.AddWithValue("$ver", record.Verification);
            cmd.Parameters.AddWithValue("$rb", record.RecoveredBytes);
            cmd.Parameters.AddWithValue("$e", record.Engine);
            cmd.Parameters.AddWithValue("$msg", record.Message);
            cmd.Parameters.AddWithValue("$u", record.UndoAvailable ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<RecoveryRecord> GetRecoveryRecords(int limit = 500)
    {
        lock (_gate)
        {
            var list = new List<RecoveryRecord>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT id, archive_path, archive_name, volumes, destination, archive_bytes, created,
                       decided, state, mode, verification, recovered_bytes, engine, message, undo
                FROM recovery ORDER BY created DESC LIMIT $limit
                """;
            cmd.Parameters.AddWithValue("$limit", limit);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new RecoveryRecord
                {
                    Id = reader.GetString(0),
                    ArchivePath = reader.GetString(1),
                    ArchiveName = reader.GetString(2),
                    VolumesEncoded = reader.GetString(3),
                    Destination = reader.GetString(4),
                    ArchiveBytes = reader.GetInt64(5),
                    CreatedUnix = reader.GetInt64(6),
                    DecidedUnix = reader.IsDBNull(7) ? null : reader.GetInt64(7),
                    State = reader.GetString(8),
                    Mode = reader.GetString(9),
                    Verification = reader.GetString(10),
                    RecoveredBytes = reader.GetInt64(11),
                    Engine = reader.GetString(12),
                    Message = reader.GetString(13),
                    UndoAvailable = reader.GetInt64(14) != 0
                });
            }
            return list;
        }
    }

    public long GetTotalRecoveredBytes()
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(SUM(recovered_bytes),0) FROM recovery WHERE state=$state";
            cmd.Parameters.AddWithValue("$state", RecoveryState.Removed.ToString());
            return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
        }
    }

    public void DeleteRecoveryRecord(string id)
    {
        lock (_gate)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "DELETE FROM recovery WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
    }

    private static FileEntry ReadFile(SqliteDataReader reader)
    {
        return new FileEntry(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? "" : reader.GetString(3),
            reader.GetInt64(4),
            DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(5)).UtcDateTime,
            DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(6)).UtcDateTime,
            (FileAttributes)reader.GetInt64(7));
    }

    private static DirectoryRow ReadDirectory(SqliteDataReader reader)
    {
        return new DirectoryRow(
            reader.GetString(0),
            reader.IsDBNull(1) ? "" : reader.GetString(1),
            reader.GetString(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetInt64(5),
            reader.GetInt64(6) != 0,
            reader.GetInt64(7));
    }

    private static string EscapeLike(string input) =>
        input.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    public void Dispose()
    {
        lock (_gate)
        {
            _connection.Dispose();
        }
    }
}

public sealed class RootWriteSession : IDisposable
{
    private readonly IndexDatabase _database;
    private readonly SqliteConnection _connection;
    private readonly SqliteTransaction _transaction;
    private readonly string _root;
    private readonly SqliteCommand _deleteCommand;
    private readonly SqliteCommand _fileCommand;
    private readonly SqliteCommand _dirCommand;
    private readonly SqliteCommand _rootCommand;
    private bool _completed;
    private long _fileCount;
    private long _byteCount;

    internal RootWriteSession(IndexDatabase database, string root)
    {
        _database = database;
        _root = PathPolicy.Normalize(root);
        _connection = database.CreateWriterConnection();
        _transaction = _connection.BeginTransaction();

        _deleteCommand = _connection.CreateCommand();
        _deleteCommand.Transaction = _transaction;
        _deleteCommand.CommandText = "DELETE FROM files WHERE root=$r; DELETE FROM dirs WHERE root=$r;";
        _deleteCommand.Parameters.AddWithValue("$r", _root);
        _deleteCommand.ExecuteNonQuery();

        _fileCommand = _connection.CreateCommand();
        _fileCommand.Transaction = _transaction;
        _fileCommand.CommandText = """
            INSERT OR REPLACE INTO files(root, path, dir, name, ext, size, ctime, mtime, attrs)
            VALUES($root,$path,$dir,$name,$ext,$size,$ctime,$mtime,$attrs)
            """;
        AddFileParameters();

        _dirCommand = _connection.CreateCommand();
        _dirCommand.Transaction = _transaction;
        _dirCommand.CommandText = """
            INSERT INTO dirs(path, parent, root, size, files, subdirs, accessible, mtime)
            VALUES($path,$parent,$root,$size,$files,$subdirs,$accessible,$mtime)
            ON CONFLICT(path) DO UPDATE SET
                parent=$parent, root=$root, size=$size, files=$files,
                subdirs=$subdirs, accessible=$accessible, mtime=$mtime
            """;
        _dirCommand.Parameters.Add("$path", SqliteType.Text);
        _dirCommand.Parameters.Add("$parent", SqliteType.Text);
        _dirCommand.Parameters.Add("$root", SqliteType.Text);
        _dirCommand.Parameters.Add("$size", SqliteType.Integer);
        _dirCommand.Parameters.Add("$files", SqliteType.Integer);
        _dirCommand.Parameters.Add("$subdirs", SqliteType.Integer);
        _dirCommand.Parameters.Add("$accessible", SqliteType.Integer);
        _dirCommand.Parameters.Add("$mtime", SqliteType.Integer);

        _rootCommand = _connection.CreateCommand();
        _rootCommand.Transaction = _transaction;
        _rootCommand.CommandText = """
            INSERT INTO roots(root, scanned_at, files, bytes, directories, errors)
            VALUES($root,$scanned,$files,$bytes,$dirs,$errors)
            ON CONFLICT(root) DO UPDATE SET
                scanned_at=$scanned, files=$files, bytes=$bytes, directories=$dirs, errors=$errors
            """;
        _rootCommand.Parameters.Add("$root", SqliteType.Text);
        _rootCommand.Parameters.Add("$scanned", SqliteType.Integer);
        _rootCommand.Parameters.Add("$files", SqliteType.Integer);
        _rootCommand.Parameters.Add("$bytes", SqliteType.Integer);
        _rootCommand.Parameters.Add("$dirs", SqliteType.Integer);
        _rootCommand.Parameters.Add("$errors", SqliteType.Integer);
    }

    private void AddFileParameters()
    {
        _fileCommand.Parameters.Add("$root", SqliteType.Text);
        _fileCommand.Parameters.Add("$path", SqliteType.Text);
        _fileCommand.Parameters.Add("$dir", SqliteType.Text);
        _fileCommand.Parameters.Add("$name", SqliteType.Text);
        _fileCommand.Parameters.Add("$ext", SqliteType.Text);
        _fileCommand.Parameters.Add("$size", SqliteType.Integer);
        _fileCommand.Parameters.Add("$ctime", SqliteType.Integer);
        _fileCommand.Parameters.Add("$mtime", SqliteType.Integer);
        _fileCommand.Parameters.Add("$attrs", SqliteType.Integer);
    }

    public void AddFiles(IReadOnlyList<FileEntry> files)
    {
        if (files.Count == 0) return;
        foreach (var file in files)
        {
            _fileCommand.Parameters["$root"].Value = _root;
            _fileCommand.Parameters["$path"].Value = file.Path;
            _fileCommand.Parameters["$dir"].Value = file.Directory;
            _fileCommand.Parameters["$name"].Value = file.Name;
            _fileCommand.Parameters["$ext"].Value = file.Extension;
            _fileCommand.Parameters["$size"].Value = file.Size;
            _fileCommand.Parameters["$ctime"].Value = new DateTimeOffset(file.CreatedUtc).ToUnixTimeSeconds();
            _fileCommand.Parameters["$mtime"].Value = new DateTimeOffset(file.ModifiedUtc).ToUnixTimeSeconds();
            _fileCommand.Parameters["$attrs"].Value = (int)file.Attributes;
            _fileCommand.ExecuteNonQuery();
            _fileCount++;
            _byteCount += file.Size;
        }
    }

    public void WriteDirectories(IReadOnlyList<DirectoryRow> directories)
    {
        foreach (var dir in directories)
        {
            _dirCommand.Parameters["$path"].Value = dir.Path;
            _dirCommand.Parameters["$parent"].Value = dir.Parent;
            _dirCommand.Parameters["$root"].Value = _root;
            _dirCommand.Parameters["$size"].Value = dir.TotalSize;
            _dirCommand.Parameters["$files"].Value = dir.FileCount;
            _dirCommand.Parameters["$subdirs"].Value = dir.SubdirCount;
            _dirCommand.Parameters["$accessible"].Value = dir.Accessible ? 1 : 0;
            _dirCommand.Parameters["$mtime"].Value = dir.ModifiedUnix;
            _dirCommand.ExecuteNonQuery();
        }
    }

    public void Complete(long directories, long errors)
    {
        _rootCommand.Parameters["$root"].Value = _root;
        _rootCommand.Parameters["$scanned"].Value = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _rootCommand.Parameters["$files"].Value = _fileCount;
        _rootCommand.Parameters["$bytes"].Value = _byteCount;
        _rootCommand.Parameters["$dirs"].Value = directories;
        _rootCommand.Parameters["$errors"].Value = errors;
        _rootCommand.ExecuteNonQuery();
        _transaction.Commit();
        _completed = true;
        try
        {
            using var checkpoint = _connection.CreateCommand();
            checkpoint.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
            checkpoint.ExecuteNonQuery();
        }
        catch
        {
            // A busy checkpoint is not an error.
        }
    }

    public void Dispose()
    {
        if (!_completed)
        {
            try { _transaction.Rollback(); } catch { }
        }
        _transaction.Dispose();
        _deleteCommand.Dispose();
        _fileCommand.Dispose();
        _dirCommand.Dispose();
        _rootCommand.Dispose();
        _connection.Dispose();
        _ = _database;
    }
}
