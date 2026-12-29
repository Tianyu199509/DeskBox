using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace DeskBox.Services;

// Shared by all attempts of one operation, including its ordinary 400/422
// fallbacks. Changing model starts a new negotiation, never a new HTTP budget.
internal sealed class AiTokenLimitNegotiation(DeskBoxAiService service)
{
    private string? _endpoint, _model;
    private bool _useCompletion, _switched;
    internal bool Exhausted { get; private set; }

    internal bool SelectField(ResolvedAiInvocation route)
    {
        if (_endpoint == route.Endpoint && _model == route.Model) return _useCompletion;
        _endpoint = route.Endpoint;
        _model = route.Model;
        _switched = Exhausted = false;
        return _useCompletion = service.UsesCompletionTokenLimit(route);
    }

    internal bool TrySwitch(HttpStatusCode status, string body, ReadOnlySpan<byte> payload)
    {
        if ((int)status is not (400 or 422) ||
            (!body.Contains("max_tokens", StringComparison.OrdinalIgnoreCase) &&
             !body.Contains("max_completion_tokens", StringComparison.OrdinalIgnoreCase))) return false;

        bool rejected = RejectsTokenLimitField(status, body, _useCompletion);
        if (!rejected && !RejectsTokenLimitField(status, body, !_useCompletion)) return false;
        if (_switched || !rejected || !HasTokenLimitField(payload, _useCompletion))
        {
            // Both names failed, or the gateway rejected a field we did not
            // send. Lowering the limit or dropping temperature cannot fix that.
            Exhausted = true;
            return false;
        }

        _useCompletion = !_useCompletion;
        _switched = true;
        return true;
    }

    // A relay can send a 200 status and then a JSON error or a broken SSE
    // stream. Only a successfully decoded reply establishes compatibility.
    internal string AcceptReply(ResolvedAiInvocation route, string content)
    {
        Accept(route);
        return content;
    }

    internal void Accept(ResolvedAiInvocation route)
    {
        if (_switched && !Exhausted && route.Endpoint == _endpoint && route.Model == _model)
            service.RememberTokenLimitField(route, _useCompletion);
    }

    internal static bool HasTokenLimitField(ReadOnlySpan<byte> payload, bool usedCompletion)
    {
        var reader = new Utf8JsonReader(payload);
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1) continue;
            if (reader.ValueTextEquals(usedCompletion ? "max_completion_tokens"u8 : "max_tokens"u8))
                return reader.Read() && reader.TokenType == JsonTokenType.Number;
            reader.Skip();
        }
        return false;
    }

    // A gateway's deployment alias need not identify a reasoning model. Negotiate
    // the field independently of the token count, temperature and thinking mode.
    internal static bool RejectsTokenLimitField(HttpStatusCode status, string body, bool usedCompletion)
    {
        if ((int)status is not (400 or 422) || string.IsNullOrWhiteSpace(body))
            return false;

        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        string sent = usedCompletion ? "max_completion_tokens" : "max_tokens";
        string alternate = usedCompletion ? "max_tokens" : "max_completion_tokens";
        string message = body;
        if (body.AsSpan().TrimStart().StartsWith("{"))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                var error = doc.RootElement.TryGetProperty("error", out var nested) ? nested : doc.RootElement;
                if (error.ValueKind == JsonValueKind.Object)
                {
                    if (error.TryGetProperty("param", out var param) && param.ValueKind == JsonValueKind.String)
                    {
                        if (!string.Equals(param.GetString(), sent, comparison)) return false;
                        if (error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
                        {
                            if (code.GetString() is "unsupported_parameter" or "unknown_parameter") return true;
                            if (code.GetString() is "unsupported_value" or "invalid_value" or "context_length_exceeded")
                                return false;
                        }
                    }
                    if (error.TryGetProperty("message", out var text) && text.ValueKind == JsonValueKind.String)
                        message = text.GetString()!;
                }
                else if (error.ValueKind == JsonValueKind.String) message = error.GetString()!;
            }
            catch (JsonException) { return false; }
        }

        int rejected = message.IndexOf(sent, comparison);
        int replacement = message.IndexOf(alternate, comparison);
        if (rejected < 0) return false;
        const string punctuation = " \t\r\n:'\"`";
        if (replacement >= 0 && replacement < rejected)
        {
            // "Use X instead of Y" rejects Y. "Y is unsupported, use X
            // instead" mentions the rejected field first.
            var separator = message.AsSpan(replacement + alternate.Length,
                rejected - replacement - alternate.Length).Trim(punctuation);
            return separator.Equals("instead of", comparison);
        }
        var before = message.AsSpan(0, rejected).TrimEnd(punctuation);
        var after = message.AsSpan(rejected + sent.Length).TrimStart(punctuation);
        return before.EndsWith("unsupported parameter", comparison) ||
            before.EndsWith("unknown parameter", comparison) ||
            before.EndsWith("unrecognized request argument", comparison) ||
            (!before.EndsWith("value for", comparison) &&
                (after.StartsWith("is not supported", comparison) || after.StartsWith("not supported", comparison))) ||
            (replacement > rejected &&
                message.AsSpan(replacement + alternate.Length).TrimStart(punctuation).StartsWith("instead", comparison) &&
                !after.StartsWith("instead of", comparison));
    }
}

internal static partial class AiChatTransportClient
{
    private static HttpRequestMessage CreateChatRequest(ResolvedAiInvocation route, byte[] payload, bool stream)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, route.Endpoint)
        {
            Content = CreateJsonContent(payload)
        };
        if (stream)
        {
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        }
        ApplyAuthHeaders(request, route.Endpoint, route.ApiKey);
        return request;
    }

    // Only retry explicit parameter rejections, before accepting a response
    // stream. Studio owns a separate, budgeted loop and uses the same classifier.
    private static async Task<HttpResponseMessage> SendWithTokenLimitFallbackAsync(
        DeskBoxAiService service, ResolvedAiInvocation route, Func<bool, byte[]> build,
        bool stream, CancellationToken cancellationToken, AiTokenLimitNegotiation limits)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] payload = build(limits.SelectField(route));
            using var request = CreateChatRequest(route, payload, stream);

            var response = await service.HttpClient.SendAsync(request, stream
                ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, cancellationToken);
            if ((int)response.StatusCode is not (400 or 422)) return response;
            try
            {
                string body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (!limits.TrySwitch(response.StatusCode, body, payload)) return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
            response.Dispose();
        }
    }
}
