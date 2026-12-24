using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Windows.AppLifecycle;
using PreviewClone.App.Interop;
using PreviewClone.QuickLook.Host;

namespace PreviewClone.App.Hosting;

/// <summary>
/// One App for all files (Milestone 5): Windows elects the first start (<see cref="AppInstance.FindOrRegisterForKey"/>), every
/// other one hands its files over through a named pipe and ends.
/// </summary>
/// <remarks>
/// A run with <c>--data-root</c> (automated checks) is on its own, as before, unless <c>--quick-look</c> asks for the behaviour of
/// the real App; its key then belongs to that folder.
/// </remarks>
internal sealed class SingleInstance : IDisposable
{
    private const int Attempts = 8;
    private const string Ending = "ending";
    private static readonly TimeSpan s_retry = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan s_answerTime = TimeSpan.FromSeconds(4);
    private readonly Queue<InstanceRequest> _requests = [];
    private readonly Lock _gate = new();
    private readonly InstanceChannel? _channel;
    private Action? _arrived;
    private bool _isEnding;

    private SingleInstance(string? key)
    {
        IsElected = key is not null;
        if (key is not null)
        {
            _channel = new InstanceChannel(key, NullLogger.Instance);
            _channel.Listen(OnRequestAsync);
        }
    }

    /// <summary>Gets a value indicating whether this start gets the files of all others, and may stay in memory without a window.</summary>
    public bool IsElected { get; }

    /// <summary>Gets or sets what runs commands of automated checks, or <see langword="null"/> to refuse them.</summary>
    public Func<string, Task<string>>? CommandHandler { get; set; }

    /// <summary>Hands the files over to the running App, or makes this start the running App.</summary>
    /// <param name="options">The command line.</param>
    /// <returns>This start's place, or <see langword="null"/> when another App took the files.</returns>
    public static SingleInstance? Acquire(CommandLineOptions options)
    {
        if (GetKey(options) is not { } key)
        {
            return new SingleInstance(null);
        }

        for (var i = 0; i < Attempts; i++)
        {
            var main = AppInstance.FindOrRegisterForKey(key);
            if (main.IsCurrent)
            {
                return new SingleInstance(key);
            }

            // This start was asked for by the user, so Windows lets it hand on the right to come to the front.
            NativeMethods.AllowSetForegroundWindow(main.ProcessId);
            var files = ActivationFiles.Get(options.Files, NullLogger.Instance);
            var answer = InstanceChannel.SendAsync(key, new InstanceRequest(files, IsBackgroundStart(options)), s_answerTime).GetAwaiter().GetResult();
            if (answer is not (null or Ending))
            {
                return null;
            }

            // It is just ending, and its key becomes free, or it hangs. The files must open either way.
            if (answer is null && i >= 2)
            {
                break;
            }

            Thread.Sleep(s_retry);
        }

        return new SingleInstance(null);
    }

    /// <summary>Returns the key that all starts share, or <see langword="null"/> for a start on its own.</summary>
    /// <param name="options">The command line.</param>
    /// <returns>The key.</returns>
    public static string? GetKey(CommandLineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var root = options.Switches.GetValueOrDefault("data-root");
        return string.IsNullOrWhiteSpace(root) ? InstanceChannel.GetKey(AppPaths.Default.Root)
            : options.Switches.ContainsKey("quick-look") ? InstanceChannel.GetKey(root)
            : null;
    }

    /// <summary>Returns whether Windows started the App at sign-in: then nothing is shown.</summary>
    /// <param name="options">The command line.</param>
    /// <returns><see langword="true"/> for a start in the background.</returns>
    public static bool IsBackgroundStart(CommandLineOptions options) => options.Switches.ContainsKey("background") || ActivationFiles.IsSignIn();

    /// <summary>Takes the requests that came so far.</summary>
    /// <returns>The requests.</returns>
    public IReadOnlyList<InstanceRequest> Take()
    {
        lock (_gate)
        {
            var requests = _requests.ToArray();
            _requests.Clear();
            return requests;
        }
    }

    /// <summary>Says that the App ends, unless another start has handed something over that nobody has looked at yet.</summary>
    /// <returns><see langword="false"/> when there is such a request. From <see langword="true"/> on none is accepted: that start becomes the next App.</returns>
    public bool TryEnd()
    {
        lock (_gate)
        {
            return _isEnding = _requests.All(r => r.IsBackground && r.Files.Count == 0);
        }
    }

    /// <summary>Reports every further request, on a pool thread.</summary>
    /// <param name="arrived">Called after each request; <see cref="Take"/> returns it.</param>
    public void OnArrival(Action arrived)
    {
        bool isWaiting;
        lock (_gate)
        {
            _arrived = arrived;
            isWaiting = _requests.Count > 0;
        }

        if (isWaiting)
        {
            arrived();
        }
    }

    /// <summary>The App ends: the next start is a new App.</summary>
    public void Release()
    {
        if (IsElected)
        {
            AppInstance.GetCurrent().UnregisterKey();
        }

        _channel?.Dispose();
    }

    /// <inheritdoc />
    public void Dispose() => _channel?.Dispose();

    private async Task<string> OnRequestAsync(InstanceRequest request)
    {
        if (request.Command is { } command)
        {
            return CommandHandler is { } handler ? await handler(command).ConfigureAwait(false) : "refused";
        }

        Action? arrived;
        lock (_gate)
        {
            if (_isEnding)
            {
                return Ending;
            }

            _requests.Enqueue(request);
            arrived = _arrived;
        }

        arrived?.Invoke();
        return "ok";
    }
}
