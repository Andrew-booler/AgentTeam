using System.Globalization;
using System.Security.Cryptography;
using AgentTeam.Core;
using Microsoft.Data.Sqlite;

namespace AgentTeam.Storage;

/// <summary>artifact 落盘：文件写到 artifacts 目录，数据库只存元数据与校验和。</summary>
public sealed class SqliteArtifactStore : IArtifactStore
{
    private readonly StoreOptions _options;

    public SqliteArtifactStore(StoreOptions options)
    {
        _options = options;
    }

    public async Task<Artifact> SaveAsync(
        string runId,
        ReadOnlyMemory<byte> content,
        string? preview = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_options.ArtifactsDirectory);

        var id = Guid.NewGuid().ToString("N");
        var relativePath = $"artifacts/{id}.bin";
        var fullPath = Path.Combine(_options.RootPath, "artifacts", $"{id}.bin");
        var bytes = content.ToArray();

        await File.WriteAllBytesAsync(fullPath, bytes, cancellationToken).ConfigureAwait(false);

        var artifact = new Artifact(
            Id: id,
            RunId: runId,
            RelativePath: relativePath,
            Bytes: bytes.LongLength,
            Sha256: Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            Preview: preview,
            CreatedAt: DateTimeOffset.UtcNow);

        try
        {
            await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText =
                """
                INSERT INTO artifacts (id, run_id, relative_path, bytes, sha256, preview, created_at)
                VALUES ($id, $rid, $path, $bytes, $sha, $preview, $created);
                """;
            command.Parameters.AddWithValue("$id", artifact.Id);
            command.Parameters.AddWithValue("$rid", artifact.RunId);
            command.Parameters.AddWithValue("$path", artifact.RelativePath);
            command.Parameters.AddWithValue("$bytes", artifact.Bytes);
            command.Parameters.AddWithValue("$sha", artifact.Sha256);
            command.Parameters.AddWithValue("$preview", (object?)artifact.Preview ?? DBNull.Value);
            command.Parameters.AddWithValue("$created", artifact.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            File.Delete(fullPath);
            throw;
        }

        return artifact;
    }

    public async Task<Artifact?> GetAsync(string artifactId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT id, run_id, relative_path, bytes, sha256, preview, created_at
            FROM artifacts WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", artifactId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new Artifact(
            Id: reader.GetString(0),
            RunId: reader.GetString(1),
            RelativePath: reader.GetString(2),
            Bytes: reader.GetInt64(3),
            Sha256: reader.GetString(4),
            Preview: reader.IsDBNull(5) ? null : reader.GetString(5),
            CreatedAt: DateTimeOffset.Parse(
                reader.GetString(6),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind));
    }

    public async Task<byte[]> ReadAsync(string artifactId, CancellationToken cancellationToken = default)
    {
        var artifact = await GetAsync(artifactId, cancellationToken).ConfigureAwait(false)
            ?? throw new FileNotFoundException($"artifact 不存在：{artifactId}");

        var fullPath = Path.Combine(
            _options.RootPath,
            artifact.RelativePath.Replace('/', Path.DirectorySeparatorChar));

        return await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _options.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true
        };

        var connection = new SqliteConnection(builder.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }
}
