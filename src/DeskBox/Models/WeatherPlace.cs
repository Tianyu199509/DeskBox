namespace DeskBox.Models;

/// <summary>Fixed place. Automatic location has its own reserved token, never coordinates here.</summary>
public sealed class WeatherPlace
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Alias { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Region { get; set; } = string.Empty;
    public string Country { get; set; } = string.Empty;
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public int GeoId { get; set; }
    public string CountryCode { get; set; } = string.Empty;
    public string Timezone { get; set; } = string.Empty;
    public string Level { get; set; } = string.Empty;
    public string NameZh { get; set; } = string.Empty;
    public string NameEn { get; set; } = string.Empty;
    public Dictionary<string, string> Translations { get; set; } = [];
}
