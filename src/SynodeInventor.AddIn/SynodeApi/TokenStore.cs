using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Synode.Inventor.AddIn.SynodeApi
{
    /// <summary>Saved Synode session of the add-in (tokens, user, workspace). The password is never known.</summary>
    public sealed class SynodeSession
    {
        public int Version { get; set; } = TokenStore.SessionVersion;
        public string WebUrl { get; set; } = "";
        public string ClientId { get; set; } = "";
        public string AccessToken { get; set; } = "";
        public string? RefreshToken { get; set; }

        /// <summary>Expiry of the access token, Unix time in seconds.</summary>
        public double ExpiresAt { get; set; }
        public string? OrganizationId { get; set; }
        public string? WorkspaceId { get; set; }
        public string? OrganizationName { get; set; }
        public string? WorkspaceName { get; set; }
        public string? UserId { get; set; }
        public string? UserEmail { get; set; }
        public string? UserName { get; set; }

        public SynodeSession Clone() => (SynodeSession)MemberwiseClone();

        public static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
    }

    /// <summary>
    /// Stores the session encrypted with DPAPI for the current Windows user in
    /// %APPDATA%\SynodeExporter\Inventor\session.bin (outside the add-in folder, so reinstalling keeps it;
    /// it cannot be decrypted by another user or computer). Writes are atomic (temporary file + move).
    /// </summary>
    public sealed class TokenStore
    {
        public const int SessionVersion = 1;
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SynodeExporter.Inventor.session.v1");

        public string Path { get; } = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SynodeExporter", "Inventor", "session.bin");

        /// <summary>Returns the saved session, or null if there is none or it cannot be read (e.g. copied from another user).</summary>
        public SynodeSession? Load()
        {
            try
            {
                if (!File.Exists(Path))
                {
                    return null;
                }
                byte[] json = ProtectedData.Unprotect(File.ReadAllBytes(Path), Entropy, DataProtectionScope.CurrentUser);
                SynodeSession? session = JsonSerializer.Deserialize<SynodeSession>(json);
                return session != null && session.Version == SessionVersion && !string.IsNullOrEmpty(session.AccessToken) ? session : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is CryptographicException || ex is JsonException)
            {
                return null;
            }
        }

        public void Save(SynodeSession session)
        {
            byte[] data = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(session), Entropy, DataProtectionScope.CurrentUser);
            string folder = System.IO.Path.GetDirectoryName(Path)!;
            Directory.CreateDirectory(folder);
            string temp = System.IO.Path.Combine(folder, ".session-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.WriteAllBytes(temp, data);
                File.Move(temp, Path, true);
            }
            finally
            {
                Synode.Inventor.Core.ExportPathHelper.TryDelete(temp, null); // no-op once moved
            }
        }

        public void Clear()
        {
            if (File.Exists(Path))
            {
                File.Delete(Path);
            }
        }
    }
}
