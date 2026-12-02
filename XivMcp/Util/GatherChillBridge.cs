using System;
using XivMcp.Mcp;

namespace XivMcp.Util;

/// <summary>
/// Gather &amp; Chill (Ice's gathering plugin, which Questionable 16 and Satisfier gather with), through its IPC by name (its
/// IPC/GatherChillProvider.cs; the plugin is GPL, so none of its code is copied). A job gathers a list of items from its own list,
/// leaving the player's saved gather list alone, travels to the nodes itself and reports its outcome once travel and the node's
/// window have settled.
/// </summary>
internal static class GatherChillBridge
{
    public const string InternalName = "GatherChill";

    /// <summary>The owner name XIV MCP's jobs carry; Gather &amp; Chill only lets the owner cancel a job.</summary>
    private const string Owner = "XIV MCP";

    public static bool Loaded => PluginCompat.IsLoaded(InternalName);

    public static void Require()
    {
        if (!Loaded) throw new ToolException("Gather & Chill is not installed or not enabled.");
    }

    /// <summary>Gathering, or a job still settling. Never throws.</summary>
    public static bool Busy
    {
        get
        {
            try { return Loaded && Svc.PluginInterface.GetIpcSubscriber<bool>("GatherChill.IsBusy").InvokeFunc(); }
            catch (Exception) { return false; }
        }
    }

    /// <summary>Gather &amp; Chill has a route for the item.</summary>
    public static bool CanGather(uint itemId) => Svc.PluginInterface.GetIpcSubscriber<uint, bool>("GatherChill.CanGather").InvokeFunc(itemId);

    public enum Start { Started = 0, Busy = 1, NoRoute = 2, Invalid = 3, NotReady = 4 }

    /// <summary>
    /// Starts a job that gathers <paramref name="amount"/> more of each item, in the order given; with <paramref name="jobId"/> only
    /// that job's routes (ClassJob row: 16 Miner, 17 Botanist). The job id is empty unless it started; the message says why not.
    /// </summary>
    public static (Start Result, Guid Job, string Message) StartList((uint ItemId, int Amount)[] items, uint? jobId)
    {
        var (result, job, message) = jobId is { } j
            ? Svc.PluginInterface.GetIpcSubscriber<string, (uint, int)[], uint, (int, Guid, string)>("GatherChill.StartListJobForJob").InvokeFunc(Owner, items, j)
            : Svc.PluginInterface.GetIpcSubscriber<string, (uint, int)[], (int, Guid, string)>("GatherChill.StartListJob").InvokeFunc(Owner, items);
        return ((Start)result, job, message);
    }

    public enum JobState { Unknown = 0, Running = 1, Stopping = 2, Succeeded = 3, Failed = 4, Cancelled = 5 }

    /// <summary>A job's state, how many it gathered of how many, and its message.</summary>
    public static (JobState State, int Gathered, int Wanted, string Message) Job(Guid job)
    {
        var (state, gathered, wanted, message) = Svc.PluginInterface.GetIpcSubscriber<Guid, (int, int, int, string)>("GatherChill.GetJob").InvokeFunc(job);
        return ((JobState)state, gathered, wanted, message);
    }

    /// <summary>The job still runs or has not settled yet (travel, the node's window). Never throws.</summary>
    public static bool Settling(Guid job)
    {
        try { return Loaded && Job(job).State is JobState.Running or JobState.Stopping; }
        catch (Exception) { return false; }
    }

    /// <summary>Cancels XIV MCP's job if it still runs; never stops other gathering. Never throws.</summary>
    public static void Cancel(Guid job)
    {
        try { if (Loaded) Svc.PluginInterface.GetIpcSubscriber<string, Guid, bool>("GatherChill.CancelJob").InvokeFunc(Owner, job); }
        catch (Exception ex) { Svc.Log.Debug($"[MCP] GatherChill.CancelJob: {ex.Message}"); }
    }
}
