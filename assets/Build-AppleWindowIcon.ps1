Add-Type -AssemblyName System.Drawing
$source = @'
using System;
using System.IO;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Collections.Generic;

public static class AppleWindowIconBuilder
{
    static GraphicsPath Rounded(float x, float y, float w, float h, float r)
    {
        var p = new GraphicsPath();
        p.AddArc(x, y, r, r, 180, 90);
        p.AddArc(x + w - r, y, r, r, 270, 90);
        p.AddArc(x + w - r, y + h - r, r, r, 0, 90);
        p.AddArc(x, y + h - r, r, r, 90, 90);
        p.CloseFigure();
        return p;
    }

    static byte[] Render(int size)
    {
        using (var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(bmp))
        using (var ms = new MemoryStream())
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.ScaleTransform(size / 256f, size / 256f);

            using (var bg = new SolidBrush(Color.FromArgb(12, 29, 58)))
            using (var border = new Pen(Color.FromArgb(4, 12, 28), 8))
            using (var path = Rounded(7, 7, 242, 242, 48))
            {
                g.FillPath(bg, path);
                g.DrawPath(border, path);
            }

            // Smartphone: large white body and saturated blue display.
            using (var phone = Rounded(35, 40, 92, 170, 20))
            using (var phoneFill = new SolidBrush(Color.White))
            using (var phoneEdge = new Pen(Color.FromArgb(4, 12, 28), 9))
            using (var screen = Rounded(45, 56, 72, 132, 9))
            using (var screenFill = new SolidBrush(Color.FromArgb(28, 132, 220)))
            {
                g.FillPath(phoneFill, phone);
                g.DrawPath(phoneEdge, phone);
                g.FillPath(screenFill, screen);
                using (var shine = new Pen(Color.FromArgb(130, 220, 250), 5))
                    g.DrawLine(shine, 56, 72, 98, 72);
                using (var dark = new SolidBrush(Color.FromArgb(4, 12, 28)))
                    g.FillEllipse(dark, 75, 193, 12, 5);
            }

            // Folder: bold golden shape with dark outline.
            using (var folder = new GraphicsPath())
            using (var folderFill = new SolidBrush(Color.FromArgb(255, 190, 38)))
            using (var folderEdge = new Pen(Color.FromArgb(4, 12, 28), 9))
            {
                folder.AddPolygon(new Point[] {
                    new Point(139, 103), new Point(171, 103), new Point(187, 119),
                    new Point(225, 119), new Point(225, 194), new Point(139, 194)
                });
                g.FillPath(folderFill, folder);
                g.DrawPath(folderEdge, folder);
                using (var tab = new SolidBrush(Color.FromArgb(255, 218, 91)))
                    g.FillRectangle(tab, 146, 111, 32, 12);
            }

            // Transfer arrow, clear even at small icon sizes.
            using (var arrow = new Pen(Color.FromArgb(65, 235, 255), 17))
            using (var arrowHead = new SolidBrush(Color.FromArgb(65, 235, 255)))
            {
                arrow.StartCap = LineCap.Round;
                arrow.EndCap = LineCap.Round;
                g.DrawLine(arrow, 91, 128, 164, 128);
                g.FillPolygon(arrowHead, new Point[] {
                    new Point(158, 105), new Point(185, 128), new Point(158, 151)
                });
            }

            bmp.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }
    }

    public static void Build(string output)
    {
        int[] sizes = new int[] { 16, 32, 48, 64, 128, 256 };
        var images = new List<byte[]>();
        foreach (int s in sizes) images.Add(Render(s));
        using (var fs = new FileStream(output, FileMode.Create, FileAccess.Write))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)sizes.Length);
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                int s = sizes[i];
                bw.Write((byte)(s == 256 ? 0 : s));
                bw.Write((byte)(s == 256 ? 0 : s));
                bw.Write((byte)0);
                bw.Write((byte)0);
                bw.Write((ushort)1);
                bw.Write((ushort)32);
                bw.Write(images[i].Length);
                bw.Write(offset);
                offset += images[i].Length;
            }
            foreach (var bytes in images) bw.Write(bytes);
        }
    }
}
'@
Add-Type -AssemblyName System.Drawing.Common
$drawingAssembly = [System.Drawing.Bitmap].Assembly.Location
$primitivesAssembly = [System.Drawing.Color].Assembly.Location
Add-Type -TypeDefinition $source -ReferencedAssemblies @($drawingAssembly, $primitivesAssembly)
New-Item -ItemType Directory -Force -Path "assets" | Out-Null
[AppleWindowIconBuilder]::Build((Join-Path (Get-Location) "assets\AppleWindow.ico"))
Write-Host "Generated high-contrast AppleWindow.ico"
