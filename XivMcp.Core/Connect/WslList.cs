using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace XivMcp.Connect;

/// <summary>
/// The distros <c>wsl.exe --list --running --quiet</c> reports, one name per line. wsl.exe writes UTF-16 when its output is
/// redirected (UTF-8 with WSL_UTF8=1 on newer WSL); with nothing running it prints a message in the system's language instead. Only
/// lines naming a registered distro count, so that message never reads as a distro.
/// </summary>
public static class WslList
{
    public static IReadOnlySet<string> Running(ReadOnlySpan<byte> output, IEnumerable<string> registered)
    {
        var known = registered.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(n => n, StringComparer.OrdinalIgnoreCase);
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in Decode(output).Split('\n'))
            if (known.TryGetValue(line.Trim().Trim('\0', '\uFEFF').Trim(), out var name)) running.Add(name);
        return running;
    }

    /// <summary>UTF-16 (little endian, as wsl.exe writes it) or UTF-8, told by a byte order mark or by the zero bytes UTF-16 puts after ASCII.</summary>
    public static string Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])) return Encoding.Unicode.GetString(bytes[2..]);
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) return Encoding.UTF8.GetString(bytes[3..]);
        var zeros = 0;
        for (var i = 1; i < bytes.Length; i += 2)
            if (bytes[i] == 0) zeros++;
        return bytes.Length >= 2 && zeros * 4 >= bytes.Length ? Encoding.Unicode.GetString(bytes) : Encoding.UTF8.GetString(bytes);
    }
}
