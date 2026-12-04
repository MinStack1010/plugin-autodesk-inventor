using System;
using System.Runtime.InteropServices;
using Synode.Inventor.AddIn.Commands;
using Synode.Inventor.AddIn.Services;
using Synode.Inventor.AddIn.Ui;
using Synode.Inventor.Core;
using Inv = global::Inventor;

namespace Synode.Inventor.AddIn
{
    /// <summary>
    /// Add-in entry point. Inventor creates this class from the ClassId in Synode.InventorExporter.addin
    /// (no COM registration/RegAsm needed). Equivalent to SwAddin (ConnectToSW/DisconnectFromSW) in the SolidWorks plugin.
    /// </summary>
    [Guid(AddInIds.AddInGuid)]
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    public sealed class StandardAddInServer : Inv.ApplicationAddInServer
    {
        private Inv.Application? _app;
        private ISynodeLogger? _log;
        private RibbonUi? _ui;
        private SynodeCommands? _synode;

        public void Activate(Inv.ApplicationAddInSite addInSiteObject, bool firstTime)
        {
            _log = FileLogger.CreateDefault();
            try
            {
                _app = addInSiteObject.Application;
                Inv.SoftwareVersion version = _app.SoftwareVersion;
                _log.Info("Activate: " + AddInIds.DisplayName + " " + typeof(StandardAddInServer).Assembly.GetName().Version +
                          " | Inventor " + version.DisplayVersion + " (major " + version.Major + ")" +
                          " | .NET " + Environment.Version + " | firstTime=" + firstTime);

                var messenger = new NativeMessageBox(MainWindowHandle);
                var documents = new InventorDocumentService(_app, _log);
                var exporter = new GlbExportService(_app, _log);
                var command = new ExportGlbCommand(
                    _app,
                    documents,
                    new InventorSaveFileDialogService(_app, _log),
                    exporter,
                    messenger,
                    _log);

                // Synode connection (same workflow as the SolidWorks add-in): Login/Logout and Upload to Library.
                _synode = new SynodeCommands(documents, exporter, messenger, _log, MainWindowHandle);
                _ui = new RibbonUi(_app, _log, new[]
                {
                    new RibbonButtonSpec(AddInIds.ExportButtonInternalName, AddInIds.ExportButtonText,
                        "Export the active part or assembly to a glTF 2.0 binary file (.glb).", "Synode: Export to GLB", "export-glb", command.Execute),
                    new RibbonButtonSpec(AddInIds.LoginButtonInternalName, AddInIds.LoginButtonText,
                        "Sign in to Synode in your web browser.", "Synode: Login to Synode", "login", _synode.ToggleLogin),
                    new RibbonButtonSpec(AddInIds.LogoutButtonInternalName, AddInIds.LogoutButtonText,
                        "Sign out of Synode on this computer (you can then sign in with another account).", "Synode: Logout from Synode", "logout", _synode.ToggleLogin),
                    new RibbonButtonSpec(AddInIds.UploadButtonInternalName, AddInIds.UploadButtonText,
                        "Export the active part or assembly to GLB and upload it to the Synode Asset Library.", "Synode: Upload to Library", "upload", _synode.Upload)
                });
                _ui.Create();
                _synode.LoginStateChanged += UpdateLoginButton;
                UpdateLoginButton();
                _log.Info("Activate completed.");
            }
            catch (Exception ex)
            {
                // Log, then rethrow so Inventor knows the add-in failed to load (do not swallow the error).
                _log.Error("Activate failed.", ex);
                throw;
            }
        }

        public void Deactivate()
        {
            try
            {
                _ui?.Dispose();
                _log?.Info("Deactivate completed.");
            }
            catch (COMException ex)
            {
                _log?.Error("Error while removing UI during Deactivate.", ex);
            }
            finally
            {
                _ui = null;
                if (_synode != null) _synode.LoginStateChanged -= UpdateLoginButton;
                _synode = null;
                ComHelper.Release(_app);
                _app = null;
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }

        /// <summary>Not used (legacy API; Inventor uses ControlDefinitions instead).</summary>
        public void ExecuteCommand(int commandID)
        {
        }

        /// <summary>No automation API is exposed.</summary>
        public object? Automation => null;

        /// <summary>Shows "Logout from Synode" while a Synode session is saved, otherwise "Login to Synode".</summary>
        private void UpdateLoginButton()
        {
            if (_ui == null || _synode == null) return;
            bool loggedIn = _synode.IsLoggedIn;
            _ui.SetButtonVisible(AddInIds.LoginButtonInternalName, !loggedIn);
            _ui.SetButtonVisible(AddInIds.LogoutButtonInternalName, loggedIn);
        }

        private IntPtr MainWindowHandle()
        {
            try
            {
                return _app == null ? IntPtr.Zero : new IntPtr(_app.MainFrameHWND);
            }
            catch (COMException)
            {
                return IntPtr.Zero;
            }
        }
    }
}
