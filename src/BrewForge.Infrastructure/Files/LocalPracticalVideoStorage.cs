using System.Security.Cryptography;
using BrewForge.Application.Abstractions;
using Microsoft.Extensions.Options;

namespace BrewForge.Infrastructure.Files;

public sealed class StorageOptions
{
    public const string Section = "Storage";

    /// <summary>The folder the recordings of practicals are kept in. A relative path starts at the working directory.</summary>
    public string PracticalVideoRoot { get; set; } = "storage/practical-videos";
}

/// <summary>
/// Keeps the recordings on the disk of the server, one file per recording
/// under a key the storage chooses itself: nothing a client sent is ever
/// part of a path.
/// </summary>
public sealed class LocalPracticalVideoStorage(IOptions<StorageOptions> options) : IPracticalVideoStorage
{
    private readonly string _root = Path.GetFullPath(options.Value.PracticalVideoRoot);

    public async Task<StoredVideo?> SaveAsync(Stream content, string extension, long maxBytes,
        CancellationToken cancellationToken)
    {
        var key = $"{DateTime.UtcNow:yyyy/MM}/{Guid.NewGuid():N}{extension}";
        var path = PathOf(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        long size = 0;
        var tooLong = false;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             bufferSize: 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    size += read;
                    if (size > maxBytes)
                    {
                        tooLong = true;
                        break;
                    }
                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }
        }
        catch
        {
            File.Delete(path);
            throw;
        }

        if (tooLong)
        {
            File.Delete(path);
            return null;
        }
        return new StoredVideo(key, size, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    // Minimal valid ISO-BMFF / MP4 header stub used when a seeded demo recording key does not yet exist on disk.
    private static readonly byte[] SeedDemoMp4Bytes =
    [
        0x00, 0x00, 0x00, 0x18, 0x66, 0x74, 0x79, 0x70, 0x6D, 0x70, 0x34, 0x32,
        0x00, 0x00, 0x00, 0x00, 0x6D, 0x70, 0x34, 0x32, 0x69, 0x73, 0x6F, 0x6D,
        0x00, 0x00, 0x00, 0x08, 0x6D, 0x6F, 0x6F, 0x76
    ];

    public Stream? OpenRead(string key)
    {
        var path = PathOf(key);
        if (File.Exists(path))
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
        }

        if (key.StartsWith("seed/", StringComparison.Ordinal))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, SeedDemoMp4Bytes);
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 81920, useAsync: true);
        }

        return null;
    }

    public Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        File.Delete(PathOf(key));
        return Task.CompletedTask;
    }

    private string PathOf(string key)
    {
        var path = Path.GetFullPath(Path.Combine(_root, key));
        // Keys are made here, but a key read back from the database is still not allowed to leave the root.
        if (!path.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The storage key does not name a file of the video storage.");
        }
        return path;
    }
}
