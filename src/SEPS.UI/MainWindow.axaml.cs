using Avalonia;
using Avalonia.Input;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SEPS.Core;
using SEPS.Editor;
using SEPS.IO;

namespace SEPS.UI;

public partial class MainWindow : Window
{
    private readonly EditorState _editorState =
    new();

    private Planet? _planet;
    private CubeFace _selectedFace = CubeFace.Front;

    private bool _heightMapLoaded;
    private int _heightMapWidth;
    private int _heightMapHeight;
    private ushort _heightMapMin;
    private ushort _heightMapMax;

    private bool _middleMouseDragging;
    private Point _lastMousePosition;

    private readonly HashSet<Key>
        _navigationKeys =
            new();
    private readonly DispatcherTimer
        _navigationTimer;
    private readonly Stopwatch
        _navigationClock =
            Stopwatch.StartNew();

    private double _lastNavigationTime;
    private double _panVelocityX;
    private double _panVelocityY;
    private double _yawVelocity;

    // V0.1.1: currently loaded mod/root directory.
    private string? _planetRoot;

    // V0.1.1: planets discovered underneath the selected root.
    private IReadOnlyList<Planet> _discoveredPlanets =
        Array.Empty<Planet>();

    // Editing infrastructure.
    private bool HasUnsavedChanges =>
        _editorState.Session?.HasUnsavedChanges
        ?? false;

    // Prevents programmatic ComboBox updates from triggering
    // planet switching recursively.
    private bool _updatingPlanetSelector;

    // V0.2.9 Invalidates stale asynchronous face loads.
    private int _faceLoadGeneration;
    private CancellationTokenSource? _globeLoad;
    private MaterialMap? _globeMaterialAtlas;
    private bool InGlobe => _editorState.Workspace == WorkspaceKind.Globe;

    public MainWindow()
    {
        InitializeComponent();
        Closed += (_, _) => { _globeLoad?.Cancel(); _faceLoadGeneration++; };
        MaterialsOverlayMode.SelectionChanged += Overlay_Click;
        EnvironmentOverlayMode.SelectionChanged += Overlay_Click;
        ResourcesOverlayMode.SelectionChanged += Overlay_Click;
        UpdateToolbarSelection();

        _navigationTimer =
            new DispatcherTimer
            {
                Interval =
                    TimeSpan.FromMilliseconds(16)
            };

        _navigationTimer.Tick +=
            NavigationTimer_Tick;

        _lastNavigationTime =
            _navigationClock.Elapsed.TotalSeconds;
    }

    private async void OpenPlanet_Click(
        object? sender,
        RoutedEventArgs e)
    {
        if (HasUnsavedChanges)
        {
            var discard =
                await ConfirmDiscardChangesAsync();

            if (!discard)
                return;
        }

        var folders =
            await StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions
                {
                    Title =
                        "Select Space Engineers Planet Mod / Root Folder",
                    AllowMultiple = false
                });

        var folder = folders.FirstOrDefault();

        if (folder == null)
            return;

        var path = folder.TryGetLocalPath();

        if (string.IsNullOrWhiteSpace(path))
        {
            StatusText.Text =
                "The selected folder does not have a usable local path.";

            return;
        }

        try
        {
            StatusText.Text =
                "Searching for planets...";

            _planetRoot = path;

            _discoveredPlanets =
                PlanetFolderLoader.Discover(path);

            if (_discoveredPlanets.Count == 0)
            {
                _planet = null;

                ClearPlanetSelection();

                StatusText.Text =
                    "No Space Engineers planet directories were found.";

                return;
            }

            // Select the first discovered planet by default.
            _planet =
                _discoveredPlanets[0];

            _editorState.SetPlanet(
                _planet);


            StatusText.Text = BuildStatus(_planet);
            UpdatePlanetSelectionUi();
        }
        catch (Exception ex)
        {
            _planet = null;
            _discoveredPlanets =
                Array.Empty<Planet>();


            ClearPlanetSelection();

            StatusText.Text =
                $"Unable to open planet mod: {ex.Message}";
        }
    }

    private async void PlanetSelector_SelectionChanged(
        object? sender,
        SelectionChangedEventArgs e)
    {
        if (_updatingPlanetSelector)
            return;

        if (PlanetSelector.SelectedItem is Planet planet)
        {
            await SwitchPlanetAsync(planet);
        }
    }

    private async void SwitchPlanetMenuItem_Click(
        object? sender,
        RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: Planet planet })
        {
            await SwitchPlanetAsync(planet);
        }
    }

    private async Task SwitchPlanetAsync(
        Planet planet)
    {
        if (ReferenceEquals(_planet, planet))
            return;

        if (HasUnsavedChanges)
        {
            var discard =
                await ConfirmDiscardChangesAsync();

            if (!discard)
            {
                RestorePlanetSelector();
                return;
            }
        }

        _faceLoadGeneration++;

        _planet = planet;

        _editorState.SetPlanet(
            planet);

        StatusText.Text = BuildStatus(_planet);
        UpdatePlanetSelectionUi();
    }

    private void UpdatePlanetSelectionUi()
    {
        _updatingPlanetSelector = true;

        try
        {
            PlanetSelector.ItemsSource =
                _discoveredPlanets;

            PlanetSelector.SelectedItem =
                _planet;
        }
        finally
        {
            _updatingPlanetSelector = false;
        }

        if (_planet == null)
        {
            ClearPlanetSelection();
            return;
        }

        PlanetSubtypeText.Text =
            _planet.DataSubtypeId;

        GeneratorDefinitionText.Text =
            _planet.GeneratorDefinition != null
                ? $"✓ {Path.GetFileName(
                    _planet.GeneratorDefinition.SourceFilePath)}"
                : "⚠ Not found";

        RebuildSwitchPlanetMenu();
        RefreshWorkspace();
    }

    private void Workspace_Click(object? sender, RoutedEventArgs e)
    {
        var next = sender == GlobeWorkspaceMenu ? WorkspaceKind.Globe : WorkspaceKind.Face;
        if (_editorState.Workspace == next || _planet == null)
            return;

        _editorState.Workspace = next;
        RefreshWorkspace();
        MapWorkspace.Focus(NavigationMethod.Pointer);
    }

    private void RefreshWorkspace()
    {
        _globeLoad?.Cancel();
        _faceLoadGeneration++;
        _navigationTimer.Stop();
        _navigationKeys.Clear();
        _panVelocityX = _panVelocityY = _yawVelocity = 0;
        _middleMouseDragging = false;
        GlViewport.GlobeActive = InGlobe;
        GlobeWorkspaceMenu.IsEnabled = _planet != null;
        FaceWorkspaceMenu.IsChecked = !InGlobe;
        GlobeWorkspaceMenu.IsChecked = InGlobe;
        FaceToolbar.IsVisible = !InGlobe;
        _globeMaterialAtlas = null;
        FaceInfoText.Text = InGlobe ? "Globe" : $"Face: {_selectedFace}";
        GlViewport.SetHeightMap(null);
        UpdateMaterialDisplay();
        UpdateViewportInfo();
        if (_planet != null)
        {
            if (InGlobe)
                _ = LoadGlobeAsync();
            else
                _ = LoadSelectedFaceAsync();
        }
    }

    private async Task LoadGlobeAsync()
    {
        var planet = _planet!;
        var session = _editorState.Session!;
        using var request = new CancellationTokenSource();
        _globeLoad = request;
        var faces = Enum.GetValues<CubeFace>().Select(face => (
            face, session.GetAsset(face, MapKind.Height).HeightMap, planet.Faces[face].HeightMapPath)).ToArray();
        var materialFaces = Enum.GetValues<CubeFace>().Select(face => (
            face, session.GetAsset(face, MapKind.Material).MaterialMap, planet.Faces[face].MaterialMapPath)).ToArray();
        StatusText.Text = "Loading globe maps…";
        try
        {
            var atlas = await Task.Run(() => GlobePreview.Build(faces, request.Token), request.Token);
            request.Token.ThrowIfCancellationRequested();
            GlViewport.SetHeightMap(atlas);
            StatusText.Text = "Globe terrain ready. Loading overlay maps.";

            var materialAtlas = await Task.Run(
                () => GlobePreview.BuildMaterialAtlas(materialFaces, request.Token), request.Token);
            request.Token.ThrowIfCancellationRequested();
            _globeMaterialAtlas = materialAtlas;
            UpdateMaterialDisplay();
            StatusText.Text = "Globe ready. Middle-drag to orbit, scroll to zoom.";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested)
                StatusText.Text = $"Globe load incomplete: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_globeLoad, request))
                _globeLoad = null;
        }
    }

    private void ClearPlanetSelection()
    {
        _editorState.Workspace = WorkspaceKind.Face;
        RefreshWorkspace();
        _updatingPlanetSelector = true;

        try
        {
            PlanetSelector.ItemsSource =
                Array.Empty<Planet>();

            PlanetSelector.SelectedItem = null;
        }
        finally
        {
            _updatingPlanetSelector = false;
        }

        PlanetSubtypeText.Text =
            string.Empty;

        GeneratorDefinitionText.Text =
            string.Empty;

        RebuildSwitchPlanetMenu();
    }

    private void RestorePlanetSelector()
    {
        _updatingPlanetSelector = true;

        try
        {
            PlanetSelector.SelectedItem =
                _planet;
        }
        finally
        {
            _updatingPlanetSelector = false;
        }
    }

    private void RebuildSwitchPlanetMenu()
    {
        SwitchPlanetMenu.Items.Clear();

        foreach (var planet in _discoveredPlanets)
        {
            var item = new MenuItem
            {
                Header =
                    ReferenceEquals(planet, _planet)
                        ? $"✓ {planet.Name}"
                        : planet.Name,

                Tag = planet
            };

            item.Click +=
                SwitchPlanetMenuItem_Click;

            SwitchPlanetMenu.Items.Add(item);
        }

        SwitchPlanetMenu.IsEnabled =
            _discoveredPlanets.Count > 1;
    }

    private async Task<bool> ConfirmDiscardChangesAsync()
    {
        var dialog = new Window
        {
            Title = "Unsaved Changes",
            Width = 460,
            Height = 190,
            CanResize = false,
            WindowStartupLocation =
                WindowStartupLocation.CenterOwner
        };

        var message = new TextBlock
        {
            Text =
                "The current planet has unsaved changes.\n\n" +
                "Switching planets without saving will discard them.",
            TextWrapping =
                Avalonia.Media.TextWrapping.Wrap
        };

        var discardButton = new Button
        {
            Content = "Discard Changes",
            Width = 130
        };

        var cancelButton = new Button
        {
            Content = "Cancel",
            Width = 100
        };

        discardButton.Click +=
            (_, _) => dialog.Close(true);

        cancelButton.Click +=
            (_, _) => dialog.Close(false);

        var buttons = new StackPanel
        {
            Orientation =
                Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment =
                Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 8,
            Children =
            {
                cancelButton,
                discardButton
            }
        };

        dialog.Content = new StackPanel
        {
            Margin =
                new Avalonia.Thickness(20),
            Spacing = 18,
            Children =
            {
                message,
                buttons
            }
        };

        var result =
            await dialog.ShowDialog<bool>(this);

        return result;
    }

    
    private void UnloadInactiveFaceAssets(
        CubeFace face)
    {
        var session =
            _editorState.Session;

        if (session == null)
            return;

        var heightUnloaded =
            session.TryUnloadCleanAsset(
                face,
                MapKind.Height);

        if (!heightUnloaded)
        {
            Console.WriteLine(
                $"HEIGHTMAP RETAINED: " +
                $"{face} has unsaved changes.");
        }

        var materialUnloaded =
            session.TryUnloadCleanAsset(
                face,
                MapKind.Material);

        if (!materialUnloaded)
        {
            Console.WriteLine(
                $"MATERIAL MAP RETAINED: " +
                $"{face} has unsaved changes.");
        }
    }

    
    private void Face_Click(
        object? sender,
        RoutedEventArgs e)
    {
        if (sender is not Button button)
            return;

        if (!Enum.TryParse<CubeFace>(
            button.Tag?.ToString(),
            out var face))
        {
            return;
        }

        if (face == _selectedFace)
            return;

        var oldFace =
            _selectedFace;
            
        // Invalidate any in-flight face load.
        _faceLoadGeneration++;

        UnloadInactiveFaceAssets(
            oldFace);

        _selectedFace =
            face;
            UpdateToolbarSelection();

        // Reset diagnostics for the newly selected face.
        _heightMapLoaded = false;
        _heightMapWidth = 0;
        _heightMapHeight = 0;
        _heightMapMin = 0;
        _heightMapMax = 0;

        FaceInfoText.Text =
            $"Face: {face}";

        _ = LoadSelectedFaceAsync();
    }

    private void TerrainMode_Click(
        object? sender,
        RoutedEventArgs e)
    {
        _editorState.EditMode = EditingMode.Terrain;
        UpdateMaterialDisplay();
        UpdateToolbarSelection();
    }

    private void MaterialsMode_Click(
        object? sender,
        RoutedEventArgs e)
    {
        _editorState.EditMode = EditingMode.Materials;
        UpdateMaterialDisplay();
        UpdateToolbarSelection();
    }

    private void MaterialChannel_Click(
        object? sender,
        RoutedEventArgs e)
    {
        if (sender is not Button button)
            return;

        if (!Enum.TryParse<MaterialChannel>(
                button.Tag?.ToString(),
                out var channel))
        {
            return;
        }

        _editorState.EditChannel = channel;
        UpdateMaterialDisplay();
        UpdateToolbarSelection();
    }

    private void Overlay_Click(object? sender, RoutedEventArgs e)
    {
        var overlays = _editorState.Overlays;
        overlays.Water = WaterOverlay.IsChecked == true;
        overlays.Contours = ContourOverlay.IsChecked == true;
        overlays.Grid = GridOverlay.IsChecked == true;
        overlays.Wireframe = WireframeOverlay.IsChecked == true;
        overlays.Heightmap = HeightOverlay.IsChecked == true;
        overlays.Materials = MaterialsOverlay.IsChecked == true &&
            MaterialsOverlayMode.SelectedItem is ComboBoxItem { Tag: MaterialView materials }
            ? materials : MaterialView.Off;
        overlays.Environment = EnvironmentOverlay.IsChecked == true &&
            EnvironmentOverlayMode.SelectedItem is ComboBoxItem { Tag: EnvironmentView environment }
            ? environment : EnvironmentView.Off;
        overlays.Resources = ResourcesOverlay.IsChecked == true &&
            ResourcesOverlayMode.SelectedItem is ComboBoxItem { Tag: ResourceView resources }
            ? resources : ResourceView.Off;
        UpdateMaterialDisplay();
    }

    private void UpdateMaterialDisplay()
    {
        var surface = _planet == null ? null : WaterSurface.FromPlanet(_planet);
        WaterOverlay.IsEnabled = surface != null;
        WaterLevelMenu.IsEnabled = surface != null;
        var plan = _editorState.Overlays.Resolve(_editorState.Workspace, _editorState.Dimension,
            InGlobe ? EditingMode.Terrain : _editorState.EditMode, _editorState.EditChannel);
        var map = InGlobe
            ? _globeMaterialAtlas
            : _planet == null ? null : _editorState.Session?.GetAsset(_selectedFace, MapKind.Material).MaterialMap;
        GlViewport.SetOverlays(plan with { Surface = surface }, _selectedFace, map, _planet?.GeneratorDefinition?.OreMapValues);
    }

    private void UpdateToolbarSelection()
    {
        // Cube face selection
        FrontFaceButton.Classes.Set(
            "selected",
            _selectedFace == CubeFace.Front);

        BackFaceButton.Classes.Set(
            "selected",
            _selectedFace == CubeFace.Back);

        LeftFaceButton.Classes.Set(
            "selected",
            _selectedFace == CubeFace.Left);

        RightFaceButton.Classes.Set(
            "selected",
            _selectedFace == CubeFace.Right);

        TopFaceButton.Classes.Set(
            "selected",
            _selectedFace == CubeFace.Top);

        BottomFaceButton.Classes.Set(
            "selected",
            _selectedFace == CubeFace.Bottom);
        // Mode Selection
        TerrainModeButton.Classes.Set(
            "selected",
            _editorState.EditMode == EditingMode.Terrain);

        MaterialsModeButton.Classes.Set(
            "selected",
            _editorState.EditMode == EditingMode.Materials);
        // Channel Selection
        MaterialsChannelButton.Classes.Set(
            "selected",
            _editorState.EditChannel == MaterialChannel.Red);

        EnvironmentChannelButton.Classes.Set(
            "selected",
            _editorState.EditChannel == MaterialChannel.Green);

        ResourcesChannelButton.Classes.Set(
            "selected",
            _editorState.EditChannel == MaterialChannel.Blue);
    }

    private void ResetView_Click(
        object? sender,
        RoutedEventArgs e)
    {
        _navigationKeys.Clear();

        _panVelocityX = 0.0;
        _panVelocityY = 0.0;
        _yawVelocity = 0.0;

        _navigationTimer.Stop();

        if (InGlobe)
        {
            GlViewport.GlobeZoom = 1;
            GlViewport.Longitude = GlViewport.Latitude = 0;
        }
        else
            GlViewport.ViewportState.Reset();

        GlViewport.RequestViewportRedraw();

        UpdateViewportInfo();

        MapWorkspace.Focus(
            NavigationMethod.Pointer);
    }

    private async void WaterLevel_Click(object? sender, RoutedEventArgs e)
    {
        if (_planet is not { } planet)
            return;

        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var input = new TextBox { Text = planet.Water.Modifier.ToString("G", culture) };
        var apply = new Button { Content = "Apply", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var dialog = new Window
        {
            Title = $"Water Level — {planet.DataSubtypeId}",
            Width = 350, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(16), Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "WaterMod radius multiplier (/wradius)" }, input,
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        Spacing = 8, Children = { apply, cancel }
                    }
                }
            }
        };
        bool TryRead(out double value)
        {
            var style = System.Globalization.NumberStyles.Float;
            return (double.TryParse(input.Text, style, culture, out value)
                 || double.TryParse(input.Text, style, System.Globalization.CultureInfo.CurrentCulture, out value))
                && value > 0 && double.IsFinite(value) && double.IsFinite(planet.RadiusMeters * value);
        }
        input.TextChanged += (_, _) => apply.IsEnabled = TryRead(out _);
        apply.Click += (_, _) =>
        {
            if (TryRead(out double value))
                dialog.Close(value);
        };
        cancel.Click += (_, _) => dialog.Close();
        if (await dialog.ShowDialog<double?>(this) is double modifier)
        {
            planet.Water.Modifier = modifier;
            UpdateMaterialDisplay();
        }
    }

    private void RawChannelIntensity_Click(
        object? sender,
        RoutedEventArgs e)
    {
        if (sender is not MenuItem menuItem)
            return;

        _editorState.Overlays.Grayscale = menuItem.IsChecked;
        UpdateMaterialDisplay();
    }

    private async void Diagnostics_Click(
        object? sender,
        RoutedEventArgs e)
    {
        var dialog =
            new Window
            {
                Title =
                    "SEPS Diagnostics",
                Width =
                    560,
                Height =
                    620,
                MinWidth =
                    500,
                MinHeight =
                    500,
                CanResize =
                    true,
                WindowStartupLocation =
                    WindowStartupLocation.CenterOwner
            };

        var diagnostics =
            BuildDiagnosticsText();

        var textBlock =
            new TextBlock
            {
                Text =
                    diagnostics,
                FontFamily =
                    new Avalonia.Media.FontFamily(
                        "Consolas"),
                FontSize =
                    13,
                TextWrapping =
                    Avalonia.Media.TextWrapping.NoWrap
            };

        var closeButton =
            new Button
            {
                Content =
                    "Close",
                HorizontalAlignment =
                    Avalonia.Layout.HorizontalAlignment.Right,
                MinWidth =
                    90
            };

        closeButton.Click +=
            (_, _) =>
                dialog.Close();

        dialog.Content =
            new StackPanel
            {
                Margin =
                    new Avalonia.Thickness(18),
                Spacing =
                    12,
                Children =
                {
                    textBlock,
                    closeButton
                }
            };

        await dialog.ShowDialog(this);
    }

    private string BuildDiagnosticsText()
    {
        var lines =
            new List<string>();

        lines.Add(
            "SEPS Diagnostics");

        lines.Add(
            "==============================");

        lines.Add(
            "Application");

        lines.Add(
            "  Version: V0.2.14");

        lines.Add(
            "  Runtime: " +
            Environment.Version);

        lines.Add(string.Empty);

        lines.Add(
            "Planet");

        lines.Add(
            "  Name: " +
            (_planet?.Name ??
            "<none>"));

        lines.Add(
            "  SubtypeId: " +
            (_planet?.DataSubtypeId ??
            "<none>"));

        lines.Add(
            "  Selected face: " +
            _selectedFace);

        var heightCount =
            _planet?.Faces.Values.Count(
                f => f.HeightMapPath != null)
            ?? 0;

        var materialCount =
            _planet?.Faces.Values.Count(
                f => f.MaterialMapPath != null)
            ?? 0;

        lines.Add(
            $"  Heightmaps: {heightCount}/6");

        lines.Add(
            $"  Material maps: {materialCount}/6");

        lines.Add(string.Empty);

        lines.Add(
            "Heightmap");

        if (_heightMapLoaded)
        {
            lines.Add(
                $"  Dimensions: " +
                $"{_heightMapWidth} × " +
                $"{_heightMapHeight}");

            lines.Add(
                "  Bit depth: 16-bit");

            lines.Add(
                $"  Range: " +
                $"{_heightMapMin} → " +
                $"{_heightMapMax}");
        }
        else
        {
            lines.Add(
                "  No heightmap loaded.");
        }

        lines.Add(string.Empty);

        lines.Add(
            "Viewport");

        lines.Add(
            $"  Zoom: " +
            $"{GlViewport.ViewportState.Zoom:0.0000}×");

        lines.Add(
            $"  Pan X: " +
            $"{GlViewport.ViewportState.PanX:0.0000}");

        lines.Add(
            $"  Pan Y: " +
            $"{GlViewport.ViewportState.PanY:0.0000}");

        lines.Add(
            $"  Yaw: " +
            $"{GlViewport.ViewportState.Yaw:0.00}°");

        lines.Add(string.Empty);

        lines.Add(
            "Renderer");

        lines.Add(
            "  OpenGL initialized: " +
            (GlViewport.IsRendererInitialized
                ? "Yes"
                : "No"));

        lines.Add(
            $"  Texture: " +
            $"{GlViewport.RendererTextureWidth} × " +
            $"{GlViewport.RendererTextureHeight}");

        return string.Join(
            Environment.NewLine,
            lines);
    }

    private void UpdateViewportInfo()
    {
        ViewportInfoText.Text =
            $"Zoom: " +
            $"{(InGlobe ? GlViewport.GlobeZoom : GlViewport.ViewportState.Zoom):0.00}×";
    }

    private void MapWorkspace_PointerWheelChanged(
        object? sender,
        PointerWheelEventArgs e)
    {
        var delta = e.Delta.Y;

        if (Math.Abs(delta) < double.Epsilon)
            return;

        var factor =
            delta > 0
                ? 1.15
                : 1.0 / 1.15;

        if (InGlobe)
            GlViewport.GlobeZoom = Math.Clamp(GlViewport.GlobeZoom * factor, 0.25, 8);
        else
            GlViewport.ViewportState.AdjustZoom(factor);

        GlViewport.RequestViewportRedraw();

        UpdateViewportInfo();

        e.Handled = true;
    }

    private void MapWorkspace_PointerPressed(
        object? sender,
        PointerPressedEventArgs e)
    {
        MapWorkspace.Focus(
            NavigationMethod.Pointer);

        var properties =
            e.GetCurrentPoint(
                MapWorkspace).Properties;

        if (properties.IsMiddleButtonPressed)
        {
            _middleMouseDragging = true;

            _lastMousePosition =
                e.GetPosition(
                    MapWorkspace);

            e.Pointer.Capture(
                MapWorkspace);
        }

        e.Handled = true;
    }

    private void MapWorkspace_PointerMoved(
        object? sender,
        PointerEventArgs e)
    {
        if (!_middleMouseDragging)
            return;

        var currentPosition =
            e.GetPosition(
                MapWorkspace);

        var deltaX =
            currentPosition.X -
            _lastMousePosition.X;

        var deltaY = currentPosition.Y - _lastMousePosition.Y;
        _lastMousePosition = currentPosition;
        if (InGlobe)
        {
            const double radiansPerPixel = Math.PI / 450;
            GlViewport.Longitude = Math.IEEERemainder(GlViewport.Longitude + deltaX * radiansPerPixel, 2 * Math.PI);
            GlViewport.Latitude = Math.Clamp(GlViewport.Latitude + deltaY * radiansPerPixel, -Math.PI / 2, Math.PI / 2);
            GlViewport.RequestViewportRedraw();
            e.Handled = true;
            return;
        }

        if (Math.Abs(deltaX) <
            double.Epsilon)
        {
            return;
        }

        const double yawSensitivity =
            0.35;

        GlViewport.ViewportState.AdjustYaw(
            deltaX *
            yawSensitivity);

        GlViewport.RequestViewportRedraw();

        e.Handled = true;
    }

    private void MapWorkspace_PointerReleased(
        object? sender,
        PointerReleasedEventArgs e)
    {
        if (!_middleMouseDragging)
            return;

        _middleMouseDragging = false;

        e.Pointer.Capture(
            null);

        e.Handled = true;
    }

    private void MapWorkspace_KeyDown(
        object? sender,
        KeyEventArgs e)
    {
        if (InGlobe) return;
        switch (e.Key)
        {
            case Key.W:
            case Key.S:
            case Key.A:
            case Key.D:
            case Key.Q:
            case Key.E:
                _navigationKeys.Add(
                    e.Key);

                _navigationTimer.Start();

                e.Handled = true;
                break;
        }
    }

    private void MapWorkspace_KeyUp(
        object? sender,
        KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.W:
            case Key.S:
            case Key.A:
            case Key.D:
            case Key.Q:
            case Key.E:
                _navigationKeys.Remove(
                    e.Key);

                e.Handled = true;
                break;
        }
    }

    private void MapWorkspace_LostFocus(
        object? sender,
        RoutedEventArgs e)
    {
        _navigationKeys.Clear();
    }

    private void NavigationTimer_Tick(
        object? sender,
        EventArgs e)
    {
        var now =
            _navigationClock.Elapsed.TotalSeconds;

        var deltaTime =
            now -
            _lastNavigationTime;

        _lastNavigationTime =
            now;

        // Protect against a large jump if the UI thread was paused.
        deltaTime =
            Math.Clamp(
                deltaTime,
                0.0,
                0.05);

        const double panAcceleration =
            4.0;

        const double yawAcceleration =
            360.0;

        const double basePanSpeed =
            0.65;

        const double yawSpeed =
            100.0;

        var targetPanX =
            0.0;

        var targetPanY =
            0.0;

        var targetYaw =
            0.0;

        if (_navigationKeys.Contains(
            Key.W))
        {
            targetPanY -= 1.0;
        }

        if (_navigationKeys.Contains(
            Key.S))
        {
            targetPanY += 1.0;
        }

        if (_navigationKeys.Contains(
            Key.A))
        {
            targetPanX += 1.0;
        }

        if (_navigationKeys.Contains(
            Key.D))
        {
            targetPanX -= 1.0;
        }

        if (_navigationKeys.Contains(
            Key.Q))
        {
            targetYaw -= 1.0;
        }

        if (_navigationKeys.Contains(
            Key.E))
        {
            targetYaw += 1.0;
        }

        var zoom =
            GlViewport.ViewportState.Zoom;

        var panSpeed =
            basePanSpeed /
            Math.Max(
                zoom,
                1.0);

        targetPanX *= panSpeed;
        targetPanY *= panSpeed;
        targetYaw *= yawSpeed;

        _panVelocityX =
            MoveTowards(
                _panVelocityX,
                targetPanX,
                panAcceleration *
                deltaTime);

        _panVelocityY =
            MoveTowards(
                _panVelocityY,
                targetPanY,
                panAcceleration *
                deltaTime);

        _yawVelocity =
            MoveTowards(
                _yawVelocity,
                targetYaw,
                yawAcceleration *
                deltaTime);

        if (Math.Abs(_panVelocityX) > 0.000001 ||
            Math.Abs(_panVelocityY) > 0.000001 ||
            Math.Abs(_yawVelocity) > 0.001)
        {
            // WASD motion stays aligned with the workspace as Q/E rotates the map.
            // Convert the workspace-space motion back into the map's unrotated pan axes.
            var panX = _panVelocityX * deltaTime;
            var panY = _panVelocityY * deltaTime;
            var yawRadians = GlViewport.ViewportState.Yaw * Math.PI / 180.0;
            var cosYaw = Math.Cos(yawRadians);
            var sinYaw = Math.Sin(yawRadians);
            GlViewport.ViewportState.Pan(
                cosYaw * panX - sinYaw * panY,
                sinYaw * panX + cosYaw * panY);

            GlViewport.ViewportState.AdjustYaw(
                _yawVelocity *
                    deltaTime);

            GlViewport.RequestViewportRedraw();

            UpdateViewportInfo();
        }

        var motionActive =
            _navigationKeys.Count > 0 ||
            Math.Abs(_panVelocityX) > 0.000001 ||
            Math.Abs(_panVelocityY) > 0.000001 ||
            Math.Abs(_yawVelocity) > 0.001;

        if (!motionActive)
        {
            _navigationTimer.Stop();
        }
    }

    private static double MoveTowards(
        double current,
        double target,
        double maxDelta)
    {
        if (Math.Abs(
                target -
                current) <= maxDelta)
        {
            return target;
        }

        return current +
            Math.Sign(
                target -
                current) *
            maxDelta;
    }
    
    private async Task LoadSelectedFaceAsync()
    {
        var generation = ++_faceLoadGeneration;
        var planet = _planet;
        var session = _editorState.Session;
        var face = _selectedFace;

        bool IsCurrentLoad() =>
            generation == _faceLoadGeneration &&
            ReferenceEquals(planet, _planet) &&
            ReferenceEquals(session, _editorState.Session) &&
            face == _selectedFace;

        if (planet == null)
        {
            GlViewport.SetHeightMap(null);

            _heightMapLoaded = false;
            _heightMapWidth = 0;
            _heightMapHeight = 0;
            _heightMapMin = 0;
            _heightMapMax = 0;

            StatusText.Text = "No planet selected.";

            UpdateMaterialDisplay();
            return;
        }

        if (session == null)
        {
            GlViewport.SetHeightMap(null);

            _heightMapLoaded = false;
            _heightMapWidth = 0;
            _heightMapHeight = 0;
            _heightMapMin = 0;
            _heightMapMax = 0;

            StatusText.Text =
                "No active planet editing session.";

            UpdateMaterialDisplay();
            return;
        }

        var planetFace = planet.Faces[face];

        var heightAsset =
            session.GetAsset(face, MapKind.Height);

        var materialAsset =
            session.GetAsset(face, MapKind.Material);

        // Clear stale textures before loading the selected face.
        if (heightAsset.HeightMap == null)
            GlViewport.SetHeightMap(null);
        UpdateMaterialDisplay();

        string? heightError = null;
        string? materialError = null;

        // -------------------------------------------------
        // HEIGHTMAP
        // -------------------------------------------------

        if (heightAsset.HeightMap != null)
        {
            if (!IsCurrentLoad())
                return;

            UpdateHeightMapDiagnostics(
                heightAsset.HeightMap);

            GlViewport.SetHeightMap(
                heightAsset.HeightMap);
        }
        else if (!string.IsNullOrWhiteSpace(
            planetFace.HeightMapPath))
        {
            var path = planetFace.HeightMapPath;

            try
            {
                StatusText.Text =
                    $"Loading {face} heightmap...";

                Console.WriteLine(
                    $"HEIGHTMAP LOAD: {face}");

                Console.WriteLine(
                    $"Path: {path}");

                var heightMap =
                    await Task.Run(
                        () => PlanetImageLoader.LoadHeightMap(path));

                // Selection may have changed during decoding.
                if (!IsCurrentLoad())
                    return;

                UpdateHeightMapDiagnostics(heightMap);

                heightAsset.SetHeightMap(heightMap);

                Console.WriteLine(
                    $"HEIGHTMAP LOADED: " +
                    $"{heightMap.Width}x{heightMap.Height}");

                Console.WriteLine(
                    $"Samples: {heightMap.Samples.Length}");

                Console.WriteLine(
                    $"Range: {_heightMapMin} → {_heightMapMax}");

                GlViewport.SetHeightMap(heightMap);
            }
            catch (Exception ex)
            {
                if (!IsCurrentLoad())
                    return;

                heightError = ex.Message;

                GlViewport.SetHeightMap(null);

                _heightMapLoaded = false;
                _heightMapWidth = 0;
                _heightMapHeight = 0;
                _heightMapMin = 0;
                _heightMapMax = 0;

                Console.WriteLine(
                    $"HEIGHTMAP LOAD FAILED: {ex}");
            }
        }
        else
        {
            if (!IsCurrentLoad())
                return;

            GlViewport.SetHeightMap(null);

            _heightMapLoaded = false;
            _heightMapWidth = 0;
            _heightMapHeight = 0;
            _heightMapMin = 0;
            _heightMapMax = 0;
        }

        if (!IsCurrentLoad())
            return;

        // -------------------------------------------------
        // MATERIAL MAP
        // -------------------------------------------------

        if (materialAsset.MaterialMap == null &&
            !string.IsNullOrWhiteSpace(
                planetFace.MaterialMapPath))
        {
            var path = planetFace.MaterialMapPath;

            try
            {
                StatusText.Text =
                    $"Loading {face} material map...";

                Console.WriteLine(
                    $"MATERIAL MAP LOAD: {face}");

                Console.WriteLine(
                    $"Path: {path}");

                var materialMap =
                    await Task.Run(
                        () => PlanetImageLoader.LoadMaterialMap(path));

                if (!IsCurrentLoad())
                    return;

                materialAsset.SetMaterialMap(materialMap);

                Console.WriteLine(
                    $"MATERIAL MAP LOADED: {face}");
            }
            catch (Exception ex)
            {
                if (!IsCurrentLoad())
                    return;

                materialError = ex.Message;

                Console.WriteLine(
                    $"MATERIAL MAP LOAD FAILED: {ex}");
            }
        }

        if (!IsCurrentLoad())
                        return;

        UpdateMaterialDisplay();

        // -------------------------------------------------
        // FINAL STATUS
        // -------------------------------------------------

        if (!IsCurrentLoad())
            return;

        if (heightError != null &&
            materialError != null)
        {
            StatusText.Text =
                $"Unable to load {face} maps. " +
                $"Height: {heightError}; " +
                $"Material: {materialError}";
        }
        else if (heightError != null)
        {
            StatusText.Text =
                $"Unable to load {face} heightmap: " +
                heightError;
        }
        else if (materialError != null)
        {
            StatusText.Text =
                _heightMapLoaded
                    ? $"Heightmap ready; material map failed: {materialError}"
                    : $"Material map failed: {materialError}";
        }
        else if (_heightMapLoaded)
        {
            StatusText.Text =
                $"{face} heightmap ready " +
                $"({_heightMapWidth}×{_heightMapHeight}).";
        }
        else
        {
            StatusText.Text =
                $"No heightmap found for {face}.";
        }
    }

    private void UpdateHeightMapDiagnostics(
        HeightMap heightMap)
    {
        ushort min =
            ushort.MaxValue;

        ushort max =
            ushort.MinValue;

        foreach (var sample in
                heightMap.Samples)
        {
            if (sample < min)
                min = sample;

            if (sample > max)
                max = sample;
        }

        _heightMapLoaded =
            true;

        _heightMapWidth =
            heightMap.Width;

        _heightMapHeight =
            heightMap.Height;

        _heightMapMin =
            min;

        _heightMapMax =
            max;
    }

    private void MainWindow_Opened(
        object? sender,
        EventArgs e)
    {
        UpdateViewportInfo();
        
        MapWorkspace.Focus(
            NavigationMethod.Pointer);
    }

    private void Exit_Click(
        object? sender,
        RoutedEventArgs e) =>
        Close();

    private async void About_Click(
        object? sender,
        RoutedEventArgs e)
    {
        var dialog = new Window
        {
            Title = "About SEPS",
            Width = 450,
            Height = 220,
            Content = new TextBlock
            {
                Text =
                    "Space Engineers Planet Studio\n\n" +
                    "V0.2.14 — Workspace Integration\n\n" +
                    "Funky Little Planet Thing - TheOnlyAce 01/09/26 ",
                Margin =
                    new Avalonia.Thickness(24),
                TextWrapping =
                    Avalonia.Media.TextWrapping.Wrap
            }
        };

        await dialog.ShowDialog(this);
    }

    private static string BuildStatus(
        Planet planet)
    {
        var heightCount =
            planet.Faces.Values.Count(
                f => f.HeightMapPath != null);

        var materialCount =
            planet.Faces.Values.Count(
                f => f.MaterialMapPath != null);

        var lines = new List<string>
        {
            $"SubtypeId: {planet.DataSubtypeId}",
            $"Detected height maps: {heightCount}/6",
            $"Detected material maps: {materialCount}/6"
        };

        if (planet.GeneratorDefinition is { } definition)
        {
            lines.Add(
                $"Generator definition: " +
                $"{Path.GetFileName(
                    definition.SourceFilePath)}");

            if (definition.HillParams is { } hills)
            {
                lines.Add(
                    $"HillParams: " +
                    $"{hills.Min} → {hills.Max}");
            }

            if (definition.SurfaceDetail is { } detail)
            {
                lines.Add(
                    $"Surface detail: " +
                    $"{detail.Texture ?? "none"}");
            }

            if (definition.SurfaceGravity is { } gravity)
            {
                lines.Add(
                    $"Surface gravity: {gravity}");
            }
        }
        else
        {
            lines.Add(
                "Generator definition: NOT FOUND");
        }

        return string.Join(
            Environment.NewLine,
            lines);
    }
}
