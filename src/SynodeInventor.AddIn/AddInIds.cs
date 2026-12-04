namespace Synode.Inventor.AddIn
{
    /// <summary>Fixed identifiers of the add-in.</summary>
    internal static class AddInIds
    {
        /// <summary>New, unique GUID of Synode Inventor Exporter (matches ClassId/ClientId in the .addin file).</summary>
        public const string AddInGuid = "7001FEF0-B792-4C1D-9FB4-0515C8F2F90B";
        public const string ClientId = "{" + AddInGuid + "}";

        public const string DisplayName = "Synode Inventor Exporter";

        /// <summary>
        /// Native glTF translator of Inventor 2027 - taken from
        /// Bin\Addins\Autodesk.TranslatorglTFExport.Inventor.addin (ClassId, "Translator: glTF", .glb;*.gltf).
        /// </summary>
        public const string GltfTranslatorId = "{856E3C5D-A1F4-4B86-A6C0-8B849C0C8BE0}";

        public const string ExportButtonInternalName = "Synode.InventorExporter.ExportGlb";
        public const string ExportButtonText = "Export to GLB";
        public const string LoginButtonInternalName = "Synode.InventorExporter.Login";
        public const string LoginButtonText = "Login to Synode";
        /// <summary>Separate button shown instead of Login while signed in (a ButtonDefinition cannot be renamed).</summary>
        public const string LogoutButtonInternalName = "Synode.InventorExporter.Logout";
        public const string LogoutButtonText = "Logout from Synode";
        public const string UploadButtonInternalName = "Synode.InventorExporter.Upload";
        public const string UploadButtonText = "Upload to Library";
        public const string TabInternalName = "id_TabSynode";
        public const string TabDisplayName = "Synode";
        public const string PanelInternalName = "id_PanelSynodeExport";
        public const string PanelDisplayName = "Synode";

        /// <summary>Ribbon environments that get the Export button (Part and Assembly only).</summary>
        public static readonly string[] RibbonNames = { "Part", "Assembly" };
    }
}
