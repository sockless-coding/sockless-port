using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.SignalR;
using Sockless.Port.Containers;
using Sockless.Port.Docker;
using Sockless.Port.Docker.Models;
using Sockless.Port.Docker.Streams;

namespace Sockless.Port.Web.Hubs;

/// <summary>
/// Interactive shells (exec with a TTY) bridged to browsers. A session belongs to the user who
/// opened it and is shown by one SignalR connection at a time. When that connection drops (a page
/// reload, a network hiccup) the shell goes on for <see cref="DetachedGrace"/>, so the same user
/// can pick it up again from a new connection; the last of its output is kept for that.
/// </summary>
public sealed partial class TerminalSessions(IHubContext<EngineHub> hub, ILogger<TerminalSessions> logger)
{
    /// <summary>Open shells per user, in all their browsers; more is almost certainly a runaway script.</summary>
    internal const int MaxPerUser = 16;

    /// <summary>Characters of output kept for a browser that comes back.</summary>
    internal const int MaxBacklog = 256 * 1024;

    /// <summary>How long a shell nobody is connected to goes on.</summary>
    internal TimeSpan DetachedGrace { get; init; } = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan InterruptPause = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan EndPatience = TimeSpan.FromSeconds(2);

    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);

    /// <summary>What a browser needs to show a session it comes back to.</summary>
    /// <param name="Output">The last of the output, raw.</param>
    /// <param name="Columns">The size that output was written for.</param>
    public sealed record Attached(string Output, int Columns, int Rows);

    public async Task<string> OpenAsync(string connectionId, string userId, int endpointId, DockerClient client, string containerId,
        string command, string? user, int columns, int rows, CancellationToken cancellationToken)
    {
        if (_sessions.Values.Count(s => s.UserId == userId) >= MaxPerUser)
            throw new HubException($"End a console first: at most {MaxPerUser} can be open at once.");

        var cmd = ContainerSpecBuilder.ShellWords(command);
        if (cmd.Count == 0)
            throw new HubException("Enter a command to run, e.g. /bin/sh.");

        var execId = await client.CreateExecAsync(containerId, new ExecCreateRequest
        {
            Cmd = cmd,
            Env = ["TERM=xterm-256color", "COLORTERM=truecolor"],
            User = string.IsNullOrWhiteSpace(user) ? null : user.Trim(),
        }, cancellationToken);
        var exec = await client.StartExecAsync(execId, cancellationToken);
        await TryResizeAsync(client, execId, columns, rows);

        var sessionId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        var session = new Session(client, exec, userId, endpointId, connectionId, columns, rows);
        _sessions[sessionId] = session;
        session.Pump = Task.Run(() => PumpAsync(sessionId, session), CancellationToken.None);
        LogOpened(logger, containerId, string.Join(' ', cmd));
        // Dropped while the shell was starting: the disconnect came too early to find this session.
        if (cancellationToken.IsCancellationRequested)
            DetachAll(connectionId);
        return sessionId;
    }

    /// <summary>The endpoint of a session of this user; null when there is none (any more).</summary>
    public int? EndpointOf(string sessionId, string userId) =>
        _sessions.TryGetValue(sessionId, out var session) && session.UserId == userId ? session.EndpointId : null;

    /// <summary>
    /// Shows a session through another connection of its user. A connection that still showed it
    /// (a duplicated tab) loses it, and is told with <c>terminalMoved</c>.
    /// </summary>
    /// <returns>Null when the user has no such session (any more).</returns>
    public async Task<Attached?> AttachAsync(string connectionId, string userId, string sessionId, CancellationToken cancellationToken)
    {
        if (!_sessions.TryGetValue(sessionId, out var session) || session.UserId != userId)
            return null;
        if (session.Attach(connectionId, out var previous) is not { } attached)
            return null;
        if (cancellationToken.IsCancellationRequested)
            DetachAll(connectionId);
        if (previous is not null && previous != connectionId)
            await hub.Clients.Client(previous).SendAsync("terminalMoved", sessionId, CancellationToken.None);
        return attached;
    }

    public async Task InputAsync(string connectionId, string sessionId, string data)
    {
        if (Shown(connectionId, sessionId) is not { } session || data.Length == 0)
            return;
        await WriteAsync(session, data);
    }

    public Task ResizeAsync(string connectionId, string sessionId, int columns, int rows)
    {
        if (Shown(connectionId, sessionId) is not { } session)
            return Task.CompletedTask;
        session.Resized(columns, rows);
        return TryResizeAsync(session.Client, session.Exec.ExecId, columns, rows);
    }

    /// <summary>Ends a session, and what runs in it. Returns at once; the shell gets a moment to go.</summary>
    public void Close(string connectionId, string sessionId)
    {
        if (Shown(connectionId, sessionId) is not null)
            _ = EndAsync(sessionId, interrupt: true);
    }

    /// <summary>The connection dropped: its sessions wait for their user to come back, then end.</summary>
    public void DetachAll(string connectionId)
    {
        foreach (var (sessionId, session) in _sessions)
        {
            if (session.Detach(connectionId) is { } detachment)
                _ = ExpireAsync(sessionId, session, detachment);
        }
    }

    private async Task ExpireAsync(string sessionId, Session session, int detachment)
    {
        await Task.Delay(DetachedGrace);
        // Not interrupted: a program someone left running finishes, and the shell goes after it.
        if (session.EndIfStillDetached(detachment))
            await EndAsync(sessionId, interrupt: false);
    }

    private Session? Shown(string connectionId, string sessionId) =>
        _sessions.TryGetValue(sessionId, out var session) && session.ConnectionId == connectionId ? session : null;

    /// <summary>
    /// The engine leaves an exec running when its connection closes, and has no call to end one. So
    /// say goodbye as a person would: Ctrl+C for what runs in the shell, Ctrl+D for the shell itself.
    /// </summary>
    private async Task EndAsync(string sessionId, bool interrupt)
    {
        if (!_sessions.TryRemove(sessionId, out var session))
            return;
        try
        {
            if (interrupt)
            {
                await WriteAsync(session, "\u0003");
                // The terminal drops input that's waiting when it gets a Ctrl+C.
                await Task.Delay(InterruptPause);
            }
            await WriteAsync(session, "\u0004");
            await session.Pump.WaitAsync(EndPatience);
        }
        catch (TimeoutException)
        {
            // Something ignores both; it's on its own from here.
        }
        await session.Exec.DisposeAsync();
    }

    private static async Task WriteAsync(Session session, string data)
    {
        await session.Gate.WaitAsync();
        try
        {
            await session.Exec.Stream.WriteAsync(Encoding.UTF8.GetBytes(data));
            await session.Exec.Stream.FlushAsync();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The shell has gone; the pump reports the exit.
        }
        finally
        {
            session.Gate.Release();
        }
    }

    /// <summary>Copies terminal output to the browser until the shell exits or the session closes.</summary>
    private async Task PumpAsync(string sessionId, Session session)
    {
        var decoder = Encoding.UTF8.GetDecoder();
        var bytes = new byte[16 * 1024];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        try
        {
            int read;
            while ((read = await session.Exec.Stream.ReadAsync(bytes)) > 0)
            {
                // The decoder keeps a multi-byte character split across reads for the next one.
                var count = decoder.GetChars(bytes, 0, read, chars, 0, flush: false);
                if (count == 0)
                    continue;
                var text = new string(chars, 0, count);
                if (session.Record(text) is { } connection)
                    await hub.Clients.Client(connection).SendAsync("terminalOutput", sessionId, text);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Closed by the browser, or the connection to the engine dropped.
        }

        int? exitCode = null;
        try
        {
            exitCode = (await session.Client.InspectExecAsync(session.Exec.ExecId)).ExitCode;
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or ObjectDisposedException or TaskCanceledException)
        {
        }

        if (_sessions.TryRemove(sessionId, out _))
            await session.Exec.DisposeAsync();
        if (session.End() is { } shownBy)
            await hub.Clients.Client(shownBy).SendAsync("terminalExit", sessionId, exitCode);
    }

    private static async Task TryResizeAsync(DockerClient client, string execId, int columns, int rows)
    {
        if (columns is < 2 or > 1000 || rows is < 2 or > 1000)
            return;
        try
        {
            await client.ResizeExecAsync(execId, rows, columns);
        }
        catch (Exception ex) when (ex is DockerApiException or HttpRequestException or IOException or TaskCanceledException)
        {
            // Resizing a shell that just exited fails; that's fine.
        }
    }

    /// <summary>Its connection and backlog change together, so a browser that comes back misses no output and gets none twice.</summary>
    private sealed class Session(DockerClient client, ExecSession exec, string userId, int endpointId, string connectionId, int columns, int rows)
    {
        private readonly Lock _lock = new();
        private readonly StringBuilder _backlog = new();
        private string? _connectionId = connectionId;
        private int _columns = columns;
        private int _rows = rows;
        private int _detachments;
        private bool _ended;

        public DockerClient Client { get; } = client;
        public ExecSession Exec { get; } = exec;
        public string UserId { get; } = userId;
        public int EndpointId { get; } = endpointId;
        public SemaphoreSlim Gate { get; } = new(1, 1);

        /// <summary>Copies its output; ends when the shell does.</summary>
        public Task Pump { get; set; } = Task.CompletedTask;

        /// <summary>The connection showing it; null while its user is away.</summary>
        public string? ConnectionId
        {
            get
            {
                lock (_lock)
                    return _connectionId;
            }
        }

        /// <summary>Keeps output for later.</summary>
        /// <returns>The connection to send it to now, if any.</returns>
        public string? Record(string text)
        {
            lock (_lock)
            {
                _backlog.Append(text);
                // Trimmed in steps, not on every read.
                if (_backlog.Length > MaxBacklog * 2)
                    Trim();
                return _connectionId;
            }
        }

        public Attached? Attach(string connectionId, out string? previous)
        {
            lock (_lock)
            {
                previous = _connectionId;
                if (_ended)
                    return null;
                _connectionId = connectionId;
                Trim();
                return new Attached(_backlog.ToString(), _columns, _rows);
            }
        }

        /// <returns>Which detachment this is, or null when another connection shows the session.</returns>
        public int? Detach(string connectionId)
        {
            lock (_lock)
            {
                if (_connectionId != connectionId)
                    return null;
                _connectionId = null;
                return ++_detachments;
            }
        }

        public bool EndIfStillDetached(int detachment)
        {
            lock (_lock)
            {
                if (_connectionId is not null || _detachments != detachment)
                    return false;
                _ended = true;
                return true;
            }
        }

        /// <returns>The connection to tell, if any.</returns>
        public string? End()
        {
            lock (_lock)
            {
                _ended = true;
                return _connectionId;
            }
        }

        public void Resized(int columns, int rows)
        {
            lock (_lock)
                (_columns, _rows) = (columns, rows);
        }

        private void Trim()
        {
            var excess = _backlog.Length - MaxBacklog;
            if (excess <= 0)
                return;
            // From a line start where there is one nearby, so it doesn't begin inside an escape sequence.
            var tail = _backlog.ToString(excess, _backlog.Length - excess);
            var line = tail.AsSpan(0, Math.Min(tail.Length, 4096)).IndexOf('\n');
            _backlog.Clear().Append(tail.AsSpan(line + 1));
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Terminal opened in container {ContainerId}: {Command}")]
    private static partial void LogOpened(ILogger logger, string containerId, string command);
}
