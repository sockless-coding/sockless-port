using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Sockless.Port.Stacks;

/// <summary>A relative bind mount of a compose file pointed at the host folder the containers really mount.</summary>
/// <param name="Written">The source as the file had it (<c>./data</c>).</param>
/// <param name="HostPath">What it says now (<c>/data/compose/12/data</c>).</param>
public sealed record PinnedBind(string Service, string Target, string Written, string HostPath);

/// <summary>A bind mount of a service that becomes a volume of the stack.</summary>
public sealed record BindToVolume(string Service, string Target, string Volume);

/// <summary>Text to put in place of a part of the compose file.</summary>
internal sealed record Edit(int Start, int End, string Text);

/// <summary>The compose file can't be changed as asked, without writing it anew.</summary>
public sealed class ComposeEditException(string message) : Exception(message);

/// <summary>
/// Reads and changes the <c>volumes:</c> of a compose file's services. Changes are made to the
/// text in place, at the positions the YAML parser reports, so comments, order and formatting
/// of the rest of the file stay as they were.
/// </summary>
public static partial class ComposeMounts
{
    /// <summary>A mount entry of a service, short (<c>./data:/data:ro</c>) or long syntax.</summary>
    /// <param name="Node">The whole entry: a scalar (short syntax) or a mapping (long syntax).</param>
    /// <param name="Mode">Short syntax: what follows the target (<c>ro</c>, <c>rw,z</c>).</param>
    /// <param name="IsBind">
    /// It mounts a host path: long syntax says so, short syntax starts like a path. A short source
    /// with a variable counts too: it's only asked about where the container mounts a host folder.
    /// </param>
    /// <param name="BindOptions">Long syntax: it has a <c>bind:</c> mapping, which a volume can't take.</param>
    /// <param name="Flow">It's inside a flow collection (<c>[…]</c>, <c>{…}</c>), where values are always quoted.</param>
    internal sealed record Entry(string Service, string Source, string Target, string? Mode, bool IsBind, YamlNode Node, YamlScalarNode? SourceNode,
        YamlScalarNode? TypeNode, bool BindOptions, bool Flow);

    /// <summary>The root mapping of the file, or null when it isn't YAML with a mapping at the top.</summary>
    internal static YamlMappingNode? Root(string compose)
    {
        YamlStream stream = [];
        try
        {
            stream.Load(new StringReader(compose));
        }
        catch (YamlException)
        {
            return null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IndexOutOfRangeException)
        {
            return null; // the scanner trips over some malformed input instead of reporting it
        }
        return stream.Documents is [{ RootNode: YamlMappingNode root }, ..] ? root : null;
    }

    /// <summary>Every mount entry of every service whose source and target the file spells out.</summary>
    internal static IEnumerable<Entry> Entries(YamlMappingNode root)
    {
        if (Child(root, "services") is not YamlMappingNode services)
            yield break;
        foreach (var (key, value) in services.Children)
        {
            if (key is not YamlScalarNode { Value: { } service } || value is not YamlMappingNode spec || Child(spec, "volumes") is not YamlSequenceNode volumes)
                continue;
            var flow = volumes.Style == YamlDotNet.Core.Events.SequenceStyle.Flow;
            foreach (var item in volumes.Children)
            {
                switch (item)
                {
                    case YamlScalarNode { Value: { } text } when ParseShort(text) is { } parsed:
                        yield return new Entry(service, parsed.Source, parsed.Target, parsed.Mode,
                            IsPath(parsed.Source) || parsed.Source.Contains('$', StringComparison.Ordinal), item, null, null, false, flow);
                        break;
                    case YamlMappingNode mapping when Child(mapping, "source") is YamlScalarNode { Value: { Length: > 0 } source } sourceNode
                                                      && Child(mapping, "target") is YamlScalarNode { Value: { Length: > 0 } target }:
                        var type = Child(mapping, "type") as YamlScalarNode;
                        yield return new Entry(service, source, target, null, type?.Value == "bind", item, sourceNode, type, Child(mapping, "bind") is not null,
                            flow || mapping.Style == YamlDotNet.Core.Events.MappingStyle.Flow);
                        break;
                }
            }
        }
    }

    /// <summary><c>source:target[:mode]</c>; null for an anonymous volume (only a target).</summary>
    internal static (string Source, string Target, string? Mode)? ParseShort(string text)
    {
        var parts = text.Split(':');
        return parts switch
        {
            [var source, var target] when source.Length > 0 && target.Length > 0 => (source, target, null),
            [var source, var target, var mode] when source.Length > 0 && target.Length > 0 => (source, target, mode),
            _ => null,
        };
    }

    /// <summary>A short-syntax source is a host path when it starts like one; otherwise it names a volume.</summary>
    internal static bool IsPath(string source) => source.StartsWith('/') || source.StartsWith('.') || source.StartsWith('~');

    /// <summary>Resolved against the folder Compose ran in: <c>./data</c>, <c>../shared</c>, <c>.</c>.</summary>
    internal static bool IsRelative(string source) => source.StartsWith('.') || source.StartsWith('~');

    /// <summary>
    /// Points relative bind mounts (<c>./data</c>) at absolute host paths. A stack here runs from
    /// Sockless Port's own folder, so a project adopted from elsewhere would otherwise mount fresh,
    /// empty folders. <paramref name="actual"/> gives the host path the running service mounts at a
    /// target (the truth); failing that, a <c>.</c> path is resolved against
    /// <paramref name="workingDirectory"/>, the folder Compose ran in. Sources with variables are left alone.
    /// </summary>
    /// <returns>The file, and what was changed; the same file when there's nothing to change or it can't be read.</returns>
    public static (string Compose, IReadOnlyList<PinnedBind> Pinned) PinRelativeBinds(string compose, Func<string, string, string?> actual, string? workingDirectory)
    {
        if (Root(compose) is not { } root)
            return (compose, []);
        var edits = new List<Edit>();
        var pinned = new List<PinnedBind>();
        foreach (var entry in Entries(root))
        {
            if (!entry.IsBind || !IsRelative(entry.Source) || entry.Source.Contains('$', StringComparison.Ordinal))
                continue;
            var host = actual(entry.Service, entry.Target)
                       ?? (entry.Source.StartsWith('.') && workingDirectory is { Length: > 0 } && workingDirectory.StartsWith('/') ? Combine(workingDirectory, entry.Source) : null);
            if (host is null || host == entry.Source)
                continue;
            if (entry.SourceNode is { } sourceNode)
            {
                edits.Add(Replace(sourceNode, Render(host, entry.Flow)));
            }
            else
            {
                if (entry.Target.Contains('$', StringComparison.Ordinal) || entry.Mode?.Contains('$', StringComparison.Ordinal) == true)
                    continue;
                edits.Add(Replace(entry.Node, Render(entry.Mode is null ? $"{host}:{entry.Target}" : $"{host}:{entry.Target}:{entry.Mode}", entry.Flow)));
            }
            pinned.Add(new PinnedBind(entry.Service, entry.Target, entry.Source, host));
        }
        return (Apply(compose, edits), pinned);
    }

    /// <summary>The names under the file's top-level <c>volumes:</c>.</summary>
    public static IReadOnlySet<string> DeclaredVolumes(string compose) =>
        Root(compose) is { } root && Child(root, "volumes") is YamlMappingNode volumes
            ? volumes.Children.Keys.OfType<YamlScalarNode>().Select(k => k.Value).OfType<string>().ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Why the file has no bind mount of <paramref name="service"/> at <paramref name="target"/> that
    /// <see cref="ToVolumes"/> can change, or null when it has one.
    /// </summary>
    public static string? Problem(string compose, string service, string target)
    {
        if (Root(compose) is not { } root)
            return "The compose file isn't YAML Sockless Port can read.";
        var entry = Entries(root).FirstOrDefault(e => e.Service == service && e.Target == target);
        if (entry is null)
            return $"The compose file doesn't spell out this mount of {service} (it comes from a variable, extends: or another file): change it by hand.";
        if (!entry.IsBind)
            return $"The compose file doesn't mount a host folder at {target} of {service} any more.";
        if (entry.BindOptions)
            return $"The mount of {service} at {target} has bind: options, which a volume can't take: change it by hand.";
        if (entry.SourceNode is not null && entry.TypeNode is null)
            return $"The mount of {service} at {target} has no type:.";
        return null;
    }

    /// <summary>
    /// Mounts volumes where the file mounts host folders, and declares the volumes (as the
    /// stack's own, <c>name: {}</c>) under the top-level <c>volumes:</c>. Short syntax keeps a
    /// read-only <c>ro</c>; options only bind mounts take (SELinux labels, propagation) are dropped.
    /// </summary>
    /// <exception cref="ComposeEditException">A mount isn't in the file as one that can be changed, a volume is declared already, or the top-level <c>volumes:</c> isn't a mapping.</exception>
    public static string ToVolumes(string compose, IReadOnlyList<BindToVolume> changes)
    {
        if (Root(compose) is not { } root)
            throw new ComposeEditException("The compose file isn't YAML Sockless Port can read.");
        var entries = Entries(root).ToList();
        var edits = new List<Edit>();
        foreach (var change in changes)
        {
            if (Problem(compose, change.Service, change.Target) is { } problem)
                throw new ComposeEditException(problem);
            var entry = entries.First(e => e.Service == change.Service && e.Target == change.Target);
            if (entry.SourceNode is { } sourceNode)
            {
                edits.Add(Replace(sourceNode, Render(change.Volume, entry.Flow)));
                edits.Add(Replace(entry.TypeNode!, "volume"));
            }
            else
            {
                var readOnly = entry.Mode?.Split(',').Contains("ro", StringComparer.Ordinal) == true;
                edits.Add(Replace(entry.Node, Render($"{change.Volume}:{entry.Target}{(readOnly ? ":ro" : "")}", entry.Flow)));
            }
        }

        var names = changes.Select(c => c.Volume).Distinct(StringComparer.Ordinal).ToList();
        var declared = DeclaredVolumes(compose);
        if (names.FirstOrDefault(declared.Contains) is { } taken)
            throw new ComposeEditException($"The compose file declares a volume {taken} already. Choose another name.");
        edits.Add(Declare(compose, root, "volumes", [.. names.Select(n => $"{StackAdopter.Key(n)}: {{}}")]));
        return Apply(compose, edits);
    }

    /// <summary>Adds <paramref name="entries"/> (<c>data: {}</c>) to a top-level mapping (<c>volumes:</c>, <c>networks:</c>), making it when there's none.</summary>
    internal static Edit Declare(string compose, YamlMappingNode root, string section, IReadOnlyList<string> entries)
    {
        var key = root.Children.Keys.OfType<YamlScalarNode>().FirstOrDefault(k => k.Value == section);
        if (key is null)
        {
            var lead = compose.Length == 0 || compose.EndsWith('\n') ? "" : "\n";
            return new Edit(compose.Length, compose.Length, $"{lead}{section}:\n{string.Concat(entries.Select(e => $"  {e}\n"))}");
        }
        switch (root.Children[key])
        {
            case YamlMappingNode { Style: YamlDotNet.Core.Events.MappingStyle.Flow } flow:
            {
                if (ClosingBracket(compose, (int)key.End.Index) is not { } close)
                    throw new ComposeEditException($"The top-level {section}: of the compose file is written in a way Sockless Port can't add to. Add the {section} by hand.");
                var items = string.Join(", ", entries);
                return new Edit(close, close, flow.Children.Count == 0 ? items : $", {items}");
            }
            case YamlMappingNode block when block.Children.Count > 0:
            {
                var first = (int)block.Children.Keys.First().Start.Index;
                var indent = first - (compose.LastIndexOf('\n', Math.Max(0, first - 1)) + 1);
                return InsertAfterLine(compose, key, new string(' ', Math.Max(1, indent)), entries);
            }
            case YamlScalarNode { Value: null or "" }:
                return InsertAfterLine(compose, key, "  ", entries);
            default:
                throw new ComposeEditException($"The top-level {section}: of the compose file isn't a mapping. Fix it, then try again.");
        }
    }

    /// <summary>The <c>}</c> or <c>]</c> closing the first <c>{</c> or <c>[</c> after <paramref name="from"/>, skipping quoted text; null when there's none.</summary>
    internal static int? ClosingBracket(string text, int from)
    {
        var open = text.IndexOfAny(['{', '['], from);
        if (open < 0)
            return null;
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '"' or '\'':
                    var quote = text[i];
                    for (i++; i < text.Length && text[i] != quote; i++)
                    {
                        if (quote == '"' && text[i] == '\\')
                            i++;
                    }
                    break;
                case '{' or '[':
                    depth++;
                    break;
                case '}' or ']' when --depth == 0:
                    return i;
            }
        }
        return null;
    }

    private static Edit InsertAfterLine(string compose, YamlNode key, string indent, IReadOnlyList<string> entries)
    {
        var lines = string.Concat(entries.Select(e => $"{indent}{e}\n"));
        var end = compose.IndexOf('\n', (int)key.End.Index);
        return end < 0 ? new Edit(compose.Length, compose.Length, "\n" + lines) : new Edit(end + 1, end + 1, lines);
    }

    /// <summary>A volume name Compose and the engines both take.</summary>
    public static bool IsVolumeName(string name) => VolumeName().IsMatch(name);

    /// <summary>A name for the volume made of <paramref name="hostPath"/>: its last folder's name, as far as volume names allow.</summary>
    public static string SuggestName(string hostPath)
    {
        var last = hostPath.TrimEnd('/').Split('/').LastOrDefault() ?? "";
        var name = new string([.. last.ToLowerInvariant().Select(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '-' ? ch : '-')]).Trim('-', '.', '_');
        return name.Length > 0 && IsVolumeName(name) ? name : "data";
    }

    /// <summary><paramref name="relative"/> (<c>./data</c>, <c>../x</c>) against an absolute POSIX folder, with <c>.</c> and <c>..</c> resolved.</summary>
    internal static string Combine(string folder, string relative)
    {
        var parts = new List<string>();
        foreach (var part in $"{folder}/{relative}".Split('/'))
        {
            if (part is "" or ".")
                continue;
            if (part == "..")
            {
                if (parts.Count > 0)
                    parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return "/" + string.Join('/', parts);
    }

    /// <summary>Plain when the value can't be mistaken for anything else in YAML; double-quoted otherwise, and always inside <c>[…]</c> or <c>{…}</c>.</summary>
    internal static string Render(string value, bool flow = false) =>
        !flow && PlainSafe().IsMatch(value) && !char.IsAsciiDigit(value[0]) && value.ToLowerInvariant() is not ("true" or "false" or "null" or "yes" or "no" or "on" or "off" or "~")
            ? value
            : StackAdopter.Quote(value);

    internal static YamlNode? Child(YamlMappingNode mapping, string key) =>
        mapping.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private static Edit Replace(YamlNode node, string text) => new((int)node.Start.Index, (int)node.End.Index, text);

    internal static string Apply(string text, IEnumerable<Edit> edits)
    {
        var builder = new StringBuilder(text);
        var last = int.MaxValue;
        // From the end, so earlier positions stay right. Overlapping edits would be a bug here.
        foreach (var edit in edits.OrderByDescending(e => e.Start).ThenByDescending(e => e.End))
        {
            if (edit.End > last)
                throw new InvalidOperationException("Overlapping edits of the compose file.");
            builder.Remove(edit.Start, edit.End - edit.Start).Insert(edit.Start, edit.Text);
            last = edit.Start;
        }
        return builder.ToString();
    }

    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9_.-]*$")]
    private static partial Regex VolumeName();

    // Paths and names: starts with a letter, digit, / . or _, and has nothing YAML reads specially.
    [GeneratedRegex(@"^[A-Za-z0-9/._~][A-Za-z0-9/._~@+:,=-]*$")]
    private static partial Regex PlainSafe();
}
