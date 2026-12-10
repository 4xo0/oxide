using System;

namespace Oxide.Diagnostics;

public static class OxideLog
{
    public static Action<string>? Log;

    internal static void Write(string message)
    {
        var sink = Log;
        if (sink is null)
            return;

        try { sink("[oxide] " + message); }
        catch { }
    }
}
