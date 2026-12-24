using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PreviewClone.App.Glass;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.QuickLook;
using PreviewClone.QuickLook.Media;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>What the user wants to do with a cut file.</summary>
internal enum TrimAnswer
{
    /// <summary>Go on cutting.</summary>
    Cancel,

    /// <summary>Write over the original.</summary>
    Replace,

    /// <summary>Write a new file next to the original.</summary>
    NewClip,
}

/// <summary>Cutting a video or sound file inside Quick Look: the bar with the handles, playing the part, and writing it.</summary>
internal sealed class MediaTrimController : IDisposable
{
    private readonly MediaViewer _viewer;
    private readonly IVersionStore _versions;
    private readonly ILogger _logger;
    private readonly TrimTimeline _timeline;
    private readonly FontIcon _playIcon = QuickLookPeekWindow.Glyph("\uE768", 16);
    private readonly Button _play;
    private readonly TextBlock _length = new() { FontSize = 13, MinWidth = 64, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    private CancellationTokenSource? _writing;

    /// <summary>Initializes a new instance of the <see cref="MediaTrimController"/> class.</summary>
    /// <param name="viewer">The viewer with the player.</param>
    /// <param name="versions">Keeps the original when it is replaced.</param>
    /// <param name="logger">The logger.</param>
    public MediaTrimController(MediaViewer viewer, IVersionStore versions, ILogger logger)
    {
        _viewer = viewer;
        _versions = versions;
        _logger = logger;
        _timeline = new TrimTimeline(viewer.Path, viewer.Info);
        _timeline.RangeChanged += (_, time) =>
        {
            _viewer.Pause();
            _viewer.Seek(time);
            Update();
        };
        _timeline.Sought += (_, time) => _viewer.Seek(time);
        _play = QuickLookPeekWindow.IconButton(_playIcon, "Play the Clip", TogglePlay);
        var content = new Grid { ColumnSpacing = 10, Height = TrimTimeline.StripHeight };
        FrameworkElement[] columns = [_play, _timeline, _length];
        for (var i = 0; i < columns.Length; i++)
        {
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetColumn(columns[i], i);
            content.Children.Add(columns[i]);
        }

        _play.VerticalAlignment = VerticalAlignment.Center;
        Element = new GlassCapsule { Height = TrimTimeline.StripHeight + 16, CornerRadius = new CornerRadius(18), Padding = new Thickness(8, 8, 12, 8), Children = { content } };
        Update();
    }

    /// <summary>Gets the bar.</summary>
    public FrameworkElement Element { get; }

    /// <summary>Gets the part that is kept.</summary>
    public TrimRange Range => _timeline.Range;

    /// <summary>Gets a short text for automated checks.</summary>
    public string Detail => $"trim {FormatExact(Range.Start)}-{FormatExact(Range.End)} of {FormatExact(Range.Duration)}, {_timeline.PictureCount} pictures";

    /// <summary>Returns a time with tenths of a second.</summary>
    /// <param name="time">The time.</param>
    /// <returns>For example 1:02.3.</returns>
    public static string FormatExact(TimeSpan time) => MediaTransportBar.Format(time) + string.Create(CultureInfo.InvariantCulture, $".{time.Milliseconds / 100}");

    /// <summary>Changes the part.</summary>
    /// <param name="start">The first moment.</param>
    /// <param name="end">The moment after the last one.</param>
    public void SetRange(TimeSpan start, TimeSpan end)
    {
        _timeline.Range = Range.Revert().WithEnd(end).WithStart(start);
        Update();
    }

    /// <summary>Puts both handles back.</summary>
    public void Revert()
    {
        _timeline.Range = Range.Revert();
        _viewer.Seek(TimeSpan.Zero);
        Update();
    }

    /// <summary>Plays the part, or pauses.</summary>
    public void TogglePlay()
    {
        if (_viewer.IsPlaying)
        {
            _viewer.Pause();
        }
        else
        {
            _viewer.Seek(Range.PlayFrom(_viewer.Position));
            _viewer.Play();
        }
    }

    /// <summary>The player went on.</summary>
    /// <param name="position">Where it is.</param>
    /// <param name="isPlaying">Whether it plays.</param>
    public void OnPosition(TimeSpan position, bool isPlaying)
    {
        if (isPlaying && position >= Range.End)
        {
            _viewer.Pause();
            _viewer.Seek(Range.Start);
            (position, isPlaying) = (Range.Start, false);
        }

        _timeline.SetPosition(position);
        var glyph = isPlaying ? "\uE769" : "\uE768";
        if (_playIcon.Glyph != glyph)
        {
            _playIcon.Glyph = glyph;
            QuickLookPeekWindow.Name(_play, isPlaying ? "Pause" : "Play the Clip");
        }
    }

    /// <summary>Asks what to do, as macOS does.</summary>
    /// <param name="root">The window.</param>
    /// <returns>The answer.</returns>
    public async Task<TrimAnswer> AskAsync(XamlRoot root)
    {
        var name = Path.GetFileName(_viewer.Path);
        var text = $"The part you keep is {FormatExact(Range.Length)} long. “Replace” changes “{name}”; “New Clip” saves a new file next to it.";
        if (!CanReplace)
        {
            text = $"Windows cannot write {Path.GetExtension(name)} files. The part you keep ({FormatExact(Range.Length)}) is saved as a new file next to “{name}”.";
        }
        else if (!CanKeepOriginal)
        {
            text += " This file is too large for the version history: replacing it cannot be undone.";
        }
        else
        {
            text += " The original stays in the version history.";
        }

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = "Save the trimmed clip",
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = CanReplace ? "Replace" : string.Empty,
            SecondaryButtonText = "New Clip",
            CloseButtonText = "Cancel",
            DefaultButton = CanReplace && CanKeepOriginal ? ContentDialogButton.Primary : ContentDialogButton.Secondary,
        };
        return await dialog.ShowAsync() switch { ContentDialogResult.Primary => TrimAnswer.Replace, ContentDialogResult.Secondary => TrimAnswer.NewClip, _ => TrimAnswer.Cancel };
    }

    /// <summary>Gets a value indicating whether Windows can write the type of the file.</summary>
    public bool CanReplace => MediaTrimmer.GetTargetExtension(_viewer.Path, _viewer.Info.HasVideo).Equals(Path.GetExtension(_viewer.Path), StringComparison.OrdinalIgnoreCase);

    /// <summary>Gets a value indicating whether the version history has room for the original.</summary>
    public bool CanKeepOriginal => new FileInfo(_viewer.Path).Length <= RetentionPolicy.Default.MaxBytesPerFile;

    /// <summary>Stops reading the file for the timeline.</summary>
    /// <returns>A task completing when nothing is read any more.</returns>
    public Task ReleaseFileAsync() => _timeline.StopAsync();

    /// <summary>Stops writing; the original is untouched.</summary>
    public void Stop() => _writing?.Cancel();

    /// <summary>Writes the part.</summary>
    /// <param name="answer">Where to.</param>
    /// <param name="progress">Gets values from 0 to 1.</param>
    /// <returns>The file that was written.</returns>
    public async Task<string> WriteAsync(TrimAnswer answer, IProgress<double> progress)
    {
        var path = _viewer.Path;
        var target = answer == TrimAnswer.Replace ? path : TrimRange.GetClipPath(Path.ChangeExtension(path, MediaTrimmer.GetTargetExtension(path, _viewer.Info.HasVideo)), File.Exists);

        // In the same folder, so that taking its place is one step for the file system.
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $"~{Guid.NewGuid():N}{Path.GetExtension(target)}");
        using var writing = _writing = new CancellationTokenSource();
        var range = Range;
        try
        {
            var result = await MediaTrimmer.TrimAsync(path, temporary, range.Start, range.End, progress, writing.Token);
            _logger.LogInformation("Trimmed {Name}: {How}.", Path.GetFileName(path), result.IsCopied ? "copied without loss" : "encoded again");
            if (answer == TrimAnswer.Replace)
            {
                if (CanKeepOriginal)
                {
                    _ = await _versions.SnapshotAsync(new VersionSnapshotRequest(path, VersionReasons.BeforeSave, SkipIfUnchanged: true), writing.Token)
                        ?? throw new IOException("The original could not be kept in the version history, so it was not replaced.");
                }

                writing.Token.ThrowIfCancellationRequested();
                await _viewer.ReleaseFileAsync(); // nobody can replace a file that is playing
                await Task.Run(() => FileReplacement.Commit(temporary, path), CancellationToken.None);
            }
            else
            {
                await Task.Run(() => File.Move(temporary, target), CancellationToken.None);
            }

            return target;
        }
        finally
        {
            _writing = null;
            if (!FileReplacement.CleanUp(temporary, path))
            {
                _logger.LogError("{Name} is gone; the clip stays in {Temporary}.", Path.GetFileName(path), temporary);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _writing?.Cancel();
        _timeline.Dispose();
    }

    private void Update() => _length.Text = FormatExact(Range.Length);
}
