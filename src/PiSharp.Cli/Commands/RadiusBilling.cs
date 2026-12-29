// Pi v1.12.0 (MIT): packages/coding-agent/src/core/billing.ts & packages/coding-agent/src/core/radius.ts.
using System.Collections.Concurrent;
using PiSharp.Contracts;
using PiSharp.Extensions;

namespace PiSharp.Cli.Commands;

/// <summary>Tracks per-session Radius credit pool responses (<c>x-radius-credit-pool</c>: <c>plan</c> or <c>payg</c>).</summary>
internal sealed class RadiusBillingTracker
{
    private readonly object _gate = new();
    private (string Provider, string ModelId, string Pool)? _lastPool;

    internal string? RecordResponse(ModelDescriptor model, int status, string? headerPool)
    {
        if (status < 200 || status >= 300) return null;
        var pool = model.Api == "pi-messages" ? headerPool : null;
        lock (_gate)
        {
            if (pool is not ("plan" or "payg"))
            {
                _lastPool = null;
                return null;
            }
            var previous = _lastPool is { } last && last.Provider == model.Provider && last.ModelId == model.Id ? last.Pool : null;
            _lastPool = (model.Provider, model.Id, pool);
            if (previous == "plan" && pool == "payg")
                return "Your Radius membership credits have been used up. This model is now using pay-as-you-go credits.";
            return null;
        }
    }

    internal string? GetCreditPool(string provider, string modelId)
    {
        lock (_gate)
        {
            return _lastPool is { } last && last.Provider == provider && last.ModelId == modelId ? last.Pool : null;
        }
    }
}

internal sealed class RadiusBillingHttpHandler(HttpMessageHandler inner, ModelDescriptor model,
    RadiusBillingTracker tracker, Func<string, CancellationToken, Task>? notifyWarning = null) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        try
        {
            var headerPool = model.Api == "pi-messages" && response.Headers.TryGetValues("x-radius-credit-pool", out var values)
                ? values.FirstOrDefault() : null;
            if (tracker.RecordResponse(model, (int)response.StatusCode, headerPool) is { } warning && notifyWarning is not null)
                await notifyWarning(warning, cancellationToken).ConfigureAwait(false);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}
