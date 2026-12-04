using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;
using Synode.Inventor.AddIn.Services;
using Synode.Inventor.AddIn.SynodeApi;
using Synode.Inventor.AddIn.Ui;
using Synode.Inventor.Core;

namespace Synode.Inventor.AddIn.Commands
{
    /// <summary>
    /// "Login to Synode / Logout from Synode" and "Upload to Library" commands. The GLB is produced by the existing
    /// Inventor export (<see cref="GlbExportService"/>, native glTF translator) on the Inventor thread; the network
    /// work (login wait, upload) runs on a worker thread behind <see cref="ProgressForm"/>.
    /// </summary>
    internal sealed class SynodeCommands
    {
        private const string UploadTitle = "Uploading 3D Model to Synode";
        private const string SignInTitle = "Signing in to Synode";

        private readonly InventorDocumentService _documents;
        private readonly GlbExportService _exporter;
        private readonly IUserMessenger _messages;
        private readonly ISynodeLogger _log;
        private readonly Func<IntPtr> _owner;
        private SynodeClient? _client;
        private bool _busy;

        public SynodeCommands(InventorDocumentService documents, GlbExportService exporter, IUserMessenger messages,
            ISynodeLogger log, Func<IntPtr> owner)
        {
            _documents = documents;
            _exporter = exporter;
            _messages = messages;
            _log = log;
            _owner = owner;
        }

        /// <summary>Raised after a login or logout attempt (or a rejected session) so the ribbon can switch Login/Logout.</summary>
        public event Action? LoginStateChanged;

        public bool IsLoggedIn
        {
            get
            {
                try
                {
                    return Client.IsLoggedIn;
                }
                catch (SynodeException ex)
                {
                    // Invalid settings.json: show "Login" and report the problem when the user clicks.
                    _log.Warn("Synode settings: " + ex.Message);
                    return false;
                }
            }
        }

        /// <summary>Client for the current settings; recreated only when settings.json changed.</summary>
        private SynodeClient Client
        {
            get
            {
                SynodeSettings settings = SynodeSettings.Load();
                if (_client == null || !_client.Settings.Equals(settings))
                {
                    _client = new SynodeClient(settings, _log);
                }
                return _client;
            }
        }

        /// <summary>Shared by the Login and Logout buttons: logs out when a session exists, otherwise logs in.</summary>
        public void ToggleLogin()
        {
            bool loggingOut = false;
            RunExclusive(() =>
            {
                SynodeClient client = Client;
                loggingOut = client.IsLoggedIn;
                if (loggingOut)
                {
                    client.Logout();
                    _log.Info("Logged out of Synode.");
                    _messages.Info("Logout Successful", "You have successfully signed out of Synode.");
                    return;
                }
                ProgressForm.Run(_owner(), SignInTitle, "Connecting to Synode...", (progress, cancel) => client.CheckServer(cancel));
                using (OAuthLogin flow = client.StartLogin())
                {
                    // The Synode authorize page sends the user to the login page first when needed,
                    // then shows the plugin authorization page and redirects back to 127.0.0.1.
                    _log.Info("Synode login authorize URL: " + flow.AuthorizeUrl);
                    OpenBrowser(flow.AuthorizeUrl);
                    ProgressForm.Run(_owner(), SignInTitle, "Complete sign in in your browser...",
                        (progress, cancel) => client.CompleteLogin(flow, cancel));
                }
                if (!string.IsNullOrEmpty(client.StorageWarning))
                {
                    _messages.Warning("Synode", client.StorageWarning);
                }
                _messages.Info("Login Successful", "You have successfully signed in to Synode.");
            },
            ex =>
            {
                string message = loggingOut ? "Unable to sign out of Synode. Please try again." : "Unable to sign in to Synode. Please try again.";
                _messages.Error(loggingOut ? "Logout Failed" : "Login Failed", ex is SynodeException ? message + "\n\n" + ex.Message : message);
            });
        }

        public void Upload()
        {
            string tempPath = Path.Combine(Path.GetTempPath(), "synode-inventor-" + Guid.NewGuid().ToString("N") + ".glb");
            RunExclusive(() =>
            {
                try
                {
                    SynodeClient client = Client;
                    if (!client.IsLoggedIn)
                    {
                        throw new AuthException("Sign in to Synode before uploading.");
                    }
                    // Throws ExportException (no document / not a part or assembly / no geometry).
                    ExportableDocument doc = _documents.GetActiveExportableDocument();
                    _log.Info("Synode upload: " + doc.Describe());
                    string assetName;
                    using (var dialog = new UploadSettingsForm(doc.DisplayName, client.WorkspaceLabel))
                    {
                        if (dialog.ShowDialog(Owner) != DialogResult.OK) return;
                        assetName = dialog.AssetName;
                    }
                    ProgressForm.Run(_owner(), UploadTitle, "Validating session...", (progress, cancel) => client.Me(cancel));
                    string path = tempPath;
                    // Like the Fusion / SolidWorks add-ins, only the GLB is uploaded: Synode generates the
                    // thumbnail when the asset is first opened in the Asset Library.
                    SynodeUploadResult result = ProgressForm.RunStaged(_owner(), UploadTitle, "Preparing model...", "Upload completed successfully.",
                        (progress, cancel) =>
                        {
                            progress(-1, "Exporting 3D model...");
                            // Existing Inventor export (native glTF translator + GLB validation) - must run on the Inventor thread.
                            path = _exporter.Export(doc.Document, tempPath).OutputPath;
                        },
                        (progress, cancel) => client.UploadGlb(path, assetName, progress, cancel));
                    _log.Info("Synode upload completed: asset '" + result.Name + "' (" + result.AssetId + ", " + result.Size + " bytes).");
                    using (var success = new UploadSuccessForm(result.Name))
                    {
                        if (success.ShowDialog(Owner) == DialogResult.Yes)
                        {
                            OpenAssetLibrary(client.Settings.PageUrl(SynodeClient.AssetLibraryPath));
                        }
                    }
                }
                finally
                {
                    ExportPathHelper.TryDelete(tempPath, _log);
                }
            },
            ex =>
            {
                string message = ex is SynodeException || ex is ExportException ? ex.Message : "Unable to upload to Synode. Please try again.";
                if (ex is ExportException export && export.Code != ExportErrorCode.TranslatorFailed)
                {
                    _messages.Warning("Upload Failed", message);
                }
                else
                {
                    _messages.Error("Upload Failed", message);
                }
            });
        }

        /// <summary>
        /// Runs a command unless another Synode command is running, reports its failure (cancel is silent) and
        /// refreshes the Login/Logout button: a login, a logout or an expired session may have changed it.
        /// </summary>
        private void RunExclusive(Action command, Action<Exception> showError)
        {
            if (_busy) return;
            _busy = true;
            try
            {
                command();
            }
            catch (OperationCanceledException)
            {
                // cancelled by the user
            }
            catch (Exception ex)
            {
                _log.Warn("Synode command failed: " + ex.GetType().Name + ": " + ex.Message);
                showError(ex);
            }
            finally
            {
                _busy = false;
                try
                {
                    LoginStateChanged?.Invoke();
                }
                catch (Exception ex)
                {
                    _log.Error("Updating the Login/Logout button failed.", ex);
                }
            }
        }

        private void OpenAssetLibrary(string url)
        {
            try
            {
                OpenBrowser(url);
            }
            catch (Exception ex)
            {
                _log.Warn("Could not open Synode Asset Library: " + ex.GetType().Name);
                _messages.Warning("Open Asset Library", "The asset was uploaded, but the browser could not be opened.");
            }
        }

        private static void OpenBrowser(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

        private IWin32Window? Owner
        {
            get
            {
                IntPtr handle = _owner();
                return handle == IntPtr.Zero ? null : new WindowOwner(handle);
            }
        }

        private sealed record WindowOwner(IntPtr Handle) : IWin32Window;
    }
}
