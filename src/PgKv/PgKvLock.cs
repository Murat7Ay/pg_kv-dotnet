namespace PgKv;

/// <summary>
/// A lock taken with <see cref="PgKvClient.AcquireLockAsync"/>. Disposing releases it, if it is still
/// held by this handle's token. The lock expires on its own after its TTL.
/// </summary>
public sealed class PgKvLock : IAsyncDisposable
{
    private readonly PgKvClient _client;

    internal PgKvLock(PgKvClient client, string key, string token)
    {
        _client = client;
        Key = key;
        Token = token;
    }

    /// <summary>The lock's key, without the client's prefix.</summary>
    public string Key { get; }

    /// <summary>The owner token generated for this lock.</summary>
    public string Token { get; }

    /// <summary>Resets the expiry to <paramref name="ttl"/> from now. Returns <see langword="false"/> when the lock was lost.</summary>
    public Task<bool> ExtendAsync(TimeSpan ttl, CancellationToken cancellationToken = default)
        => _client.ExtendLockAsync(Key, Token, ttl, cancellationToken);

    /// <summary>Releases the lock. Returns <see langword="false"/> when it had expired or been taken over.</summary>
    public Task<bool> ReleaseAsync(CancellationToken cancellationToken = default)
        => _client.UnlockAsync(Key, Token, cancellationToken);

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await ReleaseAsync().ConfigureAwait(false);
}
