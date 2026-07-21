using PS2DFB.Core.Formats.Ppaa;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace PS2DFB.UI;

/// <summary>
/// Renders a PS2 3D icon (mesh + texture + icon.sys lighting) in a WPF Viewport3D.
/// The model is fixed; the camera orbits around it — drag to rotate, wheel to zoom.
/// </summary>
public sealed class Icon3DView : Border
{
    private readonly PerspectiveCamera _camera = new() { FieldOfView = 45 };

    private double _azimuth = 20;   // degrees, around Y
    private double _elevation = 12; // degrees, clamped away from the poles
    private double _distance = 3.2; // camera distance from the target
    private const double MinElev = -85, MaxElev = 85;
    private const double MinDist = 1.6, MaxDist = 9.0;

    private Point _last;
    private bool  _dragging;

    public Icon3DView(IconMeshData mesh, IconImage? texture, IconSysInfo? sys)
    {
        ClipToBounds = true;
        Focusable = true;
        Cursor = Cursors.SizeAll;
        Background = Brushes.Transparent;   // render just the lit icon; let the panel show through

        var viewport = new Viewport3D { Camera = _camera };
        viewport.Children.Add(new ModelVisual3D { Content = BuildScene(mesh, texture, sys) });

        var hint = new TextBlock
        {
            Text = "Drag to rotate · wheel to zoom",
            Opacity = 0.55,
            Margin = new Thickness(0, 0, 0, 6),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Foreground = Brushes.White,
            FontSize = 11,
            IsHitTestVisible = false,
        };

        var grid = new Grid();
        grid.Children.Add(viewport);
        grid.Children.Add(hint);
        Child = grid;

        UpdateCamera();

        MouseLeftButtonDown += OnDown;
        MouseMove           += OnMove;
        MouseLeftButtonUp   += OnUp;
        MouseWheel          += OnWheel;
    }

    // ── camera orbit ───────────────────────────────────────────────────────────

    private void UpdateCamera()
    {
        double a = _azimuth   * Math.PI / 180.0;
        double e = _elevation * Math.PI / 180.0;

        // azimuth/elevation 0 places the camera on the -Z side, facing the icon's front.
        double x =  _distance * Math.Cos(e) * Math.Sin(a);
        double y =  _distance * Math.Sin(e);
        double z = -_distance * Math.Cos(e) * Math.Cos(a);

        _camera.Position      = new Point3D(x, y, z);
        _camera.LookDirection = new Vector3D(-x, -y, -z);
        _camera.UpDirection   = new Vector3D(0, 1, 0);
    }

    private void OnDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        _last = e.GetPosition(this);
        Focus();
        CaptureMouse();
    }

    private void OnMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var p = e.GetPosition(this);
        _azimuth   += (p.X - _last.X) * 0.4;
        _elevation += (p.Y - _last.Y) * 0.4;                 // drag down → orbit up, look down at top
        _elevation  = Math.Clamp(_elevation, MinElev, MaxElev);
        _last = p;
        UpdateCamera();
    }

    private void OnUp(object sender, MouseButtonEventArgs e)
    {
        _dragging = false;
        ReleaseMouseCapture();
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        _distance = Math.Clamp(_distance - e.Delta * 0.0016, MinDist, MaxDist);
        UpdateCamera();
        e.Handled = true;
    }

    // ── scene ──────────────────────────────────────────────────────────────────

    private Model3DGroup BuildScene(IconMeshData m, IconImage? tex, IconSysInfo? sys)
    {
        var scene = new Model3DGroup();
        scene.Children.Add(BuildModel(m, tex));

        // Ambient with a floor so the icon is never pitch-black.
        var amb = sys?.Ambient ?? (60, 60, 60);
        scene.Children.Add(new AmbientLight(Rgb(Math.Max(amb.R, (byte)48),
                                               Math.Max(amb.G, (byte)48),
                                               Math.Max(amb.B, (byte)48))));

        if (sys is not null)
        {
            var dirs = sys.LightDirs;
            var cols = sys.LightColors;
            for (int i = 0; i < 3; i++)
            {
                var (r, g, b) = cols[i];
                var (dx, dy, dz) = dirs[i];
                if ((r | g | b) == 0 || (dx == 0 && dy == 0 && dz == 0)) continue;
                var dir = new Vector3D(dx, -dy, dz);        // match the mesh's X/Y negation
                if (dir.Length < 1e-6) continue;
                dir.Normalize();
                scene.Children.Add(new DirectionalLight(Rgb(r, g, b), dir));
            }
        }
        else
        {
            scene.Children.Add(new DirectionalLight(Rgb(200, 200, 200), new Vector3D(0.4, -0.5, 1.0)));
        }

        return scene;
    }

    private GeometryModel3D BuildModel(IconMeshData m, IconImage? tex)
    {
        var positions = new Point3DCollection(m.VertexCount);
        var normals   = new Vector3DCollection(m.VertexCount);
        var texcoords = new PointCollection(m.VertexCount);
        var indices   = new Int32Collection(m.VertexCount);

        float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;

        for (int i = 0; i < m.VertexCount; i++)
        {
            float px = m.Positions[i * 3], py = m.Positions[i * 3 + 1], pz = m.Positions[i * 3 + 2];
            positions.Add(new Point3D(px, py, pz));

            var nrm = new Vector3D(m.Normals[i * 3], m.Normals[i * 3 + 1], m.Normals[i * 3 + 2]);
            if (nrm.Length < 1e-6) nrm = new Vector3D(0, 0, 1); else nrm.Normalize();
            normals.Add(nrm);

            texcoords.Add(new Point(m.TexCoords[i * 2], m.TexCoords[i * 2 + 1]));
            indices.Add(i);

            minX = Math.Min(minX, px); maxX = Math.Max(maxX, px);
            minY = Math.Min(minY, py); maxY = Math.Max(maxY, py);
            minZ = Math.Min(minZ, pz); maxZ = Math.Max(maxZ, pz);
        }

        var geometry = new MeshGeometry3D
        {
            Positions = positions,
            Normals = normals,
            TextureCoordinates = texcoords,
            TriangleIndices = indices,
        };

        Material material = BuildMaterial(tex);
        var model = new GeometryModel3D(geometry, material) { BackMaterial = material };

        // Centre at the origin and scale to a ~1.8-unit box. No rotation — the camera orbits.
        double cx = (minX + maxX) / 2, cy = (minY + maxY) / 2, cz = (minZ + maxZ) / 2;
        double extent = Math.Max(maxX - minX, Math.Max(maxY - minY, maxZ - minZ));
        double scale = extent > 1e-6 ? 1.8 / extent : 1.0;

        var t = new Transform3DGroup();
        t.Children.Add(new TranslateTransform3D(-cx, -cy, -cz));
        t.Children.Add(new ScaleTransform3D(scale, scale, scale));
        model.Transform = t;

        return model;
    }

    private static Material BuildMaterial(IconImage? tex)
    {
        if (tex is null)
            return new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(0xA0, 0xA0, 0xA0)));

        var bmp = BitmapSource.Create(tex.Width, tex.Height, 96, 96,
            PixelFormats.Bgra32, null, tex.Bgra, tex.Stride);

        var group = new MaterialGroup();
        group.Children.Add(new DiffuseMaterial(new ImageBrush(bmp) { Stretch = Stretch.Fill }));
        // Faint self-illumination so texture detail is visible even in dim lighting.
        group.Children.Add(new EmissiveMaterial(new ImageBrush(bmp) { Stretch = Stretch.Fill, Opacity = 0.15 }));
        return group;
    }

    private static Color Rgb(byte r, byte g, byte b) => Color.FromRgb(r, g, b);
}
