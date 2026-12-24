using PreviewClone.Scene3D.Native;

namespace PreviewClone.App.Scene3D;

/// <summary>Turns failures of 3D operations into the text shown to the user.</summary>
internal static class Scene3DFailure
{
    /// <summary>What the user is told once the native engine has stopped (it refuses every call until the App restarts).</summary>
    public const string EngineStoppedMessage =
        "The 3D engine stopped after an internal error. 3D scenes can’t be opened, edited or saved until you restart Preview Clone. "
        + "Your other documents aren’t affected: save them first, then close and reopen the app.";

    /// <summary>Returns whether the failure means that the native engine has stopped.</summary>
    /// <param name="exception">The failure.</param>
    /// <returns>Whether only a restart helps.</returns>
    public static bool IsEngineStopped(Exception? exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is Scene3DNativeException { IsEngineFaulted: true })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Describes a failure.</summary>
    /// <param name="exception">The failure.</param>
    /// <returns>The user-facing text.</returns>
    public static string Describe(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return IsEngineStopped(exception) ? EngineStoppedMessage : exception.Message;
    }
}
