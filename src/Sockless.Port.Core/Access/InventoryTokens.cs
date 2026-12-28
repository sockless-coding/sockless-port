using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Port.Data;

namespace Sockless.Port.Access;

/// <summary>Lets another program read which containers run where. Only a hash of the token is kept.</summary>
public sealed class InventoryToken
{
    public const int MaxName = 60;

    public int Id { get; set; }

    /// <summary>Which program it's for, as the person who made it wrote it.</summary>
    public required string Name { get; set; }

    /// <summary>SHA-256 as hex. The token is 256 random bits, so it needs no slow hash.</summary>
    public required string Hash { get; set; }

    public required string CreatedBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>To the minute, so reading doesn't write to the database each time.</summary>
    public DateTimeOffset? LastUsedAt { get; set; }
}

/// <summary>The token can't be made; the message says why.</summary>
public sealed class InventoryTokenRejectedException(string message) : Exception(message);

public sealed class InventoryTokens(IServiceScopeFactory scopes, TimeProvider time)
{
    /// <summary>Makes a token recognisable, and different from a stack's (<c>spt_</c>).</summary>
    public const string Prefix = "spi_";

    public const int Max = 10;

    private static readonly int Length = Prefix.Length + 64;

    public async Task<IReadOnlyList<InventoryToken>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PortDbContext>().InventoryTokens.AsNoTracking().OrderBy(t => t.Id).ToListAsync(cancellationToken);
    }

    /// <returns>The token itself, which can't be shown again.</returns>
    /// <exception cref="InventoryTokenRejectedException">The name is missing, too long or taken, or there are too many tokens.</exception>
    public async Task<string> CreateAsync(string? name, string createdBy, CancellationToken cancellationToken = default)
    {
        name = name?.Trim() ?? "";
        if (name.Length is 0 or > InventoryToken.MaxName)
            throw new InventoryTokenRejectedException($"Enter a name of at most {InventoryToken.MaxName} characters.");

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PortDbContext>();
        var existing = await db.InventoryTokens.Select(t => t.Name).ToListAsync(cancellationToken);
        if (existing.Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new InventoryTokenRejectedException($"There already is a token named {name}.");
        if (existing.Count >= Max)
            throw new InventoryTokenRejectedException($"There can be at most {Max} tokens. Remove one that isn't used.");

        var token = Prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        db.InventoryTokens.Add(new InventoryToken { Name = name, Hash = Hash(token), CreatedBy = createdBy, CreatedAt = time.GetUtcNow() });
        await db.SaveChangesAsync(cancellationToken);
        return token;
    }

    /// <returns>The removed token's name, or null when there is no such token.</returns>
    public async Task<string?> RemoveAsync(int tokenId, CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PortDbContext>();
        if (await db.InventoryTokens.FirstOrDefaultAsync(t => t.Id == tokenId, cancellationToken) is not { } token)
            return null;
        db.InventoryTokens.Remove(token);
        await db.SaveChangesAsync(cancellationToken);
        return token.Name;
    }

    public async Task<bool> IsValidAsync(string? token, CancellationToken cancellationToken = default)
    {
        if (token is null || token.Length != Length || !token.StartsWith(Prefix, StringComparison.Ordinal))
            return false;

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PortDbContext>();
        // Looked up by its hash, so how long that takes says nothing about the token.
        var hash = Hash(token);
        if (await db.InventoryTokens.AsNoTracking().FirstOrDefaultAsync(t => t.Hash == hash, cancellationToken) is not { } found)
            return false;

        var now = time.GetUtcNow();
        if (found.LastUsedAt is not { } last || now - last >= TimeSpan.FromMinutes(1))
            await db.InventoryTokens.Where(t => t.Id == found.Id).ExecuteUpdateAsync(set => set.SetProperty(t => t.LastUsedAt, now), cancellationToken);
        return true;
    }

    private static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
