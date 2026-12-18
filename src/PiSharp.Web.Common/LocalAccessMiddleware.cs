// Security review 2026-12-17 (M1): the sign-in check every request passes (see LocalAccess.cs). It runs after HostGuard, so a foreign Host
// still gets 421 and a cross-origin write 403, and before static files, so nothing is served to a caller without this start's token. A
// request is signed in by "Authorization: Bearer <token>" or by the sign-in cookie. A GET with ?launch=<code> swaps a valid one-time code for
// the cookie (HttpOnly, SameSite=Strict, Path=/; Secure over https) and answers 303 to the same address without the code; a used or expired
// code is refused unless the request is signed in already. POST /api/access/launch-link answers a new launch link, to the bearer header
// only. Everything else unsigned gets 401: JSON under /api, plain text elsewhere, and never a page with a script.
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace PiSharp.Web.Common;

/// <summary>Requires this start's token on every request (<see cref="WebCommonExtensions.UseLocalAccess"/>).</summary>
public sealed class LocalAccessMiddleware(RequestDelegate next, LocalAccess access)
{
    /// <summary>Signs the request in and passes it on, or answers it (the launch redirect, a new launch link, or 401).</summary>
    public async Task InvokeAsync(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        var request = http.Request;
        var cookie = access.CookieName(Port(http));
        var bearer = access.IsToken(Bearer(request));
        var signedIn = bearer || access.IsToken(request.Cookies[cookie]);
        if (request.Query.TryGetValue(LocalAccess.LaunchParameter, out var launch) && (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)))
        {
            if (access.RedeemLaunchCode(launch.ToString()))
            {
                http.Response.Cookies.Append(cookie, access.Token, new CookieOptions
                {
                    HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", Secure = request.IsHttps, IsEssential = true,
                });
                signedIn = true;
            }
            if (!signedIn)
            {
                await RefuseAsync(http, $"{access.Options.AppName} could not sign you in with this link: a launch link works once, for " +
                    $"{Minutes(access.Options.LaunchLifetime)}, and only while the app that printed it runs. {Hint()}").ConfigureAwait(false);
                return;
            }
            http.Response.StatusCode = StatusCodes.Status303SeeOther;
            http.Response.Headers.Location = CleanUrl(request);
            http.Response.Headers.CacheControl = "no-store";
            return;
        }
        if (HttpMethods.IsPost(request.Method) && request.Path.Equals(LocalAccess.LaunchLinkPath, StringComparison.OrdinalIgnoreCase))
        {
            if (!bearer)
            {
                await RefuseAsync(http, $"A new launch link needs \"Authorization: Bearer <token>\", with the token from access.json in the app's data folder.")
                    .ConfigureAwait(false);
                return;
            }
            var (code, expires) = access.IssueLaunchCode();
            var origin = access.Address ?? $"{request.Scheme}://{request.Host}";
            http.Response.Headers.CacheControl = "no-store";
            await http.Response.WriteAsJsonAsync(new { url = access.LaunchUrl(code, origin), code, expiresAt = expires }, http.RequestAborted).ConfigureAwait(false);
            return;
        }
        if (signedIn)
        {
            await next(http).ConfigureAwait(false);
            return;
        }
        await RefuseAsync(http, $"{access.Options.AppName} answers only the user who started it. Open the one-time link it printed when it " +
            $"started (start it with --open to have it opened for you). {Hint()}").ConfigureAwait(false);
    }

    private static string Hint() =>
        $"For a new link, start the app again, or POST {LocalAccess.LaunchLinkPath} with \"Authorization: Bearer <token>\", where <token> is " +
        "\"token\" in access.json in the app's data folder.";

    /// <summary>The port the app answered on (it names the cookie), or the Host header's when the connection does not say.</summary>
    private static int Port(HttpContext http) =>
        http.Connection.LocalPort is > 0 and var local ? local : http.Request.Host.Port ?? (http.Request.IsHttps ? 443 : 80);

    private static string? Bearer(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : null;
    }

    /// <summary>The request's own path and query without the launch code; a path that a browser would read as another host goes to the root.</summary>
    internal static string CleanUrl(HttpRequest request)
    {
        var query = QueryString.Create(request.Query.Where(pair => !pair.Key.Equals(LocalAccess.LaunchParameter, StringComparison.OrdinalIgnoreCase))
            .SelectMany(pair => pair.Value.Select(value => KeyValuePair.Create(pair.Key, value))));
        var path = (request.PathBase + request.Path).ToUriComponent();
        if (path.Length == 0 || path[0] != '/' || path.StartsWith("//", StringComparison.Ordinal) || path.StartsWith("/\\", StringComparison.Ordinal)) path = "/";
        return path + query.ToUriComponent();
    }

    private static string Minutes(TimeSpan lifetime) => lifetime.TotalMinutes == 1 ? "1 minute" : $"{lifetime.TotalMinutes:0.#} minutes";

    private async Task RefuseAsync(HttpContext http, string message)
    {
        http.Response.StatusCode = StatusCodes.Status401Unauthorized;
        http.Response.Headers.WWWAuthenticate = $"Bearer realm=\"{access.Options.AppName}\"";
        http.Response.Headers.CacheControl = "no-store";
        if (http.Request.Path.StartsWithSegments("/api"))
        {
            http.Response.ContentType = "application/json; charset=utf-8";
            var body = new JsonObject { ["error"] = new JsonObject { ["code"] = "unauthorized", ["message"] = message } };
            await http.Response.WriteAsync(body.ToJsonString(), http.RequestAborted).ConfigureAwait(false);
            return;
        }
        http.Response.ContentType = "text/plain; charset=utf-8";
        await http.Response.WriteAsync(message, http.RequestAborted).ConfigureAwait(false);
    }
}
