using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Sockless.Port.Containers;

namespace Sockless.Port.Networks;

/// <summary>
/// Where an endpoint's new bridge networks get their subnets: blocks of <see cref="Size"/> (a
/// prefix length) out of <see cref="Ranges"/>. Without one the engine picks from its own pools,
/// which for Docker are mostly /16 and, unlike this, only configurable on the host.
/// </summary>
public sealed record NetworkPool(IReadOnlyList<IPNetwork> Ranges, int Size)
{
    public const int DefaultSize = 24;

    /// <summary>A /29 leaves five addresses for containers; engines have no use for less.</summary>
    public const int SmallestSize = 29;

    public const int LargestSize = 8;

    public const int MaxRanges = 16;

    /// <summary>The ranges as they're stored and edited: one per line.</summary>
    public string RangesText => string.Join('\n', Ranges);

    /// <summary>How many containers fit on one network: without the network's, the gateway's and the broadcast address.</summary>
    public static int Containers(int size) => (int)((1L << (32 - size)) - 3);

    /// <summary>How many networks the ranges hold.</summary>
    public long Networks => Ranges.Sum(r => 1L << (Size - r.PrefixLength));

    /// <returns>The pool; null when <paramref name="ranges"/> is empty (the engine chooses) or wrong, which the errors say.</returns>
    public static (NetworkPool? Pool, IReadOnlyList<SpecError> Errors) Parse(string? ranges, int size)
    {
        var errors = new List<SpecError>();
        var parsed = new List<IPNetwork>();
        foreach (var text in (ranges ?? "").Split((char[])['\n', '\r', ',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (NetworkCreateSpecBuilder.ParseNetwork(errors, "Ranges", text) is not { } range)
                return (null, errors);
            if (range.BaseAddress.AddressFamily != AddressFamily.InterNetwork)
                errors.Add(new("Ranges", $"{range} is IPv6. Only IPv4 ranges can be set here."));
            else if (range.PrefixLength < LargestSize)
                errors.Add(new("Ranges", $"{range} is too large: a range is a /{LargestSize} at most."));
            else if (parsed.FirstOrDefault(p => SubnetMath.Overlap(p, range)) is { PrefixLength: > 0 } other)
                errors.Add(new("Ranges", $"{range} overlaps {other}."));
            else
                parsed.Add(range);
        }
        if (errors.Count > 0 || parsed.Count == 0)
            return (null, errors);

        if (parsed.Count > MaxRanges)
            errors.Add(new("Ranges", $"Enter at most {MaxRanges} ranges."));
        if (size is < LargestSize or > SmallestSize)
            errors.Add(new("Size", $"Choose a size from /{LargestSize} to /{SmallestSize}."));
        else if (parsed.Where(r => r.PrefixLength > size).Select(r => r.ToString()).FirstOrDefault() is { } small)
            errors.Add(new("Size", $"A /{size.ToString(CultureInfo.InvariantCulture)} network doesn't fit in {small}."));
        return errors.Count > 0 ? (null, errors) : (new NetworkPool(parsed, size), errors);
    }

    /// <summary>The first block that overlaps nothing in <paramref name="used"/>; null when every one does.</summary>
    public IPNetwork? FirstFree(IReadOnlyCollection<IPNetwork> used)
    {
        var taken = used.Where(u => u.BaseAddress.AddressFamily == AddressFamily.InterNetwork).Select(SubnetMath.Bounds).OrderBy(b => b.First).ToList();
        var length = 1L << (32 - Size);
        foreach (var range in Ranges)
        {
            var (next, last) = SubnetMath.Bounds(range);
            foreach (var (first, end) in taken)
            {
                if (end < next)
                    continue;
                if (first > next + length - 1)
                    break;
                // Past what's in the way, at the start of a block again.
                next = (end / length + 1) * length;
            }
            if (next + length - 1 <= last)
                return new IPNetwork(SubnetMath.Address(next), Size);
        }
        return null;
    }
}

internal static class SubnetMath
{
    public static bool Overlap(IPNetwork a, IPNetwork b) =>
        a.BaseAddress.AddressFamily == b.BaseAddress.AddressFamily && (a.Contains(b.BaseAddress) || b.Contains(a.BaseAddress));

    /// <summary>The first and last address of an IPv4 network, as numbers.</summary>
    public static (long First, long Last) Bounds(IPNetwork network)
    {
        var bytes = network.BaseAddress.GetAddressBytes();
        var first = ((long)bytes[0] << 24) | ((long)bytes[1] << 16) | ((long)bytes[2] << 8) | bytes[3];
        return (first, first + (1L << (32 - network.PrefixLength)) - 1);
    }

    public static IPAddress Address(long value) =>
        new([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);
}
