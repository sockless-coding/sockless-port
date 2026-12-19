using Sockless.Port.Audit;
using Sockless.Port.Docker.Models;
using Sockless.Port.Engines;
using Sockless.Port.Images;
using Sockless.Port.Stacks;

namespace Sockless.Port.Web.Infrastructure;

/// <summary>
/// The API for other programs, such as Sockless Gate: <c>GET /api/stack</c> for a stack's status, and
/// <c>POST /api/stack/update</c> and <c>/api/stack/restart</c>. The token in the <c>Authorization</c>
/// header decides which stack, so a call can't name another one, or say what to run. There's no
/// session, and so nothing for antiforgery to protect. Starting something is audited with the
/// token's name, and so are calls with a wrong token. Rate-limited per client address.
/// </summary>
public static class StackApi
{
    public const string Path = "/api/stack";
    public const string RateLimitPolicy = "stack-api";

    /// <summary>Calls per client address per minute.</summary>
    public const int PerMinute = 60;

    /// <param name="Deployed">When it was last deployed from here; null if it never was.</param>
    /// <param name="Problem">Why the services aren't known, or null.</param>
    /// <param name="CanOperate">Whether this token may update and restart.</param>
    public sealed record Status(string Name, string Endpoint, string State, DateTimeOffset? Deployed, string? Problem, bool CanOperate, IReadOnlyList<Service> Services, Job? LastJob);

    /// <param name="UpdateAvailable">From the last update check; null when the image wasn't checked.</param>
    public sealed record Service(string Name, string? Image, int Running, int Containers, bool? UpdateAvailable);

    /// <param name="Status">running, succeeded, failed or canceled.</param>
    public sealed record Job(string Operation, string Status, string? Message, DateTimeOffset Started, DateTimeOffset? Finished);

    public sealed record Error(string Message);

    public static void MapStackApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup(Path).AllowAnonymous().DisableAntiforgery().RequireRateLimiting(RateLimitPolicy);
        api.MapGet("", GetAsync);
        api.MapPost("update", (HttpContext context, EngineConnections connections, StackJobs jobs) => StartAsync(context, connections, jobs, StackOperation.Update));
        api.MapPost("restart", (HttpContext context, EngineConnections connections, StackJobs jobs) => StartAsync(context, connections, jobs, StackOperation.Restart));
    }

    private static async Task<IResult> GetAsync(HttpContext context, EngineConnections connections, StackJobs jobs, ImageUpdates updates)
    {
        if (await AuthenticateAsync(context) is not { } caller)
            return Unauthorized();
        var (stack, token) = caller;
        var cancellationToken = context.RequestAborted;
        context.Response.Headers.CacheControl = "no-store";

        var connection = connections.Get(stack.EndpointId);
        var project = ComposeProject.Empty(stack.Name);
        string? problem = null;
        if (connection?.Client is not { } client)
            problem = "The engine is offline.";
        else if (stack.Kind == StackKind.Swarm)
            problem = "The status of swarm stacks isn't available here.";
        else
        {
            try
            {
                project = await StackPageModel.LoadProjectAsync(client, stack.Name, cancellationToken);
            }
            catch (Exception ex) when (EngineFailures.IsFailure(ex, cancellationToken))
            {
                problem = EngineFailures.Describe(ex, connection);
            }
        }

        return Results.Json(new Status(stack.Name, connection?.Name ?? "", problem is null ? project.State.ToString().ToLowerInvariant() : "unknown",
            stack.DeployedAt, problem, token.CanOperate,
            [.. project.Services.Select(s => new Service(s.Name, s.Image, s.Running, s.Containers.Count, UpdateAvailable(updates, stack.EndpointId, s.Containers)))],
            jobs.Latest(stack.EndpointId, stack.Name) is { } job ? Describe(job) : null));
    }

    private static async Task<IResult> StartAsync(HttpContext context, EngineConnections connections, StackJobs jobs, StackOperation operation)
    {
        if (await AuthenticateAsync(context) is not { } caller)
            return Unauthorized();
        var (stack, token) = caller;
        var connection = connections.Get(stack.EndpointId);
        Task AuditAsync(AuditOutcome outcome, string? detail) => WriteAuditAsync(context, $"token {token.Name}", $"Stacks: {operation.ToString().ToLowerInvariant()}", outcome, detail, stack, connection);

        if (!token.CanOperate)
        {
            await AuditAsync(AuditOutcome.Denied, "The token may only read.");
            return Results.Json(new Error("This token may only read the stack's status."), statusCode: StatusCodes.Status403Forbidden);
        }
        if (connection is null)
            return Results.Json(new Error("The stack's endpoint no longer exists."), statusCode: StatusCodes.Status409Conflict);

        try
        {
            var job = await jobs.StartAsync(connection, stack.Name, operation);
            await AuditAsync(AuditOutcome.Succeeded, null);
            return Results.Json(Describe(job), statusCode: StatusCodes.Status202Accepted);
        }
        catch (StackJobRejectedException ex)
        {
            await AuditAsync(AuditOutcome.Failed, ex.Message);
            return Results.Json(new Error(ex.Message), statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<(StackDefinition Stack, StackToken Token)?> AuthenticateAsync(HttpContext context)
    {
        const string scheme = "Bearer ";
        var header = context.Request.Headers.Authorization.ToString();
        var token = header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? header[scheme.Length..].Trim() : null;
        var found = await context.RequestServices.GetRequiredService<StackTokens>().FindAsync(token, context.RequestAborted);
        if (found is null)
            await WriteAuditAsync(context, "anonymous", "Stacks: API", AuditOutcome.Denied, "The call didn't carry a valid token.", null, null);
        return found;
    }

    private static Task WriteAuditAsync(HttpContext context, string user, string action, AuditOutcome outcome, string? detail, StackDefinition? stack, EngineConnection? connection) =>
        context.RequestServices.GetRequiredService<AuditLog>().WriteAsync(new AuditRecord(
            null, user, action, stack?.Name, stack?.EndpointId, connection?.Name, outcome, detail, context.Connection.RemoteIpAddress?.ToString()));

    private static IResult Unauthorized() => Results.Json(new Error("The token is missing or wrong."), statusCode: StatusCodes.Status401Unauthorized);

    private static bool? UpdateAvailable(ImageUpdates updates, int endpointId, IReadOnlyList<ContainerSummary> containers)
    {
        var known = containers.Select(c => updates.ForContainer(endpointId, c)).OfType<UpdateStatus>().ToList();
        return known.Count == 0 ? null : known.Exists(u => u is UpdateAvailable);
    }

    private static Job Describe(StackJob job)
    {
        var (status, message) = job.Status switch
        {
            StackJobRunning => ("running", null),
            StackJobSucceeded done => ("succeeded", done.Message),
            StackJobFailed failed => ("failed", failed.Error),
            StackJobCanceled => ("canceled", (string?)null),
        };
        return new Job(job.Operation.ToString().ToLowerInvariant(), status, message, job.StartedAt, job.FinishedAt);
    }
}
