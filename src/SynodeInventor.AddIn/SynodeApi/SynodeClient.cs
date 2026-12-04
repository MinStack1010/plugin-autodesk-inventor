using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using Synode.Inventor.Core;

namespace Synode.Inventor.AddIn.SynodeApi
{
    /// <summary>Progress of a long operation: <paramref name="percent"/> 0-100, or negative when unknown.</summary>
    public delegate void ProgressCallback(int percent, string message);

    /// <summary>Result of a successful Asset Library upload.</summary>
    public sealed record SynodeUploadResult(string AssetId, string Name, long Size);

    /// <summary>
    /// Connection of the add-in to Synode (same plugin API contract as the SolidWorks / Fusion add-ins):
    /// browser login (<see cref="OAuthLogin"/>), saved session (<see cref="TokenStore"/>) with automatic refresh,
    /// and chunked GLB upload to the Asset Library of the workspace chosen at login. No Inventor API call,
    /// so it can run on a worker thread. Thread safe.
    /// </summary>
    public sealed class SynodeClient
    {
        private const string HealthPath = "/plugin-api/health";
        private const string HealthService = "synode-plugin-api";
        private const string TokenPath = "/plugin-api/oauth/token";
        private const string MePath = "/plugin-api/me";
        private const string UploadsPath = "/plugin-api/assets/uploads";
        private const string ChunkPath = "/plugin-api/assets/uploads/chunks/";
        private const string UploadTokenHeader = "X-Synode-Upload-Token";
        public const string AssetLibraryPath = "/asset-library";

        private const double RequestTimeoutSeconds = 30;
        private const double HealthTimeoutSeconds = 10;
        private const double RefreshMarginSeconds = 60;
        private const double MinValidSeconds = 5;
        private const double DefaultExpiresInSeconds = 900;
        private const double MaxExpiresInSeconds = 30 * 24 * 3600;
        private static readonly int[] RetryDelaysMs = { 1000, 2000, 4000 };

        private const long MinGlbBytes = 20;
        private const long MaxGlbBytes = 1024L * 1024 * 1024;
        private const long MaxChunkBytes = 64L * 1024 * 1024;
        private const int MaxAssetNameLength = 200;

        private const string SettingsHint = "'synode_web_url' in the Synode settings (settings.json)";
        private static readonly Regex ControlCharacters = new Regex("[\\x00-\\x1f\\x7f]");
        private static readonly Regex Whitespace = new Regex("\\s+");

        private readonly object _sync = new object();
        private readonly TokenStore _store = new TokenStore();
        private readonly ISynodeLogger _log;
        private SynodeSession? _session;
        private bool _loaded;

        public SynodeClient(SynodeSettings settings, ISynodeLogger log)
        {
            Settings = settings;
            _log = log;
        }

        public SynodeSettings Settings { get; }

        private string WebUrl => Settings.WebUrl;

        /// <summary>Set when the session could only be kept in memory (lost when Inventor closes).</summary>
        public string? StorageWarning { get; private set; }

        // ------------------------------------------------------------- session
        /// <summary>Copy of the saved session, if it was created for the configured Synode address and client id.</summary>
        private SynodeSession Session
        {
            get
            {
                lock (_sync)
                {
                    return CurrentSession()?.Clone() ?? new SynodeSession();
                }
            }
        }

        public bool IsLoggedIn
        {
            get
            {
                SynodeSession session = Session;
                return session.AccessToken.Length > 0 && (!string.IsNullOrEmpty(session.RefreshToken) || Remaining(session) > MinValidSeconds);
            }
        }

        private string UserLabel
        {
            get
            {
                SynodeSession session = Session;
                string name = (session.UserName ?? string.Empty).Trim();
                string email = (session.UserEmail ?? string.Empty).Trim();
                if (name.Length > 0 && email.Length > 0 && name != email)
                {
                    return name + " (" + email + ")";
                }
                return name.Length > 0 ? name : email.Length > 0 ? email : "Synode user";
            }
        }

        public string WorkspaceLabel
        {
            get
            {
                SynodeSession session = Session;
                string[] names = new[] { session.OrganizationName, session.WorkspaceName }
                    .Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!.Trim()).ToArray();
                return names.Length > 0 ? string.Join(" / ", names) : session.WorkspaceId ?? string.Empty;
            }
        }

        /// <summary>Forgets the session on this computer (the next upload asks to log in again).</summary>
        public void Logout()
        {
            lock (_sync)
            {
                try
                {
                    _store.Clear();
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    throw new SynodeException("The saved Synode session could not be deleted (" + ex.Message + "):\n" + _store.Path);
                }
                _session = null;
                _loaded = true;
            }
        }

        private SynodeSession? CurrentSession()
        {
            if (!_loaded)
            {
                _loaded = true;
                SynodeSession? stored = _store.Load();
                if (stored != null && stored.WebUrl == WebUrl && stored.ClientId == Settings.ClientId)
                {
                    _session = stored;
                }
            }
            return _session;
        }

        // --------------------------------------------------------------- login
        /// <summary>Checks that <c>synode_web_url</c> is Synode with the plugin API, before the browser is opened.</summary>
        public void CheckServer(CancellationToken cancel = default)
        {
            JsonObject? health = null;
            try
            {
                health = SynodeHttp.Send("GET", WebUrl + HealthPath, timeoutSeconds: HealthTimeoutSeconds, cancel: cancel);
            }
            catch (SynodeHttpException ex) when (ex.Status == 0)
            {
                throw new SynodeException("Cannot reach Synode Projects at " + WebUrl + ". Check that it is running and "
                    + SettingsHint + ".\n\n" + ex.Description);
            }
            catch (SynodeHttpException)
            {
                // reported below: not the plugin API
            }
            if (SynodeHttp.Text(health, "service") != HealthService)
            {
                throw new SynodeException(WebUrl + " did not answer like Synode Projects with the plugin API (/plugin-api). Check " + SettingsHint + ".");
            }
        }

        /// <summary>Prepares a browser login: open <see cref="OAuthLogin.AuthorizeUrl"/>, then call <see cref="CompleteLogin"/>.</summary>
        public OAuthLogin StartLogin()
        {
            try
            {
                return new OAuthLogin(WebUrl, Settings.Locale, Settings.ClientId, _log);
            }
            catch (SocketException ex)
            {
                throw new AuthException("Cannot prepare the Synode login: the add-in could not listen on 127.0.0.1 (" + ex.Message + ").");
            }
        }

        /// <summary>Waits for the browser (auth_timeout_seconds), exchanges the code for a session and saves it.</summary>
        public void CompleteLogin(OAuthLogin flow, CancellationToken cancel = default)
        {
            OAuthCallbackResult result = flow.WaitForCallback(TimeSpan.FromSeconds(Settings.AuthTimeoutSeconds), cancel);
            if (!string.IsNullOrEmpty(result.Error))
            {
                throw new AuthException(result.Error == "access_denied"
                    ? "The Synode login was cancelled in the web browser."
                    : "The Synode login failed: " + (string.IsNullOrEmpty(result.ErrorDescription) ? result.Error : result.ErrorDescription));
            }
            if (string.IsNullOrEmpty(result.Code))
            {
                throw new AuthException("Synode did not return an authorization code. Try again.");
            }
            JsonObject response;
            try
            {
                response = SynodeHttp.Send("POST", WebUrl + TokenPath, new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["client_id"] = Settings.ClientId,
                    ["redirect_uri"] = flow.RedirectUri,
                    ["code"] = result.Code,
                    ["code_verifier"] = flow.CodeVerifier
                }, timeoutSeconds: RequestTimeoutSeconds, cancel: cancel);
            }
            catch (SynodeHttpException ex) when (ex.Code == "unauthorized_client")
            {
                throw new AuthException("This Synode server (" + WebUrl + ") does not recognise the plugin client '" + Settings.ClientId
                    + "'. The Synode web app must be deployed with this client registered.");
            }
            catch (SynodeHttpException ex) when (ex.Code is "invalid_grant" or "invalid_request")
            {
                throw new AuthException("The Synode login could not be completed: " + ex.Description + " Try again.");
            }
            catch (SynodeHttpException ex)
            {
                throw Translate(ex);
            }
            Remember(SessionFrom(response, new SynodeSession()));
            _log.Info("Logged in to Synode as " + UserLabel + " (workspace " + (WorkspaceLabel.Length > 0 ? WorkspaceLabel : "-") + ").");
        }

        // -------------------------------------------------------------- tokens
        /// <summary>Returns a valid access token; it is refreshed when it expires within a minute (or when forced).</summary>
        private string AccessToken(bool forceRefresh, CancellationToken cancel)
        {
            lock (_sync)
            {
                SynodeSession session = CurrentSession()
                    ?? throw new AuthException("You are not logged in to Synode. Click 'Login to Synode' first.");
                double remaining = Remaining(session);
                if (!forceRefresh && remaining > RefreshMarginSeconds)
                {
                    return session.AccessToken;
                }
                bool stillValid = !forceRefresh && remaining > MinValidSeconds;
                if (string.IsNullOrEmpty(session.RefreshToken))
                {
                    if (stillValid)
                    {
                        return session.AccessToken;
                    }
                    Forget();
                    throw new AuthException("Your Synode session has expired. Log in to Synode again.");
                }
                var body = new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = Settings.ClientId,
                    ["refresh_token"] = session.RefreshToken
                };
                if (!string.IsNullOrEmpty(session.OrganizationId) && !string.IsNullOrEmpty(session.WorkspaceId))
                {
                    body["organization_id"] = session.OrganizationId;
                    body["workspace_id"] = session.WorkspaceId;
                }
                JsonObject response;
                try
                {
                    // The previous access token is sent too: the Synode account service expects it with the refresh token.
                    response = SynodeHttp.Send("POST", WebUrl + TokenPath, body,
                        headers: new Dictionary<string, string> { ["Authorization"] = "Bearer " + session.AccessToken },
                        timeoutSeconds: RequestTimeoutSeconds, cancel: cancel);
                }
                catch (SynodeHttpException ex) when (ex.Status is 400 or 401 or 403)
                {
                    Forget();
                    throw new AuthException("Your Synode session has expired or was revoked. Log in to Synode again.");
                }
                catch (SynodeHttpException) when (stillValid)
                {
                    return session.AccessToken; // temporary failure: the current token still works
                }
                catch (SynodeHttpException ex)
                {
                    throw Translate(ex);
                }
                SynodeSession refreshed = SessionFrom(response, session);
                Remember(refreshed);
                return refreshed.AccessToken;
            }
        }

        /// <summary>Checks the session with Synode (<c>/plugin-api/me</c>).</summary>
        public void Me(CancellationToken cancel = default) =>
            Api(() => Request("GET", MePath, null, null, null, RequestTimeoutSeconds, cancel));

        // -------------------------------------------------------------- upload
        /// <summary>Same normalization as the plugin API: no control characters, single spaces, at most 200 characters.</summary>
        public static string CleanAssetName(string? value)
        {
            string text = Whitespace.Replace(ControlCharacters.Replace(value ?? string.Empty, string.Empty), " ").Trim();
            return (text.Length > MaxAssetNameLength ? text.Substring(0, MaxAssetNameLength) : text).Trim();
        }

        /// <summary>
        /// Uploads a GLB file (already validated by the export) to the Asset Library of the session's workspace.
        /// <paramref name="cancel"/> is checked before each chunk and between retries (<see cref="OperationCanceledException"/>).
        /// </summary>
        public SynodeUploadResult UploadGlb(string path, string name, ProgressCallback progress, CancellationToken cancel = default)
        {
            string fileName = Path.GetFileName(path);
            long size = new FileInfo(path).Length;
            if (size < MinGlbBytes || size > MaxGlbBytes)
            {
                throw new SynodeException("'" + fileName + "' is " + Megabytes(size) + "; the Asset Library accepts GLB files up to 1 GB.");
            }
            string assetName = CleanAssetName(name);
            if (assetName.Length == 0)
            {
                assetName = CleanAssetName(Path.GetFileNameWithoutExtension(fileName));
            }
            if (assetName.Length == 0)
            {
                assetName = "Model";
            }
            // Only real byte counts are reported as a percentage; -1 = unknown progress (marquee).
            void Report(long sent, string message) => progress(sent < 0 ? -1 : (int)Math.Min(100, sent * 100 / size), message);

            cancel.ThrowIfCancellationRequested();
            Report(-1, "Preparing upload...");
            JsonObject started = Api(() => Request("POST", UploadsPath,
                new Dictionary<string, object> { ["name"] = assetName, ["fileName"] = fileName, ["size"] = size, ["client"] = Settings.ClientId },
                null, null, RequestTimeoutSeconds, cancel));

            string? uploadToken = SynodeHttp.Text(started, "uploadToken");
            long chunkSize = Count(started, "chunkSize");
            long totalChunks = Count(started, "totalChunks");
            if (string.IsNullOrEmpty(uploadToken) || chunkSize <= 0 || chunkSize > MaxChunkBytes
                || totalChunks != Math.Max(1, (size + chunkSize - 1) / chunkSize))
            {
                throw new SynodeException("Synode answered the upload request in an unexpected way. Check " + SettingsHint
                    + " and that the add-in is up to date.");
            }

            using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            for (long index = 0; index < totalChunks; index++)
            {
                cancel.ThrowIfCancellationRequested();
                long before = index * chunkSize;
                var data = new byte[(int)Math.Min(chunkSize, size - before)];
                if (stream.ReadAtLeast(data, data.Length, false) != data.Length)
                {
                    throw new SynodeException("'" + fileName + "' changed while it was being uploaded. Try again.");
                }
                bool last = index == totalChunks - 1;
                // The last part also creates the asset on the server, so its duration is not byte progress.
                Report(before > 0 ? before : -1, !last ? "Uploading to Synode... (" + Megabytes(before) + " of " + Megabytes(size) + ")"
                    : totalChunks > 1 ? "Uploading final chunk and creating asset..." : "Uploading to Synode and creating asset...");
                string token = uploadToken;
                long chunk = index;
                JsonObject result = Api(() => UploadChunk(chunk, data, token, cancel));
                long sent = before + data.Length;
                if (SynodeHttp.Flag(result, "done"))
                {
                    Report(sent, "Finalizing asset...");
                    JsonNode? asset = result["asset"];
                    return new SynodeUploadResult(SynodeHttp.Text(asset, "_id") ?? string.Empty, SynodeHttp.Text(asset, "name") ?? assetName, size);
                }
                Report(sent, "Uploading to Synode... (" + Megabytes(sent) + " of " + Megabytes(size) + ")");
                uploadToken = SynodeHttp.Text(result, "uploadToken");
                if (string.IsNullOrEmpty(uploadToken))
                {
                    throw new SynodeException("Synode did not continue the upload (no upload token was returned). Try again.");
                }
            }
            throw new SynodeException("Synode did not confirm the upload. Check the Asset Library, then try again.");
        }

        // ----------------------------------------------------------- internals
        private JsonObject UploadChunk(long index, byte[] data, string uploadToken, CancellationToken cancel)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    return Request("PUT", ChunkPath + index.ToString(CultureInfo.InvariantCulture), null, data, uploadToken,
                        Settings.UploadTimeoutSeconds, cancel);
                }
                catch (SynodeHttpException ex) when (ex.Retryable && attempt < RetryDelaysMs.Length)
                {
                    _log.Warn("Synode upload: chunk " + index + " failed (" + ex.Code + "), retrying in " + RetryDelaysMs[attempt] + " ms.");
                    cancel.WaitHandle.WaitOne(RetryDelaysMs[attempt]);
                    cancel.ThrowIfCancellationRequested();
                }
            }
        }

        /// <summary>Authorized plugin API request (throws SynodeHttpException). A 401 is retried once with a refreshed token.</summary>
        private JsonObject Request(string method, string path, object? json, byte[]? data, string? uploadToken,
            double timeoutSeconds, CancellationToken cancel)
        {
            for (int attempt = 0; ; attempt++)
            {
                var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer " + AccessToken(attempt == 1, cancel) };
                if (uploadToken != null)
                {
                    headers[UploadTokenHeader] = uploadToken;
                }
                try
                {
                    return SynodeHttp.Send(method, WebUrl + path, json, data, headers, timeoutSeconds, cancel);
                }
                catch (SynodeHttpException ex) when (ex.Status == 401 && attempt == 0)
                {
                    // retried with a refreshed token
                }
            }
        }

        private T Api<T>(Func<T> call)
        {
            try
            {
                return call();
            }
            catch (SynodeHttpException ex)
            {
                throw Translate(ex);
            }
        }

        /// <summary>User-facing error for a failed plugin API request.</summary>
        private SynodeException Translate(SynodeHttpException ex)
        {
            if (ex.Status == 401 || ex.Code is "invalid_token" or "workspace_required")
            {
                Forget();
                return new AuthException("Your Synode session is no longer valid. Log in to Synode again.\n\n(" + ex.Description + ")");
            }
            if (ex.Status == 0)
            {
                return new SynodeException("Cannot reach Synode Projects at " + WebUrl + ".\n\n" + ex.Description);
            }
            if (ex.Code is "invalid_response" or "unexpected_redirect" or "not_found" || ex.Status is 404 or 405)
            {
                return new SynodeException(ex.Description + "\n\nCheck " + SettingsHint + " (" + WebUrl
                    + "): it must be the address of Synode Projects with the plugin API (/plugin-api).");
            }
            return new SynodeException(ex.Code == "rate_limited"
                ? "Synode received too many requests. Wait a minute, then try again."
                : ex.Description);
        }

        /// <summary>Session from a token response; values missing from the response are kept from <paramref name="baseSession"/>.</summary>
        private SynodeSession SessionFrom(JsonObject response, SynodeSession baseSession)
        {
            string accessToken = SynodeHttp.Text(response, "access_token") is { Length: > 0 } token
                ? token
                : throw new SynodeException("Synode did not return an access token.");
            double expiresIn = SynodeHttp.Number(response, "expires_in") ?? DefaultExpiresInSeconds;
            SynodeSession session = baseSession.Clone();
            session.WebUrl = WebUrl;
            session.ClientId = Settings.ClientId;
            session.AccessToken = accessToken;
            session.ExpiresAt = SynodeSession.Now() + Math.Clamp(double.IsNaN(expiresIn) ? 0 : expiresIn, 0, MaxExpiresInSeconds);
            session.RefreshToken = ValueOr(response, "refresh_token", session.RefreshToken);
            session.OrganizationId = ValueOr(response, "organization_id", session.OrganizationId);
            session.WorkspaceId = ValueOr(response, "workspace_id", session.WorkspaceId);
            session.OrganizationName = ValueOr(response, "organization_name", session.OrganizationName);
            session.WorkspaceName = ValueOr(response, "workspace_name", session.WorkspaceName);
            if (response["user"] is JsonObject user)
            {
                session.UserId = ValueOr(user, "id", string.Empty);
                session.UserEmail = ValueOr(user, "email", string.Empty);
                session.UserName = ValueOr(user, "name", string.Empty);
            }
            return session;
        }

        private static string? ValueOr(JsonObject data, string key, string? fallback) =>
            SynodeHttp.Text(data, key) is { Length: > 0 } text ? text : fallback;

        private static long Count(JsonObject data, string key) =>
            data[key] is JsonValue value && value.TryGetValue(out long number) && number > 0 ? number : 0;

        private static double Remaining(SynodeSession session) => session.ExpiresAt - SynodeSession.Now();

        private static string Megabytes(long size) =>
            (size / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";

        private void Remember(SynodeSession session)
        {
            lock (_sync)
            {
                _session = session;
                _loaded = true;
                try
                {
                    _store.Save(session);
                    StorageWarning = null;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is CryptographicException)
                {
                    _log.Warn("The Synode session could not be saved: " + ex.Message);
                    StorageWarning = "The Synode session could not be saved on this computer (" + ex.Message
                        + "). You will have to log in again after restarting Inventor.";
                }
            }
        }

        /// <summary>
        /// Drops an expired / revoked session. The in-memory session is cleared first, so even if the file cannot
        /// be deleted the add-in treats the user as logged out.
        /// </summary>
        private void Forget()
        {
            lock (_sync)
            {
                _session = null;
                _loaded = true;
                try
                {
                    _store.Clear();
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // best effort: the caller is already reporting an AuthException to the user
                }
            }
        }
    }
}
