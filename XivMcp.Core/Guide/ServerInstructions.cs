using System;
using System.Collections.Generic;
using System.Linq;

namespace XivMcp.Guide;

/// <summary>
/// The server instructions an AI app gets when it connects, built from the guide for that session: only tools the session lists are
/// named, and the waiting advice fits the app. Apps that search tools show the model little more than these instructions up front
/// (Codex only their first line), so the first line says what XIV MCP covers in the player's words.
/// </summary>
public static class ServerInstructions
{
    /// <summary>Claude Code cuts server instructions here; the text is kept well below it.</summary>
    public const int Limit = 4096;

    /// <summary>Codex shows only the first line, cut here, before the model searches.</summary>
    public const int FirstLineLimit = 250;

    public static string Build(Func<string, bool> listed, ClientApp app, bool tasks = false)
    {
        var routing = AssistantGuide.Topics
            .Select(t => (Topic: t, Tools: t.Tools.Where(listed).ToList()))
            .Where(x => x.Tools.Count > 0)
            .Select(x => $"- {x.Topic.Title} [{x.Topic.Id}]: {string.Join(", ", x.Tools.Select(n => $"`{n}`"))}");
        var text = AssistantGuide.InstructionsTemplate.Replace("\r\n", "\n")
            .Replace("{routing}", string.Join("\n", routing))
            .Replace("{waiting}", Waiting(app, tasks));
        // A rule that names a tool this session doesn't list would send the model after a tool it can't call.
        var lines = text.Split('\n').Where(l => !l.StartsWith("- ", StringComparison.Ordinal) || AssistantGuide.MentionedTools(l).All(listed));
        return string.Join("\n", lines).Trim();
    }

    /// <summary>How to learn how a background job went, in this app.</summary>
    public static string Waiting(ClientApp app, bool tasks = false)
    {
        // The app runs wait_for_job as an MCP task: it returns at once and the app wakes the assistant when the job stops.
        if (tasks)
            return "Then call `wait_for_job`: your app runs it in the background, so keep talking with the player; you are told when the job stops.";
        var waiting = ClientApps.Waiting(app);
        return waiting.Backgrounds
            ? "Then wait for it with `wait_for_job`: a long wait moves to the background, so you can keep talking with the player."
            : $"Watch it with `wait_for_job` while the player waits too (it returns when the job stops, at most after {waiting.Limit.TotalSeconds:0} seconds); " +
              "otherwise end your turn and look with `get_job` when asked. Never call `get_job` in a loop.";
    }
}
