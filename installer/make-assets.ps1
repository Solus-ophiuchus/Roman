# Builds the app icon (roman.ico) and the installer artwork from the source logo PNG (black logo on white).
#   usage: powershell -File make-assets.ps1 -Src <logo.png> -OutDir <assets folder>
param([Parameter(Mandatory)][string]$Src, [Parameter(Mandatory)][string]$OutDir)

Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @"
using System; using System.Drawing; using System.Drawing.Drawing2D; using System.Drawing.Imaging; using System.IO; using System.Collections.Generic;
public static class LogoTool {
    // bounding box of the dark (logo) pixels
    public static Rectangle Bounds(Bitmap b) {
        var r = new Rectangle(0, 0, b.Width, b.Height);
        var d = b.LockBits(r, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        var bytes = new byte[Math.Abs(d.Stride) * b.Height];
        System.Runtime.InteropServices.Marshal.Copy(d.Scan0, bytes, 0, bytes.Length);
        b.UnlockBits(d);
        int minX = b.Width, minY = b.Height, maxX = -1, maxY = -1;
        for (int y = 0; y < b.Height; y++)
            for (int x = 0; x < b.Width; x++) {
                int i = y * d.Stride + x * 3;
                if ((bytes[i] + bytes[i + 1] + bytes[i + 2]) / 3 < 128) {
                    if (x < minX) minX = x; if (x > maxX) maxX = x; if (y < minY) minY = y; if (y > maxY) maxY = y;
                }
            }
        return Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
    }

    static GraphicsPath Rounded(float x, float y, float w, float h, float r) {
        var p = new GraphicsPath(); float d = r * 2;
        p.AddArc(x, y, d, d, 180, 90); p.AddArc(x + w - d, y, d, d, 270, 90);
        p.AddArc(x + w - d, y + h - d, d, d, 0, 90); p.AddArc(x, y + h - d, d, d, 90, 90); p.CloseFigure(); return p;
    }

    // logo centred in a square tile. tile: white rounded square with the black logo (or, inverted, a black tile with the white logo)
    public static Bitmap Tile(Bitmap src, Rectangle crop, int size, bool inverted, double pad) {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp)) {
            g.SmoothingMode = SmoothingMode.AntiAlias; g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality; g.Clear(Color.Transparent);
            using (var path = Rounded(0, 0, size, size, size * 0.2f))
            using (var br = new SolidBrush(inverted ? Color.Black : Color.White)) g.FillPath(br, path);
            float inner = (float)(size * (1 - 2 * pad));
            float scale = Math.Min(inner / crop.Width, inner / crop.Height);
            float w = crop.Width * scale, h = crop.Height * scale;
            var dest = new RectangleF((size - w) / 2, (size - h) / 2, w, h);
            using (var ia = new ImageAttributes()) {
                if (inverted) ia.SetColorMatrix(new ColorMatrix(new float[][] {
                    new float[] {-1,0,0,0,0}, new float[] {0,-1,0,0,0}, new float[] {0,0,-1,0,0}, new float[] {0,0,0,1,0}, new float[] {1,1,1,0,1} }));
                g.DrawImage(src, Rectangle.Round(dest), crop.X, crop.Y, crop.Width, crop.Height, GraphicsUnit.Pixel, ia);
            }
        }
        return bmp;
    }

    // .ico with classic 32-bit DIB entries for small sizes and a PNG entry for 256
    public static void WriteIco(string path, Bitmap src, Rectangle crop, int[] sizes) {
        var images = new List<byte[]>();
        foreach (int s in sizes) {
            using (var t = Tile(src, crop, s, false, 0.1)) {
                using (var ms = new MemoryStream()) {
                    if (s >= 128) { t.Save(ms, ImageFormat.Png); }
                    else {
                        var bw = new BinaryWriter(ms);
                        bw.Write(40); bw.Write(s); bw.Write(s * 2); bw.Write((short)1); bw.Write((short)32); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
                        for (int y = s - 1; y >= 0; y--) for (int x = 0; x < s; x++) { var c = t.GetPixel(x, y); bw.Write(c.B); bw.Write(c.G); bw.Write(c.R); bw.Write(c.A); }
                        int maskRow = ((s + 31) / 32) * 4; bw.Write(new byte[maskRow * s]);
                    }
                    images.Add(ms.ToArray());
                }
            }
        }
        using (var fs = File.Create(path)) {
            var w = new BinaryWriter(fs);
            w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++) {
                int s = sizes[i];
                w.Write((byte)(s >= 256 ? 0 : s)); w.Write((byte)(s >= 256 ? 0 : s)); w.Write((byte)0); w.Write((byte)0);
                w.Write((short)1); w.Write((short)32); w.Write(images[i].Length); w.Write(offset);
                offset += images[i].Length;
            }
            foreach (var img in images) w.Write(img);
        }
    }
}
"@ -ReferencedAssemblies System.Drawing

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$logo = [System.Drawing.Bitmap]::FromFile($Src)
$crop = [LogoTool]::Bounds($logo)
"logo bounds: $($crop.X),$($crop.Y) $($crop.Width)x$($crop.Height)"

[LogoTool]::WriteIco((Join-Path $OutDir 'roman.ico'), $logo, $crop, @(16, 20, 24, 32, 40, 48, 64, 96, 128, 256))

# README / preview PNG
$png = [LogoTool]::Tile($logo, $crop, 256, $false, 0.1); $png.Save((Join-Path $OutDir 'roman-256.png'), [System.Drawing.Imaging.ImageFormat]::Png); $png.Dispose()

# Installer banner (493x58): white, logo tile on the right
$banner = New-Object System.Drawing.Bitmap 493, 58, ([System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
$g = [System.Drawing.Graphics]::FromImage($banner); $g.Clear([System.Drawing.Color]::White)
$g.InterpolationMode = 'HighQualityBicubic'
$tile = [LogoTool]::Tile($logo, $crop, 48, $false, 0.1); $g.DrawImage($tile, 493 - 48 - 8, 5, 48, 48); $tile.Dispose()
$pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::Black), 1; $g.DrawLine($pen, 0, 57, 493, 57)
$g.Dispose(); $banner.Save((Join-Path $OutDir 'banner.bmp'), [System.Drawing.Imaging.ImageFormat]::Bmp); $banner.Dispose()

# Installer welcome/finish picture (493x312): black left panel (164 wide) with the white logo, white elsewhere
$dlg = New-Object System.Drawing.Bitmap 493, 312, ([System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
$g = [System.Drawing.Graphics]::FromImage($dlg); $g.Clear([System.Drawing.Color]::White)
$g.FillRectangle([System.Drawing.Brushes]::Black, 0, 0, 164, 312)
$g.InterpolationMode = 'HighQualityBicubic'
$logoW = [LogoTool]::Tile($logo, $crop, 132, $true, 0.06); $g.DrawImage($logoW, 16, 90, 132, 132); $logoW.Dispose()
$g.Dispose(); $dlg.Save((Join-Path $OutDir 'dialog.bmp'), [System.Drawing.Imaging.ImageFormat]::Bmp); $dlg.Dispose()
$logo.Dispose()
Get-ChildItem $OutDir | Select-Object Name, Length

