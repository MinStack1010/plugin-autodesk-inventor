using System;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Synode.Inventor.AddIn.SynodeApi
{
    /// <summary>
    /// Synode connection settings: production defaults, overridable by the optional JSON file
    /// %LOCALAPPDATA%\SynodeExporter\Inventor\settings.json (keys synode_web_url, synode_client_id, synode_locale,
    /// auth_timeout_seconds, upload_timeout_seconds). Being a record, two loads compare equal when nothing changed.
    /// </summary>
    public sealed record SynodeSettings(string WebUrl, string ClientId, string Locale, double AuthTimeoutSeconds, double UploadTimeoutSeconds)
    {
        public const string DefaultWebUrl = "https://synode-plugin-test-dot-synode-rc.nn.r.appspot.com";
        public const string DefaultClientId = "synode-inventor";
        public const string DefaultLocale = "en";

        public static readonly SynodeSettings Default = new SynodeSettings(DefaultWebUrl, DefaultClientId, DefaultLocale, 300, 120);

        public static string FilePath { get; } = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SynodeExporter", "Inventor", "settings.json");

        private static readonly Regex ClientIdPattern = new Regex("^[A-Za-z0-9._-]{1,64}$");
        private static readonly Regex LocalePattern = new Regex("^[a-z]{2}$");

        /// <summary>Address of a page of the Synode web app, e.g. <c>/asset-library</c>.</summary>
        public string PageUrl(string path) => WebUrl + "/" + Locale + path;

        /// <summary>Re-read for every command; a missing file yields <see cref="Default"/>.</summary>
        public static SynodeSettings Load()
        {
            if (!File.Exists(FilePath))
            {
                return Default;
            }
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(FilePath));
                return Parse(doc.RootElement);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException || ex is SynodeException)
            {
                throw new SynodeException("Invalid Synode settings file (" + ex.Message + "):\n" + FilePath);
            }
        }

        private static SynodeSettings Parse(JsonElement data)
        {
            if (data.ValueKind != JsonValueKind.Object)
            {
                throw new SynodeException("settings.json must contain a JSON object");
            }
            return new SynodeSettings(
                ParseWebUrl(Text(data, "synode_web_url", DefaultWebUrl)),
                Match(data, "synode_client_id", DefaultClientId, ClientIdPattern),
                Match(data, "synode_locale", DefaultLocale, LocalePattern),
                Number(data, "auth_timeout_seconds", Default.AuthTimeoutSeconds),
                Number(data, "upload_timeout_seconds", Default.UploadTimeoutSeconds));
        }

        private static bool IsLoopbackHost(string host) =>
            host is "localhost" or "127.0.0.1" or "[::1]" or "::1";

        private static string Text(JsonElement data, string key, string fallback)
        {
            if (!data.TryGetProperty(key, out JsonElement value))
            {
                return fallback;
            }
            return value.ValueKind == JsonValueKind.String
                ? value.GetString()!.Trim()
                : throw new SynodeException("'" + key + "' must be a string");
        }

        private static string Match(JsonElement data, string key, string fallback, Regex pattern)
        {
            string value = Text(data, key, fallback);
            return pattern.IsMatch(value) ? value : throw new SynodeException("'" + key + "' has an invalid value");
        }

        private static double Number(JsonElement data, string key, double fallback)
        {
            if (!data.TryGetProperty(key, out JsonElement value))
            {
                return fallback;
            }
            return value.ValueKind == JsonValueKind.Number && value.GetDouble() is double number && number > 0 && !double.IsInfinity(number)
                ? number
                : throw new SynodeException("'" + key + "' must be a positive number");
        }

        /// <summary>Tokens are only sent over https, or over http to this computer (development).</summary>
        private static string ParseWebUrl(string value)
        {
            value = value.TrimEnd('/');
            if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || uri.Host.Length == 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0)
            {
                throw new SynodeException("'synode_web_url' must be the address of Synode, e.g. " + DefaultWebUrl);
            }
            if (uri.Scheme == Uri.UriSchemeHttp && !IsLoopbackHost(uri.Host.ToLowerInvariant()))
            {
                throw new SynodeException("'synode_web_url' must use https:// (http:// is only allowed for localhost)");
            }
            return value;
        }
    }
}
