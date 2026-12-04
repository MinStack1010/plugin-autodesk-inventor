using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace Synode.Inventor.AddIn.SynodeApi
{
    /// <summary>
    /// Synchronous JSON / binary client for the Synode plugin API (same contract as the SolidWorks add-in):
    /// redirects are never followed (a Bearer token must not be forwarded to another host), errors are parsed from
    /// <c>{error, error_description | message}</c>, responses are limited to 1 MB.
    /// </summary>
    internal static class SynodeHttp
    {
        private const int MaxResponseBytes = 1024 * 1024;
        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = Timeout.InfiniteTimeSpan, // per request, see Send
                MaxResponseContentBufferSize = MaxResponseBytes
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; SynodeInventorAddin/1.0)");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            return client;
        }

        /// <summary>
        /// Sends a request and returns the JSON object of a 2xx response (empty body = empty object).
        /// <paramref name="json"/> is sent as JSON, otherwise <paramref name="data"/> as application/octet-stream.
        /// </summary>
        public static JsonObject Send(string method, string url, object? json = null, byte[]? data = null,
            IReadOnlyDictionary<string, string>? headers = null, double timeoutSeconds = 30, CancellationToken cancel = default)
        {
            cancel.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(new HttpMethod(method), url);
            string host = request.RequestUri!.Authority;
            if (json != null)
            {
                request.Content = new StringContent(JsonSerializer.Serialize(json), Encoding.UTF8, "application/json");
            }
            else if (data != null)
            {
                request.Content = new ByteArrayContent(data);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            }
            foreach (KeyValuePair<string, string> header in headers ?? new Dictionary<string, string>())
            {
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));
            int status;
            string text;
            try
            {
                using HttpResponseMessage response = Http.Send(request, timeout.Token);
                status = (int)response.StatusCode;
                text = response.Content.ReadAsStringAsync(timeout.Token).GetAwaiter().GetResult(); // already buffered
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw new SynodeHttpException(0, "timeout", host + " did not respond in time.", true);
            }
            catch (HttpRequestException ex)
            {
                throw new SynodeHttpException(0, "network_error", "Cannot connect to " + host + ": " + ex.Message, true);
            }

            if (status >= 300 && status < 400)
            {
                throw new SynodeHttpException(status, "unexpected_redirect", "The server at " + host
                    + " answered with a redirect (HTTP " + status + "). Check 'synode_web_url' in the Synode settings.", false);
            }
            JsonObject? body = text.Length == 0 ? new JsonObject() : ParseObject(text);
            if (status < 200 || status >= 300)
            {
                throw Error(status, body);
            }
            return body ?? throw new SynodeHttpException(status, "invalid_response",
                "The server at " + host + " did not answer like the Synode plugin API.", false);
        }

        private static JsonObject? ParseObject(string text)
        {
            try
            {
                return JsonNode.Parse(text) as JsonObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static SynodeHttpException Error(int status, JsonObject? body)
        {
            string? description = Text(body, "error_description") ?? Text(body, "message");
            return new SynodeHttpException(status, Text(body, "error") ?? "http_" + status,
                string.IsNullOrWhiteSpace(description) ? "The server answered HTTP " + status + "." : description.Trim(),
                status >= 500 || status == 429);
        }

        // ---------------------------------------------------------------- JSON values
        /// <summary>String (or integer, for ids) value of <paramref name="key"/>; null when missing or of another type.</summary>
        public static string? Text(JsonNode? node, string key)
        {
            if ((node as JsonObject)?[key] is not JsonValue value)
            {
                return null;
            }
            if (value.TryGetValue(out string? text))
            {
                return text;
            }
            return value.TryGetValue(out long number) ? number.ToString(CultureInfo.InvariantCulture) : null;
        }

        public static double? Number(JsonNode? node, string key) =>
            (node as JsonObject)?[key] is JsonValue value && value.TryGetValue(out double number) ? number : null;

        public static bool Flag(JsonNode? node, string key) =>
            (node as JsonObject)?[key] is JsonValue value && value.TryGetValue(out bool flag) && flag;
    }
}
