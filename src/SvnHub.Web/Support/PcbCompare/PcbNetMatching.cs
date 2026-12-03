namespace SvnHub.Web.Support;

public sealed record PcbPin(string Component, string Number)
{
    public override string ToString() => $"{Component}.{Number}";
}

public sealed record PcbNetPad(PcbPin Pin, string? Owner, double X, double Y, int Layer);

internal static class PcbNetMatching
{
    // A rename is inferred only for a disappearing and an appearing name. Splits, merges
    // and a single shared pin are insufficient evidence. Repeated copper pads may be one pin.
    internal static Dictionary<string, string> PreviousNames(PcbRoutingSnapshot before, PcbRoutingSnapshot after, CancellationToken ct)
    {
        var names = StringComparer.OrdinalIgnoreCase;
        var result = new Dictionary<string, string>(names);
        if (before.Incomplete || after.Incomplete || !before.Nets.Keys.Except(after.Nets.Keys, names).Any()
            || !after.Nets.Keys.Except(before.Nets.Keys, names).Any()) return result;

        var oldPins = Assignments(before);
        var newPins = Assignments(after);
        var sources = new Dictionary<string, HashSet<string>>(names);
        var targets = new Dictionary<string, HashSet<string>>(names);
        var votes = new Dictionary<(string, string), int>();
        foreach (var (pin, old) in oldPins)
        {
            ct.ThrowIfCancellationRequested();
            if (old == null || !newPins.TryGetValue(pin, out var current) || current == null) continue;
            if (!sources.TryGetValue(current, out var from)) sources.Add(current, from = new(names));
            if (!targets.TryGetValue(old, out var to)) targets.Add(old, to = new(names));
            from.Add(old);
            to.Add(current);
            votes[(old, current)] = votes.GetValueOrDefault((old, current)) + 1;
        }
        foreach (var ((old, current), count) in votes)
        {
            if (count >= 2 && old.Length > 0 && current.Length > 0 && !after.Nets.ContainsKey(old)
                && !before.Nets.ContainsKey(current) && sources[current].Count == 1 && targets[old].Count == 1)
                result.Add(current, old);
        }
        return result;
    }

    private static Dictionary<(string Owner, string Number), string?> Assignments(PcbRoutingSnapshot snapshot)
    {
        var pins = new Dictionary<(string, string), string?>();
        foreach (var (name, net) in snapshot.Nets)
        foreach (var pad in net.Pads)
        {
            if (pad.Owner == null) continue;
            var key = (pad.Owner, pad.Pin.Number);
            if (!pins.TryAdd(key, name) && pins[key] != name) pins[key] = null;
        }
        return pins;
    }
}
