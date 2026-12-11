using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AngelFin.Plugin.Security;

namespace AngelFin.Plugin.Registry;

/// <summary>Valid one-click report categories (PLG-055, spec §7).</summary>
public static class CommunityReportKinds
{
    public const string WrongSkip = "wrong-skip";
    public const string MissedContent = "missed-content";

    public static bool IsValid(string kind) =>
        string.Equals(kind, WrongSkip, StringComparison.Ordinal) ||
        string.Equals(kind, MissedContent, StringComparison.Ordinal);
}

/// <summary>Body of POST <c>api/registry/v1/filters/{id}/report</c> (PLG-055). §7: content-issue description only — no media, subtitle, frame or credential data.</summary>
public sealed record CommunityReportRequest(
    string FilterId,
    string RevisionId,
    string Kind,
    DateTimeOffset OccurredAtUtc,
    string? Note = null);

/// <summary>
/// Result of a one-click Community report. When the registry rejected the
/// token (401/403), <see cref="InvalidatedToken"/> carries the device token
/// marked <see cref="DeviceTokenState.Invalid"/> (fail closed) and the client
/// refuses any further report without a network call.
/// </summary>
public sealed record CommunityReportResult(
    bool Ok,
    string Detail,
    string? ReportId = null,
    string? FilterId = null,
    string? RevisionId = null,
    string? Kind = null,
    DeviceToken? InvalidatedToken = null);

/// <summary>
/// Community one-click report transport (PLG-055). Interface-first so the
/// dashboard controller and tests never depend on HttpClient — the same
/// posture as <see cref="ICommunityDraftClient"/>.
/// </summary>
public interface ICommunityReportClient
{
    /// <summary>The device token this client authenticates with (null = anonymous/unconfigured).</summary>
    DeviceToken? Token { get; }

    /// <summary>POST <c>api/registry/v1/filters/{id}/report</c> with the scoped token.</summary>
    Task<CommunityReportResult> ReportAsync(CommunityReportRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Thin HttpClient-based <see cref="ICommunityReportClient"/>. Scope/token
/// handling follows <see cref="ScopeGate"/> semantics: a missing or invalid
/// token fails closed BEFORE any request, and a 401/403 response marks the
/// token invalid with no retry loop. The token value is never logged.
/// </summary>
public sealed class JellyfinCommunityReportClient : ICommunityReportClient
{
    private readonly HttpClient _http;
    private readonly Action<string>? _log;

    public JellyfinCommunityReportClient(HttpClient http, DeviceToken? token, Action<string>? log = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        Token = token;
        _log = log;
        JellyfinCommunityRegistryClient.ApplyTokenHeader(http, token);
    }

    /// <inheritdoc />
    public DeviceToken? Token { get; private set; }

    public async Task<CommunityReportResult> ReportAsync(
        CommunityReportRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FilterId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RevisionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Kind);
        if (!CommunityReportKinds.IsValid(request.Kind))
        {
            throw new ArgumentException(
                $"kind must be '{CommunityReportKinds.WrongSkip}' or '{CommunityReportKinds.MissedContent}'.",
                nameof(request));
        }

        // ScopeGate semantics, fail closed BEFORE the network: reports are a
        // mutation — no token, or a token the registry already rejected, means
        // no request is sent at all.
        if (Token is null)
        {
            throw new DeviceTokenUnauthorizedException(
                "reporting to Community requires a device token (fail closed)");
        }

        if (Token.State == DeviceTokenState.Invalid)
        {
            throw new DeviceTokenUnauthorizedException(
                "device token is invalid/revoked; remove or replace it (fail closed)");
        }

        using var content = new StringContent(BuildBody(request), Encoding.UTF8, "application/json");
        var response = await _http
            .PostAsync(
                $"api/registry/v1/filters/{Uri.EscapeDataString(request.FilterId)}/report",
                content,
                cancellationToken)
            .ConfigureAwait(false);

        using (response)
        {
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                // 401/403: token rejected — mark invalid (fail closed, never
                // retried) and surface the reason without retrying.
                Token = DeviceTokenRevocation.MarkInvalid(Token);
                var detail = DescribeError(response, await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false));
                _log?.Invoke(TokenRedactor.Redact(
                    $"community report rejected ({(int)response.StatusCode}) for revision {request.RevisionId}; token marked invalid (no retry)", Token.Token));
                return new CommunityReportResult(
                    false,
                    detail + " Fail closed: the device token is marked invalid and the report is not retried — replace the token in Settings → Connection.",
                    FilterId: request.FilterId,
                    RevisionId: request.RevisionId,
                    Kind: request.Kind,
                    InvalidatedToken: Token);
            }

            if (!response.IsSuccessStatusCode)
            {
                var body = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
                return new CommunityReportResult(
                    false,
                    DescribeError(response, body),
                    FilterId: request.FilterId,
                    RevisionId: request.RevisionId,
                    Kind: request.Kind);
            }

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var payload = await JsonDocument.ParseAsync(stream, default, cancellationToken).ConfigureAwait(false);
            var reportId = StringOr(payload, "reportId");
            _log?.Invoke($"community report {reportId ?? "-"} filed for revision {request.RevisionId}");
            return new CommunityReportResult(
                true,
                $"Reported {request.Kind} for revision {request.RevisionId} (report {reportId ?? "-"}).",
                ReportId: reportId,
                FilterId: StringOr(payload, "filterId") ?? request.FilterId,
                RevisionId: StringOr(payload, "revisionId") ?? request.RevisionId,
                Kind: StringOr(payload, "kind") ?? request.Kind);
        }
    }

    /// <summary>
    /// Serializes the §7-constrained body: exactly
    /// <c>{ revisionId, kind, occurredAt, note? }</c> — nothing else is ever
    /// sent (no media, subtitle, frame or credential fields).
    /// </summary>
    internal static string BuildBody(CommunityReportRequest request)
    {
        using var stream = new System.IO.MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("revisionId", request.RevisionId);
            writer.WriteString("kind", request.Kind);
            writer.WriteString("occurredAt", request.OccurredAtUtc.ToString("O"));
            if (!string.IsNullOrWhiteSpace(request.Note))
            {
                writer.WriteString("note", request.Note);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return string.Empty;
        }
    }

    private static string DescribeError(HttpResponseMessage response, string body)
    {
        var detail = $"Community report failed: {(int)response.StatusCode} {response.ReasonPhrase}";
        try
        {
            // Errors are { error: { code, message } } — surface the message.
            using var error = JsonDocument.Parse(body);
            if (error.RootElement.TryGetProperty("error", out var err) &&
                err.TryGetProperty("message", out var message))
            {
                detail += " — " + message.GetString();
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body: the status line alone is enough.
        }

        return detail;
    }

    private static string? StringOr(JsonDocument payload, string property)
    {
        var element = payload.RootElement;
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(property, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }
}
