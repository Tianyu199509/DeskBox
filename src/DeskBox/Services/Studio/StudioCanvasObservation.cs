using DeskBox.Models;

namespace DeskBox.Services;

// Compare the paint instructions bound to the native preview. Do not export drawing content or
// treat changed record IDs, timing or selection labels as proof that the drawing changed.
internal static class StudioCanvasObservation
{
    internal static int Fingerprint(IReadOnlyList<CustomWidgetCanvasElementSpec> parts,
        Func<string,string> resolve)
    {
        var hash = new HashCode();
        string? Value(string? value) => value is null || !value.Contains('$') ? value : resolve(value);
        foreach (var shape in parts)
        {
            if (shape.Opacity <= 0) continue;
            hash.Add(shape with
            {
                Id = null, X=Value(shape.X), Y=Value(shape.Y), X2=Value(shape.X2), Y2=Value(shape.Y2),
                Width=Value(shape.Width), Height=Value(shape.Height), Radius=Value(shape.Radius),
                Rx=Value(shape.Rx), Ry=Value(shape.Ry), Cx=Value(shape.Cx), Cy=Value(shape.Cy),
                Text=Value(shape.Text), Points=Value(shape.Points), Data=Value(shape.Data),
                Fill=Value(shape.Fill), Stroke=Value(shape.Stroke), RotationExpression=Value(shape.RotationExpression),
                StartAngle=Value(shape.StartAngle), EndAngle=Value(shape.EndAngle), SweepAngle=Value(shape.SweepAngle),
                LinearGradient=null, RadialGradient=null
            });
            if (shape.LinearGradient is {} linear)
            {
                hash.Add(linear with { Stops=Array.Empty<CustomWidgetGradientStopSpec>() });
                foreach (var stop in linear.Stops) hash.Add(stop);
            }
            if (shape.RadialGradient is {} radial)
            {
                hash.Add(radial with { Stops=Array.Empty<CustomWidgetGradientStopSpec>() });
                foreach (var stop in radial.Stops) hash.Add(stop);
            }
        }
        return hash.ToHashCode();
    }

    // A coincident pair may be intentional layering. Report a risk, never an automatic rejection.
    internal static int CoincidentTargets(IReadOnlyList<CustomWidgetCanvasElementSpec> parts)
    {
        var positions = new Dictionary<(string,string,string,string?,string?),string>();
        int count=0;
        foreach (var part in parts)
        {
            if (part.Id is not { Length: > 0 } id || part.Opacity<=0) continue;
            if ((part.Cx??part.X) is not {} x || (part.Cy??part.Y) is not {} y) continue;
            var key=(part.Type,x,y,part.Width??part.Radius,part.Height);
            if (positions.TryGetValue(key,out var prior) && prior!=id) count++;
            positions[key]=id;
        }
        return count;
    }
}
