using DeskBox.Models;
using Xunit;

namespace DeskBox.Tests;

/// <summary>
/// Regression coverage for grid track parsing on the runtime path: <c>double.TryParse</c> accepts
/// "NaN" / "Infinity" / "1e400", and an interpolated <c>rows</c>/<c>columns</c> string bypasses the static
/// IsFinite validation, so a non-finite value could reach <c>GridLength</c> through the shared planner.
/// </summary>
public sealed class CustomWidgetGridTrackFiniteRegressionTests
{
    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("1e400")]
    [InlineData("NaN*")]
    [InlineData("Infinity*")]
    [InlineData("1e400*")]
    [InlineData("NaNpx")]
    public void Parse_NonFiniteNumericToken_FallsBackToFiniteStarTrack(string token)
    {
        CustomWidgetGridTrack track = CustomWidgetGridTrack.Parse(token);

        Assert.True(double.IsFinite(track.Value), $"track for '{token}' must be finite, got {track.Value}.");
        Assert.Equal(CustomWidgetGridTrackUnit.Star, track.Unit);
        Assert.Equal(1, track.Value);
    }

    [Theory]
    [InlineData("Auto", CustomWidgetGridTrackUnit.Auto, 1)]
    [InlineData("*", CustomWidgetGridTrackUnit.Star, 1)]
    [InlineData("2.5*", CustomWidgetGridTrackUnit.Star, 2.5)]
    [InlineData("120", CustomWidgetGridTrackUnit.Pixel, 120)]
    [InlineData("-40", CustomWidgetGridTrackUnit.Pixel, 0)]
    [InlineData("abc", CustomWidgetGridTrackUnit.Star, 1)]
    public void Parse_FiniteTokens_KeepsExistingBehaviour(string token, CustomWidgetGridTrackUnit unit, double value)
    {
        CustomWidgetGridTrack track = CustomWidgetGridTrack.Parse(token);

        Assert.Equal(unit, track.Unit);
        Assert.Equal(value, track.Value);
    }

    [Fact]
    public void Plan_RuntimeInterpolatedNonFiniteTracks_NeverYieldsNonFiniteTrackValues()
    {
        var grid = new CustomWidgetNodeSpec { Type = "Grid" };

        CustomWidgetGridPlacementPlan plan = CustomWidgetGridPlacementPlanner.Plan(grid, "NaN,Infinity", "1e400*");

        Assert.NotEmpty(plan.Columns);
        Assert.NotEmpty(plan.Rows);
        Assert.All(plan.Columns.Concat(plan.Rows), static track => Assert.True(double.IsFinite(track.Value)));
    }
}
