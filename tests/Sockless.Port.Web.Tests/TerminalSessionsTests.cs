using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Sockless.Port.Docker;
using Sockless.Port.Web.Hubs;

namespace Sockless.Port.Web.Tests;

/// <summary>Consoles outlive the connection that shows them, for their own user only, and not for long.</summary>
public sealed partial class TerminalSessionsTests : IAsyncLifetime
{
    private readonly EchoEngine _engine = new();
    private readonly RecordingHub _hub = new();
    private DockerClient _client = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() =>
        _client = await DockerClient.ConnectAsync(new TcpAddress("127.0.0.1", _engine.Port), cancellationToken: Ct);

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        _engine.Dispose();
        return ValueTask.CompletedTask;
    }

    private TerminalSessions Sessions(TimeSpan? grace = null) =>
        new(_hub, NullLogger<TerminalSessions>.Instance) { DetachedGrace = grace ?? TimeSpan.FromMinutes(1) };

    private Task<string> OpenAsync(TerminalSessions sessions, string connection = "c1", string user = "ann") =>
        sessions.OpenAsync(connection, user, 1, _client, "web", "/bin/sh", null, 80, 24, Ct);

    [Fact]
    public async Task A_new_connection_gets_the_earlier_output_and_carries_on()
    {
        var sessions = Sessions();
        var id = await OpenAsync(sessions);
        await sessions.InputAsync("c1", id, "one;");
        await _hub.WaitForOutputAsync("c1", id, "one;");
        await sessions.ResizeAsync("c1", id, 100, 30);

        sessions.DetachAll("c1");
        var attached = await sessions.AttachAsync("c2", "ann", id, Ct);

        Assert.Equal(new TerminalSessions.Attached("one;", 100, 30), attached);
        await sessions.InputAsync("c2", id, "two;");
        await _hub.WaitForOutputAsync("c2", id, "two;");
        Assert.Equal("one;", _hub.Output("c1", id));
    }

    [Fact]
    public async Task Another_user_cannot_see_or_take_a_console()
    {
        var sessions = Sessions();
        var id = await OpenAsync(sessions);

        Assert.Equal(1, sessions.EndpointOf(id, "ann"));
        Assert.Null(sessions.EndpointOf(id, "bob"));
        Assert.Null(await sessions.AttachAsync("c2", "bob", id, Ct));

        // Nor can a connection that doesn't show it type into it or end it.
        await sessions.InputAsync("c2", id, "no;");
        sessions.Close("c2", id);
        await sessions.InputAsync("c1", id, "yes;");
        await _hub.WaitForOutputAsync("c1", id, "yes;");
        Assert.Equal("yes;", _hub.Output("c1", id));
    }

    [Fact]
    public async Task A_console_nobody_returns_to_ends()
    {
        var sessions = Sessions(TimeSpan.FromMilliseconds(100));
        var id = await OpenAsync(sessions);

        sessions.DetachAll("c1");

        await WaitUntilAsync(() => sessions.EndpointOf(id, "ann") is null);
        Assert.Null(await sessions.AttachAsync("c2", "ann", id, Ct));
        await WaitUntilAsync(() => _engine.ClosedExecs == 1);
    }

    [Fact]
    public async Task Returning_in_time_keeps_it_even_when_the_old_connection_drops_later()
    {
        var sessions = Sessions(TimeSpan.FromMilliseconds(300));
        var id = await OpenAsync(sessions);

        sessions.DetachAll("c1");
        Assert.NotNull(await sessions.AttachAsync("c2", "ann", id, Ct));
        sessions.DetachAll("c1");
        await Task.Delay(600, Ct);

        Assert.Equal(1, sessions.EndpointOf(id, "ann"));
    }

    [Fact]
    public async Task Showing_it_in_a_second_tab_tells_the_first()
    {
        var sessions = Sessions();
        var id = await OpenAsync(sessions);

        Assert.NotNull(await sessions.AttachAsync("c2", "ann", id, Ct));

        Assert.Contains(_hub.Messages, m => m.Connection == "c1" && m.Method == "terminalMoved" && (string?)m.Arguments[0] == id);
    }

    [Fact]
    public async Task Closing_ends_the_shell()
    {
        var sessions = Sessions();
        var id = await OpenAsync(sessions);

        sessions.Close("c1", id);

        Assert.Null(sessions.EndpointOf(id, "ann"));
        // Ctrl+C, then Ctrl+D: the engine doesn't end an exec when its connection closes.
        await _hub.WaitForOutputAsync("c1", id, "\u0003\u0004");
        await WaitUntilAsync(() => _engine.ClosedExecs == 1);
    }

    [Fact]
    public async Task The_kept_output_is_bounded_and_starts_at_a_line()
    {
        var sessions = Sessions();
        var id = await OpenAsync(sessions);
        var line = new string('x', 99) + "\n";
        var sent = string.Concat(Enumerable.Repeat(line, TerminalSessions.MaxBacklog * 3 / line.Length));
        await sessions.InputAsync("c1", id, sent + "end");
        await WaitUntilAsync(() => _hub.Output("c1", id).EndsWith("end", StringComparison.Ordinal));

        var attached = await sessions.AttachAsync("c2", "ann", id, Ct);

        Assert.InRange(attached!.Output.Length, TerminalSessions.MaxBacklog - line.Length, TerminalSessions.MaxBacklog);
        Assert.StartsWith(line, attached.Output);
        Assert.EndsWith("end", attached.Output);
    }

    [Fact]
    public async Task Each_user_has_a_limit()
    {
        var sessions = Sessions();
        for (var i = 0; i < TerminalSessions.MaxPerUser; i++)
            await OpenAsync(sessions, "c" + i);

        await Assert.ThrowsAsync<HubException>(() => OpenAsync(sessions, "another"));
        await OpenAsync(sessions, "bobs", "bob");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out.");
            await Task.Delay(20, Ct);
        }
    }

    /// <summary>What was sent to which connection.</summary>
    private sealed class RecordingHub : IHubContext<EngineHub>, IHubClients
    {
        public ConcurrentQueue<(string Connection, string Method, object?[] Arguments)> Messages { get; } = new();

        public string Output(string connection, string session) =>
            string.Concat(Messages.Where(m => m.Connection == connection && m.Method == "terminalOutput" && (string?)m.Arguments[0] == session).Select(m => m.Arguments[1]));

        public Task WaitForOutputAsync(string connection, string session, string text) =>
            WaitUntilAsync(() => Output(connection, session).Contains(text, StringComparison.Ordinal));

        public IHubClients Clients => this;
        public IGroupManager Groups => throw new NotSupportedException();
        public IClientProxy Client(string connectionId) => new Proxy(this, connectionId);
        public IClientProxy All => throw new NotSupportedException();
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        IClientProxy IHubClients<IClientProxy>.Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IClientProxy Group(string groupName) => throw new NotSupportedException();
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        IClientProxy IHubClients<IClientProxy>.Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public IClientProxy User(string userId) => throw new NotSupportedException();
        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();

        private sealed class Proxy(RecordingHub hub, string connection) : IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                hub.Messages.Enqueue((connection, method, args));
                return Task.CompletedTask;
            }
        }
    }

    /// <summary>Just enough of an engine: every exec echoes its input until its connection closes.</summary>
    private sealed partial class EchoEngine : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private int _closedExecs;

        public EchoEngine()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptAsync();
        }

        public int Port { get; }
        public int ClosedExecs => Volatile.Read(ref _closedExecs);

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                    _ = ServeAsync(await _listener.AcceptTcpClientAsync());
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
            }
        }

        private async Task ServeAsync(TcpClient tcp)
        {
            using var _ = tcp;
            var stream = tcp.GetStream();
            try
            {
                while (await ReadHeadAsync(stream) is { } head)
                {
                    if (ContentLength().Match(head) is { Success: true } length)
                        await stream.ReadExactlyAsync(new byte[int.Parse(length.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)]);
                    else if (head.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                        await ReadUntilAsync(stream, "0\r\n\r\n");

                    var target = head.Split(' ')[1];
                    if (target.EndsWith("/start", StringComparison.Ordinal))
                    {
                        await stream.WriteAsync("HTTP/1.1 101 UPGRADED\r\nConnection: Upgrade\r\nUpgrade: tcp\r\n\r\n"u8.ToArray());
                        try
                        {
                            await stream.CopyToAsync(stream);
                        }
                        finally
                        {
                            Interlocked.Increment(ref _closedExecs);
                        }
                        return;
                    }
                    var body = target == "/version" ? """{"Version":"29.0.0","ApiVersion":"1.51","Os":"linux","Arch":"amd64"}"""
                        : target.EndsWith("/json", StringComparison.Ordinal) ? """{"ID":"e1","Running":false,"ExitCode":0}"""
                        : """{"Id":"e1"}""";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n{body}"));
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
        }

        private static Task<string?> ReadHeadAsync(NetworkStream stream) => ReadUntilAsync(stream, "\r\n\r\n");

        private static async Task<string?> ReadUntilAsync(NetworkStream stream, string end)
        {
            var text = new StringBuilder();
            var one = new byte[1];
            while (await stream.ReadAsync(one) > 0)
            {
                text.Append((char)one[0]);
                if (one[0] == end[^1] && text.Length >= end.Length && text.ToString(text.Length - end.Length, end.Length) == end)
                    return text.ToString();
            }
            return null;
        }

        [GeneratedRegex(@"Content-Length:\s*(\d+)", RegexOptions.IgnoreCase)]
        private static partial Regex ContentLength();

        public void Dispose() => _listener.Dispose();
    }
}
