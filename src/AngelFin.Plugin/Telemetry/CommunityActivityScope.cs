namespace AngelFin.Plugin.Telemetry;

/// <summary>
/// Async-local activity scope for the <c>X-AngelFin-Activity</c> header
/// (PLG-073). Background plugin activity (generation runner, sync tasks,
/// telemetry timers) defaults to <see cref="BackgroundActivity"/>; user-initiated
/// Community actions wrap their work in <see cref="User"/>, which flows across
/// awaited calls on the same execution context and restores the previous value
/// on dispose.
/// </summary>
public static class CommunityActivityScope
{
    /// <summary>Value sent for non-interactive plugin traffic (default).</summary>
    public const string BackgroundActivity = "background";

    /// <summary>Value sent for actions a human triggered in the dashboard.</summary>
    public const string UserActivity = "user";

    private static readonly AsyncLocal<string?> Current = new();

    /// <summary>Current activity value: "user" inside a <see cref="User"/> scope, else "background".</summary>
    public static string CurrentActivity => Current.Value ?? BackgroundActivity;

    /// <summary>
    /// Marks the current async flow as a user-initiated Community action.
    /// Dispose to restore the prior activity value.
    /// </summary>
    public static IDisposable User() => new Scope();

    private sealed class Scope : IDisposable
    {
        private readonly string? _previous;
        private bool _disposed;

        internal Scope()
        {
            _previous = Current.Value;
            Current.Value = UserActivity;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Current.Value = _previous;
        }
    }
}
