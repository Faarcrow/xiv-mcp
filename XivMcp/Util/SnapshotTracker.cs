using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using XivMcp.Caching;

namespace XivMcp.Util;

/// <summary>A character's snapshot of something the game only sends now and then (retainers, the dresser, the workshop...).</summary>
public interface ICharacterSnapshot
{
    ulong ContentId { get; }
    string Character { get; }
}

/// <summary>
/// Per-character snapshots in a JSON file of pluginConfigs/XivMcp, which every game client on this PC shares. A client writes the
/// characters it changed under the file's mutex, merged with what the file holds (<see cref="KeyedFile"/>), through a temp file, off
/// the calling thread; the other characters' entries it finds there (written by another client) replace its own copies of them.
/// </summary>
internal sealed class SnapshotStore<T> where T : class, ICharacterSnapshot
{
    private const string KeyProperty = nameof(ICharacterSnapshot.ContentId);

    private readonly string path;
    private readonly object sync = new();
    // One save at a time: a change during a save starts another, which must not write before (and under) the older one.
    private readonly object writing = new();
    private readonly Dictionary<ulong, T> data;
    private readonly HashSet<ulong> dirty = [];
    // The characters this client has captured: its copy of them is the newest, never replaced by the file's.
    private readonly HashSet<ulong> captured = [];
    private int scheduled;

    public SnapshotStore(string fileName)
    {
        path = Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), fileName);
        data = Load();
    }

    public T? Get(ulong contentId)
    {
        lock (sync) return data.GetValueOrDefault(contentId);
    }

    /// <summary>Every character's snapshot, by name.</summary>
    public List<T> All()
    {
        lock (sync) return [.. data.Values.OrderBy(s => s.Character)];
    }

    /// <summary>Holds the snapshot; with <paramref name="save"/>, also writes it to the file (in the background).</summary>
    public void Set(T snapshot, bool save = true)
    {
        lock (sync)
        {
            data[snapshot.ContentId] = snapshot;
            captured.Add(snapshot.ContentId);
            if (save) dirty.Add(snapshot.ContentId);
        }
        if (save && Interlocked.Exchange(ref scheduled, 1) == 0) _ = Task.Run(Write);
    }

    /// <summary>Writes what is still unsaved now (at unload).</summary>
    public void Flush() => Write();

    private void Write()
    {
        lock (writing) WriteDirty();
    }

    private void WriteDirty()
    {
        Interlocked.Exchange(ref scheduled, 0);
        // The snapshots are immutable records: taken by reference under the lock, serialized outside it.
        List<(ulong Id, T Snapshot)> changed;
        lock (sync)
        {
            if (dirty.Count == 0) return;
            changed = [.. dirty.Select(id => (id, data[id]))];
            dirty.Clear();
        }
        try
        {
            var mine = Serialize(changed);
            var others = SharedFile.Locked(path, () =>
            {
                var onDisk = File.Exists(path) ? File.ReadAllText(path) : null;
                // A file that isn't a list any more would be written over as empty: write every character this client holds then.
                if (!KeyedFile.Readable(onDisk))
                {
                    Svc.Log.Warning($"[MCP] {Path.GetFileName(path)} could not be read; writing this client's snapshots over it.");
                    List<(ulong, T)> all;
                    lock (sync) all = [.. data.Select(kv => (kv.Key, kv.Value))];
                    mine = Serialize(all);
                }
                var composed = KeyedFile.Compose(mine, onDisk, KeyProperty);
                SharedFile.WriteAtomic(path, composed.Text);
                return composed.Others;
            });
            TakeOthers(others);
        }
        catch (Exception ex)
        {
            Svc.Log.Warning($"[MCP] Could not save {Path.GetFileName(path)}: {ex.Message}");
            lock (sync)
                foreach (var (id, _) in changed)
                    dirty.Add(id); // written with the next change
        }
    }

    private static List<(string Key, string Json)> Serialize(IEnumerable<(ulong Id, T Snapshot)> snapshots) =>
        [.. snapshots.Select(s => (s.Id.ToString(CultureInfo.InvariantCulture), JsonSerializer.Serialize(s.Snapshot)))];

    // Each other character's entry as last taken in, so an unchanged one isn't read again on every save. Under the writing lock.
    private readonly Dictionary<ulong, string> othersSeen = [];

    /// <summary>
    /// The characters another client wrote (this client never captured them this session), read outside the lock and only when their
    /// entry changed; one that can't be read stays out.
    /// </summary>
    private void TakeOthers(IReadOnlyList<(string Key, string Json)> others)
    {
        var read = new List<(ulong Id, T Snapshot)>();
        foreach (var (key, json) in others)
        {
            if (!ulong.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) continue;
            if (othersSeen.TryGetValue(id, out var seen) && seen == json) continue;
            othersSeen[id] = json;
            try { if (JsonSerializer.Deserialize<T>(json) is { } other) read.Add((id, other)); }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) { /* another version's entry */ }
        }
        if (read.Count == 0) return;
        lock (sync)
            foreach (var (id, other) in read)
                if (!captured.Contains(id)) data[id] = other;
    }

    private Dictionary<ulong, T> Load()
    {
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path)) is { } list)
                return list.GroupBy(s => s.ContentId).ToDictionary(g => g.Key, g => g.Last());
        }
        catch (Exception ex) { Svc.Log.Warning(ex, $"Could not read {Path.GetFileName(path)}"); }
        return [];
    }
}

/// <summary>
/// A cache of per-character snapshots, taken while the game has the data: polled on the framework thread every
/// <c>pollInterval</c>, kept in a <see cref="SnapshotStore{T}"/>, its version bumped (and <see cref="Updated"/> raised) when a capture
/// counts as new.
/// </summary>
internal abstract class SnapshotTracker<T> : IDisposable, ICache where T : class, ICharacterSnapshot
{
    private readonly TimeSpan pollInterval;
    private DateTime nextPoll = DateTime.MinValue;
    private long version;

    protected readonly SnapshotStore<T> Store;

    protected SnapshotTracker(string fileName, TimeSpan pollInterval)
    {
        Store = new SnapshotStore<T>(fileName);
        this.pollInterval = pollInterval;
        Svc.Framework.Update += OnUpdate;
    }

    public virtual void Dispose()
    {
        Svc.Framework.Update -= OnUpdate;
        Store.Flush();
    }

    public abstract string Id { get; }
    public abstract string Title { get; }
    public abstract string Description { get; }
    public long Version => Interlocked.Read(ref version);
    public event Action<ICache>? Updated;
    public abstract IEnumerable<CacheEntryStatus> Entries();
    public virtual object Read() => All();

    public List<T> All() => Store.All();

    public T? Get(ulong contentId) => Store.Get(contentId);

    /// <summary>Takes a snapshot if the game has the data now. Framework thread.</summary>
    protected abstract void Poll();

    /// <summary>
    /// Keeps the character's snapshot; <paramref name="isNew"/> (its content changed, or the first capture of a visit) also writes it
    /// and bumps the version. Otherwise only its capture time moved, which is kept in memory.
    /// </summary>
    protected void Captured(T snapshot, bool isNew)
    {
        Store.Set(snapshot, save: isNew);
        if (!isNew) return;
        Interlocked.Increment(ref version);
        Updated?.Invoke(this);
    }

    private void OnUpdate(IFramework framework)
    {
        if (DateTime.UtcNow < nextPoll) return;
        nextPoll = DateTime.UtcNow + pollInterval;
        try { Poll(); }
        catch (Exception ex) { Svc.Log.Warning(ex, $"{Title} snapshot failed"); }
    }
}
