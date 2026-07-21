namespace PS2DFB.Core.Formats.Ppaa;

/// <summary>Decoded icon texture as a 128×128 BGRA32 pixel buffer (WPF-friendly).</summary>
public class IconImage
{
    public int    Width  { get; init; }
    public int    Height { get; init; }
    public byte[] Bgra   { get; init; } = Array.Empty<byte>();  // Width*Height*4, order B,G,R,A
    public int    Stride => Width * 4;
}

/// <summary>
/// Icon geometry for shape 0 as plain float arrays (WPF-free — the UI builds the
/// Media3D mesh). Triangle list: every 3 vertices form one triangle.
/// </summary>
public class IconMeshData
{
    public int     VertexCount { get; init; }
    public float[] Positions   { get; init; } = Array.Empty<float>();  // x,y,z per vertex
    public float[] Normals     { get; init; } = Array.Empty<float>();  // x,y,z per vertex
    public float[] TexCoords   { get; init; } = Array.Empty<float>();  // u,v per vertex
}

/// <summary>
/// Minimal decoder for the PS2 3D-icon (.icn / .ico) format. We only decode the
/// 128×128 texture — the recognisable "face" of the icon — not the 3D mesh.
///
/// File layout (little-endian), per Martin Akesson's "PS2 Icon Format v0.5" and
/// the ps2mc-browser reference parser:
///   0x00 u32 magic            (0x00010000)
///   0x04 u32 animation_shapes
///   0x08 u32 tex_type         (bit 0x08 = texture is RLE-compressed)
///   0x0C u32 (fixed 0x3F800000)
///   0x10 u32 vertex_count
///   0x14 vertex segment: vertex_count × (8×animation_shapes + 16) bytes
///   …    animation segment (variable)
///   …    texture: 128×128×16bpp — uncompressed = last 32768 bytes, or RLE-compressed tail.
/// </summary>
public static class Ps2Icon
{
    private const int TexW = 128, TexH = 128;
    private const int TexPixels = TexW * TexH;        // 0x4000
    private const int TexBytes  = TexPixels * 2;      // 0x8000

    private const float FixedScale = 4096f;   // vertex coords / normals / UVs are /4096 fixed-point

    /// <summary>
    /// Decodes the shape-0 geometry (positions, normals, UVs). Y is flipped so the
    /// icon is upright in WPF's Y-up space. Returns null if not a usable .icn.
    /// </summary>
    public static IconMeshData? DecodeMesh(byte[] d)
    {
        if (d.Length < 20) return null;
        if (ReadU32(d, 0x00) != 0x00010000u) return null;

        uint animShapes = ReadU32(d, 0x04);
        uint n          = ReadU32(d, 0x10);
        if (animShapes is 0 or > 4096) return null;
        if (n is 0 or > 2_000_000) return null;

        int  perVtx = (int)(8 * animShapes + 16);
        long need   = 20L + (long)n * perVtx;
        if (need > d.Length) return null;

        var pos = new float[n * 3];
        var nrm = new float[n * 3];
        var uv  = new float[n * 2];

        int o = 20;
        int coordSetsBytes = (int)(8 * animShapes);
        for (int i = 0; i < n; i++)
        {
            // shape-0 vertex coordinates (first of the animation-shape sets)
            short x = (short)ReadU16(d, o);
            short y = (short)ReadU16(d, o + 2);
            short z = (short)ReadU16(d, o + 4);
            o += coordSetsBytes;              // skip all shape coord sets

            short nx = (short)ReadU16(d, o);
            short ny = (short)ReadU16(d, o + 2);
            short nz = (short)ReadU16(d, o + 4);
            o += 8;                           // normal

            short u = (short)ReadU16(d, o);
            short v = (short)ReadU16(d, o + 2);
            o += 4;                           // uv
            o += 4;                           // colour (unused here)

            // Negate X and Y together (a proper 180° rotation about Z, NOT a mirror):
            // orients the icon upright and front-facing without reflecting the texture.
            pos[i * 3]     = -x / FixedScale;
            pos[i * 3 + 1] = -y / FixedScale;
            pos[i * 3 + 2] =  z / FixedScale;
            nrm[i * 3]     = -nx;
            nrm[i * 3 + 1] = -ny;
            nrm[i * 3 + 2] =  nz;
            uv[i * 2]      =  u / FixedScale;
            uv[i * 2 + 1]  =  v / FixedScale;
        }

        return new IconMeshData { VertexCount = (int)n, Positions = pos, Normals = nrm, TexCoords = uv };
    }

    /// <summary>Decodes the texture, or returns null if the blob isn't a usable .icn.</summary>
    public static IconImage? Decode(byte[] d)
    {
        if (d.Length < 20) return null;

        uint magic      = ReadU32(d, 0x00);
        uint animShapes = ReadU32(d, 0x04);
        uint texType    = ReadU32(d, 0x08);
        uint nbVtx      = ReadU32(d, 0x10);

        if (magic != 0x00010000u) return null;
        if (animShapes == 0 || animShapes > 4096) return null;
        if (nbVtx == 0 || nbVtx > 2_000_000) return null;

        long vertexEnd = 20L + (long)nbVtx * (8L * animShapes + 16L);
        if (vertexEnd < 20 || vertexEnd > d.Length) return null;

        bool compressedFirst = (texType & 0x08) != 0;

        ushort[]? px = compressedFirst
            ? (TryCompressed(d, (int)vertexEnd) ?? TryUncompressed(d, (int)vertexEnd))
            : (TryUncompressed(d, (int)vertexEnd) ?? TryCompressed(d, (int)vertexEnd));

        return px is null ? null : ToImage(px);
    }

    // Uncompressed texture is exactly the final 32768 bytes of the file.
    private static ushort[]? TryUncompressed(byte[] d, int vertexEnd)
    {
        int texOff = d.Length - TexBytes;
        if (texOff < vertexEnd || texOff < 20) return null;

        var px = new ushort[TexPixels];
        for (int i = 0; i < TexPixels; i++)
            px[i] = ReadU16(d, texOff + i * 2);
        return px;
    }

    // Compressed texture: a u32 size prefix followed by an RLE u16 stream, at the tail.
    // We locate the start by scanning for a self-consistent size prefix and validating
    // that a full 0x4000-pixel decode consumes the stream cleanly.
    private static ushort[]? TryCompressed(byte[] d, int vertexEnd)
    {
        int scanEnd = Math.Min(d.Length - 4, vertexEnd + 0x4000);
        for (int start = AlignUp(vertexEnd, 4); start <= scanEnd; start += 4)
        {
            uint sz = ReadU32(d, start);
            // size may be expressed in bytes or in u16 words — accept either if the
            // compressed block runs exactly to end-of-file.
            bool asBytes = sz > 0 && start + 4 + sz == d.Length;
            bool asWords = sz > 0 && start + 4 + sz * 2 == d.Length;
            if (!asBytes && !asWords) continue;

            var px = TryRleDecode(d, start + 4, d.Length);
            if (px is not null) return px;
        }
        return null;
    }

    // PS2 icon RLE (Akesson spec): read u16 code.
    //   code <  0xFF00 → next u16 value repeated 'code' times.
    //   code >= 0xFF00 → next (0x10000 - code) u16 values, each once.
    private static ushort[]? TryRleDecode(byte[] d, int pos, int end)
    {
        var px = new ushort[TexPixels];
        int outIdx = 0;

        while (outIdx < TexPixels && pos + 1 < end)
        {
            ushort code = ReadU16(d, pos); pos += 2;
            if (code < 0xFF00)
            {
                if (pos + 1 >= end) return null;
                ushort val = ReadU16(d, pos); pos += 2;
                for (int i = 0; i < code && outIdx < TexPixels; i++)
                    px[outIdx++] = val;
            }
            else
            {
                int count = 0x10000 - code;
                for (int i = 0; i < count && outIdx < TexPixels; i++)
                {
                    if (pos + 1 >= end) return null;
                    px[outIdx++] = ReadU16(d, pos); pos += 2;
                }
            }
        }

        return outIdx == TexPixels ? px : null;
    }

    // 16-bit texel is 5-5-5 with Red in the low bits: XBBBBBGGGGGRRRRR
    //   bits 0-4 = Red, 5-9 = Green, 10-14 = Blue (5 bits each, ×8 to 8-bit).
    private static IconImage ToImage(ushort[] px)
    {
        var bgra = new byte[TexPixels * 4];
        for (int i = 0; i < TexPixels; i++)
        {
            ushort p = px[i];
            int o = i * 4;
            bgra[o + 0] = (byte)(((p >> 10) & 0x1F) << 3); // B (high 5 bits)
            bgra[o + 1] = (byte)(((p >> 5) & 0x1F) << 3);  // G
            bgra[o + 2] = (byte)((p & 0x1F) << 3);         // R (low 5 bits)
            bgra[o + 3] = 255;                             // A (force opaque for preview)
        }
        return new IconImage { Width = TexW, Height = TexH, Bgra = bgra };
    }

    private static int AlignUp(int v, int a) => (v + a - 1) / a * a;

    private static uint ReadU32(byte[] d, int o) =>
        (uint)(d[o] | d[o + 1] << 8 | d[o + 2] << 16 | d[o + 3] << 24);
    private static ushort ReadU16(byte[] d, int o) =>
        (ushort)(d[o] | d[o + 1] << 8);
}
