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
        Interlocked.Exchange(ref scheduled, 0);
        List<(string Key, string Json)> mine;
        lock (sync)
        {
            if (dirty.Count == 0) return;
            mine = [.. dirty.Select(id => (id.ToString(CultureInfo.InvariantCulture), JsonSerializer.Serialize(data[id])))];
            dirty.Clear();
        }
        try
        {
            SharedFile.Locked(path, () =>
            {
                var composed = KeyedFile.Compose(mine, File.Exists(path) ? File.ReadAllText(path) : null, KeyProperty);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, composed.Text);
                File.Move(tmp, path, overwrite: true);
                lock (sync)
                    foreach (var (key, json) in composed.Others)
                        if (ulong.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && !captured.Contains(id) &&
                            JsonSerializer.Deserialize<T>(json) is { } other)
                            data[id] = other;
            });
        }
        catch (Exception ex)
        {
            Svc.Log.Warning($"[MCP] Could not save {Path.GetFileName(path)}: {ex.Message}");
            lock (sync)
                foreach (var (key, _) in mine)
                    dirty.Add(ulong.Parse(key, CultureInfo.InvariantCulture)); // written with the next change
        }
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

    /// <summary>Polls at the next frame instead of waiting for the interval (something the snapshot holds may have changed).</summary>
    protected void PollSoon() => nextPoll = DateTime.MinValue;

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
