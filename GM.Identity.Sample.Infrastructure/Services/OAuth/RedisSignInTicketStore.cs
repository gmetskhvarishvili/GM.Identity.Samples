using System;
using System.Text.Json;
using System.Threading.Tasks;
using GM.Identity;
using GM.Identity.Sample.Application.Infrastructure.Services.OAuth;
using StackExchange.Redis;

namespace GM.Identity.Sample.Infrastructure.Services.OAuth;

/// <summary>Sign-in tickets in Redis, under the ticket's hash, so any instance can finish the sign-in.</summary>
public class RedisSignInTicketStore(IConnectionMultiplexer redis) : ISignInTicketStore
{
    private const int MaxWrongCodes = 5;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    public async Task<string> CreateAsync(SignInTicket ticket)
    {
        var value = TokenGenerator.Generate();
        await redis.GetDatabase().StringSetAsync(KeyOf(value), JsonSerializer.Serialize(ticket), Lifetime);
        return value;
    }

    public async Task<SignInTicket?> FindAsync(string ticket)
    {
        var json = await redis.GetDatabase().StringGetAsync(KeyOf(ticket));
        return json.IsNullOrEmpty ? null : JsonSerializer.Deserialize<SignInTicket>(json.ToString());
    }

    public async Task CountWrongCodeAsync(string ticket)
    {
        var database = redis.GetDatabase();
        var counter = KeyOf(ticket) + ":wrong";
        var wrongCodes = await database.StringIncrementAsync(counter);
        await database.KeyExpireAsync(counter, Lifetime);
        if (wrongCodes >= MaxWrongCodes)
            await database.KeyDeleteAsync(KeyOf(ticket));
    }

    public Task<bool> RemoveAsync(string ticket) => redis.GetDatabase().KeyDeleteAsync(KeyOf(ticket));

    private static string KeyOf(string ticket) => "gm-identity:sign-in-ticket:" + TokenGenerator.Hash(ticket);
}
