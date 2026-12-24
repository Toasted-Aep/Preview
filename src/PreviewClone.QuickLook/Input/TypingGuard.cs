using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using PreviewClone.QuickLook.Shell;
using Windows.Win32.UI.Accessibility;

namespace PreviewClone.QuickLook.Input;

/// <summary>What has the focus in the program in front.</summary>
public enum FocusedElement
{
    /// <summary>There was no answer in time.</summary>
    Unknown,

    /// <summary>A text field: a space must reach it.</summary>
    TextField,

    /// <summary>A list in which nothing is selected.</summary>
    ListWithoutSelection,

    /// <summary>Something else, for example a selected file.</summary>
    Other,
}

/// <summary>Tells whether the user is typing text, so that a space must reach the program, or whether there is nothing to look at.</summary>
public interface ITypingGuard
{
    /// <summary>Asks what has the focus.</summary>
    /// <param name="limit">The longest time the answer may take.</param>
    /// <returns>The answer.</returns>
    FocusedElement GetFocused(TimeSpan limit);
}

/// <summary>Asks UI Automation which element has the focus. It answers from the other program, so the time is limited.</summary>
public sealed class TypingGuard : ITypingGuard, IDisposable
{
    private readonly ComThread _thread;
    private readonly ILogger _logger;
    private IUIAutomation? _automation;

    /// <summary>Initializes a new instance of the <see cref="TypingGuard"/> class.</summary>
    /// <param name="logger">The logger.</param>
    public TypingGuard(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _thread = new ComThread("Quick Look focus", isSta: false);
        _ = _thread.InvokeAsync(Prepare); // the first call takes a while
    }

    /// <inheritdoc />
    public FocusedElement GetFocused(TimeSpan limit)
    {
        var answer = _thread.InvokeAsync(() =>
        {
            Prepare();
            return _automation?.GetFocusedElement() is not { } element ? FocusedElement.Unknown
                : IsTextField(element.CurrentControlType) ? FocusedElement.TextField
                : HasNoSelection(element) ? FocusedElement.ListWithoutSelection
                : FocusedElement.Other;
        });
        try
        {
            return answer.Wait(limit) ? answer.Result : FocusedElement.Unknown;
        }
        catch (AggregateException ex) when (ex.InnerException is COMException or InvalidCastException or ObjectDisposedException)
        {
            _logger.LogDebug(ex.InnerException, "UI Automation could not name the focused element.");
            return FocusedElement.Unknown;
        }
    }

    /// <inheritdoc />
    public void Dispose() => _thread.Dispose();

    /// <summary>Returns whether text is typed into a kind of control. A search box is an edit field to UI Automation.</summary>
    /// <param name="type">The kind.</param>
    /// <returns><see langword="true"/> for text fields.</returns>
    internal static bool IsTextField(UIA_CONTROLTYPE_ID type)
        => type is UIA_CONTROLTYPE_ID.UIA_EditControlTypeId or UIA_CONTROLTYPE_ID.UIA_ComboBoxControlTypeId or UIA_CONTROLTYPE_ID.UIA_DocumentControlTypeId;

    /// <summary>Returns whether the element is a list, or an item of one, and nothing in the list is selected.</summary>
    private static bool HasNoSelection(IUIAutomationElement element)
    {
        if (element.GetCurrentPattern(UIA_PATTERN_ID.UIA_SelectionItemPatternId) is IUIAutomationSelectionItemPattern item)
        {
            if (item.CurrentIsSelected || item.CurrentSelectionContainer is not { } container)
            {
                return false;
            }

            element = container;
        }

        return element.GetCurrentPattern(UIA_PATTERN_ID.UIA_SelectionPatternId) is IUIAutomationSelectionPattern list && list.GetCurrentSelection().Length == 0;
    }

    private void Prepare() => _automation ??= (IUIAutomation)new CUIAutomation8();
}
