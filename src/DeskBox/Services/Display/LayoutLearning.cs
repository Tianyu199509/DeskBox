using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Windows.Graphics;

namespace DeskBox.Services.Display;

// The prior is trained offline by scripts/train-layout-ranker.py. The personal
// model is updated only after deliberate gestures or explicit feedback.
// Storage is outside the settings/layout graph: losing it must never lose a layout.
internal sealed record LayoutExample(string Screen, string Unit, bool Compact, double X, double Y,
    double Width, double Height, bool Explicit = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Formation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CreatedKind { get; init; }

    internal bool Valid => Screen is { Length: 24 } && Unit is { Length: 24 } &&
        (Formation is null || Formation.Length is >= 2 and <= 64 && Formation.All(k => k is { Length: 24 })) &&
        X is >= 0 and <= 1 && Y is >= 0 and <= 1 && Width is > 0 and <= 1 && Height is > 0 and <= 1;
}

internal sealed record LayoutLearningDocument(int Version, List<LayoutExample> Examples, double[] Weights,
    List<string> RejectedModes);

[JsonSerializable(typeof(LayoutLearningDocument))]
internal sealed partial class LayoutLearningJson : JsonSerializerContext { }

internal sealed class LayoutLearning
{
    private const int MaxExamples = 256;
    private const int MaxBytes = 192 * 1024;
    private static readonly double[] Prior = [8.49437, 8.45104, 4.81191, 4.57825, 9.23414, 1.15770];
    private readonly string? _path;
    private readonly object _gate = new();
    private LayoutLearningDocument? _state;
    private LayoutLearningDocument? _undo;
    private Task _write = Task.CompletedTask;
    private int _revision;
    private readonly Dictionary<string, Decision> _recent = new();
    private sealed record Decision(string Mode, double[] Difference, RectInt32[] Basic, RectInt32[] Chosen, string[] Units);

    internal LayoutLearning(string? directory = null)
    {
        if (!string.IsNullOrWhiteSpace(directory))
            _path = Path.Combine(directory, "local-cache", "layout-learning-v1.json");
    }

    private static LayoutLearningDocument Empty() => new(1, [], [.. Prior], []);
    internal static string Key(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)).AsSpan(0, 12));

    private LayoutLearningDocument State => _state ??= Read();
    internal int Count => State.Examples.Count;
    internal Task FlushAsync() => _write;

    private LayoutLearningDocument Read()
    {
        if (_path is null) return Empty();
        try
        {
            if (new FileInfo(_path) is not { Exists: true, Length: > 0 and <= MaxBytes }) return Empty();
            var data = JsonSerializer.Deserialize(File.ReadAllBytes(_path), LayoutLearningJson.Default.LayoutLearningDocument);
            if (data is { Version: 1, Examples.Count: <= MaxExamples, Weights.Length: 6, RejectedModes.Count: <= 24 } &&
                data.Examples.All(e => e is { Valid: true }) && data.Weights.All(w => w is >= .1 and <= 24) &&
                data.RejectedModes.All(m => m is { Length: 24 })) return data;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            App.Log("[LayoutLearning] Ignored unreadable local preferences");
        }
        return Empty();
    }

    private static LayoutLearningDocument Copy(LayoutLearningDocument d) =>
        new(1, [.. d.Examples], [.. d.Weights], [.. d.RejectedModes]);

    private void Save()
    {
        if (_path is null) return;
        var snapshot = Copy(State);
        int revision = Interlocked.Increment(ref _revision);
        _write = Task.Run(() =>
        {
            try
            {
                lock (_gate)
                {
                    if (revision != Volatile.Read(ref _revision)) return;
                    byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, LayoutLearningJson.Default.LayoutLearningDocument);
                    Platform.LocalStateFileOps.WriteBytesAtomically(_path, bytes);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                App.Log("[LayoutLearning] Local preference write failed");
            }
        });
    }

    internal void Clear()
    {
        Interlocked.Increment(ref _revision);
        _state = Empty();
        _undo = null;
        _recent.Clear();
        if (_path is null) return;
        lock (_gate)
        {
            Platform.LocalStateFileOps.TryDelete(_path);
            if (File.Exists(_path)) throw new IOException("Cannot erase layout learning state.");
        }
    }

    internal void Forget(string unit)
    {
        string hash = Key(unit);
        if (State.Examples.RemoveAll(e => e.Unit == hash || e.Formation?.Contains(hash) == true) != 0) Save();
        _recent.Clear();
        _undo = null;
    }

    internal void Prune(IEnumerable<string> validIds)
    {
        var keep = validIds.Select(Key).ToHashSet(StringComparer.Ordinal);
        if (State.Examples.RemoveAll(e => e.Formation is { } members
            ? members.Any(m => !keep.Contains(m)) : !keep.Contains(e.Unit)) > 0)
        {
            _undo = null;
            Save();
        }
    }

    internal void Checkpoint() => _undo = Copy(State);
    internal void Undo()
    {
        if (_undo is null) return;
        _state = _undo;
        _undo = null;
        _recent.Clear();
        Save();
    }

    internal static LayoutExample Sample(string screen, string unit, bool compact, RectInt32 bounds,
        int w, int h, bool confirmed = false) =>
        new(Key(screen), Key(unit), compact, bounds.X / (double)Math.Max(1, w - bounds.Width),
            bounds.Y / (double)Math.Max(1, h - bounds.Height), bounds.Width / (double)w, bounds.Height / (double)h, confirmed);

    internal void Observe(LayoutExample example, string mode, RectInt32 actual, bool explicitChange = false)
    {
        if (!example.Valid) return;
        var data = State;
        if (!explicitChange) _undo = null;
        if (_recent.TryGetValue(example.Screen, out var last) && last.Mode == mode)
        {
            int index = Array.IndexOf(last.Units, example.Unit);
            if (index >= 0 && !last.Basic[index].Equals(last.Chosen[index]))
            {
                static double Distance(RectInt32 a, RectInt32 b) =>
                    Math.Abs(a.X - b.X) + Math.Abs(a.Y - b.Y) + Math.Abs(a.Width - b.Width) + Math.Abs(a.Height - b.Height);
                if (Distance(actual, last.Basic[index]) + 2 < Distance(actual, last.Chosen[index]))
                {
                    Feedback(data, last.Difference, false);
                    _recent.Remove(example.Screen);
                }
            }
        }
        if (example.Formation is not null)
        {
            // A coordinated operation has a single vote, irrespective of the
            // number of windows. Cap the extra membership metadata separately.
            while (data.Examples.Count(e => e.Formation is not null) >= 16)
                data.Examples.RemoveAt(data.Examples.FindIndex(e => e.Formation is not null));
        }
        data.Examples.Add(example);
        if (data.Examples.Count > MaxExamples) data.Examples.RemoveAt(0);
        if (!explicitChange) Save();
    }

    internal void ObserveFormation(string screen, string mode, string[] units, RectInt32[] local, int w, int h)
    {
        if (units.Length is < 2 or > 64 || units.Length != local.Length || !WorkspaceLayout.Valid(local, w, h)) return;
        var ids = units.Select(Key).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (ids.Length != units.Length) return;
        var bounds = Union(local);
        Observe(Sample(screen, string.Join("|", ids), false, bounds, w, h) with { Formation = ids }, mode, bounds);
    }

    private static RectInt32 Union(RectInt32[] positions)
    {
        int x = positions.Min(r => r.X), y = positions.Min(r => r.Y);
        return new(x, y, positions.Max(r => r.X + r.Width) - x, positions.Max(r => r.Y + r.Height) - y);
    }

    private static bool Consistent(LayoutExample[] samples) =>
        samples.Length >= 2 && samples.Max(s => s.X) - samples.Min(s => s.X) <= .14 &&
        samples.Max(s => s.Y) - samples.Min(s => s.Y) <= .14;

    internal RectInt32? CreationTarget(string screen, string mode, int kind, RectInt32 area, int width, int height)
    {
        if (Count == 0 || State.RejectedModes.Contains(Key(screen + "|" + mode))) return null;
        string display = Key(screen);
        // Require independent corrections to two distinct new widgets.
        // Multiple drag ticks or resizes of the same widget never qualify.
        var history = State.Examples.AsEnumerable().Reverse()
            .Where(e => e.Screen == display && e.CreatedKind == kind && !e.Compact)
            .DistinctBy(e => e.Unit).Take(3).ToArray();
        if (!Consistent(history)) return null;
        int x = (int)Math.Round(history.Average(e => e.X) * Math.Max(0, area.Width - width));
        int y = (int)Math.Round(history.Average(e => e.Y) * Math.Max(0, area.Height - height));
        return new RectInt32(area.X + x, area.Y + y, width, height);
    }

    internal void Confirm(string screen, string mode, IEnumerable<LayoutExample> entries)
    {
        string id = Key(screen);
        if (_recent.Remove(id, out var previous) && previous.Mode == mode)
            Feedback(State, previous.Difference, true);
        State.RejectedModes.Remove(Key(screen + "|" + mode));
        foreach (var e in entries)
        {
            if (!e.Valid || e.Screen != id) continue;
            State.Examples.RemoveAll(old => old.Screen == id && old.Unit == e.Unit && old.Compact == e.Compact);
            State.Examples.Add(e with { Explicit = true });
        }
        if (Count > MaxExamples) State.Examples.RemoveRange(0, Count - MaxExamples);
        Save();
    }

    internal void Reject(string screen, string mode)
    {
        if (_recent.Remove(Key(screen), out var last) && last.Mode == mode)
            Feedback(State, last.Difference, false);
        string key = Key(screen + "|" + mode);
        if (!State.RejectedModes.Contains(key)) State.RejectedModes.Add(key);
        if (State.RejectedModes.Count > 24) State.RejectedModes.RemoveAt(0);
        Save();
    }

    // One bounded SGD step on a preferred/rejected pair. No automatic
    // placement, elapsed time or lack of interaction is labelled "accepted".
    private static void Feedback(LayoutLearningDocument data, double[] difference, bool accept)
    {
        double p = 1 / (1 + Math.Exp(-Score(data.Weights, difference)));
        for (int i = 0; i < data.Weights.Length; i++)
            data.Weights[i] = Math.Clamp(data.Weights[i] + 1.5 * ((accept ? 1 : 0) - p) * difference[i],
                .25 * Prior[i], 2 * Prior[i]);
    }

    private static double Score(double[] weights, double[] costs)
    {
        double result = 0;
        for (int i = 0; i < weights.Length; i++) result += weights[i] * costs[i];
        return result;
    }

    private static bool KeepsSnappedNeighbors(RectInt32 a, RectInt32 b, RectInt32 p, RectInt32 q, int gap)
    {
        bool sameRow = a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;
        bool sameColumn = a.X < b.X + b.Width && b.X < a.X + a.Width;
        if (sameRow && Math.Abs(b.X - a.X - a.Width - gap) <= 1)
            return Math.Abs(q.X - p.X - p.Width - gap) <= 1 && p.Y < q.Y + q.Height && q.Y < p.Y + p.Height;
        if (sameColumn && Math.Abs(b.Y - a.Y - a.Height - gap) <= 1)
            return Math.Abs(q.Y - p.Y - p.Height - gap) <= 1 && p.X < q.X + q.Width && q.X < p.X + p.Width;
        return true;
    }

    private static bool Safe(AdaptiveItem[] items, RectInt32[] original, RectInt32[] proposal, int w, int h, int? spacing)
    {
        for (int i = 0; i < items.Length; i++)
        {
            var a = proposal[i];
            if (a.X < 0 || a.Y < 0 || a.Width <= 0 || a.Height <= 0 ||
                a.X + a.Width > w || a.Y + a.Height > h) return false;
            if ((items[i].Locked || items[i].Capsule) &&
                (a.Width != original[i].Width || a.Height != original[i].Height)) return false;
            if ((items[i].Tuned || items[i].Pinned) && !a.Equals(original[i])) return false;
            if (a.Width < Math.Min(items[i].MinimumWidth, original[i].Width) ||
                a.Height < Math.Min(items[i].MinimumHeight, original[i].Height)) return false;
            for (int j = 0; j < i; ++j)
            {
                if (AdaptiveDisplayPlan.Intersects(a, proposal[j])) return false;
                if (spacing is not { } gap ||
                    (!items[i].Capsule && !items[j].Capsule && (items[i].SnapEdges | items[j].SnapEdges) == 0)) continue;
                if (!KeepsSnappedNeighbors(original[i], original[j], a, proposal[j], gap) ||
                    !KeepsSnappedNeighbors(original[j], original[i], proposal[j], a, gap)) return false;
            }
        }
        return true;
    }

    private static int Relation(RectInt32 a, RectInt32 b)
    {
        int horizontal = a.X + a.Width <= b.X ? -1 : b.X + b.Width <= a.X ? 1 : 0;
        int vertical = a.Y + a.Height <= b.Y ? -1 : b.Y + b.Height <= a.Y ? 1 : 0;
        return horizontal + 3 * vertical;
    }

    private static double[] Features(RectInt32[] placement, RectInt32[] original, RectInt32[] goal,
        bool[] known, int w, int h)
    {
        var f = new double[6];
        int count = 0, pairs = 0;
        for (int i = 0; i < placement.Length; ++i)
        {
            var r = placement[i];
            f[5] += Math.Abs(r.X - original[i].X) / (double)w + Math.Abs(r.Y - original[i].Y) / (double)h;
            if (!known[i]) continue;
            count++;
            var target = goal[i];
            f[0] += Math.Abs(r.X - target.X + .5 * (r.Width - target.Width)) / w;
            f[1] += Math.Abs(r.Y - target.Y + .5 * (r.Height - target.Height)) / h;
            f[2] += Math.Abs(r.Width - target.Width) / (double)w;
            f[3] += Math.Abs(r.Height - target.Height) / (double)h;
            for (int j = 0; j < i; j++)
            {
                if (!known[j]) continue;
                pairs++;
                if (Relation(r, placement[j]) != Relation(target, goal[j])) f[4]++;
            }
        }
        for (int k = 0; k < 4; k++) f[k] /= Math.Max(1, count);
        f[4] /= Math.Max(1, pairs);
        f[5] /= Math.Max(1, placement.Length);
        return f;
    }

    private static bool PreservesStructure(RectInt32[] baseline, RectInt32[] candidate, bool[] known)
    {
        for (int i = 0; i < baseline.Length; i++)
        {
            if (!known[i] && !baseline[i].Equals(candidate[i])) return false;
            for (int j = 0; j < i; j++)
            {
                var a = baseline[i]; var b = baseline[j];
                var p = candidate[i]; var q = candidate[j];
                if (Math.Abs(a.X - b.X) <= 1 && Math.Abs(p.X - q.X) > 1 ||
                    Math.Abs(a.Y - b.Y) <= 1 && Math.Abs(p.Y - q.Y) > 1 ||
                    Math.Abs(a.X + a.Width - b.X - b.Width) <= 1 && Math.Abs(p.X + p.Width - q.X - q.Width) > 1 ||
                    Math.Abs(a.Y + a.Height - b.Y - b.Height) <= 1 && Math.Abs(p.Y + p.Height - q.Y - q.Height) > 1) return false;
            }
        }
        return true;
    }

    internal bool Rank(string screen, string mode, AdaptiveItem[] items, int w, int h, double scale,
        double? spacing, bool grow, ref RectInt32[] baseline)
    {
        if (items.Length is 0 or > 64 || string.IsNullOrEmpty(screen) || Count == 0 ||
            State.RejectedModes.Contains(Key(screen + "|" + mode))) return false;
        string id = Key(screen);
        var keys = items.Select(i => Key(i.Id)).ToArray();
        // Rigid translation is the only learned whole-layout transformation.
        // Keep every physical extent, ordering and gap unchanged. A locked
        // position or local tuning prevents translating the whole arrangement.
        if (items.Length >= 2 && items.All(i => !i.Tuned && !i.Pinned) && WorkspaceLayout.Valid(baseline, w, h))
        {
            var formation = Key(string.Join("|", keys.Order(StringComparer.Ordinal)));
            var moves = State.Examples.Where(e => e.Screen == id && e.Formation is not null &&
                e.Unit == formation).TakeLast(3).ToArray();
            if (Consistent(moves))
            {
                var envelope = Union(baseline);
                int dx = (int)Math.Round((w - envelope.Width) * moves.Average(e => e.X)) - envelope.X;
                int dy = (int)Math.Round((h - envelope.Height) * moves.Average(e => e.Y)) - envelope.Y;
                var shifted = baseline.Select(r => new RectInt32(r.X + dx, r.Y + dy, r.Width, r.Height)).ToArray();
                if ((Math.Abs(dx) > 2 || Math.Abs(dy) > 2) && WorkspaceLayout.Valid(shifted, w, h))
                {
                    double[] benefit = [Math.Abs(dx)/(double)w,Math.Abs(dy)/(double)h,0,0,0,
                        -Math.Abs(dx)/(double)w-Math.Abs(dy)/(double)h];
                    if (Score(State.Weights, benefit) > .12)
                    {
                        if (_recent.Count >= 16) _recent.Clear();
                        _recent[id] = new(mode, benefit, baseline, shifted, keys);
                        baseline = shifted;
                        return true;
                    }
                }
                return false;
            }
        }
        var goal = (RectInt32[])baseline.Clone();
        var known = new bool[items.Length];
        var candidates = (AdaptiveItem[])items.Clone();
        int learned = 0;
        for (int i = 0; i < items.Length; ++i)
        {
            var item = items[i];
            if (item.Pinned || item.Tuned || item.Capsule) continue;
            var history = State.Examples.Where(e => e.Screen == id && e.Unit == keys[i] && e.Compact == item.Capsule)
                .TakeLast(8).ToArray();
            if (history.Length == 0) continue;
            var recent = history[^1];
            if (!recent.Explicit && !Consistent(history.TakeLast(3).ToArray())) continue;
            // Give the newest correction more influence without immediately
            // throwing away all long-term preferences.
            double Mean(Func<LayoutExample, double> field) => .6 * field(recent) + .4 * history.Average(field);
            var rect = baseline[i];
            if (grow && !item.FixedContent && !item.Locked)
            {
                rect.Width = Math.Clamp((int)Math.Round(w * Mean(x => x.Width)), Math.Min(w, item.MinimumWidth), w);
                rect.Height = Math.Clamp((int)Math.Round(h * Mean(x => x.Height)), Math.Min(h, item.MinimumHeight), h);
            }
            rect.X = (int)Math.Round((w - rect.Width) * Mean(x => x.X));
            rect.Y = (int)Math.Round((h - rect.Height) * Mean(x => x.Y));
            known[i] = true;
            goal[i] = rect;
            learned++;
            candidates[i] = item with { Preferred = rect };
        }
        if (learned == 0) return false;
        var baseCost = Features(baseline, baseline, goal, known, w, h);
        double best = Score(State.Weights, baseCost);
        RectInt32[]? winner = null;
        double[]? delta = null;
        for (int pass = 0; pass < 2; ++pass)
        {
            if (pass == 1)
            {
                // Try the learned neighborhood as a second topology. The
                // original source and tuning dictionaries remain immutable.
                for (int i = 0; i < candidates.Length; i++)
                {
                    var r = goal[i];
                    candidates[i] = candidates[i] with
                    {
                        FrameWidth = w / scale,
                        FrameHeight = h / scale,
                        Source = new ElasticRect(r.X / scale, r.Y / scale, (r.X + r.Width) / scale, (r.Y + r.Height) / scale)
                    };
                }
            }
            var fit = AdaptiveDisplayPlan.Compute(candidates, w, h, scale, spacing, grow, out var proposed);
            if (fit is AdaptiveFit.Conflict or AdaptiveFit.Limited or AdaptiveFit.Reordered ||
                !Safe(items, baseline, proposed, w, h, spacing.HasValue ? (int)Math.Round(spacing.Value * scale) : null)) continue;
            // A local preference cannot displace unedited neighbours or break a column.
            if (!PreservesStructure(baseline, proposed, known)) continue;
            var cost = Features(proposed, baseline, goal, known, w, h);
            double value = Score(State.Weights, cost);
            if (value + .12 >= best) continue;
            best = value;
            winner = proposed;
            delta = baseCost.Zip(cost, (x, y) => x - y).ToArray();
        }
        if (winner is null) return false;
        if (_recent.Count >= 16) _recent.Clear();
        _recent[id] = new(mode, delta!, baseline, winner, keys);
        baseline = winner;
        return true;
    }
}
