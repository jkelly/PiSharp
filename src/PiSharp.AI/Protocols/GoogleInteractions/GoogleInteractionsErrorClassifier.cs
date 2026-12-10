// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): packages/ai/src/api/google-interactions-errors.ts.
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PiSharp.AI.Protocols.GoogleInteractions;

/// <summary>What the user sees, and whether a non-2xx response must fail at once instead of retrying.</summary>
public sealed record GoogleInteractionsErrorResult(string Message, bool Final);

/// <summary>Error responses of the Google AI Ultra plan endpoint (<c>:createPerUserQuota</c>).</summary>
public static partial class GoogleInteractionsErrorClassifier
{
    private const string UpgradeUrl = "https://ai.dev/ultra";
    private const string GuideUrl = "https://ai.dev/connect";
    private const string SignInAgain = "Run /login to sign in again.";
    private const double MinResetSeconds = 300;

    private sealed record ErrorBody(string Message, string? Reason, bool? QuotaAllowance, double? QuotaLimit);

    public static GoogleInteractionsErrorResult Classify(int status, HttpResponseHeaders? headers, string body, string modelId)
    {
        var error = ParseErrorBody(body ?? "");
        string Format(string? hint) => string.Join(' ', new[] { status.ToString(CultureInfo.InvariantCulture), error.Message, hint }.Where(s => !string.IsNullOrEmpty(s)));

        if (status == 429)
        {
            double? wait = null;
            if (headers is not null && headers.TryGetValues("retry-after", out var values))
            {
                var raw = values.FirstOrDefault()?.Trim();
                if (double.TryParse(raw, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed) && parsed >= 0) wait = parsed;
            }
            var allowanceMessage = AllowanceMessage().IsMatch(error.Message);
            var sanitized = SanitizedRateLimit().Match(error.Message);
            var upgradeOnly = error.Message.Contains("Please upgrade your tier", StringComparison.Ordinal) &&
                !error.Message.Contains("Please retry in", StringComparison.Ordinal) && wait is null;
            if ((sanitized.Success && sanitized.Groups[1].Value == "0") ||
                (!allowanceMessage && (error.QuotaLimit == 0 || upgradeOnly)))
                return new(Format(NotOnPlan(modelId)), Final: true);
            if (allowanceMessage || sanitized.Success || error.QuotaAllowance == true || (wait is not null && wait >= MinResetSeconds))
            {
                var resetSeconds = wait is not null && wait >= MinResetSeconds ? wait : null;
                var resetsIn = resetSeconds is null ? null : FormatDuration(resetSeconds.Value);
                var learnMore = $"Learn more: {GuideUrl}";
                var hint = allowanceMessage
                    ? string.Join(' ', new[] { resetsIn is null ? null : $"Resets in {resetsIn}.", learnMore }.Where(s => s is not null))
                    : $"Monthly Google AI Ultra allowance reached{(resetsIn is not null ? $" (resets in {resetsIn})" : "")}. Use a Gemini API key until then. {learnMore}";
                return new(Format(hint), Final: true);
            }
            return new(Format(null), Final: false);
        }
        return new(Format(HintFor(status, error, modelId)), Final: false);
    }

    private static string? HintFor(int status, ErrorBody error, string modelId)
    {
        if (status == 400 && NotSupportedForPerUserQuota().IsMatch(error.Message)) return NotOnPlan(modelId);
        if (status == 401) return SignInAgain;
        if (status == 403 && (error.Reason == "ACCESS_TOKEN_SCOPE_INSUFFICIENT" || InsufficientScopes().IsMatch(error.Message))) return SignInAgain;
        if (status == 403 && (error.Reason == "SERVICE_DISABLED" || ClientNotAuthorized().IsMatch(error.Message)))
            return "The Google AI Ultra plan is currently unavailable in Pi.";
        if (status is 402 or 403)
            return $"Your Google account does not have an eligible Google AI Ultra plan. Upgrade at {UpgradeUrl}, or use a Gemini API key.";
        return null;
    }

    private static string NotOnPlan(string modelId) =>
        $"{modelId} is not available on the Google AI Ultra plan. Choose another model.";

    internal static string FormatDuration(double seconds)
    {
        var totalMinutes = (long)Math.Ceiling(seconds / 60d);
        var days = totalMinutes / 1440;
        var hours = (totalMinutes % 1440) / 60;
        var minutes = totalMinutes % 60;
        if (days > 0) return $"{days}d {hours}h";
        return hours > 0 ? $"{hours}h {minutes}m" : $"{minutes}m";
    }

    private static ErrorBody ParseErrorBody(string body)
    {
        var trimmed = body.Trim();
        var json = trimmed.StartsWith('[') || trimmed.StartsWith('{')
            ? trimmed
            : trimmed.Split('\n').FirstOrDefault(line => line.StartsWith("data:", StringComparison.Ordinal))?[5..].Trim();
        if (string.IsNullOrEmpty(json)) return new(trimmed, null, null, null);
        JsonDocument document;
        try { document = JsonDocument.Parse(json); }
        catch (JsonException) { return new(trimmed, null, null, null); }
        using (document)
        {
            var first = document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.GetArrayLength() > 0
                ? document.RootElement[0] : document.RootElement;
            if (first.ValueKind != JsonValueKind.Object || !first.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object ||
                !error.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.String)
                return new(trimmed, null, null, null);
            string? reason = null;
            bool? allowance = null;
            double? limit = null;
            if (error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
            {
                JsonElement? selectedViolation = null;
                foreach (var detail in details.EnumerateArray())
                {
                    if (detail.ValueKind != JsonValueKind.Object || !detail.TryGetProperty("@type", out var type)) continue;
                    var typeStr = type.ToString();
                    if (typeStr.EndsWith("google.rpc.ErrorInfo", StringComparison.Ordinal) && reason is null &&
                        detail.TryGetProperty("reason", out var reasonProp) && reasonProp.ValueKind == JsonValueKind.String)
                        reason = reasonProp.GetString();
                    if (typeStr.EndsWith("google.rpc.QuotaFailure", StringComparison.Ordinal) &&
                        detail.TryGetProperty("violations", out var violations) && violations.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var violation in violations.EnumerateArray())
                        {
                            if (violation.ValueKind != JsonValueKind.Object) continue;
                            selectedViolation ??= violation;
                            if (violation.TryGetProperty("quotaId", out var qid) && qid.ValueKind == JsonValueKind.String &&
                                AllowanceQuotaId().IsMatch(qid.GetString()!))
                            {
                                selectedViolation = violation;
                                break;
                            }
                        }
                    }
                }
                if (selectedViolation is { } v)
                {
                    allowance = v.TryGetProperty("quotaId", out var qid) && qid.ValueKind == JsonValueKind.String &&
                        AllowanceQuotaId().IsMatch(qid.GetString()!);
                    if (v.TryGetProperty("quotaValue", out var qv))
                    {
                        if (qv.ValueKind == JsonValueKind.Number && qv.TryGetDouble(out var d) && double.IsFinite(d)) limit = d;
                        else if (qv.ValueKind == JsonValueKind.String && double.TryParse(qv.GetString()?.Trim(), CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)) limit = parsed;
                    }
                }
            }
            return new(msg.GetString()!, reason, allowance, limit);
        }
    }

    [GeneratedRegex("reached (?:your monthly|today's) .*?(?:allowance|limit)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AllowanceMessage();

    [GeneratedRegex(@"rate limit exceeded(?: for model \S+)? \((?:limit: (\d+) )?(?:tokens|requests|usage|allowance) per (?:month|day)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SanitizedRateLimit();

    [GeneratedRegex("not supported for per-user quota|(?:isn't|aren't) supported for this request", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NotSupportedForPerUserQuota();

    [GeneratedRegex("insufficient authentication scopes", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InsufficientScopes();

    [GeneratedRegex("oauth client is not authorized", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClientNotAuthorized();

    [GeneratedRegex("Month|Per30Days|Week|PerDay", RegexOptions.CultureInvariant)]
    private static partial Regex AllowanceQuotaId();
}
