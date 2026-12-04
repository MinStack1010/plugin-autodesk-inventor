using System;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Synode.Inventor.Core;

namespace Synode.Inventor.AddIn.SynodeApi
{
    /// <summary>What the browser brought back to the loopback redirect: a code, or an OAuth error (e.g. access_denied).</summary>
    public sealed record OAuthCallbackResult(string? Code, string? Error = null, string? ErrorDescription = null);

    /// <summary>
    /// One browser login attempt: OAuth 2.0 Authorization Code + PKCE for native apps (RFC 7636, RFC 8252).
    /// A one-shot HTTP receiver listens on 127.0.0.1 (random port, <see cref="TcpListener"/>, so no URL ACL is
    /// needed); only <c>GET /callback</c> with the expected <c>state</c> completes the login. Requests with another
    /// state (old tab, forged request) are answered with an error page and ignored. The code is never logged.
    /// </summary>
    public sealed class OAuthLogin : IDisposable
    {
        private const string CallbackPath = "/callback";
        private const int MaxRequestBytes = 16 * 1024;
        private const int ClientTimeoutMs = 10000;
        private const string AppName = "Autodesk Inventor";
        private const string OnlyForLogin = "This address is only used to finish the Synode login.";

        private readonly TcpListener _listener;
        private readonly ISynodeLogger _log;
        private readonly string _state;
        private readonly TaskCompletionSource<OAuthCallbackResult> _result =
            new TaskCompletionSource<OAuthCallbackResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        public OAuthLogin(string webUrl, string locale, string clientId, ISynodeLogger log)
        {
            _log = log;
            CodeVerifier = Base64Url(RandomNumberGenerator.GetBytes(64)); // 86 characters (RFC 7636: 43-128)
            _state = Base64Url(RandomNumberGenerator.GetBytes(32));
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Server.ExclusiveAddressUse = true;
            _listener.Start(16);
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            RedirectUri = "http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + CallbackPath;
            string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(CodeVerifier)));
            AuthorizeUrl = webUrl.TrimEnd('/') + "/" + locale + "/plugin/authorize"
                + "?client_id=" + Uri.EscapeDataString(clientId)
                + "&redirect_uri=" + Uri.EscapeDataString(RedirectUri)
                + "&state=" + _state
                + "&code_challenge=" + challenge
                + "&code_challenge_method=S256&response_type=code";
            _ = AcceptLoopAsync();
        }

        public string CodeVerifier { get; }

        public string RedirectUri { get; }

        public string AuthorizeUrl { get; }

        private static string Base64Url(byte[] data) =>
            Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        /// <summary>
        /// Waits until the browser comes back with the expected state. Throws <see cref="AuthException"/> on timeout
        /// and <see cref="OperationCanceledException"/> when <paramref name="cancel"/> is signaled or the login is disposed.
        /// </summary>
        public OAuthCallbackResult WaitForCallback(TimeSpan timeout, CancellationToken cancel)
        {
            bool done;
            try
            {
                done = _result.Task.Wait(timeout < TimeSpan.FromDays(1) ? timeout : TimeSpan.FromDays(1), cancel);
            }
            catch (AggregateException)
            {
                done = true; // rethrown below with its original type
            }
            if (!done)
            {
                _log.Warn("Synode login callback_timeout.");
                throw new AuthException("The Synode login timed out after " + ((int)timeout.TotalSeconds).ToString(CultureInfo.InvariantCulture)
                    + " seconds. Click 'Login to Synode' to try again. If the browser showed 'Invalid sign-in request',"
                    + " this Synode server does not accept the add-in's sign-in request (for example, an unregistered client ID).");
            }
            return _result.Task.GetAwaiter().GetResult();
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (true)
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    _ = Task.Run(() => HandleClient(client));
                }
            }
            catch (Exception ex) when (ex is SocketException || ex is ObjectDisposedException || ex is InvalidOperationException)
            {
                // After Dispose the result is already cancelled and this does nothing.
                _result.TrySetException(new AuthException("The Synode login receiver on 127.0.0.1 stopped: " + ex.Message));
            }
        }

        private void HandleClient(TcpClient client)
        {
            try
            {
                using (client)
                {
                    client.ReceiveTimeout = ClientTimeoutMs;
                    client.SendTimeout = ClientTimeoutMs;
                    NetworkStream stream = client.GetStream();
                    string? requestLine = ReadRequestLine(stream);
                    if (requestLine == null)
                    {
                        return; // idle / speculative connection of the browser
                    }
                    (int status, string page) = Respond(requestLine);
                    WriteResponse(stream, status, page);
                }
            }
            catch (Exception ex)
            {
                // Never log the request line: it contains the authorization code.
                _log.Warn("Synode login receiver: a browser request failed (" + ex.GetType().Name + ").");
            }
        }

        private (int Status, string Page) Respond(string requestLine)
        {
            string[] parts = requestLine.Split(' ');
            if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
            {
                return (400, Page("Bad request", OnlyForLogin, false));
            }
            string[] target = parts[1].Split('?', 2);
            if (target[0] != CallbackPath)
            {
                return (404, Page("Not found", OnlyForLogin, false));
            }
            if (parts[0] != "GET")
            {
                return (405, Page("Not allowed", OnlyForLogin, false));
            }
            NameValueCollection query = HttpUtility.ParseQueryString(target.Length > 1 ? target[1] : string.Empty);
            string? state = query["state"];
            if (state == null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(_state)))
            {
                _log.Warn("Synode login invalid_state on callback.");
                return (400, Page("Login request not recognized",
                    "This response does not belong to the current login attempt. Start the login again from " + AppName + ".", false));
            }
            string? error = query["error"];
            string? code = query["code"];
            OAuthCallbackResult result;
            bool ok;
            if (!string.IsNullOrEmpty(error))
            {
                result = new OAuthCallbackResult(null, Truncate(error, 100), Truncate(query["error_description"], 500));
                ok = false;
            }
            else if (!string.IsNullOrEmpty(code))
            {
                result = new OAuthCallbackResult(code);
                ok = true;
            }
            else
            {
                return (400, Page("Login failed", "The login response is incomplete. Start the login again from " + AppName + ".", false));
            }
            return (200, _result.TrySetResult(result)
                ? Page(ok ? "Connected to Synode" : "Login cancelled", "You can close this tab and return to " + AppName + ".", ok)
                : Page("Already completed", "This login was already completed. You can close this tab.", true));
        }

        /// <summary>Reads the request head (up to the empty line); returns its first line, or null if nothing was sent.</summary>
        private static string? ReadRequestLine(NetworkStream stream)
        {
            var buffer = new byte[MaxRequestBytes];
            int length = 0;
            try
            {
                int read;
                while (length < buffer.Length && (read = stream.Read(buffer, length, buffer.Length - length)) > 0)
                {
                    length += read;
                    if (buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8) >= 0)
                    {
                        break;
                    }
                }
            }
            catch (IOException)
            {
                // read timeout / connection reset: use what was received
            }
            if (length == 0)
            {
                return null;
            }
            ReadOnlySpan<byte> head = buffer.AsSpan(0, length);
            int end = head.IndexOf("\r\n"u8);
            return Encoding.ASCII.GetString(end >= 0 ? head.Slice(0, end) : head);
        }

        private static void WriteResponse(NetworkStream stream, int status, string page)
        {
            byte[] body = Encoding.UTF8.GetBytes(page);
            string reason = status switch { 200 => "OK", 404 => "Not Found", 405 => "Method Not Allowed", _ => "Bad Request" };
            string head = "HTTP/1.1 " + status.ToString(CultureInfo.InvariantCulture) + " " + reason + "\r\n"
                + "Content-Type: text/html; charset=utf-8\r\n"
                + "Content-Length: " + body.Length.ToString(CultureInfo.InvariantCulture) + "\r\n"
                + "Cache-Control: no-store\r\n"
                + "X-Content-Type-Options: nosniff\r\n"
                + "Referrer-Policy: no-referrer\r\n"
                + "Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'\r\n"
                + "Connection: close\r\n\r\n";
            stream.Write(Encoding.ASCII.GetBytes(head));
            stream.Write(body);
            stream.Flush();
        }

        private static string Truncate(string? value, int max)
        {
            value ??= string.Empty;
            return value.Length > max ? value.Substring(0, max) : value;
        }

        private static string Page(string title, string text, bool ok)
        {
            return "<!DOCTYPE html>\n<html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n"
                + "<title>" + WebUtility.HtmlEncode(title) + " - Synode for Autodesk Inventor</title>\n"
                + "<style>body{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;"
                + "font-family:-apple-system,\"Segoe UI\",Roboto,Helvetica,Arial,sans-serif;color:#fff;background:linear-gradient(180deg,#000000,#2B575D)}"
                + "main{max-width:480px;margin:24px;padding:40px 32px;border-radius:10px;background:rgba(17,24,39,.85);text-align:center}"
                + "h1{font-size:22px;margin:0 0 12px}p{margin:0;line-height:1.5;color:#d1d5db}"
                + ".mark{font-size:44px;line-height:1;margin-bottom:16px;color:" + (ok ? "#4CAF50" : "#FB8C00") + "}</style></head>\n"
                + "<body><main><div class=\"mark\">" + (ok ? "&#10003;" : "&#9888;") + "</div><h1>" + WebUtility.HtmlEncode(title)
                + "</h1><p>" + WebUtility.HtmlEncode(text) + "</p></main></body></html>\n";
        }

        public void Dispose()
        {
            _result.TrySetCanceled();
            _listener.Stop();
        }
    }
}
