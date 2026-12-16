using System.Text.Json.Nodes;

namespace DeskBox.Services;

internal sealed record WidgetReferenceBand(int Top, int Bottom, int Left, int Right, string Node);

/// <summary>Small spatial features only. Caller owns the original image and its retention policy.</summary>
internal sealed class WidgetReferenceProfile
{
    internal const int Side = 64;
    private readonly byte[] _rgb = new byte[Side * Side * 3];
    private readonly double[] _ink = new double[Side * Side];
    private readonly List<WidgetReferenceBand> _bands = [];
    internal int Width { get; }
    internal int Height { get; }
    internal bool Dark { get; }
    internal string Accent { get; }
    internal double Coverage { get; }
    internal bool HasSignal => Coverage is >= 0.002 and < 0.96;
    internal IReadOnlyList<WidgetReferenceBand> Bands => _bands;
    internal int Inset { get; }
    internal string Gap { get; }

    internal WidgetReferenceProfile(int width, int height, ReadOnlySpan<byte> bgra)
    {
        if (width <= 0 || height <= 0 || bgra.Length != Side*Side*4) throw new ArgumentException("Invalid image dimensions.");
        Width = width;
        Height = height;
        var backgrounds = new Dictionary<int,int>();
        for (int i=0; i<bgra.Length; i+=4)
        {
            if (bgra[i+3] < 128) continue;
            int rgb = (bgra[i+2] >> 4) * 256 + (bgra[i+1] >> 4) * 16 + (bgra[i] >> 4);
            backgrounds[rgb] = backgrounds.GetValueOrDefault(rgb) + 1;
        }
        int baseColor = backgrounds.Count == 0 ? 4095 : backgrounds.MaxBy(p=>p.Value).Key;
        int br = (baseColor >> 8) * 17, bg = ((baseColor >> 4)&15)*17, bb = (baseColor&15)*17;
        Dark = (br*3+bg*6+bb)/10 < 128;
        var colors = new Dictionary<string,int>();
        var rows = new int[Side];
        var accents = new int[Side];
        int content = 0;
        int left = Side;
        for (int i=0; i<Side*Side; i++)
        {
            byte a = bgra[4*i+3];
            int r = (bgra[4*i+2]*a + br*(255-a))/255;
            int g = (bgra[4*i+1]*a + bg*(255-a))/255;
            int b = (bgra[4*i]*a + bb*(255-a))/255;
            _rgb[3*i]=(byte)r; _rgb[3*i+1]=(byte)g; _rgb[3*i+2]=(byte)b;
            int diff = Math.Max(Math.Abs(r-br),Math.Max(Math.Abs(g-bg),Math.Abs(b-bb)));
            _ink[i] = Math.Clamp((diff-10)/96.0,0,1);
            if (diff < 22) continue;
            rows[i/Side]++;
            left = Math.Min(left,i%Side);
            content++;
            if (Math.Max(r,Math.Max(g,b))-Math.Min(r,Math.Min(g,b)) < 40) continue;
            accents[i/Side]++;
            string name = r > b && r > g ? (g > b+45 ? "amber" : "coral") :
                g > r && g >= b ? "emerald" : r >= g+12 ? "violet" : g > r+50 && b-g < 65 ? "cyan" : "system";
            colors[name] = colors.GetValueOrDefault(name)+1;
        }
        Accent = colors.Count == 0 || colors.Values.Max() < 6 ? "system" : colors.MaxBy(p=>p.Value).Key;
        Coverage = content / (double)(Side*Side);
        Inset = left == Side ? 0 : left;
        var gaps = new List<int>();
        for (int y=0; y<Side && _bands.Count<16; y++)
        {
            if (rows[y] < 2) continue;
            int top = y;
            while (y+1 < Side && rows[y+1]>=2) y++;
            int from=Side, to=0, colored=0, active=0;
            int[] cols = new int[Side];
            for (int line=top; line<=y; line++)
            {
                colored += accents[line];
                for (int col=0; col<Side; col++)
                    if (_ink[line*Side+col]>=0.12)
                    {
                        active++;
                        cols[col]++;
                        from=Math.Min(from,col); to=Math.Max(to,col);
                    }
            }
            if (from>to) continue;
            bool split = Enumerable.Range(25,13).Count(x=>cols[x]==0)>=3 && cols.Take(23).Sum()>4 && cols.Skip(41).Sum()>4;
            int h=y-top+1;
            double fill=active/(double)((to-from+1)*h);
            string tag = split ? "Grid" :
                colored > active*0.55 && fill>0.52 && to-from>18 ? (h<=2 ? "ProgressBar" : "Button") :
                h>=11 && fill>0.55 ? "Card" : h>=5 && to-from<42 ? "Text.hero" : "Text";
            if (_bands.Count>0) gaps.Add(top-_bands[^1].Bottom);
            _bands.Add(new(top,y+1,from,to+1,tag));
        }
        Gap = gaps.Count == 0 ? "sm" : gaps.Order().ElementAt(gaps.Count/2) switch { <=1 => "xs", <=2 => "sm", <=4 => "md", _ => "lg" };
    }

    internal string InkMap()
    {
        // Each cell summarizes 4x4 measured pixels. Never include source image bytes.
        var result = new System.Text.StringBuilder();
        const string ramp = ".:-+=*#";
        for (int y=0; y<Side; y+=4)
        {
            if (y>0) result.Append('/');
            for (int x=0; x<Side; x+=4)
            {
                double sum=0;
                for (int j=0;j<4;j++)
                    for (int i=0;i<4;i++) sum+=_ink[(y+j)*Side+x+i];
                result.Append(ramp[Math.Clamp((int)Math.Round(sum*1.35),0,ramp.Length-1)]);
            }
        }
        return result.ToString();
    }

    internal JsonObject Describe()
    {
        var bands = new JsonArray();
        foreach (var band in _bands)
            bands.Add((JsonNode)new JsonObject { ["candidate"] = band.Node, ["top"]=band.Top,["bottom"]=band.Bottom,
                ["left"]=band.Left,["right"]=band.Right });
        return new JsonObject
        {
            ["width"]=Width, ["height"]=Height, ["theme"]=Dark ? "dark" : "light",
            ["accent"]=Accent, ["coverage"]=Math.Round(Coverage,3), ["usable"]=HasSignal,
            ["coordinates"]="0..64 normalized, exclusive end", ["bands"]=bands, ["gap"]=Gap,
            ["container"]=_bands.Count(x=>x.Node=="Grid")>=2 ? "Grid / ItemsGrid" : "Stack",
            ["guidance"]="Inferred structure only. Build native controls, preserve user semantics, and never substitute a screenshot for UI."
        };
    }

    internal WidgetReferenceMatch Compare(WidgetReferenceProfile candidate)
    {
        double color=0, ink=0;
        var regions = new double[9];
        var counts = new int[9];
        for (int i=0;i<Side*Side;i++)
        {
            double delta = (Math.Abs(_rgb[3*i]-candidate._rgb[3*i]) +
                Math.Abs(_rgb[3*i+1]-candidate._rgb[3*i+1]) + Math.Abs(_rgb[3*i+2]-candidate._rgb[3*i+2]))/765d;
            double mass = Math.Abs(_ink[i]-candidate._ink[i]);
            color+=delta; ink+=mass;
            int region=(i/Side*3/Side)*3 + (i%Side*3/Side);
            counts[region]++;
            regions[region]+=0.6*mass+0.4*delta;
        }
        double aspect = Math.Min(1,Math.Abs(Math.Log((double)Width*candidate.Height/Height/candidate.Width)));
        int worst = Enumerable.Range(0,9).MaxBy(i=>regions[i]/counts[i]);
        return new(color/(Side*Side), ink/(Side*Side), aspect, worst,
            candidate.Dark != Dark, candidate.Accent != Accent);
    }
}

internal sealed record WidgetReferenceMatch(double Color, double Structure, double Aspect, int Region,
    bool ThemeMismatch, bool AccentMismatch)
{
    internal double Distance => 0.35*Color + 0.55*Structure + 0.10*Aspect;
    internal JsonObject ToJson() => new()
    {
        ["distance"]=Math.Round(Distance,5), ["colorDifference"]=Math.Round(Color,5),
        ["structureDifference"]=Math.Round(Structure,5), ["aspectDifference"]=Math.Round(Aspect,5),
        ["largestDifference"]=Distance<0.00001 ? null : new[]{"top-left","top","top-right","left","center","right","bottom-left","bottom","bottom-right"}[Region],
        ["themeMismatch"]=ThemeMismatch, ["accentMismatch"]=AccentMismatch,
        ["metric"]="Relative visual distance (lower is closer), not a semantic match."
    };
}
