namespace DeskBox.Tests;

public sealed class WeatherViewModeInitializationContractTests
{
    [Fact]
    public void WeatherPicker_DoesNotPersistItsTemplateDefaultAsUserIntent()
    {
        string root = FindRepositoryRoot();
        string xaml = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/Controls/WidgetContents/WeatherWidgetContent.xaml"));
        string code = File.ReadAllText(Path.Combine(
            root,
            "src/DeskBox/Controls/WidgetContents/WeatherWidgetContent.xaml.cs"));

        Assert.DoesNotContain("toolkit:Segmented", xaml, StringComparison.Ordinal);
        Assert.Contains("WeatherViewButton_Click", xaml, StringComparison.Ordinal);
        Assert.Contains("item.Click += (_, _) => SelectWeatherPage(index);", code, StringComparison.Ordinal);
        Assert.Contains("IsChecked = index == SelectedWeatherPage", code, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"OverviewScroll\"", xaml, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "src", "DeskBox")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate repository root.");
    }
}
