using System.IO;

namespace WindowDock;

public class ConfigManager
{
    public string DockPosition { get; set; } = "Bottom";
    public int HoverDelayMs { get; set; } = 300;
    public int MaxDropFiles { get; set; } = 30;
    public HashSet<string> ExcludeList { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> FileAssociations { get; } = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _filePath;

    public ConfigManager(string filePath)
    {
        _filePath = filePath;
    }

    public void Load()
    {
        if (!File.Exists(_filePath))
        {
            Save();
            return;
        }

        string? currentSection = null;
        foreach (var line in File.ReadAllLines(_filePath))
        {
            var trimmed = line.Trim();

            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(";") || trimmed.StartsWith("#"))
                continue;

            if (trimmed.StartsWith("[") && trimmed.EndsWith("]"))
            {
                currentSection = trimmed[1..^1].Trim();
                continue;
            }

            var eqPos = trimmed.IndexOf('=');
            if (eqPos < 0) continue;

            var key = trimmed[..eqPos].Trim();
            var value = eqPos < trimmed.Length - 1 ? trimmed[(eqPos + 1)..].Trim() : "";

            switch (currentSection)
            {
                case "General":
                    if (key.Equals("DockPosition", StringComparison.OrdinalIgnoreCase))
                        DockPosition = value.Equals("Bottom", StringComparison.OrdinalIgnoreCase) ? "Bottom" : "Top";
                    else if (key.Equals("HoverDelayMs", StringComparison.OrdinalIgnoreCase))
                        if (int.TryParse(value, out int delay) && delay >= 200 && delay <= 10000)
                            HoverDelayMs = delay;
                    else if (key.Equals("MaxDropFiles", StringComparison.OrdinalIgnoreCase))
                        if (int.TryParse(value, out int mdf) && mdf >= 1 && mdf <= 10000)
                            MaxDropFiles = mdf;
                    break;

                case "Exclude":
                    if (!string.IsNullOrEmpty(key))
                        ExcludeList.Add(key);
                    break;

                case "FileAssociations":
                    if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(value))
                        FileAssociations[key] = value;
                    break;
            }
        }
    }

    public void Save()
    {
        using var sw = new StreamWriter(_filePath);
        sw.WriteLine("[General]");
        sw.WriteLine($"DockPosition={DockPosition}");
        sw.WriteLine($"HoverDelayMs={HoverDelayMs}");
        sw.WriteLine($"MaxDropFiles={MaxDropFiles}");
        sw.WriteLine();
        sw.WriteLine("[Exclude]");
        sw.WriteLine("; Add executable filenames below to exclude them from the dock");
        sw.WriteLine("TextInputHost.exe=");
        foreach (var exe in ExcludeList)
        {
            if (!exe.Equals("TextInputHost.exe", StringComparison.OrdinalIgnoreCase))
                sw.WriteLine($"{exe}=");
        }
        sw.WriteLine();
        sw.WriteLine("[FileAssociations]");
        sw.WriteLine("; Map file extensions to programs for drop-to-open (without matching dock icon)");
        sw.WriteLine("; Format: .ext=full_or_relative_program_path");
        foreach (var kv in FileAssociations)
            sw.WriteLine($"{kv.Key}={kv.Value}");
    }
}
