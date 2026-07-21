using System.Text;

namespace PS2DFB.Core.Formats.Ppaa;

/// <summary>
/// Parser for the HDD-OSD flavour of icon.sys, which — unlike the binary
/// memory-card icon.sys — is a plain UTF-8 text file of "key=value" lines,
/// starting with a "PS2X" tag. Fields include title0/title1 (two 16-char
/// lines shown in the Browser), background colours and lighting.
/// </summary>
public static class IconSys
{
    /// <summary>Returns null if the blob is not a text HDD icon.sys.</summary>
    public static IconSysInfo? Parse(byte[] data)
    {
        if (data.Length < 4) return null;

        // Text HDD icon.sys begins with the ASCII tag "PS2X" (or "PS2D").
        string head = Encoding.ASCII.GetString(data, 0, 4);
        if (head != "PS2X" && head != "PS2D") return null;

        string text = Encoding.UTF8.GetString(data);
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim('\r', ' ', '\t', '\0');
            if (line.Length == 0) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line[..eq].Trim();
            string val = line[(eq + 1)..].Trim();
            fields[key] = val;
        }

        return new IconSysInfo(head, fields);
    }
}

public class IconSysInfo
{
    public string Tag { get; }
    public IReadOnlyDictionary<string, string> Fields { get; }

    public IconSysInfo(string tag, IReadOnlyDictionary<string, string> fields)
    {
        Tag = tag;
        Fields = fields;
    }

    public string Title0 => Fields.TryGetValue("title0", out var v) ? v : string.Empty;
    public string Title1 => Fields.TryGetValue("title1", out var v) ? v : string.Empty;

    /// <summary>Both title lines joined for display.</summary>
    public string Title => string.Join(" ", new[] { Title0, Title1 }.Where(s => s.Length > 0));

    // ── Lighting & background (used by the 3D preview) ─────────────────────────
    // Values are WPF-free tuples so the Core layer stays UI-agnostic.

    public (byte R, byte G, byte B) Ambient => Color3("lightcolamb", (48, 48, 48));

    /// <summary>The three directional-light directions (x,y,z).</summary>
    public (double X, double Y, double Z)[] LightDirs => new[]
    {
        Dir3("lightdir0", (1, -1, 1)),
        Dir3("lightdir1", (-1, 1, -1)),
        Dir3("lightdir2", (0, 0, 0)),
    };

    /// <summary>The three directional-light colours.</summary>
    public (byte R, byte G, byte B)[] LightColors => new[]
    {
        Color3("lightcol0", (64, 64, 64)),
        Color3("lightcol1", (16, 16, 16)),
        Color3("lightcol2", (0, 0, 0)),
    };

    /// <summary>Background gradient corners (top-left, top-right, bottom-left, bottom-right).</summary>
    public (byte R, byte G, byte B)[] BackgroundColors => new[]
    {
        Color3("bgcol0", (0, 0, 0)),
        Color3("bgcol1", (0, 0, 0)),
        Color3("bgcol2", (0, 0, 0)),
        Color3("bgcol3", (0, 0, 0)),
    };

    private (byte, byte, byte) Color3(string key, (byte, byte, byte) fallback)
    {
        var p = Parts(key);
        return p.Length >= 3 && byte.TryParse(p[0], out var r) && byte.TryParse(p[1], out var g) && byte.TryParse(p[2], out var b)
            ? (r, g, b) : fallback;
    }

    private (double, double, double) Dir3(string key, (double, double, double) fallback)
    {
        var p = Parts(key);
        return p.Length >= 3
               && double.TryParse(p[0], System.Globalization.CultureInfo.InvariantCulture, out var x)
               && double.TryParse(p[1], System.Globalization.CultureInfo.InvariantCulture, out var y)
               && double.TryParse(p[2], System.Globalization.CultureInfo.InvariantCulture, out var z)
            ? (x, y, z) : fallback;
    }

    private string[] Parts(string key) =>
        Fields.TryGetValue(key, out var v) ? v.Split(',', StringSplitOptions.TrimEntries) : Array.Empty<string>();

    public string ToDisplayText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"icon.sys (HDD format, tag {Tag})");
        if (Title.Length > 0)
            sb.AppendLine($"Title: {Title}");
        sb.AppendLine();
        foreach (var (k, v) in Fields)
            sb.AppendLine($"{k} = {v}");
        return sb.ToString();
    }
}
