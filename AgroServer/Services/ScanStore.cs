using System.Text.Json;
using Agro;
using AgroServer.Models;

namespace AgroServer.Services;

/// <summary>A scan could not be changed; the message is meant for the person who asked.</summary>
public sealed class ScanException(string message, int status = StatusCodes.Status409Conflict) : Exception(message)
{
    public int Status => status;
}

/// <summary>
/// The files of uploaded scans, and what became of them.
/// </summary>
/// <remarks>
/// Scans are tens of gigabytes, so files go straight to disk and nothing here is ever read whole. They have a budget of
/// their own and are never evicted: an upload that does not fit is refused. Runs do not need them - a run refers to the
/// reconstruction, which is an ordinary dataset - so a scan can be deleted at any time.
/// </remarks>
public sealed class ScanStore
{
    /// <summary>Space that stays free on the disk, whatever the budget says.</summary>
    const long Reserve = 2L << 30;
    /// <summary>Scans nobody started are deleted after this long.</summary>
    static readonly TimeSpan Abandoned = TimeSpan.FromDays(1);
    const string Partial = ".part";
    /// <summary>Prefix of directories that are being deleted.</summary>
    const string Deleted = ".deleted-";

    readonly string Root;
    readonly object Gate = new();
    readonly Dictionary<string, ScanRecord> Scans = new(StringComparer.Ordinal);
    /// <summary>Bytes of uploads that are under way.</summary>
    long Reserved;

    /// <summary>What all scans together may occupy.</summary>
    public long Budget { get; set; } = 64L << 30;
    public bool Disabled { get; }

    public ScanStore(string root)
    {
        Root = root;
        try
        {
            Directory.CreateDirectory(Root);
            foreach (var directory in Directory.GetDirectories(Root))
            {
                if (Path.GetFileName(directory).StartsWith(Deleted, StringComparison.Ordinal)) { Directory.Delete(directory, recursive: true); continue; }
                foreach (var part in Directory.EnumerateFiles(directory, "*" + Partial)) File.Delete(part);
                if (Load(directory) is not { } scan) continue;
                //nothing can be computing in a server that has just started
                if (scan.IsActive) scan = scan with { State = ScanState.Failed, Message = "The server was restarted. Start the reconstruction again." };
                Scans[scan.Id] = scan;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Disabled = true;
            Console.Error.WriteLine($"ScanStore disabled: cannot use '{root}' ({e.Message}). Scans cannot be uploaded.");
        }
    }

    public ScanRecord[] List()
    {
        lock (Gate) return [.. Scans.Values.OrderByDescending(scan => scan.Created)];
    }

    public ScanRecord? Get(string id)
    {
        lock (Gate) return Scans.GetValueOrDefault(id);
    }

    public ScanRecord Create(string? name)
    {
        if (Disabled) throw new ScanException("This server cannot store scans.", StatusCodes.Status503ServiceUnavailable);
        Collect();
        var scan = new ScanRecord { Id = Guid.NewGuid().ToString("N"), Name = string.IsNullOrWhiteSpace(name) ? "Scan" : name.Trim(), Created = DateTime.UtcNow };
        Directory.CreateDirectory(DirectoryOf(scan.Id));
        return Put(scan);
    }

    /// <summary>Streams one file of a scan to disk. A file of the same name is replaced.</summary>
    /// <param name="length">Its size, when the client says it.</param>
    public async Task<ScanRecord> Receive(string id, string name, Stream body, long? length, CancellationToken stop)
    {
        name = SafeName(name);
        Editable(id);
        var reserved = 0L;
        void Claim(long bytes)
        {
            lock (Gate)
            {
                var used = Reserved + Scans.Values.Sum(scan => scan.Files.Sum(file => file.Size));
                if (used + bytes > Budget)
                    throw new ScanException($"There is no room for this file: scans may take {Size(Budget)} on this server, and {Size(used)} are in use. Delete a scan first.", StatusCodes.Status507InsufficientStorage);
                Reserved += bytes;
                reserved += bytes;
            }
            if (FreeSpace() is { } free && free - bytes < Reserve)
                throw new ScanException($"The server's disk is nearly full ({Size(free)} left).", StatusCodes.Status507InsufficientStorage);
        }

        var path = Path.Combine(DirectoryOf(id), name);
        var partial = $"{path}.{Guid.NewGuid():N}{Partial}";
        try
        {
            if (length is > 0) Claim(length.Value);
            var written = 0L;
            await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[1 << 20];
                int read;
                while ((read = await body.ReadAsync(buffer, stop)) > 0)
                {
                    if (written + read > reserved) Claim(Math.Max(64L << 20, read));
                    await file.WriteAsync(buffer.AsMemory(0, read), stop);
                    written += read;
                }
            }
            if (written == 0) throw new ScanException($"'{name}' is empty.", StatusCodes.Status400BadRequest);
            if (length is > 0 && written != length) throw new ScanException($"The upload of '{name}' was interrupted.", StatusCodes.Status400BadRequest);
            lock (Gate)
            {
                //it may have been started or deleted during the upload
                var scan = Editable(id);
                File.Move(partial, path, overwrite: true);
                return Put(scan with { Files = [.. scan.Files.Where(file => file.Name != name), new(name, written)] });
            }
        }
        finally
        {
            lock (Gate) Reserved -= reserved;
            if (File.Exists(partial)) try { File.Delete(partial); } catch (IOException) { /* removed with the next start */ }
        }
    }

    /// <summary>Changes a scan's record; <paramref name="change"/> runs under the lock and may refuse.</summary>
    public ScanRecord Update(string id, Func<ScanRecord, ScanRecord> change, bool save = true)
    {
        lock (Gate)
        {
            var scan = change(Require(id));
            return save ? Put(scan) : Scans[id] = scan;
        }
    }

    public void Delete(string id)
    {
        lock (Gate)
        {
            if (Require(id).IsActive) throw new ScanException("This scan is being reconstructed. Cancel that first.");
            //moved aside first: either all of it goes or, while a file is still being written, none
            var aside = Path.Combine(Root, Deleted + id);
            try { Directory.Move(DirectoryOf(id), aside); }
            catch (DirectoryNotFoundException) { }
            catch (IOException) { throw new ScanException("This scan is in use. Try again when its upload has ended."); }
            Scans.Remove(id);
            try { if (Directory.Exists(aside)) Directory.Delete(aside, recursive: true); }
            catch (IOException e) { Console.Error.WriteLine($"ScanStore: {aside} is removed with the next start: {e.Message}"); }
        }
    }

    public ScanFiles FilesOf(ScanRecord scan) =>
        ScanFiles.Of(scan.Files.Select(file => (file.Name, Path.Combine(DirectoryOf(scan.Id), file.Name))));

    ScanRecord Require(string id) => Scans.GetValueOrDefault(id) ?? throw new ScanException("The server does not have this scan.", StatusCodes.Status404NotFound);

    ScanRecord Editable(string id)
    {
        lock (Gate)
        {
            var scan = Require(id);
            return scan.IsActive ? throw new ScanException("This scan is being reconstructed. Its files cannot change now.") : scan;
        }
    }

    ScanRecord Put(ScanRecord scan)
    {
        lock (Gate)
        {
            Scans[scan.Id] = scan;
            var path = RecordPath(DirectoryOf(scan.Id));
            var temp = path + Partial;
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(scan, AppJsonSerializerContext.Default.ScanRecord));
            File.Move(temp, path, overwrite: true);
            return scan;
        }
    }

    /// <summary>Removes uploads that were never finished or never used.</summary>
    void Collect()
    {
        foreach (var scan in List())
        {
            if (scan.State != ScanState.Open || DateTime.UtcNow - scan.Created < Abandoned) continue;
            try
            {
                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(DirectoryOf(scan.Id)) < Abandoned) continue;
                Delete(scan.Id);
                Console.WriteLine($"ScanStore: removed '{scan.Name}', which was never reconstructed.");
            }
            catch (ScanException e) { Console.Error.WriteLine($"ScanStore: {e.Message}"); }
        }
    }

    static ScanRecord? Load(string directory)
    {
        try
        {
            var path = RecordPath(directory);
            var scan = File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllBytes(path), AppJsonSerializerContext.Default.ScanRecord) : null;
            return scan?.Id == Path.GetFileName(directory) ? scan : null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"ScanStore: {directory} cannot be read: {e.Message}");
            return null;
        }
    }

    string DirectoryOf(string id) => Path.Combine(Root, id);
    static string RecordPath(string directory) => Path.Combine(directory, "scan.record");

    /// <summary>The name without any path, and one that cannot collide with the store's own files.</summary>
    static string SafeName(string name)
    {
        name = name[(name.LastIndexOfAny(['/', '\\']) + 1)..].Trim();
        if (name.Length is 0 or > 200 || name.StartsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || name.EndsWith(Partial, StringComparison.OrdinalIgnoreCase) || name.EndsWith(".record", StringComparison.OrdinalIgnoreCase))
            throw new ScanException($"'{name}' cannot be used as a file name.", StatusCodes.Status400BadRequest);
        return name;
    }

    long? FreeSpace()
    {
        try { return new DriveInfo(Path.GetFullPath(Root)).AvailableFreeSpace; }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return null; }
    }

    static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.#} GB" : $"{bytes / (double)(1L << 20):0} MB";
}
