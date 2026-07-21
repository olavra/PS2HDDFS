using System.IO;
using System.Text.Json;

namespace PS2DFB.UI;

/// <summary>
/// Persisted window layout, stored as JSON under %AppData%\PS2HDDFS so the app
/// reopens at the size, position and column widths the user left it at.
/// </summary>
public class AppSettings
{
    public double Width  { get; set; }
    public double Height { get; set; }
    public double Left   { get; set; } = double.NaN;
    public double Top    { get; set; } = double.NaN;
    public bool   Maximized { get; set; }
    public double TreeColumnWidth   { get; set; }
    public double DetailColumnWidth { get; set; }
    public string? LastDrivePath { get; set; }

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "PS2HDDFS", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new();
        }
        catch { /* ignore corrupt/unreadable settings */ }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath,
                JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* non-fatal */ }
    }
}
