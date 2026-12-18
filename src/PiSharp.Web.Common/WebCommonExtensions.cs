// Decision 0011 (run W2, WU3): how an app takes PiSharp.Web.Common. Registration is explicit, so each app's Program.cs shows what it uses:
// AddWebCommon for the renderers, AddHostGuard + UseHostGuard for the guard (first in the pipeline, before static files), and since the
// security review of 2026-12-17 (M1) AddLocalAccess + UseLocalAccess for this start's token (right after the guard).
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace PiSharp.Web.Common;

/// <summary>Service and pipeline registration for PiSharp.Web.Common.</summary>
public static class WebCommonExtensions
{
    /// <summary>Registers <see cref="FragmentRenderer"/> and <see cref="MarkdownRenderer"/> as singletons. The app still calls
    /// <c>AddControllersWithViews</c> (or <c>AddRazorPages</c>) for the view engine the fragment renderer uses.</summary>
    public static IServiceCollection AddWebCommon(this IServiceCollection services)
    {
        services.AddSingleton<FragmentRenderer>();
        services.AddSingleton<MarkdownRenderer>();
        return services;
    }

    /// <summary>Registers <see cref="HostGuardOptions"/>, changed by <paramref name="configure"/>, for <see cref="UseHostGuard"/>.</summary>
    public static IServiceCollection AddHostGuard(this IServiceCollection services, Action<HostGuardOptions>? configure = null)
    {
        var options = services.AddOptions<HostGuardOptions>();
        if (configure is not null) options.Configure(configure);
        return services;
    }

    /// <summary>Adds <see cref="HostGuard"/> to the pipeline. Call it first, so nothing (static files included) answers a foreign host.</summary>
    public static IApplicationBuilder UseHostGuard(this IApplicationBuilder app) => app.UseMiddleware<HostGuard>();

    /// <summary>Security review 2026-12-17 (M1): registers <see cref="LocalAccess"/> (this start's token), its options changed by
    /// <paramref name="configure"/> (which must name the access file), and <see cref="LocalAccessService"/>, which checks the bound addresses
    /// and prints the launch link once the app listens. Pair it with <see cref="UseLocalAccess"/>.</summary>
    public static IServiceCollection AddLocalAccess(this IServiceCollection services, Action<LocalAccessOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        services.AddOptions<LocalAccessOptions>().Configure(configure);
        services.TryAddSingleton<LocalAccess>();
        services.AddHostedService<LocalAccessService>();
        return services;
    }

    /// <summary>Adds <see cref="LocalAccessMiddleware"/>: every request needs this start's token. Call it right after
    /// <see cref="UseHostGuard"/>, before static files.</summary>
    public static IApplicationBuilder UseLocalAccess(this IApplicationBuilder app) => app.UseMiddleware<LocalAccessMiddleware>();
}
