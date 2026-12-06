using Avalonia.Controls;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using SEPS.Core;
using SEPS.Editor;
using SEPS.Rendering;

namespace SEPS.UI.Controls;

public sealed class SEPSOpenGlViewport
    : OpenGlControlBase
{
    private readonly OpenGlRenderer _renderer =
        new();
    private readonly MapViewportState _viewportState =
    new();

    private bool _initialized;
    public bool GlobeActive { get; set; }
    public double GlobeZoom { get; set; } = 1;
    public double Longitude { get; set; }
    public double Latitude { get; set; }

    private HeightMap? _pendingHeightMap;
    private bool _hasPendingHeightMapUpdate;

    private MaterialMap? _material;
    private IReadOnlySet<byte>? _oreValues;
    private bool _uploadMaterial;
    private CubeFace _face;
    private OverlayPlan _plan = new OverlayState().Resolve(WorkspaceKind.Face, ViewDimension.TwoD);

    public MapViewportState ViewportState =>
        _viewportState;
    public bool IsRendererInitialized =>
    _initialized;

    public int RendererTextureWidth =>
        _renderer.TextureWidth;
    public int RendererTextureHeight =>
        _renderer.TextureHeight;

    public SEPSOpenGlViewport()
    {
        Focusable = true;
        IsTabStop = true;
        IsHitTestVisible = true;
    }

    public void SetHeightMap(
        HeightMap? heightMap)
    {
        _pendingHeightMap = heightMap;
        _hasPendingHeightMapUpdate = true;

        Console.WriteLine(
            heightMap == null
                ? "Viewport: heightmap cleared."
                : $"Viewport: heightmap queued " +
                  $"{heightMap.Width}x{heightMap.Height}.");

        if (_initialized)
            RequestNextFrameRendering();
    }

    
    public void SetOverlays(OverlayPlan plan, CubeFace face, MaterialMap? map, IReadOnlySet<byte>? oreValues)
    {
        _plan = plan;
        _face = face;
        if (!ReferenceEquals(_material, map) || !ReferenceEquals(_oreValues, oreValues))
        {
            _oreValues = oreValues;
            _material = map;
            _uploadMaterial = true;
        }
        RequestViewportRedraw();
    }

    public void RequestViewportRedraw()
    {
        if (_initialized)
            RequestNextFrameRendering();
    }

    protected override void OnOpenGlInit(
        GlInterface gl)
    {
        Console.WriteLine(
            "OpenGL INIT callback reached.");

        try
        {
            Console.WriteLine(
                "Creating SEPS OpenGL renderer...");

            _renderer.Initialize(
                gl.GetProcAddress);

            Console.WriteLine(
                "SEPS OpenGL renderer initialized.");

            _initialized = true;

            RequestNextFrameRendering();

            Console.WriteLine(
                "Requested first OpenGL frame.");
        }
        catch (Exception ex)
        {
            Console.WriteLine(
                $"OpenGL INIT FAILED: {ex}");

            throw;
        }
    }

    protected override void OnOpenGlRender(
        GlInterface gl,
        int fb)
    {

        if (_hasPendingHeightMapUpdate)
        {
            var map = _pendingHeightMap;

            _hasPendingHeightMapUpdate = false;

            if (map != null)
            {
                _renderer.SetHeightMap(map);
            }
            else
            {
                _renderer.ClearHeightMap();
            }
        }

        if (_uploadMaterial)
        {
            if (_material is { } material)
                _renderer.SetMaterialChannelImage(material.Width, material.Height,
                    material.CreateOverlayTexture(_oreValues));
            else
                _renderer.ClearMaterialChannelImage();
            _uploadMaterial = false;
        }

        // OpenGL uses framebuffer pixels, while Bounds uses device-independent units.
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        _renderer.Render(
            Math.Max(1, (int)Math.Round(Bounds.Width * scaling)),
            Math.Max(1, (int)Math.Round(Bounds.Height * scaling)),
            GlobeActive ? GlobeZoom : _viewportState.Zoom,
            GlobeActive ? 0 : _viewportState.PanX,
            GlobeActive ? 0 : _viewportState.PanY,
            GlobeActive ? 0 : _viewportState.Yaw,
            _plan.Heightmap,
            _material == null ? RawChannels.None : _plan.Channels,
            _plan.Grayscale,
            _material == null ? RawChannels.None : _plan.EditLayer,
            _plan.Contours, _plan.Grid, _plan.Wireframe, _face, _material != null,
            _plan.Water == WaterView.UnderwaterMask ? _plan.Surface?.HeightmapLevel : null,
            GlobeActive, Longitude, Latitude);

        RequestNextFrameRendering();
    }

    protected override void OnOpenGlDeinit(
        GlInterface gl)
    {
        _initialized = false;

        _hasPendingHeightMapUpdate = true;

        _uploadMaterial = _material != null;

        _renderer.Dispose();
    }
}
