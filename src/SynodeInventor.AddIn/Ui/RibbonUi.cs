using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Inventor;
using Synode.Inventor.Core;

namespace Synode.Inventor.AddIn.Ui
{
    /// <summary>Description of one Synode ribbon button; <paramref name="Icon"/> is the embedded PNG name (Resources/Icons/&lt;Icon&gt;-16/32.png).</summary>
    internal sealed record RibbonButtonSpec(string InternalName, string Text, string Description, string Tooltip, string Icon, Action OnExecute);

    /// <summary>
    /// Creates (idempotently) the "Synode" tab &gt; "Synode" panel with the Synode buttons
    /// ("Export to GLB", "Login to Synode" or "Logout from Synode", "Upload to Library") in the Part and Assembly ribbons,
    /// and removes them cleanly when the add-in is unloaded.
    /// </summary>
    internal sealed class RibbonUi : IDisposable
    {
        private readonly Application _app;
        private readonly ISynodeLogger _log;
        private readonly IReadOnlyList<RibbonButtonSpec> _specs;
        private readonly List<ButtonEntry> _buttons = new List<ButtonEntry>();
        private readonly HashSet<string> _hidden = new HashSet<string>(StringComparer.Ordinal);
        private UserInterfaceEvents? _uiEvents;
        private bool _disposed;

        private sealed record ButtonEntry(RibbonButtonSpec Spec, ButtonDefinition Button, ButtonDefinitionSink_OnExecuteEventHandler Handler,
            stdole.IPictureDisp? SmallIcon, stdole.IPictureDisp? LargeIcon);

        public RibbonUi(Application app, ISynodeLogger log, IReadOnlyList<RibbonButtonSpec> buttons)
        {
            _app = app ?? throw new ArgumentNullException(nameof(app));
            _log = log ?? throw new ArgumentNullException(nameof(log));
            _specs = buttons ?? throw new ArgumentNullException(nameof(buttons));
        }

        public void Create()
        {
            ControlDefinitions defs = _app.CommandManager.ControlDefinitions;
            foreach (RibbonButtonSpec spec in _specs)
            {
                stdole.IPictureDisp? small = null;
                stdole.IPictureDisp? large = null;
                ButtonDefinition? button = FindButton(defs, spec.InternalName);
                if (button == null)
                {
                    small = IconFactory.Create(spec.Icon, 16, _log); // StandardIcon
                    large = IconFactory.Create(spec.Icon, 32, _log); // LargeIcon
                    button = defs.AddButtonDefinition(
                        spec.Text,
                        spec.InternalName,
                        CommandTypesEnum.kNonShapeEditCmdType,
                        AddInIds.ClientId,
                        spec.Description,
                        spec.Tooltip,
                        (object?)small ?? Type.Missing,
                        (object?)large ?? Type.Missing,
                        ButtonDisplayEnum.kAlwaysDisplayText);
                    _log.Info("Button definition created: " + spec.InternalName + (small == null ? " (no icon)" : " (with icon)"));
                }
                else
                {
                    _log.Info("Reusing existing button definition: " + spec.InternalName);
                }

                ButtonDefinitionSink_OnExecuteEventHandler handler = context => spec.OnExecute();
                button.OnExecute += handler;
                _buttons.Add(new ButtonEntry(spec, button, handler, small, large));
            }

            _uiEvents = _app.UserInterfaceManager.UserInterfaceEvents;
            _uiEvents.OnResetRibbonInterface += OnResetRibbonInterface;

            BuildRibbon();
        }

        /// <summary>
        /// Shows or hides a button in the Synode panel of every ribbon. The Inventor API does not allow renaming a
        /// ButtonDefinition, so "Login to Synode" and "Logout from Synode" are two buttons of which only one is visible.
        /// The state is remembered and re-applied when Inventor resets the ribbon.
        /// </summary>
        public void SetButtonVisible(string internalName, bool visible)
        {
            if (visible)
            {
                _hidden.Remove(internalName);
            }
            else
            {
                _hidden.Add(internalName);
            }
            ForEachRibbon("update the Synode buttons in", (ribbon, tab, panel) =>
            {
                if (panel != null)
                {
                    ApplyVisibility(panel);
                }
            });
        }

        private void ApplyVisibility(RibbonPanel panel)
        {
            foreach (CommandControl control in panel.CommandControls)
            {
                bool visible = !_hidden.Contains(control.InternalName);
                if (control.Visible != visible && _specs.Any(spec => spec.InternalName == control.InternalName))
                {
                    control.Visible = visible;
                }
            }
        }

        private void BuildRibbon()
        {
            ForEachRibbon("create UI in", (ribbon, tab, panel) =>
            {
                tab ??= ribbon.RibbonTabs.Add(AddInIds.TabDisplayName, AddInIds.TabInternalName, AddInIds.ClientId, "", false, false);
                panel ??= tab.RibbonPanels.Add(AddInIds.PanelDisplayName, AddInIds.PanelInternalName, AddInIds.ClientId, "", false);
                foreach (ButtonEntry entry in _buttons)
                {
                    if (!panel.CommandControls.Cast<CommandControl>().Any(c => c.InternalName == entry.Spec.InternalName))
                    {
                        panel.CommandControls.AddButton(entry.Button, true, true, "", false);
                    }
                }
                ApplyVisibility(panel);
                _log.Info("Ribbon '" + ribbon.InternalName + "': tab/panel/buttons ready.");
            });
        }

        private void RemoveRibbonItems()
        {
            ForEachRibbon("remove UI from", (ribbon, tab, panel) =>
            {
                panel?.Delete();
                // Only delete the tab if it belongs to Synode and has no other panels left.
                if (tab != null && tab.RibbonPanels.Count == 0)
                {
                    tab.Delete();
                }
            });
        }

        /// <summary>
        /// Runs <paramref name="action"/> with the Synode tab and panel (null when missing) of the Part and Assembly
        /// ribbons. A failure in one ribbon is logged and does not affect the other ribbons.
        /// </summary>
        private void ForEachRibbon(string what, Action<Ribbon, RibbonTab?, RibbonPanel?> action)
        {
            foreach (string ribbonName in AddInIds.RibbonNames)
            {
                try
                {
                    Ribbon ribbon = _app.UserInterfaceManager.Ribbons[ribbonName];
                    RibbonTab? tab = ribbon.RibbonTabs.Cast<RibbonTab>().FirstOrDefault(t => t.InternalName == AddInIds.TabInternalName);
                    RibbonPanel? panel = tab?.RibbonPanels.Cast<RibbonPanel>().FirstOrDefault(p => p.InternalName == AddInIds.PanelInternalName);
                    action(ribbon, tab, panel);
                }
                catch (COMException ex)
                {
                    _log.Error("Failed to " + what + " ribbon '" + ribbonName + "'.", ex);
                }
            }
        }

        private void OnResetRibbonInterface(NameValueMap context)
        {
            _log.Info("OnResetRibbonInterface: rebuilding Synode ribbon UI.");
            BuildRibbon();
        }

        private static ButtonDefinition? FindButton(ControlDefinitions defs, string internalName)
        {
            try
            {
                // ControlDefinitions.Item(InternalName) throws if it does not exist yet.
                return defs[internalName] as ButtonDefinition;
            }
            catch (Exception ex) when (ex is COMException || ex is ArgumentException)
            {
                return null; // not created yet => create a new one (not an error)
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            if (_uiEvents != null)
            {
                _uiEvents.OnResetRibbonInterface -= OnResetRibbonInterface;
                ComHelper.Release(_uiEvents);
                _uiEvents = null;
            }

            RemoveRibbonItems();

            foreach (ButtonEntry entry in _buttons)
            {
                entry.Button.OnExecute -= entry.Handler;
                try
                {
                    entry.Button.Delete();
                }
                catch (COMException ex)
                {
                    _log.Error("Failed to delete button definition '" + entry.Spec.InternalName + "'.", ex);
                }
                ComHelper.Release(entry.Button);
                ComHelper.Release(entry.SmallIcon);
                ComHelper.Release(entry.LargeIcon);
            }
            _buttons.Clear();
        }
    }
}
