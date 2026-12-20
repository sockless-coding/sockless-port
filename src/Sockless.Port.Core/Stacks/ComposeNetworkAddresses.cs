using Sockless.Port.Docker.Models;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Sockless.Port.Stacks;

/// <summary>
/// Writes a network's addresses into the <c>ipam:</c> of its declaration in a compose file. Like
/// <see cref="ComposeNetworks"/>, the text is changed in place and read again: anything that
/// changed besides the addresses refuses the edit.
/// </summary>
public static class ComposeNetworkAddresses
{
    private const string Networks = "networks";
    private const string Ipam = "ipam";

    /// <param name="network">The stack's network on the engine, which says its key in the file.</param>
    /// <param name="configs">The subnets the network gets, with their gateways and ranges.</param>
    /// <returns>The changed file.</returns>
    /// <exception cref="ComposeEditException">The file can't be changed in place.</exception>
    public static string Set(string compose, string stack, NetworkSummary network, IReadOnlyList<NetworkIpamConfig> configs)
    {
        var text = StackContent.NormalizeText(compose);
        if (ComposeMounts.Root(text) is not { } root)
            throw new ComposeEditException("The compose file isn't YAML Sockless Port can read.");
        if (ComposeNetworks.KeyOf(root, stack, network) is not { } key)
            throw new ComposeEditException($"The compose file of {stack} doesn't declare the network {network.Name}: change it by hand.");

        var edited = ComposeMounts.Apply(text, [Change(text, root, stack, key, configs)]);
        var after = ComposeMounts.Root(edited);
        // Read again, because comparing takes the addresses out of the tree.
        var before = ComposeMounts.Root(text)!;
        if (after is null || !Matches(after, key, configs) || !Without(after, key).Equals(Without(before, key)))
            throw ByHand(stack, key);
        return edited;
    }

    private static Edit Change(string text, YamlMappingNode root, string stack, string key, IReadOnlyList<NetworkIpamConfig> configs)
    {
        var section = ComposeMounts.Child(root, Networks) as YamlMappingNode;
        var node = section?.Children.Keys.OfType<YamlScalarNode>().FirstOrDefault(k => k.Value == key);
        if (section is null || node is null)
        {
            IReadOnlyList<string> lines = section is { Style: MappingStyle.Flow }
                ? [$"{StackAdopter.Key(key)}: {{{Inline(configs)}}}"]
                : [$"{StackAdopter.Key(key)}:", .. Block(configs).Select(l => "  " + l)];
            return ComposeMounts.Declare(text, root, Networks, lines);
        }

        var column = (int)node.Start.Index - LineStart(text, (int)node.Start.Index);
        switch (section.Children[node])
        {
            case YamlScalarNode { Value: null or "" or "~" or "null" } empty when section.Style != MappingStyle.Flow && empty.Anchor.IsEmpty:
                // "backend:", perhaps with a comment behind it, or "backend: null".
                var colon = text.IndexOf(':', (int)node.End.Index) + 1;
                return empty.Value is null or ""
                    ? new Edit(colon, colon, $" {{{Inline(configs)}}}")
                    : new Edit((int)empty.Start.Index, (int)empty.End.Index, $"{{{Inline(configs)}}}");
            case YamlMappingNode mapping when mapping.Start.Index > node.End.Index && mapping.Anchor.IsEmpty && ComposeMounts.Child(mapping, "<<") is null:
                return ChangeMapping(text, stack, key, node, mapping, column, configs);
            default:
                throw ByHand(stack, key);
        }
    }

    private static Edit ChangeMapping(string text, string stack, string key, YamlScalarNode node, YamlMappingNode mapping, int column,
        IReadOnlyList<NetworkIpamConfig> configs)
    {
        var own = mapping.Children.Keys.OfType<YamlScalarNode>().FirstOrDefault(k => k.Value == Ipam);
        if (own is not null && !IsReplaceable(own, mapping.Children[own]))
            throw new ComposeEditException($"The ipam: of the network {key} in the compose file of {stack} has settings Sockless Port would lose: change it by hand.");

        if (mapping.Style == MappingStyle.Flow)
        {
            if (own is null)
            {
                var close = ComposeMounts.ClosingBracket(text, (int)node.End.Index) ?? throw ByHand(stack, key);
                return new Edit(close, close, $"{(mapping.Children.Count == 0 ? "" : ", ")}{Inline(configs)}");
            }
            if (mapping.Children[own] is not YamlMappingNode || ComposeMounts.ClosingBracket(text, (int)own.End.Index) is not { } end)
                throw ByHand(stack, key);
            return new Edit((int)own.Start.Index, end + 1, Inline(configs));
        }

        var first = (int)mapping.Children.Keys.First().Start.Index;
        var indent = text[LineStart(text, first)..first];
        if (indent.Trim().Length > 0 || indent.Length <= column)
            throw ByHand(stack, key);
        var block = string.Concat(Block(configs).Select(l => $"{indent}{l}\n"));
        if (own is null)
            return new Edit(LineStart(text, first), LineStart(text, first), block);

        // The lines of ipam: up to the first that isn't further in than it, so what follows stays.
        var from = LineStart(text, (int)own.Start.Index);
        var to = LineEnd(text, from);
        for (var line = to; line < text.Length; line = LineEnd(text, line))
        {
            var content = text[line..LineEnd(text, line)];
            if (content.Trim().Length == 0)
                continue;
            if (content.Length - content.TrimStart(' ').Length <= indent.Length)
                break;
            to = LineEnd(text, line);
        }
        return new Edit(from, to, text[to - 1] == '\n' ? block : "\n" + block);
    }

    /// <summary>Whether an <c>ipam:</c> holds only what's written again; anything else would be lost.</summary>
    private static bool IsReplaceable(YamlScalarNode key, YamlNode value) => value switch
    {
        YamlScalarNode { Value: null or "" } => true,
        YamlMappingNode ipam => ipam.Anchor.IsEmpty && ipam.Start.Index > key.End.Index
            && ipam.Children.All(c => c.Key is YamlScalarNode { Value: "config" }
                                      || (c.Key is YamlScalarNode { Value: "driver" } && c.Value is YamlScalarNode { Value: "default" }))
            && Configs(ipam) is { } configs
            && configs.All(c => c.Children.Keys.All(k => k is YamlScalarNode { Value: "subnet" or "gateway" or "ip_range" })),
        _ => false,
    };

    private static IReadOnlyList<string> Block(IReadOnlyList<NetworkIpamConfig> configs) =>
        [$"{Ipam}:", "  config:", .. configs.SelectMany(c => Pairs(c).Select((p, i) => $"    {(i == 0 ? "- " : "  ")}{p.Key}: {Scalar(p.Value)}"))];

    private static string Inline(IReadOnlyList<NetworkIpamConfig> configs)
    {
        var items = configs.Select(c => "{" + string.Join(", ", Pairs(c).Select(p => $"{p.Key}: {StackAdopter.Quote(p.Value)}")) + "}");
        return $"{Ipam}: {{config: [{string.Join(", ", items)}]}}";
    }

    /// <summary>IPv6 has colons, which YAML may read as a mapping.</summary>
    private static string Scalar(string value) => value.Contains(':', StringComparison.Ordinal) ? StackAdopter.Quote(value) : value;

    private static IEnumerable<(string Key, string Value)> Pairs(NetworkIpamConfig config)
    {
        yield return ("subnet", config.Subnet!);
        if (config.IpRange is { Length: > 0 } range)
            yield return ("ip_range", range);
        if (config.Gateway is { Length: > 0 } gateway)
            yield return ("gateway", gateway);
    }

    private static bool Matches(YamlMappingNode root, string key, IReadOnlyList<NetworkIpamConfig> configs)
    {
        if (ComposeMounts.Child(root, Networks) is not YamlMappingNode networks || ComposeMounts.Child(networks, key) is not YamlMappingNode network
            || ComposeMounts.Child(network, Ipam) is not YamlMappingNode ipam || Configs(ipam) is not { } written || written.Count != configs.Count)
            return false;
        return written.Zip(configs).All(pair =>
        {
            var expected = Pairs(pair.Second).ToList();
            return pair.First.Children.Count == expected.Count
                   && expected.All(e => (ComposeMounts.Child(pair.First, e.Key) as YamlScalarNode)?.Value == e.Value);
        });
    }

    /// <summary>The mappings under <c>config:</c>; null when it's something else.</summary>
    private static List<YamlMappingNode>? Configs(YamlMappingNode ipam) => ComposeMounts.Child(ipam, "config") switch
    {
        null => [],
        YamlSequenceNode list when list.Anchor.IsEmpty && list.Children.All(c => c is YamlMappingNode) => [.. list.Children.Cast<YamlMappingNode>()],
        _ => null,
    };

    /// <summary>The file without the network's addresses, and without a declaration that says nothing else.</summary>
    private static YamlMappingNode Without(YamlMappingNode root, string key)
    {
        var networks = ComposeMounts.Child(root, Networks) as YamlMappingNode;
        if (networks is not null)
        {
            var declaration = ComposeMounts.Child(networks, key);
            if (declaration is YamlMappingNode network)
                network.Children.Remove(new YamlScalarNode(Ipam));
            if (declaration is YamlScalarNode or YamlMappingNode { Children.Count: 0 })
                networks.Children.Remove(new YamlScalarNode(key));
        }
        if (networks is null or { Children.Count: 0 })
            root.Children.Remove(new YamlScalarNode(Networks));
        return root;
    }

    private static int LineStart(string text, int index) => index == 0 ? 0 : text.LastIndexOf('\n', index - 1) + 1;

    private static int LineEnd(string text, int index) => text.IndexOf('\n', index) is var end and >= 0 ? end + 1 : text.Length;

    private static ComposeEditException ByHand(string stack, string key) =>
        new($"The network {key} is written in a way Sockless Port can't change in the compose file of {stack}: change it by hand.");
}
