using System.Globalization;
using DeskBox.Controls.Studio;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Views.SettingsSections;

internal enum GalleryFilter { All, Visible, Hidden }
internal enum GalleryOrder { Created, Modified, Name }

// Store small searchable metadata, never keep a script, live view model or parsed manifest per card.
internal sealed record WidgetGalleryEntry(
    string Id, string Name, bool IsEnabled, string ManifestName, string TemplateName, string Description,
    string? Hash, long Created, long Modified, string Stamp, string Culture)
{
    internal bool Matches(string query, GalleryFilter filter, CompareInfo compare)
    {
        if (filter == GalleryFilter.Visible && !IsEnabled || filter == GalleryFilter.Hidden && IsEnabled)
            return false;
        if (query.Length == 0) return true;
        bool Contains(string value) => compare.IndexOf(value, query,
            CompareOptions.IgnoreCase | CompareOptions.IgnoreWidth | CompareOptions.IgnoreNonSpace) >= 0;
        return Contains(Name) || Contains(ManifestName) || Contains(TemplateName) || Contains(Description);
    }

    internal static WidgetGalleryEntry[] Select(IEnumerable<WidgetGalleryEntry> entries, string query,
        GalleryFilter filter, GalleryOrder order, CultureInfo culture)
    {
        string term = query.Trim();
        var matches = entries.Where(item => item.Matches(term, filter, culture.CompareInfo));
        var sorted = order switch
        {
            GalleryOrder.Name => matches.OrderBy(item => item.Name, StringComparer.Create(culture, true)),
            GalleryOrder.Modified => matches.OrderByDescending(item => item.Modified),
            _ => matches.OrderByDescending(item => item.Created)
        };
        return sorted.ThenBy(item => item.Id, StringComparer.Ordinal).ToArray();
    }

    internal static int Columns(double width) =>
        !double.IsFinite(width) || width < 1 ? 1 : Math.Clamp((int)((width + 12) / (212 + 12)), 1, 5);

    internal static CustomWidgetLocaleCatalog ResolveLocales(CustomWidgetDataStore store, CustomWidgetManifest manifest)
    {
        var locales = store.ReadLocaleCatalog();
        if (!locales.HasAnyLocale &&
            CustomWidgetTemplates.TryNormalizeKnownTemplateId(manifest.Id) is { } template &&
            CustomWidgetTemplates.GetTemplateBundle(template).Locales is { HasAnyLocale: true } builtIn)
            return builtIn;
        return locales;
    }

    internal static (string Manifest, CustomWidgetLocaleCatalog Locales)? ReadPreview(string id)
    {
        if (!CustomWidgetDataStore.HasExistingWidgetDirectory(id)) return null;
        var store = CustomWidgetDataStore.ForWidget(id);
        string json = File.ReadAllText(store.ManifestPath);
        var manifest = CustomWidgetManifestParser.Parse(json).Manifest;
        return manifest is null ? null : (json, ResolveLocales(store, manifest));
    }

    internal static WidgetGalleryEntry Read(GlanceWidgetInstanceInfo info, string culture, WidgetGalleryEntry? previous)
    {
        string Name(string manifestName) =>
            !string.IsNullOrWhiteSpace(info.Name) && !info.Name.Contains("$i18n", StringComparison.Ordinal)
                ? info.Name : !string.IsNullOrWhiteSpace(manifestName) ? manifestName
                : LocalizationService.TranslateForCulture(culture, "CustomWidget.Title");

        WidgetGalleryEntry Empty() => new(info.Id, Name(""), info.IsEnabled, "", "", "", null, 0, 0, "", culture);
        try
        {
            if (!CustomWidgetDataStore.HasExistingWidgetDirectory(info.Id)) return Empty();
            var store = CustomWidgetDataStore.ForWidget(info.Id);
            var manifestFile = new FileInfo(store.ManifestPath);
            if (!manifestFile.Exists) return Empty();
            long created = Directory.GetCreationTimeUtc(store.WidgetDirectory).Ticks;
            long modified = manifestFile.LastWriteTimeUtc.Ticks;
            var stamp = new System.Text.StringBuilder();
            void Track(FileInfo file)
            {
                if (!file.Exists) return;
                modified = Math.Max(modified, file.LastWriteTimeUtc.Ticks);
                stamp.Append(file.Name).Append(':').Append(file.Length).Append(':').Append(file.LastWriteTimeUtc.Ticks).Append('|');
            }
            Track(manifestFile);
            Track(new FileInfo(store.LogicJsPath));
            var localesDir = new DirectoryInfo(store.LocalesDirectoryPath);
            if (localesDir.Exists)
                foreach (var file in localesDir.EnumerateFiles("*.json").OrderBy(f => f.Name, StringComparer.Ordinal))
                    Track(file);
            string version = stamp.ToString();
            if (previous is not null && previous.Stamp == version && previous.Culture == culture)
            {
                string name = Name(previous.ManifestName);
                return name == previous.Name && previous.IsEnabled == info.IsEnabled
                    ? previous : previous with { Name = name, IsEnabled = info.IsEnabled };
            }

            string raw = File.ReadAllText(store.ManifestPath);
            var manifest = CustomWidgetManifestParser.Parse(raw).Manifest;
            if (manifest is null) return previous ?? Empty();
            var locales = ResolveLocales(store, manifest);
            if (locales.HasAnyLocale) manifest = manifest.WithLocales(locales);
            string manifestName = manifest.ResolveLocalizedName(culture);
            string description = manifest.ResolveLocalizedDescription(culture);
            string? logic = File.Exists(store.LogicJsPath) ? File.ReadAllText(store.LogicJsPath) : null;
            var preset = CustomWidgetTemplates.MatchPresetOrNull(manifest.Id);
            string templateName = preset is not null ? LocalizationService.TranslateForCulture(culture, preset.NameKey) : "";
            return new(info.Id, Name(manifestName), info.IsEnabled, manifestName, templateName, description,
                StudioGalleryThumbnailCache.ComputeUserWidgetContentHash(raw, logic, locales, culture),
                created, modified, version, culture);
        }
        catch (Exception ex)
        {
            App.Log($"[SettingsGallery] Cannot read metadata ({ex.GetType().Name}).");
            return previous ?? Empty();
        }
    }
}
