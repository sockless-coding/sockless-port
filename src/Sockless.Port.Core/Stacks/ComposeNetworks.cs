using System.Text;
using Sockless.Port.Containers;
using Sockless.Port.Docker.Models;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Sockless.Port.Stacks;

/// <summary>
/// Changes which networks a compose file's service joins, so the file matches a container that was
/// connected or disconnected on the engine. Like <see cref="ComposeMounts"/>, changes are made to the
/// text in place. The result is read again before it's returned: an edit that didn't come out as
/// meant is refused, never saved.
/// </summary>
public static class ComposeNetworks
{
    private const string Networks = "networks";
    private const string NetworkMode = "network_mode";

    /// <summary>The network Compose makes for a project, which services without <c>networks:</c> join.</summary>
    private const string Default = "default";

    /// <summary>Compose's label naming a network by its key in the file.</summary>
    internal const string NetworkLabel = "com.docker.compose.network";

    /// <summary>
    /// Makes <paramref name="service"/> join <paramref name="network"/>. A network the file doesn't know is
    /// declared under the top-level <c>networks:</c> as external: something else made it.
    /// </summary>
    /// <returns>The changed file; the same text when the service joins the network already.</returns>
    /// <exception cref="ComposeEditException">The file can't be changed in place.</exception>
    public static string Connect(string compose, string stack, string service, NetworkSummary network, NetworkConnectOptions options)
    {
        if (network.IsPredefined)
            throw new ComposeEditException($"{network.Name} is the engine's own network, which a compose file can't add to a service.");
        var file = File.Read(compose, service);
        var key = KeyOf(file.Root, stack, network);
        var joined = file.Keys;
        if (key is not null && joined.Contains(key))
            return file.Text;

        var edits = new List<Edit>();
        if (key is null)
        {
            RefuseUnnamed(file);
            key = FreeKey(file.Root, network.Name);
            // First in the list: where both end up at the end of the file, the service's edit goes before it.
            edits.Add(Declare(file, key, network.Name));
        }
        var entry = Entry(options);

        if (file.Value is null)
        {
            var mode = ComposeMounts.Child(file.Spec, NetworkMode);
            if (mode is YamlScalarNode { Value: "none" })
                edits.Add(new Edit(file.LineStart(file.KeyNode(NetworkMode)), file.LineEnd(Last(file.KeyNode(NetworkMode), mode)), NewBlock(file, [], key, entry)));
            else if (mode is not null)
                throw new ComposeEditException($"{service} has a network_mode:, which Compose doesn't combine with networks: change the file by hand.");
            else
                // Without networks: it's on the default one, and stays there.
                edits.Add(InsertBlock(file, NewBlock(file, [Default], key, entry)));
        }
        else
        {
            edits.Add(Add(file, key, entry));
        }
        return file.Apply(edits, stack, [.. joined, key]);
    }

    /// <summary>
    /// Makes <paramref name="service"/> leave <paramref name="network"/>. A service that leaves its last network
    /// gets <c>network_mode: none</c>: without any networks, Compose would put it on the default one. The top-level
    /// declaration stays.
    /// </summary>
    /// <returns>The changed file; the same text when the service doesn't join the network.</returns>
    /// <exception cref="ComposeEditException">The file can't be changed in place.</exception>
    public static string Disconnect(string compose, string stack, string service, NetworkSummary network)
    {
        var file = File.Read(compose, service);
        var key = KeyOf(file.Root, stack, network);
        var joined = file.Keys;
        if (key is null || !joined.Contains(key))
        {
            RefuseUnnamed(file);
            return file.Text;
        }

        var none = $"{file.Indent}{NetworkMode}: none\n";
        if (file.Value is null)
            return file.Apply([InsertBlock(file, none)], stack, []);
        if (joined.Count == 1)
        {
            var networks = file.KeyNode(Networks);
            return file.Apply([new Edit(file.LineStart(networks), file.LineEnd(file.ValueEnd(networks, file.Value)), none)], stack, []);
        }

        Edit edit;
        var children = file.Children;
        var index = children.FindIndex(c => c.Key.Value == key);
        var (node, value) = children[index];
        if (IsFlow(file.Value))
        {
            // Up to the next entry, or from the comma before the last one.
            var start = (int)node.Start.Index;
            edit = index < children.Count - 1
                ? new Edit(start, (int)children[index + 1].Key.Start.Index, "")
                : new Edit(file.Text.LastIndexOf(',', start - 1), file.Closing(file.KeyNode(Networks)), "");
        }
        else
        {
            edit = new Edit(file.LineStart(node), file.LineEnd(file.ValueEnd(node, value)), "");
        }
        return file.Apply([edit], stack, [.. joined.Where(k => k != key)]);
    }

    /// <summary>The file's key for an engine network; null when the file doesn't name it.</summary>
    internal static string? KeyOf(YamlMappingNode root, string stack, NetworkSummary network)
    {
        var declared = Declared(root);
        // What Compose made for this stack says its key, also when its name comes from a variable.
        if (network.Labels?.GetValueOrDefault(ContainerLabels.ComposeProject) == stack
            && network.Labels.GetValueOrDefault(NetworkLabel) is { Length: > 0 } own && (own == Default || declared.ContainsKey(own)))
            return own;
        if (declared.FirstOrDefault(d => NameOf(d.Key, d.Value, stack) == network.Name) is { Key: { } key })
            return key;
        return !declared.ContainsKey(Default) && network.Name == $"{stack}_{Default}" ? Default : null;
    }

    private static Dictionary<string, YamlNode> Declared(YamlMappingNode root)
    {
        var result = new Dictionary<string, YamlNode>(StringComparer.Ordinal);
        if (ComposeMounts.Child(root, Networks) is YamlMappingNode networks)
        {
            foreach (var (key, value) in networks.Children)
            {
                if (key is YamlScalarNode { Value: { Length: > 0 } name })
                    result[name] = value;
            }
        }
        return result;
    }

    /// <summary>The engine's name for a declared network; null when a variable decides it.</summary>
    private static string? NameOf(string key, YamlNode declaration, string stack)
    {
        var name = $"{stack}_{key}";
        if (declaration is YamlMappingNode mapping)
        {
            var external = ComposeMounts.Child(mapping, "external");
            if (ComposeMounts.Child(mapping, "name") is YamlScalarNode { Value: { Length: > 0 } spelled })
                name = spelled;
            // The old form: external: { name: proxy }.
            else if (external is YamlMappingNode old)
                name = (ComposeMounts.Child(old, "name") as YamlScalarNode)?.Value ?? key;
            else if (external is YamlScalarNode { Value: { } flag })
            {
                if (flag.Contains('$', StringComparison.Ordinal))
                    return null;
                if (flag.Equals("true", StringComparison.OrdinalIgnoreCase))
                    name = key;
            }
        }
        return name.Contains('$', StringComparison.Ordinal) ? null : name;
    }

    /// <summary>A network the service joins has a name only a variable knows: it may be the very one that's being changed.</summary>
    private static void RefuseUnnamed(File file)
    {
        var declared = Declared(file.Root);
        if (file.Keys.FirstOrDefault(k => declared.TryGetValue(k, out var d) && NameOf(k, d, "stack") is null) is { } unnamed)
            throw new ComposeEditException($"The name of the network {unnamed} comes from a variable, so which one it is can't be told: change the file by hand.");
    }

    private static string FreeKey(YamlMappingNode root, string name)
    {
        var declared = Declared(root);
        var key = name;
        // "default" has a meaning of its own, also when it isn't declared.
        for (var i = 2; key == Default || declared.ContainsKey(key); i++)
            key = $"{name}-{i}";
        return key;
    }

    private static Edit Declare(File file, string key, string name) =>
        ComposeMounts.Declare(file.Text, file.Root, Networks,
            [$"{StackAdopter.Key(key)}: {{external: true{(key == name ? "" : $", name: {StackAdopter.Quote(name)}")}}}"]);

    /// <summary>The service's settings on the network, as an inline mapping; null when there are none.</summary>
    private static string? Entry(NetworkConnectOptions options)
    {
        var parts = new List<string>();
        if (options.Aliases is { Count: > 0 } aliases)
            parts.Add($"aliases: [{string.Join(", ", aliases.Select(StackAdopter.Quote))}]");
        if (options.Ipv4Address is { } v4)
            parts.Add($"ipv4_address: {StackAdopter.Quote(v4)}");
        if (options.Ipv6Address is { } v6)
            parts.Add($"ipv6_address: {StackAdopter.Quote(v6)}");
        return parts.Count == 0 ? null : $"{{{string.Join(", ", parts)}}}";
    }

    /// <summary>A new <c>networks:</c> for the service: a list, or a mapping when the new network has settings.</summary>
    private static string NewBlock(File file, IReadOnlyList<string> others, string key, string? entry)
    {
        var text = new StringBuilder($"{file.Indent}{Networks}:\n");
        foreach (var other in others)
            text.Append(entry is null ? $"{file.Indent}  - {StackAdopter.Key(other)}\n" : $"{file.Indent}  {StackAdopter.Key(other)}: {{}}\n");
        text.Append(entry is null ? $"{file.Indent}  - {StackAdopter.Key(key)}\n" : $"{file.Indent}  {StackAdopter.Key(key)}: {entry}\n");
        return text.ToString();
    }

    /// <summary>New lines for the service: after its <c>image:</c>, or before its first key.</summary>
    private static Edit InsertBlock(File file, string block)
    {
        var image = ComposeMounts.Child(file.Spec, "image") as YamlScalarNode;
        var at = image is { Style: ScalarStyle.Plain or ScalarStyle.SingleQuoted or ScalarStyle.DoubleQuoted } && image.Start.Index > file.KeyNode("image").Start.Index
            ? file.LineEnd((int)image.End.Index)
            : file.LineStart(file.Spec.Children.Keys.First());
        return new Edit(at, at, block);
    }

    /// <summary>Adds an entry to the service's <c>networks:</c>. A list becomes a mapping when the entry has settings.</summary>
    private static Edit Add(File file, string key, string? entry)
    {
        var name = StackAdopter.Key(key);
        var children = file.Children;
        var networks = file.KeyNode(Networks);
        var list = file.Value is YamlSequenceNode;
        if (IsFlow(file.Value!))
        {
            var close = file.Closing(networks);
            var separator = children.Count == 0 ? "" : ", ";
            if (!list)
                return new Edit(close, close, $"{separator}{name}: {entry ?? "{}"}");
            if (entry is null)
                return new Edit(close, close, separator + name);
            var items = children.Select(c => $"{StackAdopter.Key(c.Key.Value!)}: {{}}").Append($"{name}: {entry}");
            return new Edit(file.Opening(networks), close + 1, $"{{{string.Join(", ", items)}}}");
        }

        var first = children[0].Key;
        var last = children[^1];
        var start = file.LineStart(first);
        var end = file.LineEnd(file.ValueEnd(last.Key, last.Value));
        if (!list)
        {
            var mappingIndent = file.Text[start..(int)first.Start.Index];
            return new Edit(end, end, $"{mappingIndent}{name}: {entry ?? "{}"}\n");
        }
        var indent = file.Text[start..file.Dash(first)];
        if (entry is null)
            return new Edit(end, end, $"{indent}- {name}\n");

        // Each "- web" becomes "web: {}", further in than networks: itself (a list may start in the same column).
        var deeper = indent.Length > file.Indent.Length ? "" : "  ";
        var text = new StringBuilder();
        var from = start;
        foreach (var (item, _) in children)
        {
            text.Append(file.Text, from, file.Dash(item) - from).Append(deeper).Append(StackAdopter.Key(item.Value!)).Append(": {}");
            from = (int)item.End.Index;
        }
        text.Append(file.Text, from, end - from).Append($"{indent}{deeper}{name}: {entry}\n");
        return new Edit(start, end, text.ToString());
    }

    private static bool IsFlow(YamlNode node) =>
        node is YamlSequenceNode { Style: SequenceStyle.Flow } or YamlMappingNode { Style: MappingStyle.Flow };

    /// <summary>Where the last thing in <paramref name="value"/> ends; the key's own end for an empty or aliased value.</summary>
    private static int Last(YamlNode key, YamlNode value)
    {
        var end = (int)key.End.Index;
        if (value.Start.Index < key.End.Index)
            return end;
        return value switch
        {
            YamlScalarNode { Value: { Length: > 0 } } scalar => (int)scalar.End.Index,
            YamlMappingNode mapping => mapping.Children.Aggregate(end, (last, child) => Math.Max(last, Last(child.Key, child.Value))),
            YamlSequenceNode sequence => sequence.Children.Aggregate(end, (last, child) => child.Start.Index < key.End.Index ? last : Math.Max(last, Last(child, child))),
            _ => end,
        };
    }

    /// <summary>The compose file, and the service being changed in it.</summary>
    private sealed record File(string Text, YamlMappingNode Root, string Service, YamlMappingNode Spec)
    {
        /// <summary>The service's <c>networks:</c>; null when it has none, or an empty one.</summary>
        public YamlNode? Value { get; private init; }

        /// <summary>The indentation of the service's keys.</summary>
        public string Indent => Text[LineStart(Spec.Children.Keys.First())..(int)Spec.Children.Keys.First().Start.Index];

        public static File Read(string compose, string service)
        {
            var text = StackContent.NormalizeText(compose);
            if (ComposeMounts.Root(text) is not { } root)
                throw new ComposeEditException("The compose file isn't YAML Sockless Port can read.");
            if (ComposeMounts.Child(root, "services") is not YamlMappingNode services || ComposeMounts.Child(services, service) is not YamlMappingNode { Children.Count: > 0 } spec)
                throw new ComposeEditException($"The compose file has no service {service} of its own: change it by hand.");
            var key = services.Children.Keys.First(k => k is YamlScalarNode { Value: { } name } && name == service);
            if (spec.Style == MappingStyle.Flow || services.Style == MappingStyle.Flow)
                throw new ComposeEditException($"{service} is written on one line ({{…}}) in the compose file: change it by hand.");
            // An edit of shared YAML would change the other services that use it.
            if (spec.Start.Index < key.End.Index || !spec.Anchor.IsEmpty)
                throw new ComposeEditException($"{service} shares its settings with other services (a YAML anchor): change the compose file by hand.");

            var networks = ComposeMounts.Child(spec, Networks);
            if (networks is null && ComposeMounts.Child(spec, NetworkMode) is null && (ComposeMounts.Child(spec, "<<") is not null || ComposeMounts.Child(spec, "extends") is not null))
                throw new ComposeEditException($"{service} takes settings from elsewhere (<<: or extends:), which may include its networks: change the compose file by hand.");
            var file = new File(text, root, service, spec);
            if (networks is null)
                return file;
            if (networks.Start.Index < file.KeyNode(Networks).End.Index || !networks.Anchor.IsEmpty)
                throw new ComposeEditException($"The networks of {service} are shared with other services (a YAML anchor): change the compose file by hand.");
            if (Names(networks) is not { Count: > 0 } names || names.Any(n => n.Contains('$', StringComparison.Ordinal) || n == "<<"))
                throw new ComposeEditException($"The networks: of {service} are written in a way Sockless Port can't change: change the compose file by hand.");
            return file with { Value = networks };
        }

        /// <summary>The names in a list or mapping of networks; null when it's something else.</summary>
        private static IReadOnlyList<string>? Names(YamlNode networks)
        {
            IEnumerable<YamlNode>? nodes = networks switch
            {
                YamlSequenceNode sequence => sequence.Children,
                YamlMappingNode mapping => mapping.Children.Keys,
                _ => null,
            };
            return nodes?.All(n => n is YamlScalarNode { Value.Length: > 0 }) == true ? [.. nodes.Select(n => ((YamlScalarNode)n).Value!)] : null;
        }

        /// <summary>The networks the service joins, by their key: the default one when the file doesn't say.</summary>
        public IReadOnlyList<string> Keys =>
            Value is not null ? Names(Value)! : ComposeMounts.Child(Spec, NetworkMode) is null ? [Default] : [];

        /// <summary>The entries of <see cref="Value"/>; in a list, each is its own value.</summary>
        public List<(YamlScalarNode Key, YamlNode Value)> Children => Value switch
        {
            YamlSequenceNode sequence => [.. sequence.Children.Select(c => ((YamlScalarNode)c, c))],
            YamlMappingNode mapping => [.. mapping.Children.Select(c => ((YamlScalarNode)c.Key, c.Value))],
            _ => [],
        };

        public YamlNode KeyNode(string name) => Spec.Children.Keys.First(k => k is YamlScalarNode { Value: { } value } && value == name);

        /// <summary>Where a value's text ends, with the bracket that closes it.</summary>
        public int ValueEnd(YamlNode key, YamlNode value) =>
            IsFlow(value) && value.Start.Index >= key.End.Index ? Closing(key) + 1 : Last(key, value);

        public int Opening(YamlNode key) => Text.IndexOfAny(['[', '{'], (int)key.End.Index);

        public int Closing(YamlNode key) => ComposeMounts.ClosingBracket(Text, (int)key.End.Index)
            ?? throw new ComposeEditException($"The networks: of {Service} are written in a way Sockless Port can't change: change the compose file by hand.");

        public int Dash(YamlNode item) => Text.LastIndexOf('-', (int)item.Start.Index - 1);

        public int LineStart(YamlNode node) => node.Start.Index == 0 ? 0 : Text.LastIndexOf('\n', (int)node.Start.Index - 1) + 1;

        /// <summary>Just after the line break that ends the line <paramref name="index"/> is on.</summary>
        public int LineEnd(int index) => Text.IndexOf('\n', Math.Max(0, index)) is var end and >= 0 ? end + 1 : Text.Length;

        /// <summary>Makes the edits, and checks that they did what was meant and nothing else.</summary>
        public string Apply(IReadOnlyList<Edit> edits, string stack, IReadOnlyList<string> expected)
        {
            var text = ComposeMounts.Apply(Text, edits);
            var after = Joins(text);
            var before = Joins(Text);
            var none = expected.Count == 0;
            var ok = after is not null && before is not null && after.Count == before.Count
                     && after.All(s => s.Key == Service
                         ? (none ? s.Value is null : s.Value?.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)) == true)
                         : before.TryGetValue(s.Key, out var same) && (same is null ? s.Value is null : s.Value?.SequenceEqual(same) == true));
            return ok ? text : throw new ComposeEditException($"The compose file of {stack} is written in a way Sockless Port can't change: change it by hand.");
        }

        /// <summary>Service → the networks it joins (null for none of its own, with a <c>network_mode:</c>).</summary>
        private static Dictionary<string, IReadOnlyList<string>?>? Joins(string text)
        {
            if (ComposeMounts.Root(text) is not { } root || ComposeMounts.Child(root, "services") is not YamlMappingNode services)
                return null;
            var result = new Dictionary<string, IReadOnlyList<string>?>(StringComparer.Ordinal);
            foreach (var (key, value) in services.Children)
            {
                if (key is not YamlScalarNode { Value: { } name })
                    continue;
                var spec = value as YamlMappingNode;
                var networks = spec is null ? null : ComposeMounts.Child(spec, Networks);
                result[name] = networks is not null ? Names(networks) ?? ["?"] : spec is not null && ComposeMounts.Child(spec, NetworkMode) is not null ? null : [Default];
            }
            return result;
        }
    }
}
