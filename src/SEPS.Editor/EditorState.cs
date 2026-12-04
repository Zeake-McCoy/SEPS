using SEPS.Core;

namespace SEPS.Editor;

public sealed class EditorState
{
    public Planet? Planet { get; private set; }
    public PlanetEditingSession? Session { get; private set; }
    public CubeFace SelectedFace { get; set; } = CubeFace.Front;
    public WorkspaceKind Workspace { get; set; } = WorkspaceKind.Face;
    public ViewDimension Dimension { get; set; } = ViewDimension.TwoD;
    public EditingMode EditMode { get; set; } = EditingMode.Terrain;
    public MaterialChannel EditChannel { get; set; } = MaterialChannel.Red;
    public OverlayState Overlays { get; } = new();

    public MapViewportState Viewport { get; } =
        new();

    public void SetPlanet(Planet planet)
    {
        Session?
            .DiscardAll();
        Planet =
            planet;
        Session =
            new PlanetEditingSession(
                planet);
    }
}
