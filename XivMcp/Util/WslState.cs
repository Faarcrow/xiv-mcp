using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XivMcp.Connect;

namespace XivMcp.Util;

/// <summary>
/// Which WSL distros run now. Touching a distro's files (\\wsl.localhost\...) starts it, so XIV MCP looks into a distro only while it
/// runs, and never starts one. <c>wsl.exe --list --running --quiet</c> answers without starting anything (checked 2026-12-12: a
/// stopped distro stayed stopped). <see cref="IsRunning"/> is the last answer, cheap enough for a window; <see cref="Check"/> asks
/// again, off the framework thread.
/// </summary>
internal static class WslState
{
    private static readonly IReadOnlySet<string> None = new HashSet<string>();
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static volatile IReadOnlySet<string> running = None;
    private static DateTime checkedAt = DateTime.MinValue;

    /// <summary>Whether the distro ran at the last <see cref="Check"/>; false before the first one.</summary>
    public static bool IsRunning(string distro) => running.Contains(distro);

    /// <summary>
    /// Asks wsl.exe which of the registered distros run. Answers within a second of each other are shared. Not on the framework thread:
    /// wsl.exe takes a moment to answer.
    /// </summary>
    public static async Task Check()
    {
        var distros = AppInstaller.Hosts.Where(h => h.IsWsl).Select(h => h.Distro).ToList();
        if (distros.Count == 0) return;
        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (DateTime.UtcNow - checkedAt < TimeSpan.FromSeconds(1)) return;
            running = await Query(distros).ConfigureAwait(false);
            checkedAt = DateTime.UtcNow;
        }
        finally { Gate.Release(); }
    }

    private static async Task<IReadOnlySet<string>> Query(List<string> distros)
    {
        var wsl = Path.Combine(Environment.SystemDirectory, "wsl.exe");
        if (!File.Exists(wsl)) return None;
        try
        {
            var start = new ProcessStartInfo(wsl)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var arg in new[] { "--list", "--running", "--quiet" }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            using var output = new MemoryStream();
            var copy = process.StandardOutput.BaseStream.CopyToAsync(output);
            _ = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                await copy.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(); } catch { /* gone meanwhile */ }
                Svc.Log.Warning("[MCP] wsl.exe did not say within 5 seconds which distros run: none counts as running.");
                return None;
            }
            return WslList.Running(output.ToArray(), distros);
        }
        catch (Exception ex)
        {
            Svc.Log.Debug($"[MCP] Could not ask wsl.exe which distros run: {ex.Message}");
            return None;
        }
    }
}
