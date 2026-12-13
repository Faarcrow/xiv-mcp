using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using XivMcp.Caching;
using XivMcp.Connect;

namespace XivMcp.Util;

/// <summary>
/// Read-modify-write of a file in pluginConfigs/XivMcp that several game clients on one PC share (they run the same plugin install):
/// a named mutex per file keeps two clients from writing it at once.
/// </summary>
internal static class SharedFile
{
    public static void Locked(string path, Action body) => Locked(path, () => { body(); return 0; });

    public static T Locked<T>(string path, Func<T> body)
    {
        using var mutex = Open(path);
        var owned = Take(mutex, TimeSpan.FromSeconds(5));
        try { return body(); }
        finally
        {
            if (owned) mutex.ReleaseMutex();
        }
    }

    /// <summary>Runs <paramref name="body"/> under the file's mutex only if it is free right now: false, without running it, while another client holds it.</summary>
    public static bool TryLocked<T>(string path, Func<T> body, out T result)
    {
        using var mutex = Open(path);
        if (!Take(mutex, TimeSpan.Zero))
        {
            result = default!;
            return false;
        }
        try { result = body(); }
        finally { mutex.ReleaseMutex(); }
        return true;
    }

    private static Mutex Open(string path)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToLowerInvariant())))[..24];
        return new Mutex(false, $@"Local\XivMcp.{hash}");
    }

    private static bool Take(Mutex mutex, TimeSpan wait)
    {
        try { return mutex.WaitOne(wait); }
        catch (AbandonedMutexException) { return true; } // the other client died while holding it: the file is ours now
    }

    /// <summary>
    /// Writes the file whole through a temp file, so a crash or another client never reads it half written. The temp file is this
    /// process's own: when the mutex wasn't had in time (<see cref="Locked{T}"/> goes on without it), two clients don't share one.
    /// </summary>
    public static void WriteAtomic(string path, string text)
    {
        var tmp = $"{path}.{Environment.ProcessId}.tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>
/// A JSON list file of pluginConfigs/XivMcp that every game client on this PC shares, whose entries have a key property (approvals by
/// Id, decisions by Key, characters by ContentId): <see cref="Save"/> writes what this client changed since it last read or wrote the
/// file (new, changed and removed entries), merged under the file's mutex with what the file holds now (<see cref="KeyedFile"/>),
/// atomically, and returns the merged list, other clients' changes included. Callers hold their own lock.
/// </summary>
internal sealed class SharedJsonList<T>(string fileName, string keyProperty) where T : class
{
    private string FilePath => Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), fileName);

    // Each entry's JSON as this client last read or wrote it, by key: an entry that differs from it is this client's change.
    private Dictionary<string, string> known = new(StringComparer.Ordinal);

    // The file's text as this client last read or wrote it: another client wrote it when the file holds something else. (Its write
    // time and size missed a write in the same clock tick with the same length; its file id, new with every atomic write, can only
    // be read with the file open, which is no cheaper than reading it.)
    private string? lastText;

    // The last save failed: this client's changes are only in memory, and go to the file before anything is read from it.
    private bool unsaved;

    // When the file is looked at again for other clients' changes (callers may ask every frame).
    private DateTime nextLook;

    public List<T> Load() => SharedFile.Locked(FilePath, () => Parse(File.Exists(FilePath) ? File.ReadAllText(FilePath) : null));

    /// <summary>
    /// <paramref name="current"/> with other game clients' changes when one wrote the file since this client last read or wrote it, else
    /// null; after a failed save, it is saved again instead (with theirs taken in). Looks at the file at most once a second.
    /// </summary>
    public List<T>? Refresh(List<T> current)
    {
        if (unsaved) return Save(current);
        if (DateTime.UtcNow < nextLook) return null;
        nextLook = DateTime.UtcNow + TimeSpan.FromSeconds(1);
        // Read under the file's mutex, never beside a writer: its move over the file fails while a read has it open. The caller may be
        // the game thread, so while another client holds the mutex this look is skipped (the next one comes a second later).
        return SharedFile.TryLocked(FilePath, () =>
        {
            var text = File.Exists(FilePath) ? File.ReadAllText(FilePath) : null;
            return text == lastText ? null : Parse(text);
        }, out var fresh) ? fresh : null;
    }

    public List<T> Save(IEnumerable<T> current)
    {
        var entries = current.Select(e => JsonSerializer.SerializeToNode(e)).Select(n => (Key: KeyedFile.KeyOf(n, keyProperty), Json: n!.ToJsonString()))
            .Where(e => e.Key is not null).Select(e => (Key: e.Key!, e.Json)).ToList();
        var keys = entries.Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        var mine = entries.Where(e => !known.TryGetValue(e.Key, out var was) || was != e.Json).ToList();
        var removed = known.Keys.Where(k => !keys.Contains(k)).ToList();
        unsaved = true; // until the write below went through
        return SharedFile.Locked(FilePath, () =>
        {
            var onDisk = File.Exists(FilePath) ? File.ReadAllText(FilePath) : null;
            // A file that isn't a list any more would be written over as empty: write every entry this client holds then.
            if (!KeyedFile.Readable(onDisk))
            {
                Svc.Log.Warning($"[MCP] {fileName} could not be read; writing this client's {entries.Count} entries over it.");
                (mine, removed) = (entries, []);
            }
            var composed = KeyedFile.Compose(mine, onDisk, keyProperty, removed);
            SharedFile.WriteAtomic(FilePath, composed.Text);
            unsaved = false;
            return Parse(composed.Text);
        });
    }

    private List<T> Parse(string? text)
    {
        known = new(StringComparer.Ordinal);
        lastText = text;
        var list = new List<T>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        JsonArray entries;
        try { entries = JsonNode.Parse(text) as JsonArray ?? []; }
        catch (JsonException ex)
        {
            Svc.Log.Warning($"[MCP] Could not read {fileName}: {ex.Message}");
            return list;
        }
        foreach (var node in entries)
        {
            // One entry this version can't read leaves the others readable (it stays in the file as it is).
            T? item;
            try { item = node?.Deserialize<T>(); }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException) { continue; }
            if (item is null) continue;
            list.Add(item);
            // As this client would write it, so an entry it doesn't touch never counts as changed.
            var again = JsonSerializer.SerializeToNode(item);
            if (KeyedFile.KeyOf(again, keyProperty) is { } key) known[key] = again!.ToJsonString();
        }
        return list;
    }
}

/// <summary>
/// The MCP port of each game account seen on this PC (pluginConfigs/XivMcp/ports.json), so every client gets its own and an account
/// keeps its port across restarts (see <see cref="PortPlan"/>).
/// </summary>
internal static class PortStore
{
    private static string File => Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "ports.json");

    public static int ForAccount(string account, int basePort, Func<int, bool> isFree) =>
        SharedFile.Locked(File, () =>
        {
            var map = Read();
            var port = PortPlan.ForAccount(account, map, basePort, isFree);
            if (!map.TryGetValue(account, out var known) || known != port) { map[account] = port; Write(map); }
            return port;
        });

    public static void Rename(string from, string to) =>
        SharedFile.Locked(File, () =>
        {
            var map = Read();
            PortPlan.Rename(map, from, to);
            Write(map);
        });

    /// <summary>The configured first port changed: assign ports afresh from it.</summary>
    public static void Reset() => SharedFile.Locked(File, () => { try { System.IO.File.Delete(File); } catch { /* none */ } });

    public static IReadOnlyDictionary<string, int> All() => SharedFile.Locked(File, Read);

    private static Dictionary<string, int> Read()
    {
        try { return System.IO.File.Exists(File) ? JsonSerializer.Deserialize<Dictionary<string, int>>(System.IO.File.ReadAllText(File)) ?? [] : []; }
        catch { return []; }
    }

    private static void Write(Dictionary<string, int> map)
    {
        try { SharedFile.WriteAtomic(File, JsonSerializer.Serialize(map)); }
        catch (Exception ex) { Svc.Log.Warning($"[MCP] Could not save ports.json: {ex.Message}"); }
    }

    /// <summary>Whether nothing listens on the port yet (tries to take it for a moment).</summary>
    public static bool IsFree(int port)
    {
        var probe = new HttpListener();
        try
        {
            probe.Prefixes.Add($"http://localhost:{port}/");
            probe.Start();
            return true;
        }
        catch { return false; }
        finally
        {
            try { probe.Close(); } catch { /* not started */ }
        }
    }
}
