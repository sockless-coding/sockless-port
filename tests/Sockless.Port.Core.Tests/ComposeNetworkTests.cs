using Sockless.Port.Docker.Models;
using Sockless.Port.Stacks;

namespace Sockless.Port.Core.Tests;

/// <summary>Changing a service's networks in a compose file's text.</summary>
public sealed class ComposeNetworkTests
{
    private static NetworkSummary Net(string name, string? stack = null, string? key = null) => new()
    {
        Id = name + "-id",
        Name = name,
        Labels = stack is null ? null : new Dictionary<string, string> { ["com.docker.compose.project"] = stack, ["com.docker.compose.network"] = key! },
    };

    private static readonly NetworkConnectOptions Plain = new();
    private static readonly NetworkConnectOptions Fixed = new() { Aliases = ["db", "a$b"], Ipv4Address = "10.1.0.5" };

    private static string Connect(string compose, NetworkSummary network, NetworkConnectOptions? options = null) =>
        ComposeNetworks.Connect(compose, "shop", "web", network, options ?? Plain);

    private static string Disconnect(string compose, NetworkSummary network) => ComposeNetworks.Disconnect(compose, "shop", "web", network);

    [Fact]
    public void A_service_without_networks_stays_on_the_default_one()
    {
        const string compose = "services:\n  web:\n    image: nginx # pinned later\n    ports: [\"80:80\"]\n  db:\n    image: postgres\n";
        Assert.Equal("services:\n  web:\n    image: nginx # pinned later\n    networks:\n      - default\n      - proxy\n    ports: [\"80:80\"]\n  db:\n    image: postgres\nnetworks:\n  proxy: {external: true}\n",
            Connect(compose, Net("proxy")));
        Assert.Contains("    networks:\n      default: {}\n      proxy: {aliases: [\"db\", \"a$$b\"], ipv4_address: \"10.1.0.5\"}\n", Connect(compose, Net("proxy"), Fixed), StringComparison.Ordinal);
    }

    [Fact]
    public void A_service_at_the_end_of_the_file_keeps_its_place_before_the_declaration() =>
        Assert.Equal("services:\n  web:\n    image: nginx\n    networks:\n      - default\n      - proxy\nnetworks:\n  proxy: {external: true}\n",
            Connect("services:\n  web:\n    image: nginx", Net("proxy")));

    private const string Lists =
        "services:\n  web:\n    image: nginx\n    networks:\n      - front # public\n      # the rest\n      - back\n    restart: always\n"
        + "  db:\n    image: postgres\n    networks: [back]\n"
        + "networks:\n  front: {}\n  back:\n    internal: true\n  edge:\n    external: true\n    name: proxy\n";

    [Fact]
    public void A_list_gets_one_more_under_the_name_the_file_uses() =>
        Assert.Equal(Lists.Replace("      - back\n", "      - back\n      - edge\n", StringComparison.Ordinal), Connect(Lists, Net("proxy")));

    [Fact]
    public void A_list_becomes_a_mapping_for_settings()
    {
        var result = Connect(Lists, Net("proxy"), new NetworkConnectOptions { Ipv6Address = "fd00::5" });
        Assert.Contains("    networks:\n      front: {} # public\n      # the rest\n      back: {}\n      edge: {ipv6_address: \"fd00::5\"}\n    restart: always\n", result, StringComparison.Ordinal);
    }

    [Fact]
    public void A_list_in_the_same_column_as_its_key_is_indented_as_a_mapping()
    {
        const string compose = "services:\n  web:\n    networks:\n    - a\n    - b\nnetworks:\n  a:\n  b:\n  c:\n";
        Assert.Equal("services:\n  web:\n    networks:\n      a: {}\n      b: {}\n      c: {ipv4_address: \"10.0.0.2\"}\nnetworks:\n  a:\n  b:\n  c:\n",
            Connect(compose, Net("shop_c"), new NetworkConnectOptions { Ipv4Address = "10.0.0.2" }));
    }

    [Theory]
    [InlineData("[a, \"b\"]", "[a, \"b\", c]", "[\"b\"]")]
    [InlineData("{a: {}, b: {aliases: [x]}}", "{a: {}, b: {aliases: [x]}, c: {}}", "{b: {aliases: [x]}}")]
    public void Inline_networks_are_changed_inline(string before, string connected, string disconnected)
    {
        var compose = $"services:\n  web:\n    networks: {before}\nnetworks:\n  a:\n  b:\n  c:\n";
        Assert.Equal(compose.Replace(before, connected, StringComparison.Ordinal), Connect(compose, Net("shop_c")));
        Assert.Equal(compose.Replace(before, disconnected, StringComparison.Ordinal), Disconnect(compose, Net("shop_a")));
    }

    [Fact]
    public void The_last_of_an_inline_list_goes_with_its_comma()
    {
        const string compose = "services:\n  web:\n    networks: [a, b]\nnetworks: {a: {}, b: {}}\n";
        Assert.Equal(compose.Replace("[a, b]", "[a]", StringComparison.Ordinal), Disconnect(compose, Net("shop_b")));
    }

    [Fact]
    public void Disconnecting_takes_the_entry_with_its_settings()
    {
        const string compose = "services:\n  web:\n    networks:\n      a:\n        aliases:\n          - x\n          - y\n      b:\n    image: nginx\nnetworks:\n  a:\n  b:\n";
        Assert.Equal("services:\n  web:\n    networks:\n      b:\n    image: nginx\nnetworks:\n  a:\n  b:\n", Disconnect(compose, Net("shop_a")));
        Assert.Equal("services:\n  web:\n    networks:\n      a:\n        aliases:\n          - x\n          - y\n    image: nginx\nnetworks:\n  a:\n  b:\n", Disconnect(compose, Net("shop_b")));
    }

    [Fact]
    public void Without_its_last_network_a_service_has_none_and_can_get_one_again()
    {
        const string compose = "services:\n  web:\n    networks:\n      - a\n    image: nginx\nnetworks:\n  a:\n";
        var none = Disconnect(compose, Net("shop_a"));
        Assert.Equal("services:\n  web:\n    network_mode: none\n    image: nginx\nnetworks:\n  a:\n", none);
        Assert.Equal(compose, Connect(none, Net("shop_a")));

        Assert.Equal("services:\n  web:\n    image: nginx\n    network_mode: none\n", Disconnect("services:\n  web:\n    image: nginx\n", Net("shop_default", "shop", "default")));
    }

    [Fact]
    public void What_the_file_says_already_changes_nothing()
    {
        Assert.Equal(Lists, Connect(Lists, Net("shop_back")));
        Assert.Equal(Lists, Disconnect(Lists, Net("proxy")));
        Assert.Equal(Lists, Disconnect(Lists, Net("shop_default")));
    }

    [Fact]
    public void Networks_are_found_by_composes_label_or_name()
    {
        const string compose = "services:\n  web:\n    networks: [a, b]\nnetworks:\n  a:\n    name: ${NAME}\n  b:\n    name: other\n";
        Assert.Contains("networks: [b]", Disconnect(compose, Net("from-env", "shop", "a")), StringComparison.Ordinal);
        Assert.Contains("networks: [a]", Disconnect(compose, Net("other")), StringComparison.Ordinal);
        // Without the stack's own label, whether it's "a" can't be told.
        Assert.Contains("variable", Assert.Throws<ComposeEditException>(() => Connect(compose, Net("from-env"))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_taken_key_gets_a_number_and_the_real_name()
    {
        const string compose = "services:\n  web:\n    image: nginx\nnetworks:\n  proxy: {}\n";
        Assert.EndsWith("networks:\n  proxy-2: {external: true, name: \"proxy\"}\n  proxy: {}\n", Connect(compose, Net("proxy")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("services:\n  web:\n    network_mode: host\n", "network_mode")]
    [InlineData("services:\n  web: {image: nginx}\n", "one line")]
    [InlineData("services:\n  web:\n    extends: base\n", "extends")]
    [InlineData("x-base: &base\n  image: nginx\nservices:\n  web:\n    <<: *base\n", "extends")]
    [InlineData("x-base: &base\n  image: nginx\nservices:\n  web: *base\n", "anchor")]
    [InlineData("services:\n  web:\n    networks: &nets [a]\n  db:\n    networks: *nets\nnetworks:\n  a:\n", "anchor")]
    [InlineData("services:\n  db:\n    networks: &nets [a]\n  web:\n    networks: *nets\nnetworks:\n  a:\n", "anchor")]
    [InlineData("services:\n  web:\n    networks: [\"${NET}\"]\n", "by hand")]
    [InlineData("services:\n  db:\n    image: postgres\n", "no service web")]
    [InlineData("services: [", "read")]
    public void Files_that_cant_be_changed_say_why(string compose, string reason) =>
        Assert.Contains(reason, Assert.Throws<ComposeEditException>(() => Connect(compose, Net("proxy"))).Message, StringComparison.Ordinal);

    [Fact]
    public void The_engines_own_networks_arent_written_to_a_file() =>
        Assert.Throws<ComposeEditException>(() => Connect("services:\n  web:\n    image: nginx\n", Net("bridge")));
}
