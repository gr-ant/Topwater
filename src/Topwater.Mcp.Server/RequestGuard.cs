// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Topwater.Mcp.Server;

/// <summary>
/// Checks every request to the MCP endpoint before the SDK reads its body: loopback and host name (no authentication),
/// origin, body size, the caller, and the caller's request rate.
/// </summary>
internal sealed class RequestGuard
{
    internal const string ApiKeyAuthenticationType = "TopwaterApiKey";
    internal const string PrincipalClaim = "topwater.principal";
    private const string TenantClaim = "http://schemas.microsoft.com/identity/claims/tenantid";
    private const string ObjectClaim = "http://schemas.microsoft.com/identity/claims/objectidentifier";

    private readonly TopwaterServerOptions _options;
    private readonly (string Name, byte[] Hash)[] _keys;
    private readonly HashSet<string> _origins;
    private readonly PartitionedRateLimiter<string> _rate;

    public RequestGuard(TopwaterServerOptions options)
    {
        this._options = options;
        this._keys = [.. options.ApiKeys.Select(k => (k.Key, Convert.FromHexString(k.Value)))];
        this._origins = new(options.AllowedOrigins.Select(o => o.TrimEnd('/')), StringComparer.OrdinalIgnoreCase);
        this._rate = PartitionedRateLimiter.CreateChained(
            PartitionedRateLimiter.Create<string, string>(p => RateLimitPartition.GetTokenBucketLimiter(p, _ => new TokenBucketRateLimiterOptions
            {
                TokenLimit = options.MaxRequestsPerSecond,
                TokensPerPeriod = options.MaxRequestsPerSecond,
                ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                QueueLimit = 0,
            })),
            PartitionedRateLimiter.Create<string, string>(p => RateLimitPartition.GetFixedWindowLimiter(p, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = options.MaxRequestsPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            })));
    }

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        if (this._options.Authentication == TopwaterAuthentication.None && !IsLocal(context))
        {
            await Refuse(context, StatusCodes.Status403Forbidden, "this server answers only on the loopback address (localhost)").ConfigureAwait(false);
            return;
        }

        // A web page in the user's browser can send requests here; only listed origins may.
        if (context.Request.Headers.Origin is { Count: > 0 } origin && !(origin.Count == 1 && this._origins.Contains(origin.ToString().TrimEnd('/'))))
        {
            await Refuse(context, StatusCodes.Status403Forbidden, "origin not allowed").ConfigureAwait(false);
            return;
        }

        if (context.Request.ContentLength > this._options.MaxRequestBodyBytes)
        {
            await Refuse(context, StatusCodes.Status413PayloadTooLarge, "request too large").ConfigureAwait(false);
            return;
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
            size.MaxRequestBodySize = this._options.MaxRequestBodyBytes;
        }

        string? principal;
        switch (this._options.Authentication)
        {
            case TopwaterAuthentication.ApiKey:
                if (this.KeyName(context.Request.Headers[this._options.ApiKeyHeader]) is not { } name)
                {
                    await Refuse(context, StatusCodes.Status401Unauthorized, "a valid API key is required").ConfigureAwait(false);
                    return;
                }

                // The caller is this key and nothing else the request carried.
                principal = "key:" + name;
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(PrincipalClaim, principal)], ApiKeyAuthenticationType));
                break;
            case TopwaterAuthentication.Host:
                if (context.User.Identity?.IsAuthenticated != true)
                {
                    await ChallengeAsync(context).ConfigureAwait(false);
                    return;
                }

                principal = PrincipalOf(context.User, TopwaterAuthentication.Host);
                if (principal is null)
                {
                    await Refuse(context, StatusCodes.Status403Forbidden, "the signed-in identity has no tenant and object id (tid, oid)").ConfigureAwait(false);
                    return;
                }

                break;
            default:
                principal = "local";
                break;
        }

        using var lease = this._rate.AttemptAcquire(principal);
        if (!lease.IsAcquired)
        {
            context.Response.Headers.RetryAfter = "1";
            await Refuse(context, StatusCodes.Status429TooManyRequests, "too many requests").ConfigureAwait(false);
            return;
        }

        await next(context).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets who a call belongs to: <c>local</c>, <c>key:NAME</c> or <c>entra:TENANT:OBJECT</c>, or <see langword="null"/> when
    /// the user does not say.
    /// </summary>
    internal static string? PrincipalOf(ClaimsPrincipal user, TopwaterAuthentication mode)
    {
        switch (mode)
        {
            case TopwaterAuthentication.None:
                return "local";
            case TopwaterAuthentication.ApiKey:
                // Only the identity the guard made counts, not a claim of the same name from elsewhere.
                return user.Identities.FirstOrDefault(i => i.AuthenticationType == ApiKeyAuthenticationType)?.FindFirst(PrincipalClaim)?.Value;
            default:
                // Both from one signed-in identity, so a second identity on the user (another scheme, a claims
                // transformation) cannot lend its tenant or object id to a caller's token.
                foreach (var identity in user.Identities.Where(i => i.IsAuthenticated))
                {
                    // Both are GUIDs in Entra ID; parsing them keeps a colon in one from making two users' names alike.
                    if (Guid.TryParse(identity.FindFirst("tid")?.Value ?? identity.FindFirst(TenantClaim)?.Value, out var tenant)
                        && Guid.TryParse(identity.FindFirst("oid")?.Value ?? identity.FindFirst(ObjectClaim)?.Value, out var id))
                    {
                        return $"entra:{tenant:D}:{id:D}";
                    }
                }

                return null;
        }
    }

    /// <summary>
    /// Finds the name of the key a request carries, comparing its hash with every configured hash in constant time.
    /// </summary>
    private string? KeyName(Microsoft.Extensions.Primitives.StringValues header)
    {
        if (header.Count != 1 || string.IsNullOrEmpty(header[0]))
        {
            return null;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(header[0]!));
        string? found = null;
        foreach (var (name, expected) in this._keys)
        {
            if (CryptographicOperations.FixedTimeEquals(hash, expected))
            {
                found = name;
            }
        }

        return found;
    }

    /// <summary>
    /// Checks that both ends of the connection are loopback addresses, that no proxy forwarded the request, and that the
    /// Host header names this computer, so that neither another computer nor a page using DNS rebinding reaches an
    /// unauthenticated server.
    /// </summary>
    private static bool IsLocal(HttpContext context)
    {
        static bool Loopback(IPAddress? a) => a is not null && IPAddress.IsLoopback(a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a);
        var host = context.Request.Host.Host;
        var headers = context.Request.Headers;
        // A proxy on this computer makes every caller look local; these headers say one is in between.
        if (headers.ContainsKey("Forwarded") || headers.ContainsKey("X-Forwarded-For") || headers.ContainsKey("X-Forwarded-Host") || headers.ContainsKey("X-Real-IP"))
        {
            return false;
        }

        return Loopback(context.Connection.RemoteIpAddress) && Loopback(context.Connection.LocalIpAddress)
            && (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1" || host == "[::1]");
    }

    private static async Task ChallengeAsync(HttpContext context)
    {
        try
        {
            await context.ChallengeAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // No default challenge scheme: a plain 401.
            await Refuse(context, StatusCodes.Status401Unauthorized, "sign-in required").ConfigureAwait(false);
        }
    }

    private static Task Refuse(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/plain; charset=utf-8";
        return context.Response.WriteAsync(message + "\n");
    }
}
