using System.Globalization;
using System.Numerics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Helpers;
using PreviewClone.App.Hosting;
using PreviewClone.App.Scene3D;
using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.App.Views;

/// <summary>
/// The 3D editing tabs of the Inspector (M4-DESIGN §8): <b>Object</b> (scrubbable Translate / Rotate / Scale number boxes,
/// Constrain Proportions, Visible, Adjust / Reset Pivot, read-only path and type), <b>Material</b> (Diffuse, Emissive,
/// Specular as a colour or a metallic-roughness pair, Opacity; a texture-bound channel is dimmed with the texture name and
/// <b>Reset Value</b>) and <b>Camera</b> (Standard: focal length, vertical aperture, resolution; Immersive: also IPD and
/// convergence distance; lock). Every change is an undoable <see cref="Scene3DCommand"/>; one scrub, slider drag or
/// colour pick is one undo step (<see cref="EditGestureKey"/>).
/// </summary>
internal sealed partial class InspectorWindow
{
    private EditTab? _editTab;

    /// <summary>Selects a tab (Alt+Shift-click on a material opens the Material tab).</summary>
    /// <param name="tab">The tab.</param>
    public void SelectTab(InspectorTab tab)
    {
        if (_tabs.Items.FirstOrDefault(i => i.Tag is InspectorTab t && t == tab) is { } item)
        {
            _selectedTab = tab;
            _tabs.SelectedItem = item;
            ShowTab();
        }
    }

    private static Vector3 SrgbFromLinear(Vector3 linear) => new(Encode(linear.X), Encode(linear.Y), Encode(linear.Z));

    private static Vector3 LinearFromSrgb(Vector3 srgb) => new(Decode(srgb.X), Decode(srgb.Y), Decode(srgb.Z));

    private static float Encode(float c)
    {
        c = Math.Clamp(c, 0f, 1f);
        return c <= 0.0031308f ? c * 12.92f : (1.055f * MathF.Pow(c, 1f / 2.4f)) - 0.055f;
    }

    private static float Decode(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);

    private static Windows.UI.Color ToColor(Vector3 linear)
    {
        var s = SrgbFromLinear(linear);
        return Windows.UI.Color.FromArgb(255, (byte)Math.Round(s.X * 255), (byte)Math.Round(s.Y * 255), (byte)Math.Round(s.Z * 255));
    }

    private static string? MaterialTarget(Scene3DDocumentView view)
    {
        var snapshot = view.Snapshot;
        foreach (var path in view.Selection.Reverse())
        {
            if (snapshot.FindMaterial(path) is not null)
            {
                return path;
            }

            if (snapshot.FindPrim(path)?.MaterialBindingPath is { } bound && snapshot.FindMaterial(bound) is not null)
            {
                return bound;
            }

            // A group: the first bound material of the meshes below it.
            foreach (var mesh in snapshot.Meshes.Where(m => ScenePath.IsDescendantOf(m.PrimPath, path, includeSelf: true)))
            {
                var part = mesh.Parts.FirstOrDefault(p => p.MaterialPath is not null && snapshot.FindMaterial(p.MaterialPath) is not null);
                if (part?.MaterialPath is { } partMaterial)
                {
                    return partMaterial;
                }

                if (snapshot.FindPrim(mesh.PrimPath)?.MaterialBindingPath is { } meshMaterial && snapshot.FindMaterial(meshMaterial) is not null)
                {
                    return meshMaterial;
                }
            }
        }

        return null;
    }

    private static SceneCamera? CameraTarget(Scene3DDocumentView view)
    {
        var cameras = view.Snapshot.Cameras;
        foreach (var path in view.Selection.Reverse())
        {
            if (cameras.FirstOrDefault(c => c.Path == path) is { } selected)
            {
                return selected;
            }
        }

        return view.ActiveCamera;
    }

    private Scene3DDocumentView? EditView(PreviewDocument doc)
        => _aiServices is { } services ? Scene3DDocumentView.Get(doc, services.GetRequiredService<EngineServices>(), services.GetRequiredService<IPreferencesStore>(), _logger) : null;

    private string? EditKey(Scene3DDocumentView view) => _selectedTab switch
    {
        InspectorTab.Object3D => view.PrimaryTransformTarget,
        InspectorTab.Material3D => MaterialTarget(view) is { } m ? m + "|" + (view.Snapshot.FindMaterial(m)?.BoundChannels.ToString() ?? string.Empty) + "|" + view.Snapshot.FindMaterial(m)?.UseSpecularWorkflow : null,
        InspectorTab.Camera3D => CameraTarget(view) is { } c ? c.Path + "|" + c.Kind : null,
        _ => null,
    };

    /// <summary>Updates the 3D editing tab after a scene or selection change (in place when it still shows the same object).</summary>
    private void RefreshEditTab()
    {
        if (_document is not { } doc || _selectedTab is not (InspectorTab.Object3D or InspectorTab.Material3D or InspectorTab.Camera3D) || EditView(doc) is not { } view)
        {
            return;
        }

        if (_editTab is { } tab && tab.Tab == _selectedTab && ReferenceEquals(tab.View, view) && tab.Key == EditKey(view))
        {
            tab.Refresh?.Invoke();
        }
        else
        {
            ShowTab();
        }
    }

    private void Append3DEditTab(PreviewDocument doc)
    {
        _editTab = null;
        if (doc.Kind != DocumentKind.Scene3D || _selectedTab is not (InspectorTab.Object3D or InspectorTab.Material3D or InspectorTab.Camera3D))
        {
            return;
        }

        if (EditView(doc) is not { } view)
        {
            _content.Children.Add(Secondary("The 3D engine is not available, so the scene can’t be edited."));
            return;
        }

        var tab = new EditTab(_selectedTab.Value, view, EditKey(view), _logger, Note);
        _editTab = tab;
        if (!view.CanEdit)
        {
            Note(view.ViewOnlyReason ?? "This 3D document is view only.");
        }

        switch (_selectedTab)
        {
            case InspectorTab.Object3D:
                BuildObjectTab(view, tab);
                break;
            case InspectorTab.Material3D:
                BuildMaterialTab(view, tab);
                break;
            default:
                BuildCameraTab(view, tab);
                break;
        }
    }

    private void Note(string message)
    {
        // One note line at the top of the tab (view-only reason, the last failed edit).
        if (_content.Children.FirstOrDefault() is TextBlock { Tag: "edit-note" } existing)
        {
            existing.Text = message;
            return;
        }

        var note = Secondary(message);
        note.Tag = "edit-note";
        note.Margin = new Thickness(0, 6, 0, 2);
        _content.Children.Insert(0, note);
    }

    private void Header3D(string text)
        => _content.Children.Add(new TextBlock { Text = text, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 12, Margin = new Thickness(0, 10, 0, 2) });

    private Grid Row3D(string label, FrameworkElement value)
    {
        var row = new Grid { ColumnSpacing = 10, MinHeight = 30 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var caption = Secondary(label);
        caption.HorizontalAlignment = HorizontalAlignment.Right;
        caption.TextAlignment = TextAlignment.Right;
        caption.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(caption);
        Grid.SetColumn(value, 1);
        value.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(value);
        _content.Children.Add(row);
        return row;
    }

    private TextBlock Value3D(string text) => new() { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };

    // ---------------------------------------------------------------------------------------------------------------
    // Object
    // ---------------------------------------------------------------------------------------------------------------
    private void BuildObjectTab(Scene3DDocumentView view, EditTab tab)
    {
        if (view.PrimaryTransformTarget is not { } path || view.Snapshot.FindPrim(path) is not { } prim)
        {
            _content.Children.Add(Secondary("Select an object in the viewport or the Object Hierarchy to edit its position, rotation and scale."));
            return;
        }

        var editable = view.CanEdit;
        Header3D("Object");
        Row3D("Name", Value3D(prim.Name));
        Row3D("Type", Value3D(prim.TypeName.Length > 0 ? prim.TypeName : "Prim"));
        Row3D("Path", Value3D(path));

        Header3D("Transform");
        var current = TransformTrs.Identity;
        var loaded = false;
        var fields = new ScrubField[9];
        string[] axes = ["X", "Y", "Z"];
        string[] groups = ["Translate", "Rotate", "Scale"];
        double[] steps = [0.01, 0.5, 0.01];
        for (var g = 0; g < 3; g++)
        {
            var grid = new Grid { ColumnSpacing = 4 };
            for (var a = 0; a < 3; a++)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var group = g;
                var axis = a;
                var field = new ScrubField(axes[a], groups[g] + " " + axes[a], steps[g], g == 1 ? "0.#" : "0.###", (value, scrubbing) => OnTrsChanged(group, axis, value, scrubbing));
                field.Element.IsHitTestVisible = editable;
                field.Box.IsEnabled = editable;
                Grid.SetColumn(field.Element, a);
                grid.Children.Add(field.Element);
                fields[(g * 3) + a] = field;
                tab.Add(field);
            }

            Row3D(groups[g] + (g == 1 ? " (°)" : string.Empty), grid);
        }

        var constrain = new CheckBox { Content = "Constrain Proportions", IsChecked = view.ConstrainProportions, IsEnabled = editable };
        constrain.Click += (_, _) => view.ConstrainProportions = constrain.IsChecked == true;
        Row3D(string.Empty, constrain);
        var visible = new CheckBox { Content = "Visible", IsChecked = prim.Visibility != PrimVisibility.Invisible, IsEnabled = editable };
        visible.Click += (_, _) => tab.Pump.Request(() => view.ToggleVisibilityAsync(path));
        Row3D(string.Empty, visible);

        Header3D("Pivot");
        var pivotText = Value3D("—");
        Row3D("Pivot", pivotText);
        var adjust = new ToggleButton { Content = "Adjust Pivot", IsChecked = view.IsAdjustingPivot, IsEnabled = editable };
        ToolTipService.SetToolTip(adjust, "Shows the pivot handle in the viewport: drag it to move the pivot.");
        adjust.Click += (_, _) => view.IsAdjustingPivot = adjust.IsChecked == true;
        var reset = new Button { Content = "Reset Pivot", IsEnabled = editable };
        reset.Click += (_, _) => tab.Pump.Request(() => view.ResetPivotAsync(path));
        Row3D(string.Empty, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { adjust, reset } });

        void OnTrsChanged(int group, int axis, double value, bool scrubbing)
        {
            if (!loaded || !double.IsFinite(value))
            {
                return;
            }

            var before = current;
            var v = (float)value;
            var after = group switch
            {
                0 => before with { Translate = With(before.Translate, axis, v) },
                1 => before with { RotateXyzDegrees = With(before.RotateXyzDegrees, axis, v) },
                _ => before with { Scale = ScaleWith(before.Scale, axis, v, view.ConstrainProportions) },
            };
            if (after == before)
            {
                return;
            }

            current = after;
            if (group == 2 && view.ConstrainProportions)
            {
                for (var a = 0; a < 3; a++)
                {
                    fields[6 + a].SetValue(a == 0 ? after.Scale.X : a == 1 ? after.Scale.Y : after.Scale.Z);
                }
            }

            var label = groups[group];
            var mergeKey = tab.MergeKey(("inspector-trs", path, group));
            tab.Pump.Request(() => view.ExecuteAsync([new SetTransformEdit(path, before, after, label)], label, mergeKey));
        }

        async void Load()
        {
            try
            {
                var trs = await view.GetLocalTransformAsync(path);
                if (!ReferenceEquals(_editTab, tab) || tab.IsInteracting)
                {
                    return;
                }

                current = trs;
                loaded = true;
                float[] values = [trs.Translate.X, trs.Translate.Y, trs.Translate.Z, trs.RotateXyzDegrees.X, trs.RotateXyzDegrees.Y, trs.RotateXyzDegrees.Z, trs.Scale.X, trs.Scale.Y, trs.Scale.Z];
                for (var i = 0; i < 9; i++)
                {
                    fields[i].SetValue(values[i]);
                }

                pivotText.Text = string.Format(CultureInfo.CurrentCulture, "{0:0.###}, {1:0.###}, {2:0.###}", trs.Pivot.X, trs.Pivot.Y, trs.Pivot.Z);
                reset.IsEnabled = editable && trs.Pivot != Vector3.Zero;
                visible.IsChecked = view.Snapshot.FindPrim(path)?.Visibility != PrimVisibility.Invisible;
                adjust.IsChecked = view.IsAdjustingPivot;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogDebug(ex, "Reading the transform of {Path} failed.", path);
            }
        }

        tab.Refresh = Load;
        Load();

        static Vector3 With(Vector3 v, int axis, float value) => axis switch
        {
            0 => v with { X = value },
            1 => v with { Y = value },
            _ => v with { Z = value },
        };

        static Vector3 ScaleWith(Vector3 scale, int axis, float value, bool constrain)
        {
            if (!constrain)
            {
                return With(scale, axis, value);
            }

            var old = axis == 0 ? scale.X : axis == 1 ? scale.Y : scale.Z;
            return MathF.Abs(old) < 1e-12f ? new Vector3(value) : scale * (value / old);
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Material
    // ---------------------------------------------------------------------------------------------------------------
    private void BuildMaterialTab(Scene3DDocumentView view, EditTab tab)
    {
        if (MaterialTarget(view) is not { } path || view.Snapshot.FindMaterial(path) is not { } material)
        {
            _content.Children.Add(Secondary("Select an object with a material (or Alt+Shift-click a surface) to edit its material."));
            return;
        }

        var editable = view.CanEdit;
        Header3D("Material");
        Row3D("Name", Value3D(ScenePath.GetName(path)));
        Row3D("Path", Value3D(path));
        Row3D("Workflow", Value3D(material.UseSpecularWorkflow ? "Specular" : "Metallic-roughness"));
        Header3D("Channels");
        var committed = new Dictionary<MaterialChannel, MaterialInputValue>();
        MaterialInputValue Before(MaterialChannel channel)
            => committed.TryGetValue(channel, out var value) ? value : Scene3DDocumentView.MaterialValueOf(view.Snapshot.FindMaterial(path) ?? material, channel);

        void Commit(MaterialChannel channel, MaterialInputValue after)
        {
            var before = Before(channel);
            if (before == after)
            {
                return;
            }

            committed[channel] = after;
            var mergeKey = tab.MergeKey(("inspector-material", path, channel));
            tab.Pump.Request(() => view.ExecuteAsync([new SetMaterialInputEdit(path, channel, before, after)], null, mergeKey), slot: channel);
        }

        var refreshers = new List<Action<ScenePbrMaterial>>();
        AddChannel(MaterialChannel.Diffuse, "Diffuse", ColorEditor(material.BaseColor, c => Commit(MaterialChannel.Diffuse, new MaterialColorValue(c)), m => m.BaseColor, "Diffuse colour"));
        AddChannel(MaterialChannel.Emissive, "Emissive", ColorEditor(material.Emissive, c => Commit(MaterialChannel.Emissive, new MaterialColorValue(c)), m => m.Emissive, "Emissive colour"));
        if (material.UseSpecularWorkflow)
        {
            AddChannel(MaterialChannel.Specular, "Specular", ColorEditor(material.SpecularColor, c => Commit(MaterialChannel.Specular, new MaterialColorValue(c)), m => m.SpecularColor, "Specular colour"));
        }
        else
        {
            var metallic = SliderEditor(material.Metallic, "Metallic", m => m.Metallic);
            var roughness = SliderEditor(material.Roughness, "Roughness", m => m.Roughness);
            metallic.Changed = v => Commit(MaterialChannel.Specular, new MaterialMetallicRoughnessValue((float)v, (float)roughness.Slider.Value));
            roughness.Changed = v => Commit(MaterialChannel.Specular, new MaterialMetallicRoughnessValue((float)metallic.Slider.Value, (float)v));
            var pair = new StackPanel { Spacing = 2, Children = { metallic.Element, roughness.Element } };
            AddChannel(MaterialChannel.Specular, "Specular", pair);
        }

        var opacity = SliderEditor(material.Opacity, null, m => m.Opacity);
        opacity.Changed = v => Commit(MaterialChannel.Opacity, new MaterialScalarValue((float)v));
        AddChannel(MaterialChannel.Opacity, "Opacity", opacity.Element);

        tab.Refresh = () =>
        {
            if (tab.IsInteracting || view.Snapshot.FindMaterial(path) is not { } latest)
            {
                return;
            }

            committed.Clear();
            foreach (var refresh in refreshers)
            {
                refresh(latest);
            }
        };

        void AddChannel(MaterialChannel channel, string label, FrameworkElement editor)
        {
            var texture = material.GetTexture(channel);
            var bound = material.BoundChannels.HasFlag((MaterialChannels)(1 << (int)channel)) || texture is not null;
            var stack = new StackPanel { Spacing = 4 };
            stack.Children.Add(editor);
            editor.IsHitTestVisible = editable && !bound;
            if (editor is Control control)
            {
                control.IsEnabled = editable && !bound;
            }

            if (bound)
            {
                // A texture-bound channel is dimmed; Reset Value detaches the texture so the value becomes editable.
                editor.Opacity = 0.4;
                var textureName = texture?.DisplayName ?? "texture";
                var reset = new Button { Content = "Reset Value", IsEnabled = editable, Padding = new Thickness(10, 3, 10, 4), FontSize = 12 };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(reset, $"Reset Value ({label})");
                ToolTipService.SetToolTip(reset, $"Disconnects {textureName} so {label.ToLowerInvariant()} uses a value you can edit (undoable).");
                reset.Click += (_, _) => tab.Pump.Request(async () =>
                {
                    var before = await view.GetMaterialChannelAsync(path, channel);
                    if (before is not MaterialTextureConnection)
                    {
                        before = texture is not null ? new MaterialTextureConnection(texture.Key, texture.AssetPath) : before;
                    }

                    await view.ExecuteAsync([new SetMaterialInputEdit(path, channel, before, MaterialDetachTexture.Instance)], "Reset Value");
                });
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                line.Children.Add(new FontIcon { Glyph = "\uEB9F", FontSize = 12, FontFamily = (FontFamily)Application.Current.Resources["SymbolThemeFontFamily"], Foreground = ThemeResources.Brush(_root, "SecondaryTextBrush"), VerticalAlignment = VerticalAlignment.Center });
                var name = Secondary(textureName);
                name.VerticalAlignment = VerticalAlignment.Center;
                name.MaxWidth = 130;
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                name.TextWrapping = TextWrapping.NoWrap;
                ToolTipService.SetToolTip(name, texture?.AssetPath ?? textureName);
                line.Children.Add(name);
                line.Children.Add(reset);
                stack.Children.Add(line);
            }

            Row3D(label, stack);
        }

        FrameworkElement ColorEditor(Vector3 initial, Action<Vector3> changed, Func<ScenePbrMaterial, Vector3> read, string automationName)
        {
            var swatch = new Border { Width = 44, Height = 20, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), BorderBrush = ThemeResources.Brush(_root, "SidebarSeparatorBrush"), Background = new SolidColorBrush(ToColor(initial)) };
            var hex = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            var button = new Button { Padding = new Thickness(4), Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { swatch, hex } } };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, automationName);
            void Show(Vector3 linear)
            {
                var c = ToColor(linear);
                swatch.Background = new SolidColorBrush(c);
                hex.Text = string.Format(CultureInfo.InvariantCulture, "#{0:X2}{1:X2}{2:X2}", c.R, c.G, c.B);
            }

            Show(initial);
            var picker = new ColorPicker { IsAlphaEnabled = false, IsMoreButtonVisible = false, ColorSpectrumShape = ColorSpectrumShape.Ring, Color = ToColor(initial) };
            var flyout = new Flyout { Content = picker };
            var syncing = false;
            picker.ColorChanged += (_, e) =>
            {
                if (syncing)
                {
                    return;
                }

                var linear = LinearFromSrgb(new Vector3(e.NewColor.R / 255f, e.NewColor.G / 255f, e.NewColor.B / 255f));
                Show(linear);
                changed(linear);
            };
            flyout.Opened += (_, _) => tab.BeginInteraction(); // one visit to the colour picker is one undo step
            flyout.Closed += (_, _) => tab.EndInteraction();
            button.Flyout = flyout;
            refreshers.Add(m =>
            {
                var value = read(m);
                Show(value);
                syncing = true;
                picker.Color = ToColor(value);
                syncing = false;
            });
            return button;
        }

        SliderEditor SliderEditor(float initial, string? name, Func<ScenePbrMaterial, float> read)
        {
            var editor = new SliderEditor(name, name ?? "Opacity", initial, tab);
            refreshers.Add(m => editor.SetValue(read(m)));
            return editor;
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Camera
    // ---------------------------------------------------------------------------------------------------------------
    private void BuildCameraTab(Scene3DDocumentView view, EditTab tab)
    {
        if (CameraTarget(view) is not { } camera)
        {
            _content.Children.Add(Secondary("Select a camera in the Cameras sidebar or the Object Hierarchy, or look through one, to edit it."));
            return;
        }

        var editable = view.CanEdit;
        var path = camera.Path;
        var latest = camera;
        Header3D("Camera");
        Row3D("Name", Value3D(ScenePath.GetName(path)));
        var kind = new ComboBox { Items = { "Standard", "Immersive" }, SelectedIndex = camera.Kind == CameraKind.Immersive ? 1 : 0, IsEnabled = editable, MinWidth = 140 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(kind, "Camera type");
        kind.SelectionChanged += (_, _) => Commit(latest with { Kind = kind.SelectedIndex == 1 ? CameraKind.Immersive : CameraKind.Standard, ConvergenceDistance = latest.ConvergenceDistance > 0 ? latest.ConvergenceDistance : Math.Max(latest.FocusDistance, 1) });
        Row3D("Type", kind);
        var locked = new ToggleSwitch { IsOn = camera.IsLocked, IsEnabled = editable, OnContent = "Locked", OffContent = "Unlocked" };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(locked, "Lock camera");
        locked.Toggled += (_, _) =>
        {
            if (locked.IsOn != latest.IsLocked)
            {
                Commit(latest with { IsLocked = locked.IsOn });
            }
        };
        Row3D("Lock", locked);

        Header3D(camera.Kind == CameraKind.Immersive ? "Immersive camera" : "Standard camera");
        var focal = Field("Focal length", "mm", 0.5, "0.##", camera.FocalLengthMm, v => latest with { FocalLengthMm = Math.Max(v, 0.1) });
        var aperture = Field("Vert. aperture", "mm", 0.1, "0.##", camera.VerticalApertureMm, v => latest with { VerticalApertureMm = Math.Max(v, 0.01), HorizontalApertureMm = Math.Max(v, 0.01) * latest.ResolutionWidth / latest.ResolutionHeight });
        var width = new NumberBox { Value = camera.ResolutionWidth, Minimum = 16, Maximum = 16384, Width = 76, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden, IsEnabled = editable };
        var height = new NumberBox { Value = camera.ResolutionHeight, Minimum = 16, Maximum = 16384, Width = 76, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden, IsEnabled = editable };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(width, "Resolution width");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(height, "Resolution height");
        var syncing = false;
        void OnResolution()
        {
            if (syncing || !double.IsFinite(width.Value) || !double.IsFinite(height.Value))
            {
                return;
            }

            var w = (int)Math.Clamp(Math.Round(width.Value), 16, 16384);
            var h = (int)Math.Clamp(Math.Round(height.Value), 16, 16384);
            if (w != latest.ResolutionWidth || h != latest.ResolutionHeight)
            {
                Commit(latest with { ResolutionWidth = w, ResolutionHeight = h, HorizontalApertureMm = latest.VerticalApertureMm * w / h });
            }
        }

        width.ValueChanged += (_, _) => OnResolution();
        height.ValueChanged += (_, _) => OnResolution();
        Row3D("Resolution", new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { width, new TextBlock { Text = "×", VerticalAlignment = VerticalAlignment.Center }, height } });
        ScrubField? ipd = null;
        ScrubField? convergence = null;
        if (camera.Kind == CameraKind.Immersive)
        {
            ipd = Field("IPD", "mm", 0.5, "0.#", camera.IpdMm, v => latest with { IpdMm = Math.Max(v, 0.1) });
            convergence = Field("Convergence", "units", 0.05, "0.###", camera.ConvergenceDistance, v => latest with { ConvergenceDistance = Math.Max(v, 0) });
        }

        tab.Refresh = () =>
        {
            if (tab.IsInteracting || view.Snapshot.Cameras.FirstOrDefault(c => c.Path == path) is not { } now)
            {
                return;
            }

            latest = now;
            focal.SetValue(now.FocalLengthMm);
            aperture.SetValue(now.VerticalApertureMm);
            ipd?.SetValue(now.IpdMm);
            convergence?.SetValue(now.ConvergenceDistance);
            syncing = true;
            width.Value = now.ResolutionWidth;
            height.Value = now.ResolutionHeight;
            locked.IsOn = now.IsLocked;
            syncing = false;
        };

        ScrubField Field(string label, string unit, double step, string format, double value, Func<double, SceneCamera> apply)
        {
            var field = new ScrubField(unit, label, step, format, (v, _) =>
            {
                if (double.IsFinite(v))
                {
                    Commit(apply(v));
                }
            });
            field.Element.IsHitTestVisible = editable;
            field.Box.IsEnabled = editable;
            field.SetValue(value);
            field.Element.Width = 150; // matches the 76 + "x" + 76 resolution row below
            field.Element.HorizontalAlignment = HorizontalAlignment.Left;
            tab.Add(field);
            Row3D(label, field.Element);
            return field;
        }

        void Commit(SceneCamera after)
        {
            var before = latest;
            if (after == before)
            {
                return;
            }

            latest = after;
            var mergeKey = tab.MergeKey(("inspector-camera", path));
            tab.Pump.Request(() => view.ExecuteAsync([new SetCameraEdit(before, after)], null, mergeKey));
        }
    }

    /// <summary>The state of the visible 3D editing tab.</summary>
    private sealed class EditTab(InspectorTab tab, Scene3DDocumentView view, string? key, ILogger logger, Action<string> report)
    {
        private static long s_gestures;
        private int _depth;
        private long _gesture;

        public InspectorTab Tab { get; } = tab;

        public Scene3DDocumentView View { get; } = view;

        public string? Key { get; } = key;

        public EditPump Pump { get; } = new(logger, report);

        public bool IsInteracting => _depth > 0;

        public Action? Refresh { get; set; }

        /// <summary>Adds a scrub field: each drag on its label is one gesture.</summary>
        /// <param name="field">The field.</param>
        public void Add(ScrubField field)
        {
            field.ScrubStarted += (_, _) => BeginInteraction();
            field.ScrubEnded += (_, _) => EndInteraction(refresh: false);
        }

        /// <summary>Starts a continuous gesture (scrub, slider drag, colour pick): its edits become one undo step.</summary>
        public void BeginInteraction()
        {
            _depth++;
            _gesture = Interlocked.Increment(ref s_gestures);
        }

        /// <summary>Ends the gesture.</summary>
        /// <param name="refresh">Whether to read the values back from the scene.</param>
        public void EndInteraction(bool refresh = true)
        {
            _depth = Math.Max(0, _depth - 1);
            if (refresh && _depth == 0)
            {
                Refresh?.Invoke();
            }
        }

        /// <summary>Returns the merge key of an edit: the running gesture's, or for typed values the scope (merged within a short window).</summary>
        /// <param name="scope">What is edited.</param>
        /// <returns>The key.</returns>
        public object MergeKey(object scope) => IsInteracting ? new EditGestureKey(scope, _gesture) : scope;
    }

    /// <summary>Runs edits one at a time, keeping only the latest pending one per slot (scrubbing produces many).</summary>
    private sealed class EditPump(ILogger logger, Action<string> report)
    {
        private readonly List<(object? Slot, Func<Task> Edit)> _pending = [];
        private bool _busy;

        /// <summary>Queues an edit; it replaces a pending edit of the same slot.</summary>
        /// <param name="edit">The edit.</param>
        /// <param name="slot">What the edit sets as a whole (a material channel); edits of other slots stay queued.</param>
        public void Request(Func<Task> edit, object? slot = null)
        {
            _pending.RemoveAll(p => Equals(p.Slot, slot));
            _pending.Add((slot, edit));
            if (!_busy)
            {
                _ = RunAsync();
            }
        }

        private async Task RunAsync()
        {
            _busy = true;
            try
            {
                while (_pending is [var next, ..])
                {
                    _pending.RemoveAt(0);
                    try
                    {
                        await next.Edit();
                    }
                    catch (InvalidOperationException ex)
                    {
                        report(ex.Message);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        logger.LogWarning(ex, "A 3D Inspector edit failed.");
                        report("The change couldn’t be made: " + Scene3DFailure.Describe(ex));
                    }
                }
            }
            finally
            {
                _busy = false;
            }
        }
    }

    /// <summary>A number box with a scrubbable label (drag the label left / right to change the value; Shift is 10× faster).</summary>
    private sealed class ScrubField
    {
        private readonly double _step;
        private readonly Action<double, bool> _changed;
        private bool _syncing;
        private double _startValue;
        private double _startX;

        public ScrubField(string handle, string name, double step, string format, Action<double, bool> changed)
        {
            _step = step;
            _changed = changed;
            Box = new NumberBox
            {
                MinWidth = 0,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden,
                NumberFormatter = new Windows.Globalization.NumberFormatting.DecimalFormatter { FractionDigits = 0, IntegerDigits = 1, NumberRounder = new Windows.Globalization.NumberFormatting.IncrementNumberRounder { Increment = format.Count(c => c == '#') switch { 1 => 0.1, 2 => 0.01, _ => 0.001 } } },
                SmallChange = step,
                LargeChange = step * 10,
            };
            Box.Resources["TextControlThemeMinWidth"] = 0.0; // three boxes share a narrow Inspector row
            Box.Resources["TextControlThemePadding"] = new Thickness(8, 5, 4, 6);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Box, name);
            Box.ValueChanged += (_, e) =>
            {
                if (!_syncing && !double.IsNaN(e.NewValue))
                {
                    _changed(e.NewValue, false);
                }
            };
            Label = new ScrubLabel(handle);
            ToolTipService.SetToolTip(Label, $"Drag to change {name.ToLowerInvariant()}");
            Label.PointerPressed += OnPressed;
            Label.PointerMoved += OnMoved;
            Label.PointerReleased += OnReleased;
            Label.PointerCaptureLost += (_, _) => EndScrub();
            var grid = new Grid { ColumnSpacing = 3 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(Label);
            Grid.SetColumn(Box, 1);
            grid.Children.Add(Box);
            Element = grid;
        }

        public FrameworkElement Element { get; }

        public NumberBox Box { get; }

        public ScrubLabel Label { get; }

        public bool IsScrubbing { get; private set; }

        public event EventHandler? ScrubStarted;

        public event EventHandler? ScrubEnded;

        public void SetValue(double value)
        {
            if (IsScrubbing || Box.FocusState != FocusState.Unfocused)
            {
                return;
            }

            _syncing = true;
            Box.Value = Math.Round(value, 6);
            _syncing = false;
        }

        private void OnPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!Box.IsEnabled)
            {
                return;
            }

            if (!Label.CapturePointer(e.Pointer))
            {
                return;
            }

            IsScrubbing = true;
            ScrubStarted?.Invoke(this, EventArgs.Empty);
            _startX = e.GetCurrentPoint(Label).Position.X;
            _startValue = double.IsFinite(Box.Value) ? Box.Value : 0;
            e.Handled = true;
        }

        private void OnMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!IsScrubbing)
            {
                return;
            }

            var fast = (e.KeyModifiers & Windows.System.VirtualKeyModifiers.Shift) != 0 ? 10 : 1;
            var value = _startValue + (Math.Round(e.GetCurrentPoint(Label).Position.X - _startX) * _step * fast);
            _syncing = true;
            Box.Value = Math.Round(value, 6);
            _syncing = false;
            _changed(Box.Value, true);
            e.Handled = true;
        }

        private void OnReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!IsScrubbing)
            {
                return;
            }

            _changed(Box.Value, false); // still part of the gesture
            EndScrub();
            Label.ReleasePointerCapture(e.Pointer);
            e.Handled = true;
        }

        private void EndScrub()
        {
            if (IsScrubbing)
            {
                IsScrubbing = false;
                ScrubEnded?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>The draggable label of a <see cref="ScrubField"/> (horizontal resize cursor).</summary>
    private sealed partial class ScrubLabel : Grid
    {
        public ScrubLabel(string text)
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            Padding = new Thickness(2, 0, 2, 0);
            Children.Add(new TextBlock { Text = text, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7 });
            ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        }
    }

    /// <summary>A 0–1 slider with its value (material Metallic / Roughness / Opacity).</summary>
    private sealed class SliderEditor
    {
        private readonly TextBlock _value = new() { FontSize = 12, Width = 32, VerticalAlignment = VerticalAlignment.Center };
        private bool _syncing;
        private bool _dragging;

        public SliderEditor(string? caption, string name, float initial, EditTab tab)
        {
            Slider = new Slider { Minimum = 0, Maximum = 1, StepFrequency = 0.01, Value = initial, Width = caption is null ? 150 : 96, VerticalAlignment = VerticalAlignment.Center };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Slider, name);
            _value.Text = initial.ToString("0.00", CultureInfo.CurrentCulture);
            Slider.ValueChanged += (_, e) =>
            {
                _value.Text = e.NewValue.ToString("0.00", CultureInfo.CurrentCulture);
                if (!_syncing)
                {
                    // A press on the track already moves the thumb before the press is reported below.
                    if ((InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.LeftButton) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0)
                    {
                        SetDragging(true);
                    }

                    Changed?.Invoke(e.NewValue);
                }
            };

            // The Slider handles its own pointer events, so the start of a drag is only seen with handledEventsToo.
            Slider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => SetDragging(true)), handledEventsToo: true);
            Slider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => SetDragging(false)), handledEventsToo: true);
            Slider.PointerCaptureLost += (_, _) => SetDragging(false);
            void SetDragging(bool dragging)
            {
                if (_dragging == dragging)
                {
                    return;
                }

                _dragging = dragging;
                if (dragging)
                {
                    tab.BeginInteraction();
                }
                else
                {
                    tab.EndInteraction();
                }
            }

            var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            if (caption is not null)
            {
                panel.Children.Add(new TextBlock { Text = caption, FontSize = 11, Opacity = 0.7, Width = 58, VerticalAlignment = VerticalAlignment.Center });
            }

            panel.Children.Add(Slider);
            panel.Children.Add(_value);
            Element = panel;
        }

        public Slider Slider { get; }

        public FrameworkElement Element { get; }

        public Action<double>? Changed { get; set; }

        public void SetValue(float value)
        {
            _syncing = true;
            Slider.Value = value;
            _syncing = false;
        }
    }
}
