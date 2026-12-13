using System;

namespace XivMcp.Util;

/// <summary>Undoes a subscription (an IPC event handler) once, when disposed.</summary>
internal sealed class Unsubscribe(Action undo) : IDisposable
{
    private Action? undo = undo;

    public void Dispose()
    {
        undo?.Invoke();
        undo = null;
    }
}
