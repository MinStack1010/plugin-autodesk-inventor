using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using Synode.Inventor.Core;

namespace Synode.Inventor.AddIn.Ui
{
    /// <summary>
    /// Creates an icon as stdole.IPictureDisp (the type Inventor requires for a ControlDefinition) from an embedded
    /// PNG (Resources/Icons/&lt;name&gt;-&lt;size&gt;.png, logical name Synode.Icons.*), or from <see cref="IconRenderer"/> if the
    /// PNG is missing: GDI CreateDIBSection (32bpp) + OleCreatePictureIndirect.
    /// On failure => returns null and the button is still displayed as text.
    /// </summary>
    internal static class IconFactory
    {
        public static stdole.IPictureDisp? Create(string iconName, int size, ISynodeLogger log)
        {
            IntPtr hBitmap = IntPtr.Zero;
            try
            {
                uint[] topDown = LoadPng(iconName, size, log) ?? IconRenderer.Render(size);

                var bmi = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = size,
                    biHeight = size, // positive = bottom-up (best compatibility with OLE pictures)
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                };
                hBitmap = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
                if (hBitmap == IntPtr.Zero || bits == IntPtr.Zero)
                {
                    log.Warn("Icon: CreateDIBSection failed (Win32 error " + Marshal.GetLastWin32Error() + ").");
                    return null;
                }

                var row = new int[size];
                for (int y = 0; y < size; y++)
                {
                    int srcRow = size - 1 - y; // flip rows for bottom-up
                    for (int x = 0; x < size; x++) row[x] = unchecked((int)topDown[srcRow * size + x]);
                    Marshal.Copy(row, 0, bits + y * size * 4, size);
                }

                var desc = new PICTDESC
                {
                    cbSizeofstruct = (uint)Marshal.SizeOf<PICTDESC>(),
                    picType = 1, // PICTYPE_BITMAP
                    hbitmap = hBitmap,
                    hpal = IntPtr.Zero
                };
                Guid iid = typeof(stdole.IPictureDisp).GUID;
                int hr = OleCreatePictureIndirect(ref desc, ref iid, true, out object picture);
                if (hr < 0 || picture == null)
                {
                    log.Warn("Icon: OleCreatePictureIndirect failed (HRESULT 0x" + hr.ToString("X8") + ").");
                    return null;
                }
                hBitmap = IntPtr.Zero; // the picture owns the HBITMAP (fOwn = true)
                return (stdole.IPictureDisp)picture;
            }
            catch (Exception ex) when (ex is COMException || ex is InvalidCastException || ex is ExternalException || ex is DllNotFoundException || ex is EntryPointNotFoundException)
            {
                log.Error("Icon creation failed; the button will be shown without an icon.", ex);
                return null;
            }
            finally
            {
                if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            }
        }

        /// <summary>Embedded PNG as premultiplied BGRA pixels (top-down), or null when the resource is missing or invalid.</summary>
        private static uint[]? LoadPng(string iconName, int size, ISynodeLogger log)
        {
            string resource = "Synode.Icons." + iconName + "-" + size + ".png";
            try
            {
                using Stream? stream = typeof(IconFactory).Assembly.GetManifestResourceStream(resource);
                if (stream == null)
                {
                    log.Warn("Icon: embedded resource '" + resource + "' not found; using the default icon.");
                    return null;
                }
                using var png = new Bitmap(stream);
                using var bitmap = new Bitmap(png, size, size); // no-op resize for correctly sized PNGs
                BitmapData data = bitmap.LockBits(new Rectangle(0, 0, size, size), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
                try
                {
                    var pixels = new int[size * size];
                    for (int y = 0; y < size; y++) Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * size, size);
                    return Array.ConvertAll(pixels, p => unchecked((uint)p));
                }
                finally
                {
                    bitmap.UnlockBits(data);
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is ExternalException || ex is IOException)
            {
                log.Error("Icon: cannot read embedded resource '" + resource + "'; using the default icon.", ex);
                return null;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        /// <summary>PICTDESC with the "bmp" union branch (HBITMAP + HPALETTE).</summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct PICTDESC
        {
            public uint cbSizeofstruct;
            public uint picType;
            public IntPtr hbitmap;
            public IntPtr hpal;
        }

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("oleaut32.dll", PreserveSig = true)]
        private static extern int OleCreatePictureIndirect(ref PICTDESC pictDesc, ref Guid riid, [MarshalAs(UnmanagedType.Bool)] bool fOwn,
            [MarshalAs(UnmanagedType.IUnknown)] out object ppvObj);
    }
}
