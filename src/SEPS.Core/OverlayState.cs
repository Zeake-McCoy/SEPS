namespace SEPS.Core;

public enum WorkspaceKind { Face, Globe }
public enum ViewDimension { TwoD, ThreeD }
public enum EditingMode { Terrain, Materials }
public enum MaterialView { Off, Raw, Basic, Rendered }
public enum EnvironmentView { Off, Raw, Rendered }
public enum ResourceView { Off, Raw, Physical }
public enum WaterView { Off, UnderwaterMask, Plane, Sphere }

[Flags]
public enum RawChannels { None = 0, Materials = 1, Environment = 2, Resources = 4 }

public sealed class OverlayState
{
    public bool Heightmap { get; set; } = true;
    public MaterialView Materials { get; set; }
    public EnvironmentView Environment { get; set; }
    public ResourceView Resources { get; set; }
    public bool Water { get; set; }
    public bool Contours { get; set; }
    public bool Grid { get; set; }
    public bool Wireframe { get; set; }
    public bool Grayscale { get; set; }

    // Resolve transient view restrictions without changing the user's selections.
    public OverlayPlan Resolve(WorkspaceKind workspace, ViewDimension dimension,
        EditingMode editMode = EditingMode.Terrain, MaterialChannel editChannel = MaterialChannel.Red)
    {
        bool elevated = dimension == ViewDimension.ThreeD;
        var resources = Resources == ResourceView.Physical && !elevated
            ? ResourceView.Off : Resources;
        var water = !Water ? WaterView.Off
            : !elevated ? WaterView.UnderwaterMask
            : workspace == WorkspaceKind.Face ? WaterView.Plane : WaterView.Sphere;
        var active = editMode == EditingMode.Materials ? editChannel switch
        {
            MaterialChannel.Red => RawChannels.Materials,
            MaterialChannel.Green => RawChannels.Environment,
            MaterialChannel.Blue => RawChannels.Resources,
            _ => throw new ArgumentOutOfRangeException(nameof(editChannel))
        } : RawChannels.None;
        return new OverlayPlan(elevated, Heightmap, Materials, Environment,
            resources, water, Contours, Grid, Wireframe, Grayscale, active);
    }
}

public sealed record OverlayPlan(bool ElevateGeometry, bool Heightmap,
    MaterialView Materials, EnvironmentView Environment, ResourceView Resources,
    WaterView Water, bool Contours, bool Grid, bool Wireframe, bool Grayscale, RawChannels EditLayer = RawChannels.None)
{
    public WaterSurface? Surface { get; init; }

    public RawChannels Channels =>
        ((Materials == MaterialView.Raw ? RawChannels.Materials : RawChannels.None) |
        (Environment == EnvironmentView.Raw ? RawChannels.Environment : RawChannels.None) |
        (Resources == ResourceView.Raw ? RawChannels.Resources : RawChannels.None)) & ~EditLayer;
}
