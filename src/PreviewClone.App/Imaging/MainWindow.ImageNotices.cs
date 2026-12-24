using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace PreviewClone.App;

/// <summary>
/// The notice bar over the image canvas: a 16-bit picture that was opened with 8 bits, and that its first edit makes a copy.
/// It belongs to the active document and stays until it is closed, because it explains what Save will do.
/// </summary>
public sealed partial class MainWindow
{
    private InfoBar? _imageNoticeBar;

    private void UpdateImageNotice()
    {
        if (ViewModel.ImageNotice is not { } notice)
        {
            if (_imageNoticeBar is not null)
            {
                _imageNoticeBar.IsOpen = false;
            }

            return;
        }

        if (_imageNoticeBar is null)
        {
            _imageNoticeBar = AddStatusBar();
            _imageNoticeBar.IsClosable = true;
            _imageNoticeBar.CloseButtonClick += (_, _) => ViewModel.DismissImageNotice();
            AutomationProperties.SetAutomationId(_imageNoticeBar, "ImageNotice");
        }

        _imageNoticeBar.Message = notice;
        _imageNoticeBar.IsOpen = true;
    }
}
