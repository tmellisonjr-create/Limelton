using System.Text.Json;

namespace Limelton.Core;

/// <summary>Settings saved in %APPDATA%\Limelton\settings.json. The LimeDJ API key is not stored here.</summary>
public sealed class LimeltonSettings
{
    /// <summary>AbleSet's web address. Use the IP address when AbleSet runs on another PC.</summary>
    public string AbleSetUrl { get; set; } = "http://127.0.0.1";

    /// <summary>Only needed if a password is set in AbleSet.</summary>
    public string? AbleSetPassword { get; set; }

    /// <summary>The LimeDJ show to watch. Empty: today's active show, if there is exactly one.</summary>
    public string? ShowToken { get; set; }

    /// <summary>The show day (6 AM to 6 AM) the show was last chosen, by hand or automatically. Today's show
    /// is picked automatically only once per show day, so a show picked by hand sticks across restarts.</summary>
    public DateOnly? ShowPickedOn { get; set; }

    public int GraceSeconds { get; set; } = 30;
    public int LimeDjPollSeconds { get; set; } = 5;
    public int MaxRequestAgeHours { get; set; } = 12;

    /// <summary>Extra request titles mapped to AbleSet song names, e.g. "Stacy's Mom" → "Stacys Mom".</summary>
    public Dictionary<string, string> Aliases { get; set; } = new();

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static LimeltonSettings Load(string path)
    {
        if (!File.Exists(path)) return new LimeltonSettings();
        try { return JsonSerializer.Deserialize<LimeltonSettings>(File.ReadAllText(path)) ?? new LimeltonSettings(); }
        catch (JsonException) { return new LimeltonSettings(); }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }

    public EngineOptions ToEngineOptions() => new()
    {
        Grace = TimeSpan.FromSeconds(Math.Max(0, GraceSeconds)),
        MaxRequestAge = TimeSpan.FromHours(Math.Max(1, MaxRequestAgeHours)),
        Aliases = Aliases,
    };
}
