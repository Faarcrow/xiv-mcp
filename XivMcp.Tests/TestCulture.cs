using System.Globalization;
using System.Runtime.CompilerServices;
using XivMcp.Locale;

namespace XivMcp.Tests;

/// <summary>
/// Tests run the way the plugin runs tool code: the permission gate gives every tool call <see cref="ResultText.Culture"/>, so the text
/// it writes for the assistant reads the same whatever the machine's region. Tests call that code directly, outside a call, so the
/// test run gets it as its default. (Text for the player never depends on it: it follows <see cref="GameLocale"/>.)
/// </summary>
internal static class TestCulture
{
    [ModuleInitializer]
    internal static void Use()
    {
        CultureInfo.DefaultThreadCurrentCulture = ResultText.Culture;
        CultureInfo.CurrentCulture = ResultText.Culture;
    }
}
