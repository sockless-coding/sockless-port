using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Port.Data;

namespace Sockless.Port.Stacks;

/// <summary>Lets another program use the API for one stack. Only a hash of the token is kept.</summary>
public sealed class StackToken
{
    public const int MaxName = 60;

    public int Id { get; set; }

    public int StackId { get; set; }

    /// <summary>Which program it's for, as the person who made it wrote it.</summary>
    public required string Name { get; set; }

    /// <summary>SHA-256 as hex. The token is 256 random bits, so it needs no slow hash.</summary>
    public required string Hash { get; set; }

    /// <summary>May update and restart the stack, not only read its status.</summary>
    public bool CanOperate { get; set; }

    public required string CreatedBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>To the minute, so reading a status doesn't write to the database each time.</summary>
    public DateTimeOffset? LastUsedAt { get; set; }
}

public sealed class StackTokens(IServiceScopeFactory scopes, TimeProvider time)
{
    /// <summary>Makes a token recognisable, also for tools that look for leaked secrets.</summary>
    public const string Prefix = "spt_";

    public const int MaxPerStack = 10;

    private static readonly int Length = Prefix.Length + 64;

    public async Task<IReadOnlyList<StackToken>> ListAsync(int stackId, CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PortDbContext>();
        return await db.StackTokens.AsNoTracking().Where(t => t.StackId == stackId).OrderBy(t => t.Id).ToListAsync(cancellationToken);
    }

    /// <returns>The token itself, which can't be shown again.</returns>
    /// <exception cref="StackRejectedException">The name is missing, too long or taken, or the stack has too many tokens.</exception>
    public async Task<string> CreateAsync(int stackId, string? name, bool canOperate, string createdBy, CancellationToken cancellationToken = default)
    {
        name = name?.Trim() ?? "";
        if (name.Length is 0 or > StackToken.MaxName)
            throw new StackRejectedException($"Enter a name of at most {StackToken.MaxName} characters.");

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PortDbContext>();
        var existing = await db.StackTokens.Where(t => t.StackId == stackId).Select(t => t.Name).ToListAsync(cancellationToken);
        if (existing.Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new StackRejectedException($"This stack already has a token named {name}.");
        if (existing.Count >= MaxPerStack)
            throw new StackRejectedException($"A stack can have at most {MaxPerStack} tokens. Remove one that isn't used.");

        var token = Prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        db.StackTokens.Add(new StackToken { StackId = stackId, Name = name, Hash = Hash(token), CanOperate = canOperate, CreatedBy = createdBy, CreatedAt = time.GetUtcNow() });
        await db.SaveChangesAsync(cancellationToken);
        return token;
    }

    /// <returns>The removed token's name, or null when the stack has no such token.</returns>
    public async Task<string?> RemoveAsync(int stackId, int tokenId, CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PortDbContext>();
        if (await db.StackTokens.FirstOrDefaultAsync(t => t.Id == tokenId && t.StackId == stackId, cancellationToken) is not { } token)
            return null;
        db.StackTokens.Remove(token);
        await db.SaveChangesAsync(cancellationToken);
        return token.Name;
    }

    /// <summary>The stack a token is for, or null when it isn't a valid one.</summary>
    public async Task<(StackDefinition Stack, StackToken Token)?> FindAsync(string? token, CancellationToken cancellationToken = default)
    {
        if (token is null || token.Length != Length || !token.StartsWith(Prefix, StringComparison.Ordinal))
            return null;

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PortDbContext>();
        // Looked up by its hash, so how long that takes says nothing about the token.
        var hash = Hash(token);
        if (await db.StackTokens.FirstOrDefaultAsync(t => t.Hash == hash, cancellationToken) is not { } found)
            return null;
        var stack = await db.Stacks.AsNoTracking().FirstAsync(s => s.Id == found.StackId, cancellationToken);

        var now = time.GetUtcNow();
        if (found.LastUsedAt is not { } last || now - last >= TimeSpan.FromMinutes(1))
        {
            // Not through the tracked entity: the token may be removed at this moment, which isn't an error.
            await db.StackTokens.Where(t => t.Id == found.Id).ExecuteUpdateAsync(set => set.SetProperty(t => t.LastUsedAt, now), cancellationToken);
        }
        return (stack, found);
    }

    private static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
