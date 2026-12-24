using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PreviewClone.App.Helpers;
using PreviewClone.App.Hosting;
using PreviewClone.App.Scene3D;
using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.Views;

/// <summary>
/// The 3D part of the Inspector's General tab (M4-DESIGN §8): format, prim / mesh / triangle / light / material / camera /
/// splat counts, volumes, up axis, metres per unit, time range, layer count, file size and edit policy, plus stage
/// reorientation (Y-up / Z-up) as an undoable edit.
/// </summary>
internal sealed partial class InspectorWindow
{
    private bool _reorienting;

    /// <summary>Re-renders the visible tab after the 3D scene or selection changed (edits, undo, time, selection).</summary>
    /// <param name="selectionChanged">Whether the selection changed (the General tab does not depend on it).</param>
    public void Refresh3D(bool selectionChanged = false)
    {
        if (_document is not { Kind: DocumentKind.Scene3D } || _reorienting)
        {
            return;
        }

        if (_selectedTab is null or InspectorTab.General)
        {
            if (!selectionChanged)
            {
                UiThread.Post(ShowTab);
            }
        }
        else if (_selectedTab is InspectorTab.Object3D or InspectorTab.Material3D or InspectorTab.Camera3D)
        {
            UiThread.Post(RefreshEditTab);
        }
    }

    private void Append3DSections(PreviewDocument doc)
    {
        if (doc.Kind != DocumentKind.Scene3D || _selectedTab is not (null or InspectorTab.General))
        {
            return;
        }

        if (_aiServices is not { } services)
        {
            return;
        }

        var view = Scene3DDocumentView.Get(doc, services.GetRequiredService<EngineServices>(), services.GetRequiredService<IPreferencesStore>(), _logger);
        if (view is null)
        {
            _content.Children.Add(Secondary("The 3D engine is not available, so scene details can’t be shown."));
            return;
        }

        var culture = CultureInfo.CurrentCulture;
        var snapshot = view.Snapshot;
        var stage = snapshot.StageInfo;
        string N(long value) => value.ToString("N0", culture);

        Header("Scene");
        Row("Format", view.StatusText);
        Row("Prims", N(snapshot.Prims.Count));
        Row("Meshes", N(snapshot.Meshes.Count));
        Row("Triangles", N(snapshot.TriangleCount));
        if (snapshot.SplatCount > 0)
        {
            Row("Splats", N(snapshot.SplatCount));
        }

        if (snapshot.Volumes.Count > 0)
        {
            Row("Volumes", string.Join(", ", snapshot.Volumes.Select(v => string.Format(culture, "{0} × {1} × {2}", v.Dimensions.X, v.Dimensions.Y, v.Dimensions.Z))));
        }

        Row("Materials", N(snapshot.Materials.Count));
        Row("Lights", N(snapshot.Lights.Count));
        Row("Cameras", N(snapshot.Cameras.Count));

        Header("Stage");
        Row("Metres per unit", stage.MetersPerUnit.ToString("0.####", culture));
        Row("Time range", stage.HasTimeRange
            ? string.Format(culture, "{0:0.##} – {1:0.##} ({2:0.##} fps, {3:0.00} s)", stage.StartTimeCode, stage.EndTimeCode, stage.TimeCodesPerSecond, (stage.EndTimeCode - stage.StartTimeCode) / stage.TimeCodesPerSecond)
            : "Not animated");
        Row("Layers", stage.IsMultiLayer ? string.Format(culture, "{0} (multi-layer)", stage.LayerCount) : N(stage.LayerCount));
        if (stage.DefaultPrimPath is { } defaultPrim)
        {
            Row("Default prim", defaultPrim);
        }

        if (doc.Metadata.FileSizeBytes is var bytes and > 0)
        {
            Row("File size", Sheets.FormatBytes(bytes));
        }

        Row("Editing", view.Session.EditPolicy switch
        {
            Scene3DEditMode.EditInPlace => "Edits save into this file",
            Scene3DEditMode.ForkOnFirstEdit => view.Session.IsForked ? "Edited copy — Save asks where to save it" : "The first edit makes a copy",
            _ => view.Capabilities.Reason is { Length: > 0 } reason ? $"View only ({reason})" : "View only",
        });

        // Stage reorientation (M4-DESIGN §8): Y-up / Z-up as one undoable edit.
        var up = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var yUp = new RadioButton { Content = "Y-up", GroupName = "StageUpAxis", IsChecked = stage.UpAxis == UpAxis.Y, MinWidth = 0 };
        var zUp = new RadioButton { Content = "Z-up", GroupName = "StageUpAxis", IsChecked = stage.UpAxis == UpAxis.Z, MinWidth = 0 };
        var editable = view.Session.EditPolicy != Scene3DEditMode.ViewOnly;
        yUp.IsEnabled = zUp.IsEnabled = editable;
        if (!editable)
        {
            ToolTipService.SetToolTip(up, "This document is view only.");
        }

        async void Reorient(UpAxis axis)
        {
            if (view.Snapshot.StageInfo.UpAxis == axis)
            {
                return;
            }

            _reorienting = true;
            try
            {
                await view.ReorientStageAsync(axis);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Reorienting the stage failed.");
                _content.Children.Add(Secondary(ex.Message));
            }
            finally
            {
                _reorienting = false;
            }

            ShowTab();
        }

        yUp.Checked += (_, _) => Reorient(UpAxis.Y);
        zUp.Checked += (_, _) => Reorient(UpAxis.Z);
        up.Children.Add(yUp);
        up.Children.Add(zUp);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(up, "Up axis");
        RowElement("Up axis", up);

        void Header(string text)
            => _content.Children.Add(new TextBlock { Text = text, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 12, Margin = new Thickness(0, 10, 0, 2) });

        void Row(string label, string value)
            => RowElement(label, new TextBlock { Text = value, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, VerticalAlignment = VerticalAlignment.Center });

        void RowElement(string label, FrameworkElement value)
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var caption = Secondary(label);
            caption.HorizontalAlignment = HorizontalAlignment.Right;
            caption.TextAlignment = TextAlignment.Right;
            caption.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(caption);
            Grid.SetColumn(value, 1);
            row.Children.Add(value);
            _content.Children.Add(row);
        }
    }
}
