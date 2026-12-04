using System.Drawing;
using System.IO;
using System.Windows.Forms;
using Synode.Inventor.AddIn.SynodeApi;

namespace Synode.Inventor.AddIn.Ui
{
    /// <summary>Asks for the asset name before an upload (same dialog as the SolidWorks add-in).</summary>
    internal sealed class UploadSettingsForm : Form
    {
        private readonly TextBox _assetName;

        public UploadSettingsForm(string documentName, string workspace)
        {
            InitDialog(this, "Upload 3D Model to Synode", 460, 238);
            StartPosition = FormStartPosition.CenterScreen;

            AddLabel("Current document:", 16, 20);
            AddReadOnly(documentName, 140, 16);
            AddLabel("Asset name:", 16, 60);
            _assetName = new TextBox { Left = 140, Top = 56, Width = 300, MaxLength = 200,
                Text = Path.GetFileNameWithoutExtension(documentName) };
            Controls.Add(_assetName);
            AddLabel("Workspace:", 16, 100);
            AddReadOnly(workspace, 140, 96);
            AddLabel("Export format:", 16, 140);
            AddReadOnly("GLB (geometry, colors and materials)", 140, 136);

            var upload = new Button { Text = "Upload", Left = 260, Top = 190, Width = 85 };
            var cancel = new Button { Text = "Cancel", Left = 355, Top = 190, Width = 85, DialogResult = DialogResult.Cancel };
            upload.Click += (sender, args) =>
            {
                if (AssetName.Length == 0)
                {
                    MessageBox.Show(this, "Enter an asset name.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    _assetName.Focus();
                    return;
                }
                DialogResult = DialogResult.OK;
            };
            AcceptButton = upload;
            CancelButton = cancel;
            Controls.Add(upload);
            Controls.Add(cancel);
        }

        public string AssetName => SynodeClient.CleanAssetName(_assetName.Text);

        /// <summary>Common look of the Synode dialogs.</summary>
        internal static void InitDialog(Form form, string title, int width, int height)
        {
            form.Text = title;
            form.Font = SystemFonts.MessageBoxFont;
            form.FormBorderStyle = FormBorderStyle.FixedDialog;
            form.StartPosition = FormStartPosition.CenterParent;
            form.ShowInTaskbar = false;
            form.MaximizeBox = false;
            form.MinimizeBox = false;
            form.ClientSize = new Size(width, height);
        }

        private void AddLabel(string value, int x, int y)
        {
            Controls.Add(new Label { Text = value, Left = x, Top = y, Width = 120, AutoSize = false });
        }

        private void AddReadOnly(string value, int x, int y)
        {
            Controls.Add(new TextBox { Text = value, Left = x, Top = y, Width = 300, ReadOnly = true, TabStop = false });
        }
    }

    /// <summary>"Upload Successful" dialog; returns <see cref="DialogResult.Yes"/> for "Open Asset Library".</summary>
    internal sealed class UploadSuccessForm : Form
    {
        public UploadSuccessForm(string modelName)
        {
            UploadSettingsForm.InitDialog(this, "Upload Successful", 470, 175);
            Controls.Add(new PictureBox { Image = SystemIcons.Information.ToBitmap(), Left = 18, Top = 22,
                Width = 32, Height = 32, SizeMode = PictureBoxSizeMode.StretchImage });
            Controls.Add(new Label { Text = "Your 3D model has been successfully uploaded to the Synode Asset Library.",
                Left = 62, Top = 20, Width = 390, Height = 42 });
            Controls.Add(new Label { Text = "Model name: " + modelName, Left = 62, Top = 72,
                Width = 390, Height = 34, AutoEllipsis = true });
            var open = new Button { Text = "Open Asset Library", Left = 244, Top = 128, Width = 130, Height = 30,
                BackColor = Color.FromArgb(0x25, 0x63, 0xEB), ForeColor = Color.White, FlatStyle = FlatStyle.Flat,
                DialogResult = DialogResult.Yes };
            var close = new Button { Text = "Close", Left = 384, Top = 128, Width = 70, Height = 30, DialogResult = DialogResult.Cancel };
            Controls.Add(open);
            Controls.Add(close);
            AcceptButton = open;
            CancelButton = close;
        }
    }
}
