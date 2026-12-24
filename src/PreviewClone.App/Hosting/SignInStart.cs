using PreviewClone.App.Interop;
using PreviewClone.QuickLook.Host;
using Windows.ApplicationModel;

namespace PreviewClone.App.Hosting;

/// <summary>"Start Quick Look silently at Windows sign-in": a startup task of the installed App, an entry in the registry otherwise.</summary>
internal sealed class SignInStart
{
    /// <summary>The startup task in the manifest of the package.</summary>
    private const string TaskId = "PreviewQuickLook";
    private const int NoPackage = 15700; // APPMODEL_ERROR_NO_PACKAGE
    private readonly bool _isTest;
    private readonly RunKeyStart? _entry;

    /// <summary>Initializes a new instance of the <see cref="SignInStart"/> class.</summary>
    /// <param name="options">The command line. An automated check (<c>--data-root</c>) never changes what Windows starts.</param>
    public SignInStart(CommandLineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _isTest = options.Switches.ContainsKey("data-root");
        var length = 0;
        if (NativeMethods.GetCurrentPackageFullName(ref length, 0) == NoPackage)
        {
            _entry = new RunKeyStart("PreviewClone", $"\"{Environment.ProcessPath}\" --background");
        }
    }

    /// <summary>Reads whether Windows starts the App.</summary>
    /// <returns>The state.</returns>
    public async Task<SignInStartState> GetAsync()
        => _isTest ? SignInStartState.Unavailable : _entry?.Get() ?? Map((await StartupTask.GetAsync(TaskId)).State);

    /// <summary>Changes whether Windows starts the App.</summary>
    /// <param name="isOn">Whether it should.</param>
    /// <returns>The state after it.</returns>
    public async Task<SignInStartState> SetAsync(bool isOn)
    {
        if (_isTest)
        {
            return SignInStartState.Unavailable;
        }

        if (_entry is not null)
        {
            return _entry.Set(isOn);
        }

        var task = await StartupTask.GetAsync(TaskId);
        if (isOn)
        {
            return Map(await task.RequestEnableAsync());
        }

        task.Disable();
        return Map(task.State);
    }

    private static SignInStartState Map(StartupTaskState state) => state switch
    {
        StartupTaskState.Enabled => SignInStartState.On,
        StartupTaskState.Disabled => SignInStartState.Off,
        StartupTaskState.DisabledByUser => SignInStartState.OffInWindows,
        _ => SignInStartState.Unavailable,
    };
}
