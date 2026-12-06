using SEPS.Core;
using Silk.NET.OpenGL;

namespace SEPS.Rendering;

public sealed unsafe class OpenGlRenderer : IDisposable
{
    private GL? _gl;

    private uint _vertexArray;
    private uint _vertexBuffer;
    private uint _shaderProgram;
    private uint _heightTexture;
    private uint _materialTexture;

    private int _heightMapLocation;
    private int _materialMapLocation;
    private int _editLayerLocation;
    private int _channelsLocation;
    private int _heightVisibleLocation;
    private int _grayscaleLocation;
    private int _lineOverlaysLocation;
    private int _polarFaceLocation;
    private int _globeLocation;
    private int _orbitBasisLocation;
    private int _waterLevelLocation;


    private int _zoomLocation;
    private int _panLocation;
    private int _yawLocation;

    private int _textureWidth;
    private int _textureHeight;

    public bool IsInitialized =>
    _gl != null;
    public int TextureWidth =>
        _textureWidth;
    public int TextureHeight =>
        _textureHeight;

    private static readonly float[] Vertices =
    {
        // Position      UV
        -1f, -1f,        0f, 1f,
         1f, -1f,        1f, 1f,
         1f,  1f,        1f, 0f,

        -1f, -1f,        0f, 1f,
         1f,  1f,        1f, 0f,
        -1f,  1f,        0f, 0f
    };

    private const string VertexShader = """
        #version 300 es
        precision highp float;

        layout (location = 0) in vec2 aPosition;
        layout (location = 1) in vec2 aTexCoord;

        uniform float uZoom;
        uniform vec2 uPan;
        uniform float uYaw;

        out vec2 vTexCoord;

        void main()
        {
            float angle =
                radians(uYaw);

            float c =
                cos(angle);

            float s =
                sin(angle);

            mat2 rotation =
                mat2(
                    c, -s,
                    s,  c);

            vec2 position =
                rotation *
                (aPosition + uPan);

            position *= uZoom;

            gl_Position =
                vec4(
                    position,
                    0.0,
                    1.0);

            vTexCoord = aTexCoord;
        }
        """;

    
    private const string FragmentShader = """
        #version 300 es
        precision highp float;

        in vec2 vTexCoord;

        uniform highp sampler2D uHeightMap;
        uniform sampler2D uMaterialMap;
        uniform int uEditLayer;
        uniform int uChannels;
        uniform bool uHeightVisible;
        uniform bool uGrayscale;

        uniform ivec3 uLineOverlays; // Contours, geographic grid, wireframe
        uniform bool uPolarFace;
        uniform bool uGlobe;
        uniform vec4 uOrbitBasis; // cos(yaw), sin(yaw), cos(pitch), sin(pitch)
        uniform highp float uWaterLevel;

        out vec4 FragColor;

        float pixelLine(float distanceToLine, float unitsPerPixel)
        {
            return 1.0 - smoothstep(0.25, 1.25, distanceToLine / max(unitsPerPixel, 1e-8));
        }

        float periodicLine(float level)
        {
            return pixelLine(abs(fract(level + 0.5) - 0.5), fwidth(level));
        }

        float contourLines(vec2 uv, ivec2 tile, ivec2 size)
        {
            // Interpolate the height field only for isolines. The raw display uses nearest sampling.
            vec2 position = uv * vec2(size) - 0.5;
            ivec2 base = ivec2(floor(position));
            ivec2 lo = tile + clamp(base, ivec2(0), size - 1);
            ivec2 hi = tile + clamp(base + 1, ivec2(0), size - 1);
            vec2 t = fract(position);
            float top = mix(texelFetch(uHeightMap, lo, 0).r,
                            texelFetch(uHeightMap, ivec2(hi.x, lo.y), 0).r, t.x);
            float bottom = mix(texelFetch(uHeightMap, ivec2(lo.x, hi.y), 0).r,
                               texelFetch(uHeightMap, hi, 0).r, t.x);
            float level = mix(top, bottom, t.y) * 32.0;
            float line = periodicLine(level);
            return fwidth(level) > 1e-7 ? line : 0.0;
        }

        vec3 faceGridDirection(vec2 uv, bool polar)
        {
            // An unlabelled 15-degree grid repeats under quarter turns and reflections.
            // All four equatorial faces share one projection, and both caps share the other.
            vec2 face = uv * 2.0 - 1.0;
            return polar ? vec3(face.x, 1.0, face.y) : vec3(face.x, face.y, 1.0);
        }

        float geographicGrid(vec3 direction)
        {
            float horizontal = length(direction.xz);
            float latitude = degrees(atan(direction.y, horizontal)) / 15.0;
            float longitude = degrees(atan(abs(direction.x), max(abs(direction.z), 1e-8))) / 15.0;
            return max(periodicLine(latitude), periodicLine(longitude));
        }

        float faceWireframe(vec2 uv)
        {
            vec2 border = min(uv, 1.0 - uv);
            float outline = max(pixelLine(border.x, fwidth(uv.x)),
                                pixelLine(border.y, fwidth(uv.y)));
            float diagonal = uv.x + uv.y - 1.0;
            return max(outline, pixelLine(abs(diagonal), fwidth(diagonal)));
        }

        void main()
        {
            vec2 uv = vTexCoord;
            vec2 sampleUV = uv;
            ivec2 size = textureSize(uHeightMap, 0);
            ivec2 tile = ivec2(0);
            vec3 gridDirection = faceGridDirection(uv, uPolarFace);
            if (uGlobe)
            {
                vec2 screen = (uv * 2.0 - 1.0) / 0.94;
                float r2 = dot(screen, screen);
                if (r2 > 1.0) discard;
                vec3 n = vec3(-screen.x, -screen.y, -sqrt(max(0.0, 1.0 - r2)));
                n.yz = mat2(uOrbitBasis.z, uOrbitBasis.w, -uOrbitBasis.w, uOrbitBasis.z) * n.yz;
                n.xz = mat2(uOrbitBasis.x, uOrbitBasis.y, -uOrbitBasis.y, uOrbitBasis.x) * n.xz;
                gridDirection = n;

                // Space Engineers MyCubemapHelpers: Z- front, X+ left, Y+ up.
                vec3 a = abs(n);
                int face;
                if (a.x > a.y && a.x > a.z)
                {
                    face = n.x > 0.0 ? 2 : 3;
                    uv = vec2(n.x > 0.0 ? -n.z : n.z, -n.y) / a.x;
                }
                else if (a.y > a.z)
                {
                    face = n.y > 0.0 ? 4 : 5;
                    uv = vec2(n.y > 0.0 ? -n.x : n.x, -n.z) / a.y;
                }
                else
                {
                    face = n.z > 0.0 ? 1 : 0;
                    uv = vec2(n.z > 0.0 ? n.x : -n.x, -n.y) / a.z;
                }
                uv = uv * 0.5 + 0.5;
                size /= ivec2(3, 2);
                tile = ivec2(face % 3, face / 3) * size;
                vec2 pixel = clamp(uv * vec2(size), vec2(0.5), vec2(size) - 0.5);
                sampleUV = (vec2(tile) + pixel) / vec2(textureSize(uHeightMap, 0));
            }
            vec3 color = vec3(0.0);
            float height = texture(uHeightMap, sampleUV).r;
            if (uHeightVisible)
                color = vec3(height);
            vec4 sampleData = texture(uMaterialMap, sampleUV);
            bool ore = (uChannels & 4) != 0 && sampleData.a > 0.5;
            vec3 overlay = vec3((uChannels & 1) != 0 ? sampleData.r : 0.0,
                                (uChannels & 2) != 0 ? sampleData.g : 0.0,
                                ore ? 1.0 : 0.0);
            float strength = max(overlay.r, max(overlay.g, overlay.b));
            if (strength > 0.0)
            {
                if (uGrayscale)
                    overlay = vec3(strength);
                color = uHeightVisible ? mix(color, overlay, 0.5) : overlay;
            }
            else if (uEditLayer != 0 && !uHeightVisible)
                color = vec3(0.0);

            // Keep the active edit channel prominent while allowing the heightmap
            // to remain visible underneath it.
            if (uEditLayer != 0)
            {
                vec3 edit = uEditLayer == 1 ? vec3(sampleData.r, 0.0, 0.0)
                          : uEditLayer == 2 ? vec3(0.0, sampleData.g, 0.0)
                          : vec3(0.0, 0.0, sampleData.b);
                float value = max(edit.r, max(edit.g, edit.b));
                if (value > 0.0)
                {
                    vec3 editColor = uGrayscale ? vec3(value) : edit;
                    color = uHeightVisible ? mix(color, editColor, 0.5) : editColor;
                }
            }
            if (height < uWaterLevel)
                color = mix(color, vec3(0.06, 0.44, 0.76), 0.52);
            if (uLineOverlays.x != 0)
                color = mix(color, vec3(1.0, 0.68, 0.22), contourLines(uv, tile, size));
            if (uLineOverlays.y != 0)
                color = mix(color, vec3(0.15, 0.85, 1.0), geographicGrid(gridDirection));
            if (uLineOverlays.z != 0)
                color = mix(color, vec3(0.85, 0.45, 0.95), faceWireframe(uv));
            FragColor = vec4(color, 1.0);
        }
        """;

    public void Initialize(
        Func<string, nint> getProcAddress)
    {
        if (_gl != null)
            return;

        _gl =
            GL.GetApi(getProcAddress);

        _shaderProgram =
            CreateShaderProgram();

        _heightMapLocation =
            _gl.GetUniformLocation(
                _shaderProgram,
                "uHeightMap");

        _materialMapLocation =
            _gl.GetUniformLocation(
                _shaderProgram,
                "uMaterialMap");

        _lineOverlaysLocation = _gl.GetUniformLocation(_shaderProgram, "uLineOverlays");
        _waterLevelLocation = _gl.GetUniformLocation(_shaderProgram, "uWaterLevel");
        _globeLocation = _gl.GetUniformLocation(_shaderProgram, "uGlobe");
        _orbitBasisLocation = _gl.GetUniformLocation(_shaderProgram, "uOrbitBasis");
        _polarFaceLocation = _gl.GetUniformLocation(_shaderProgram, "uPolarFace");
        _editLayerLocation = _gl.GetUniformLocation(_shaderProgram, "uEditLayer");
        _channelsLocation = _gl.GetUniformLocation(_shaderProgram, "uChannels");
        _heightVisibleLocation = _gl.GetUniformLocation(_shaderProgram, "uHeightVisible");
        _grayscaleLocation = _gl.GetUniformLocation(_shaderProgram, "uGrayscale");

        _zoomLocation =
            _gl.GetUniformLocation(
                _shaderProgram,
                "uZoom");

        _panLocation =
            _gl.GetUniformLocation(
                _shaderProgram,
                "uPan");

        _yawLocation =
            _gl.GetUniformLocation(
                _shaderProgram,
                "uYaw");

        _vertexArray =
            _gl.GenVertexArray();

        _vertexBuffer =
            _gl.GenBuffer();

        _gl.BindVertexArray(
            _vertexArray);

        _gl.BindBuffer(
            BufferTargetARB.ArrayBuffer,
            _vertexBuffer);

        fixed (float* vertices = Vertices)
        {
            _gl.BufferData(
                BufferTargetARB.ArrayBuffer,
                (nuint)(
                    Vertices.Length *
                    sizeof(float)),
                vertices,
                BufferUsageARB.StaticDraw);
        }

        _gl.VertexAttribPointer(
            0,
            2,
            VertexAttribPointerType.Float,
            false,
            4 * sizeof(float),
            0);

        _gl.EnableVertexAttribArray(0);

        _gl.VertexAttribPointer(
            1,
            2,
            VertexAttribPointerType.Float,
            false,
            4 * sizeof(float),
            2 * sizeof(float));

        _gl.EnableVertexAttribArray(1);

        _gl.BindVertexArray(0);
        _gl.BindBuffer(
            BufferTargetARB.ArrayBuffer,
            0);
    }

    public void SetHeightMap(
        HeightMap heightMap)
    {
        if (_gl == null)
        {
            Console.WriteLine(
                "OpenGL renderer: SetHeightMap called before initialization.");

            return;
        }

        var gl = _gl;
        if (_heightTexture == 0)
        {
            _heightTexture =
                gl.GenTexture();
        }

        gl.BindTexture(
            TextureTarget.Texture2D,
            _heightTexture);

        _gl.TexParameter(
            TextureTarget.Texture2D,
            TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.Nearest);

        _gl.TexParameter(
            TextureTarget.Texture2D,
            TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Nearest);

        gl.TexParameter(
            TextureTarget.Texture2D,
            TextureParameterName.TextureWrapS,
            (int)GLEnum.ClampToEdge);

        gl.TexParameter(
            TextureTarget.Texture2D,
            TextureParameterName.TextureWrapT,
            (int)GLEnum.ClampToEdge);

        fixed (ushort* samples =
            heightMap.Samples)
        {
            gl.TexImage2D(
                TextureTarget.Texture2D,
                0,
                InternalFormat.R16,
                (uint)heightMap.Width,
                (uint)heightMap.Height,
                0,
                PixelFormat.Red,
                PixelType.UnsignedShort,
                samples);
        }

        gl.BindTexture(
            TextureTarget.Texture2D,
            0);

        _textureWidth =
            heightMap.Width;

        _textureHeight =
            heightMap.Height;
    }

    public void ClearHeightMap()
    {
        if (_gl == null)
            return;

        if (_heightTexture != 0)
        {
            _gl.DeleteTexture(_heightTexture);
            _heightTexture = 0;
        }

        _textureWidth = 0;
        _textureHeight = 0;
    }

    public void ClearMaterialChannelImage()
    {
        if (_gl == null || _materialTexture == 0)
            return;

        _gl.DeleteTexture(_materialTexture);
        _materialTexture = 0;
    }

    public void SetMaterialChannelImage(
        int width,
        int height,
        byte[] rgba)
    {
        if (_gl == null)
        {
            Console.WriteLine(
                "OpenGL renderer: material image upload " +
                "requested before initialization.");

            return;
        }

        if (width <= 0 ||
            height <= 0 ||
            rgba.Length != checked(width * height * 4))
        {
            throw new ArgumentException(
                "Invalid material channel image dimensions or data.");
        }

        var gl = _gl;

        if (_materialTexture == 0)
            _materialTexture = gl.GenTexture();

        gl.BindTexture(
            TextureTarget.Texture2D,
            _materialTexture);

        gl.TexParameter(
            TextureTarget.Texture2D,
            TextureParameterName.TextureMinFilter,
            (int)GLEnum.Nearest);

        gl.TexParameter(
            TextureTarget.Texture2D,
            TextureParameterName.TextureMagFilter,
            (int)GLEnum.Nearest);

        gl.TexParameter(
            TextureTarget.Texture2D,
            TextureParameterName.TextureWrapS,
            (int)GLEnum.ClampToEdge);

        gl.TexParameter(
            TextureTarget.Texture2D,
            TextureParameterName.TextureWrapT,
            (int)GLEnum.ClampToEdge);

        fixed (byte* pixels = rgba)
        {
            gl.TexImage2D(
                TextureTarget.Texture2D,
                0,
                InternalFormat.Rgba8,
                (uint)width,
                (uint)height,
                0,
                PixelFormat.Rgba,
                PixelType.UnsignedByte,
                pixels);
        }

        gl.BindTexture(
            TextureTarget.Texture2D,
            0);
    }

    public void Render(int width, int height, double zoom, double panX,
        double panY, double yaw, bool heightVisible, RawChannels channels, bool grayscale,
        RawChannels editLayer = RawChannels.None, bool contours = false, bool grid = false,
        bool wireframe = false, CubeFace face = CubeFace.Front, bool hasMaterialMap = false,
        double? waterLevel = null, bool globe = false, double longitude = 0, double latitude = 0)
    {
        if (_gl == null)
            return;

        var gl = _gl;

        var viewportSize =
            Math.Min(
                width,
                height);

        var viewportX =
            (width - viewportSize) / 2;

        var viewportY =
            (height - viewportSize) / 2;

        gl.Viewport(
            viewportX,
            viewportY,
            (uint)Math.Max(viewportSize, 1),
            (uint)Math.Max(viewportSize, 1));

        gl.ClearColor(
            0.055f,
            0.065f,
            0.08f,
            1.0f);

        gl.Clear(ClearBufferMask.ColorBufferBit);
        if (globe && _heightTexture == 0)
            return;

        gl.UseProgram(_shaderProgram);

        gl.Uniform1(
            _zoomLocation,
            (float)zoom);

        gl.Uniform2(
            _panLocation,
            (float)panX,
            (float)panY);

        gl.Uniform1(
            _yawLocation,
            (float)yaw);
        
        gl.ActiveTexture(TextureUnit.Texture0);
        gl.BindTexture(
            TextureTarget.Texture2D,
            _heightTexture);

        gl.Uniform1(_heightMapLocation, 0);

        gl.ActiveTexture(TextureUnit.Texture1);
        gl.BindTexture(
            TextureTarget.Texture2D,
            _materialTexture);

        gl.Uniform1(_materialMapLocation, 1);

        gl.Uniform1(_editLayerLocation, (int)editLayer);
        gl.Uniform1(_channelsLocation, (int)channels);
        gl.Uniform1(_heightVisibleLocation, heightVisible && _heightTexture != 0 ? 1 : 0);
        gl.Uniform1(_grayscaleLocation, grayscale ? 1 : 0);

        // Preserve the all-wet case above the maximum sample. Zero disables the mask.
        gl.Uniform1(_waterLevelLocation, _heightTexture != 0 && waterLevel is double level
            ? (float)Math.Clamp(level, 0.0, 2.0) : 0f);
        bool hasFace = _heightTexture != 0 || hasMaterialMap;
        gl.Uniform3(_lineOverlaysLocation, contours && _heightTexture != 0 ? 1 : 0,
            grid && hasFace ? 1 : 0, wireframe && hasFace ? 1 : 0);
        gl.Uniform1(_polarFaceLocation, face is CubeFace.Top or CubeFace.Bottom ? 1 : 0);

        gl.Uniform1(_globeLocation, globe ? 1 : 0);
        if (globe)
        {
            gl.Uniform4(_orbitBasisLocation, (float)Math.Cos(longitude), (float)Math.Sin(longitude),
                (float)Math.Cos(latitude), (float)Math.Sin(latitude));
        }
        // Bind the geometry and draw the two triangles.
        gl.BindVertexArray(_vertexArray);
        gl.DrawArrays(PrimitiveType.Triangles, 0, 6);

        // Unbind textures after drawing.
        gl.BindVertexArray(0);

        gl.ActiveTexture(TextureUnit.Texture1);
        gl.BindTexture(TextureTarget.Texture2D, 0);

        gl.ActiveTexture(TextureUnit.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, 0);

        gl.UseProgram(0);
    }

    private uint CreateShaderProgram()
    {
        var gl = _gl!;

        var vertexShader =
            CompileShader(
                ShaderType.VertexShader,
                VertexShader);

        var fragmentShader =
            CompileShader(
                ShaderType.FragmentShader,
                FragmentShader);

        var program =
            gl.CreateProgram();

        gl.AttachShader(
            program,
            vertexShader);

        gl.AttachShader(
            program,
            fragmentShader);

        gl.LinkProgram(
            program);

        gl.GetProgram(
            program,
            ProgramPropertyARB.LinkStatus,
            out var linked);

        if (linked == 0)
        {
            var log =
                gl.GetProgramInfoLog(
                    program);

            gl.DeleteProgram(
                program);

            gl.DeleteShader(
                vertexShader);

            gl.DeleteShader(
                fragmentShader);

            throw new InvalidOperationException(
                $"OpenGL shader program link failed: {log}");
        }

        gl.DetachShader(
            program,
            vertexShader);

        gl.DetachShader(
            program,
            fragmentShader);

        gl.DeleteShader(
            vertexShader);

        gl.DeleteShader(
            fragmentShader);

        return program;
    }

    private uint CompileShader(
        ShaderType type,
        string source)
    {
        var gl = _gl!;

        var shader =
            gl.CreateShader(type);

        gl.ShaderSource(
            shader,
            source);

        gl.CompileShader(
            shader);

        gl.GetShader(
            shader,
            ShaderParameterName.CompileStatus,
            out var compiled);

        if (compiled == 0)
        {
            var log =
                gl.GetShaderInfoLog(
                    shader);

            gl.DeleteShader(
                shader);

            throw new InvalidOperationException(
                $"OpenGL {type} shader compilation failed: {log}");
        }

        return shader;
    }

    public void Dispose()
    {
        if (_gl == null)
            return;

        var gl = _gl;

        if (_heightTexture != 0)
            gl.DeleteTexture(
                _heightTexture);

        if (_materialTexture != 0)
            gl.DeleteTexture(_materialTexture);

        if (_vertexBuffer != 0)
            gl.DeleteBuffer(
                _vertexBuffer);

        if (_vertexArray != 0)
            gl.DeleteVertexArray(
                _vertexArray);

        if (_shaderProgram != 0)
            gl.DeleteProgram(
                _shaderProgram);

        _heightTexture = 0;
        _materialTexture = 0;
        _vertexBuffer = 0;
        _vertexArray = 0;
        _shaderProgram = 0;

        gl.Dispose();

        _gl = null;
    }
}
