using System.Globalization;
using System.Security.Cryptography;

namespace ToolsMcp;

/// <summary>
/// The hosted server's files, each kept for an hour under a 128-bit random id. The id is the link's only credential: a
/// person's browser or messenger opening the link sends no token, and fetching it with the token inside the agent would
/// put the token in the model's context (design, 2026-10-22). Laid out as &lt;root&gt;/&lt;id&gt;/&lt;name&gt;, with ".owner"
/// and ".expires" beside the file. A full store refuses a new file; it never takes a link away before its hour.
/// </summary>
public sealed class DownloadStore
{
    private const long MB = 1024 * 1024;
    public const long MaxFile = 100 * MB;
    public const long MaxPerPerson = 300 * MB;
    public const long MaxTotal = 1024 * MB;
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    private const string OwnerFile = ".owner", ExpiresFile = ".expires", Part = ".part";

    private readonly string _root;
    private readonly Func<DateTimeOffset> _now;
    private readonly long _maxFile, _maxPerPerson, _maxTotal;
    /** The free space of the disk the files are on, for a room that keeps part of it free. */
    private readonly Func<long> _freeSpace;
    /** Serialize opening a download with writing and sweeping, never with streaming its contents. */
    private readonly object _gate = new();

    private readonly Dictionary<string, (string Owner, long Size)> _pending = new();

    public DownloadStore(string root, Func<DateTimeOffset>? clock = null) : this(root, clock, MaxFile, MaxPerPerson, MaxTotal) { }

    /** Smaller limits, for tests that would otherwise write hundreds of megabytes. */
    internal DownloadStore(string root, Func<DateTimeOffset>? clock, long maxFile, long maxPerPerson, long maxTotal, Func<long>? freeSpace = null)
    {
        _root = Path.GetFullPath(root);
        _now = clock ?? (() => DateTimeOffset.UtcNow);
        (_maxFile, _maxPerPerson, _maxTotal) = (maxFile, maxPerPerson, maxTotal);
        _freeSpace = freeSpace ?? (() => FreeSpaceOf(_root));
    }

    /**
     * What one person's links may hold, and everyone's together, for one call: the store's own limits or wider ones. A
     * wider room may also keep part of the disk free (KeepFree): then no file takes the disk below it.
     */
    public readonly record struct Room(long Share, long Total, long KeepFree = 0);

    /** The store's own limits. A call may bring wider ones (WideShare); they count for that call only. */
    public Room Usual => new(_maxPerPerson, _maxTotal);

    /** The store's refusal, in words for the person: which limit, and what to do. */
    public sealed class FullException(string message) : Exception(message);

    /** A file over the limit, refused in the same words wherever it is measured (ToolsApi, before reading it). */
    public static FullException TooLarge(long maxFile) => new($"a file holds at most {Mb(maxFile)}");

    /**
     * Throws when the person's share, or the server's space, is full already: asked before the site builds a file
     * that could not be kept (final review, 2026-10-22).
     */
    public void EnsureRoom(string owner) => EnsureRoom(owner, Usual);

    public void EnsureRoom(string owner, Room room)
    {
        lock (_gate)
        {
            Purge();
            var live = Live();
            if (live.Where(f => f.Owner == owner).Sum(f => f.Size) >= room.Share) throw ShareFull(room);
            if (live.Sum(f => f.Size) >= room.Total) throw ServerFull();
            if (room.KeepFree > 0 && AvailableDisk() < room.KeepFree) throw ServerFull();
        }
    }

    private static FullException ShareFull(Room room) => new($"your links hold {Mb(room.Share)} - wait for older ones to expire (1 hour)");

    private static FullException ServerFull() => new("the server's file space is full - try again later");

    /** Keeps the file for an hour as owner's ("user:" and a hash) and returns its id. Nothing is left of a refused or failed one. */
    public string Keep(DownloadedFile file, string owner) => Keep(file, owner, Usual);

    public string Keep(DownloadedFile file, string owner, Room room)
    {
        long size = file.Bytes.LongLength;
        if (size > _maxFile) throw TooLarge(_maxFile);
        lock (_gate)
        {
            Purge();
            var live = Live();
            if (live.Where(f => f.Owner == owner).Sum(f => f.Size) + size > room.Share) throw ShareFull(room);
            if (live.Sum(f => f.Size) + size > room.Total) throw ServerFull();
            if (room.KeepFree > 0 && AvailableDisk() - size < room.KeepFree) throw ServerFull();

            var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var dir = Path.Combine(_root, id);
            Directory.CreateDirectory(dir);
            try
            {
                File.WriteAllText(Path.Combine(dir, OwnerFile), owner);
                File.WriteAllText(Path.Combine(dir, ExpiresFile),
                    (_now() + Lifetime).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
                var path = Path.Combine(dir, NameOf(file.FileName));
                File.WriteAllBytes(path + Part, file.Bytes);
                File.Move(path + Part, path);
                return id;
            }
            catch
            {
                try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
        }
    }

    /** Reserve capacity under the same lock as other writes. The HTTP copy runs outside the lock. */
    public async Task<string> KeepGtc(GtcPackage package, string owner, Room room)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var dir = Path.Combine(_root, id);
        long capacity;
        lock (_gate)
        {
            Purge();
            var live = Live();
            long share = room.Share - live.Where(f => f.Owner == owner).Sum(f => f.Size);
            long total = room.Total - live.Sum(f => f.Size);
            if (room.KeepFree > 0) total = Math.Min(total, AvailableDisk() - room.KeepFree);
            // A GTC goes straight to disk, so the byte-array limit for other downloads does not apply.
            capacity = package.Length ?? Math.Min(share, total);
            if (share <= 0 || capacity > share) throw ShareFull(room);
            if (total <= 0 || capacity > total) throw ServerFull();
            Directory.CreateDirectory(dir);
            _pending.Add(dir, (owner, capacity));
        }
        try
        {
            // Mark this directory before streaming so a restart can identify an abandoned transfer.
            File.WriteAllText(Path.Combine(dir, OwnerFile), owner);
            var path = Path.Combine(dir, NameOf(package.FileName));
            await package.WriteAsync(path + Part, capacity);
            lock (_gate)
            {
                File.WriteAllText(Path.Combine(dir, ExpiresFile),
                    (_now() + Lifetime).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
                File.Move(path + Part, path);
                _pending.Remove(dir);
            }
            return id;
        }
        catch
        {
            lock (_gate)
            {
                _pending.Remove(dir);
                try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    private long AvailableDisk()
    {
        long remaining = 0;
        foreach (var (dir, reservation) in _pending)
        {
            var partial = Directory.GetFiles(dir, "*" + Part).FirstOrDefault();
            remaining += Math.Max(0, reservation.Size - (partial == null ? 0 : new FileInfo(partial).Length));
        }
        return _freeSpace() - remaining;
    }

    /** The file behind an id: null for an id never handed out, a malformed one, or one whose hour has passed. */
    public (string Path, string Name)? Find(string id) =>
        WithPayload(id, static (path, name) => (path, name));

    /** The caller owns the stream. A sweep after opening can remove the link without interrupting the reader. */
    internal (FileStream Stream, string Name)? Open(string id) =>
        WithPayload(id, static (path, name) =>
            (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete), name));

    private T? WithPayload<T>(string id, Func<string, string, T> read) where T : struct
    {
        if (!IsId(id)) return null; // 32 lower-case hex: nothing else reaches the disk, no "..", no separator
        lock (_gate)
        {
            try
            {
                var dir = Path.Combine(_root, id);
                if (Expired(dir) || Payload(dir) is not { } path) return null;
                // A file kept by an older server can still carry control characters on Unix.
                return read(path, NameOf(Path.GetFileName(path)));
            }
            catch (IOException) { return null; } // another process may have removed it
            catch (UnauthorizedAccessException) { return null; }
        }
    }

    /** A directory can have a GUID for a name and still belong to another application. */
    private IEnumerable<string> LinkDirectories() =>
        Directory.GetDirectories(_root).Where(dir => IsId(Path.GetFileName(dir))
            && (_pending.ContainsKey(dir) || File.Exists(Path.Combine(dir, OwnerFile))));

    /** Removes expired and abandoned links; returns how many links went. */
    public int Purge()
    {
        lock (_gate)
        {
            if (!Directory.Exists(_root)) return 0;
            var removed = 0;
            foreach (var dir in LinkDirectories())
            {
                if (_pending.ContainsKey(dir) || !Expired(dir)) continue;
                try
                {
                    Directory.Delete(dir, true);
                    removed++;
                }
                catch (IOException) { } // open for a download right now (Windows): the next sweep takes it
                catch (UnauthorizedAccessException) { }
            }
            return removed;
        }
    }

    private List<(string Owner, long Size)> Live() =>
        !Directory.Exists(_root)
            ? new()
            : LinkDirectories()
                .Select(dir => _pending.TryGetValue(dir, out var reservation) ? reservation : (Owner: ReadText(Path.Combine(dir, OwnerFile)) ?? "",
                    Size: Directory.GetFiles(dir).Where(f => !IsOwn(f)).Sum(f => new FileInfo(f).Length)))
                .ToList();

    private bool Expired(string dir) =>
        !long.TryParse(ReadText(Path.Combine(dir, ExpiresFile)), NumberStyles.None, CultureInfo.InvariantCulture, out var at)
        || _now().ToUnixTimeSeconds() >= at;

    private static string? Payload(string dir) =>
        Directory.GetFiles(dir).FirstOrDefault(f => !IsOwn(f) && !f.EndsWith(Part, StringComparison.Ordinal));

    /** The store's own files start with a dot. */
    private static bool IsOwn(string path) => Path.GetFileName(path).StartsWith('.');

    /** The name as a disk takes it, and never one of the store's own dot-names. */
    internal static string NameOf(string fileName)
    {
        var name = SavedFiles.Safe(fileName);
        // A completed attachment must never look like the store's unfinished write.
        if (name.EndsWith(Part, StringComparison.Ordinal)) name = name[..^Part.Length] + "_part";
        return name.StartsWith('.') ? "_" + name : name;
    }

    /** The free space of the disk under root, from the nearest folder that exists (root itself appears with the first file). */
    internal static long FreeSpaceOf(string root)
    {
        var dir = Path.GetFullPath(root);
        while (!Directory.Exists(dir) && Path.GetDirectoryName(dir) is { } parent) dir = parent;
        return new DriveInfo(dir).AvailableFreeSpace;
    }

    private static string? ReadText(string path)
    {
        try { return File.ReadAllText(path).Trim(); }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static bool IsId(string id) => id.Length == 32 && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /** "100 MB"; a limit that is no whole number of megabytes (the tests' small ones) in bytes. */
    private static string Mb(long bytes) => bytes % MB == 0 ? bytes / MB + " MB" : bytes + " bytes";
}
