namespace PgKv.Tests;

[Collection(PgKvCollection.Name)]
public sealed class PgKv1FeatureTests(PgKvFixture db)
{
    private sealed record Config(string Name, int Retries, string[] Hosts);

    [Fact]
    public async Task Set_nx_and_xx()
    {
        var kv = db.NewClient();
        Assert.False(await kv.SetIfExistsAsync("k", "a"));
        Assert.Null(await kv.GetAsync("k"));
        Assert.True(await kv.SetIfNotExistsAsync("k", "a", TimeSpan.FromMinutes(1)));
        Assert.False(await kv.SetIfNotExistsAsync("k", "b"));
        Assert.Equal("a", await kv.GetAsync("k"));
        Assert.True(await kv.SetIfExistsAsync("k", "c"));
        Assert.Equal("c", await kv.GetAsync("k"));
    }

    [Fact]
    public async Task Json_round_trip_and_wrong_type()
    {
        var kv = db.NewClient();
        var config = new Config("svc", 3, ["a", "b"]);
        await kv.SetJsonAsync("cfg", config, TimeSpan.FromMinutes(1));
        var back = await kv.GetJsonAsync<Config>("cfg");
        Assert.NotNull(back);
        Assert.Equal("svc", back.Name);
        Assert.Equal(3, back.Retries);
        Assert.Equal(["a", "b"], back.Hosts);
        Assert.NotNull(await kv.GetTimeToLiveAsync("cfg"));

        Assert.Null(await kv.GetJsonAsync<Config>("missing"));
        await Assert.ThrowsAsync<PgKvWrongTypeException>(() => kv.GetAsync("cfg"));

        await kv.SetAsync("plain", "x");
        await Assert.ThrowsAsync<PgKvWrongTypeException>(() => kv.GetJsonAsync<Config>("plain"));
    }

    [Fact]
    public async Task Bytes_are_binary_safe()
    {
        var kv = db.NewClient();
        byte[] data = [0, 1, 2, 0, 255, 128, 0];
        await kv.SetBytesAsync("img", data);
        Assert.Equal(data, await kv.GetBytesAsync("img"));
        Assert.Null(await kv.GetBytesAsync("missing"));
        await kv.SetBytesAsync("empty", ReadOnlyMemory<byte>.Empty);
        Assert.Empty((await kv.GetBytesAsync("empty"))!);
        await Assert.ThrowsAsync<PgKvWrongTypeException>(() => kv.GetAsync("img"));
    }

    [Fact]
    public async Task Lock_ownership()
    {
        var kv = db.NewClient();
        Assert.True(await kv.TryLockAsync("l", "me", TimeSpan.FromMinutes(1)));
        Assert.False(await kv.TryLockAsync("l", "other", TimeSpan.FromMinutes(1)));
        Assert.False(await kv.UnlockAsync("l", "other"));
        Assert.False(await kv.ExtendLockAsync("l", "other", TimeSpan.FromMinutes(5)));
        Assert.True(await kv.ExtendLockAsync("l", "me", TimeSpan.FromMinutes(5)));
        Assert.InRange((await kv.GetTimeToLiveAsync("l"))!.Value, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(5));
        Assert.True(await kv.UnlockAsync("l", "me"));
        Assert.True(await kv.TryLockAsync("l", "other", TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task Live_lock_is_protected()
    {
        var kv = db.NewClient();
        Assert.True(await kv.TryLockAsync("l", "me", TimeSpan.FromMinutes(1)));
        var e = await Assert.ThrowsAsync<PgKvLockedException>(() => kv.SetAsync("l", "x"));
        Assert.Equal("55006", e.SqlState);
        await Assert.ThrowsAsync<PgKvLockedException>(() => kv.DeleteAsync("l"));
        await Assert.ThrowsAsync<PgKvLockedException>(() => kv.ExpireAsync("l", null));
        await Assert.ThrowsAsync<PgKvLockedException>(() => kv.SetIfExistsAsync("l", "x"));
        Assert.False(await kv.SetIfNotExistsAsync("l", "x"));
    }

    [Fact]
    public async Task Expired_lock_can_be_taken_and_not_extended()
    {
        var kv = db.NewClient();
        Assert.True(await kv.TryLockAsync("l", "a", TimeSpan.FromMilliseconds(150)));
        await Task.Delay(400);
        Assert.False(await kv.ExtendLockAsync("l", "a", TimeSpan.FromMinutes(1)));
        Assert.True(await kv.TryLockAsync("l", "b", TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task Acquire_lock_handle_releases_on_dispose()
    {
        var kv = db.NewClient();
        var held = await kv.AcquireLockAsync("job", TimeSpan.FromMinutes(1));
        Assert.NotNull(held);
        Assert.Null(await kv.AcquireLockAsync("job", TimeSpan.FromMinutes(1)));
        Assert.True(await held.ExtendAsync(TimeSpan.FromMinutes(2)));
        await held.DisposeAsync();
        Assert.False(await kv.ExistsAsync("job"));
        await using var again = await kv.AcquireLockAsync("job", TimeSpan.FromMinutes(1));
        Assert.NotNull(again);
    }

    [Fact]
    public async Task Force_unlock_breaks_a_lock()
    {
        var kv = db.NewClient();
        Assert.False(await kv.ForceUnlockAsync("l"));
        Assert.True(await kv.TryLockAsync("l", "me", TimeSpan.FromMinutes(1)));
        Assert.True(await kv.ForceUnlockAsync("l"));
        Assert.False(await kv.ExistsAsync("l"));
    }

    [Fact]
    public async Task Only_one_of_many_concurrent_lockers_wins()
    {
        var kv = db.NewClient();
        var results = await Task.WhenAll(Enumerable.Range(0, 50)
            .Select(i => kv.TryLockAsync("race", $"t{i}", TimeSpan.FromMinutes(1))));
        Assert.Single(results, r => r);
    }

    [Fact]
    public async Task Hash_operations()
    {
        var kv = db.NewClient();
        Assert.True(await kv.HashSetAsync("h", "name", "Ada"));
        Assert.False(await kv.HashSetAsync("h", "name", "Grace"));
        Assert.True(await kv.HashSetAsync("h", "age", "36"));
        Assert.Equal("Grace", await kv.HashGetAsync("h", "name"));
        Assert.Null(await kv.HashGetAsync("h", "nope"));
        Assert.True(await kv.HashExistsAsync("h", "age"));
        Assert.Equal(2, await kv.HashLengthAsync("h"));
        Assert.Equal(40, await kv.HashIncrementAsync("h", "age", 4));
        Assert.Equal(1, await kv.HashIncrementAsync("h", "visits"));
        Assert.Equal(
            [new HashEntry("name", "Grace"), new HashEntry("age", "40"), new HashEntry("visits", "1")],
            await kv.HashGetAllAsync("h"));
        Assert.True(await kv.HashDeleteAsync("h", "name"));
        Assert.False(await kv.HashDeleteAsync("h", "name"));
        Assert.Empty(await kv.HashGetAllAsync("missing"));
        Assert.Equal(0, await kv.HashLengthAsync("missing"));
        await Assert.ThrowsAsync<PgKvWrongTypeException>(() => kv.GetAsync("h"));
        await kv.HashSetAsync("h", "s", "x");
        await Assert.ThrowsAsync<PgKvException>(() => kv.HashIncrementAsync("h", "s"));
    }

    [Fact]
    public async Task Set_operations()
    {
        var kv = db.NewClient();
        Assert.True(await kv.SetAddAsync("s", "a"));
        Assert.False(await kv.SetAddAsync("s", "a"));
        Assert.True(await kv.SetAddAsync("s", "b"));
        Assert.True(await kv.SetContainsAsync("s", "a"));
        Assert.False(await kv.SetContainsAsync("s", "z"));
        Assert.Equal(2, await kv.SetLengthAsync("s"));
        Assert.Equal(["a", "b"], await kv.SetMembersAsync("s"));
        Assert.True(await kv.SetRemoveAsync("s", "a"));
        Assert.False(await kv.SetRemoveAsync("s", "a"));
        Assert.True(await kv.SetRemoveAsync("s", "b"));
        Assert.False(await kv.ExistsAsync("s"));
        Assert.Empty(await kv.SetMembersAsync("s"));
        await kv.SetAddAsync("s2", "x");
        await Assert.ThrowsAsync<PgKvWrongTypeException>(() => kv.GetAsync("s2"));
    }
}
