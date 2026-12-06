using SEPS.Core;
using SEPS.IO;

namespace SEPS.UI;

// The atlas is a disposable preview. Never attach these reduced samples to an editing session.
internal static class GlobePreview
{
    private const int TileSize = 512;

    public static HeightMap Build((CubeFace Face, HeightMap? Resident, string? Path)[] faces,
        CancellationToken token)
    {
        int width = 3 * TileSize;
        var samples = new ushort[width * 2 * TileSize];
        foreach (var face in faces)
        {
            token.ThrowIfCancellationRequested();
            var map = face.Resident;
            if (map == null)
            {
                if (face.Path == null)
                    throw new InvalidDataException($"Missing {face.Face} heightmap.");
                try { map = PlanetImageLoader.LoadHeightMap(face.Path); }
                catch (Exception ex) { throw new InvalidDataException($"{face.Face}: {ex.Message}", ex); }
            }

            // Row 0: Front, Back, Left. Row 1: Right, Top, Bottom (CubeFace order).
            int left = (int)face.Face % 3 * TileSize;
            int top = (int)face.Face / 3 * TileSize;
            for (int y = 0; y < TileSize; y++)
            {
                token.ThrowIfCancellationRequested();
                int sourceY = (int)((2L * y + 1) * map.Height / (2 * TileSize));
                for (int x = 0; x < TileSize; x++)
                {
                    int sourceX = (int)((2L * x + 1) * map.Width / (2 * TileSize));
                    samples[(top + y) * width + left + x] = map.Sample(sourceX, sourceY);
                }
            }
        }
        return new HeightMap(width, 2 * TileSize, samples);
    }

    public static MaterialMap? BuildMaterialAtlas(
        (CubeFace Face, MaterialMap? Resident, string? Path)[] faces,
        CancellationToken token)
    {
        int width = 3 * TileSize;
        int height = 2 * TileSize;
        var pixels = new byte[width * height * 4];
        bool hasMap = false;

        foreach (var face in faces)
        {
            token.ThrowIfCancellationRequested();
            var map = face.Resident;
            if (map == null && !string.IsNullOrWhiteSpace(face.Path))
            {
                try { map = PlanetImageLoader.LoadMaterialMap(face.Path); }
                catch (Exception ex) { throw new InvalidDataException($"{face.Face}: {ex.Message}", ex); }
            }

            if (map == null)
                continue;

            hasMap = true;
            int left = (int)face.Face % 3 * TileSize;
            int top = (int)face.Face / 3 * TileSize;
            for (int y = 0; y < TileSize; y++)
            {
                token.ThrowIfCancellationRequested();
                int sourceY = (int)((2L * y + 1) * map.Height / (2 * TileSize));
                for (int x = 0; x < TileSize; x++)
                {
                    int sourceX = (int)((2L * x + 1) * map.Width / (2 * TileSize));
                    int sourceIndex = (sourceY * map.Width + sourceX) * 4;
                    int targetIndex = ((top + y) * width + left + x) * 4;
                    pixels[targetIndex] = map.Rgba[sourceIndex];
                    pixels[targetIndex + 1] = map.Rgba[sourceIndex + 1];
                    pixels[targetIndex + 2] = map.Rgba[sourceIndex + 2];
                    pixels[targetIndex + 3] = map.Rgba[sourceIndex + 3];
                }
            }
        }

        return hasMap ? new MaterialMap(width, height, pixels) : null;
    }
}
