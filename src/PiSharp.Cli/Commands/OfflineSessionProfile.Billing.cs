// Pi v1.12.0 (MIT): packages/coding-agent/src/core/billing.ts & packages/coding-agent/src/core/radius.ts.
using PiSharp.Contracts;
using PiSharp.Extensions;

namespace PiSharp.Cli.Commands;

internal sealed partial class OfflineSessionProfile
{
    private RadiusBillingTracker _billing = new();

    internal string? GetRadiusCreditPool(string provider, string modelId) => _billing.GetCreditPool(provider, modelId);

    internal async Task NotifyBillingWarningAsync(string warning, CancellationToken token)
    {
        if (BuiltinCommandUi is not { } provider) return;
        try
        {
            await using var scope = provider.OpenScope(new BillingNotificationContext(token));
            await scope.PublishAsync(new ExtensionUiNotify(warning, ExtensionUiNotifyKind.Warning), token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or ObjectDisposedException or ArgumentException) { }
    }

    private sealed class BillingNotificationContext(CancellationToken token) : IExtensionContext
    {
        public string OwnerId => "builtin:radius-billing";
        public long OwnerGeneration => 1;
        public CancellationToken OperationCancellationToken => token;
        public CancellationToken SessionCancellationToken => CancellationToken.None;
        public CancellationToken ExtensionLifetimeCancellationToken => CancellationToken.None;
    }

    private Func<HttpMessageHandler?>? HttpHooksForModel(ModelDescriptor model, Func<HttpMessageHandler?>? baseFactory)
    {
        var hooks = _extension?.ProviderHttpHooks(model);
        if (hooks is null && model.Api != "pi-messages") return null;
        return () => WrapBillingHandler(hooks is not null ? hooks(baseFactory?.Invoke()) : baseFactory?.Invoke(), model, _billing, NotifyBillingWarningAsync);
    }

    private static HttpMessageHandler WrapBillingHandler(HttpMessageHandler? inner, ModelDescriptor model,
        RadiusBillingTracker tracker, Func<string, CancellationToken, Task> notifyWarning)
    {
        var socketHandler = inner ?? new SocketsHttpHandler();
        return model.Api == "pi-messages"
            ? new RadiusBillingHttpHandler(socketHandler, model, tracker, notifyWarning)
            : socketHandler;
    }
}
