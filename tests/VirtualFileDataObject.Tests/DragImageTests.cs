#nullable enable

using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VirtualFiles.Tests;

[TestClass]
public class DragImageTests
{
    // The shell's drag image helper stores a stream (DragContext) in the data object, besides HGLOBAL data
    [TestMethod]
    public void ShellHelperTakesTheImage() => Assert.IsTrue(RunSta(vfdo =>
    {
        var pixels = new byte[64 * 32 * 4];
        Array.Fill(pixels, (byte)0x80);
        var image = BitmapSource.Create(64, 32, 96, 96, PixelFormats.Pbgra32, null, pixels, 64 * 4);

        vfdo.SetDragImage(image, new Point(32, 32));
    }));

    // Padded rows: the stride is wider than the image
    [TestMethod]
    public void ShellHelperTakesRawPixels() => Assert.IsTrue(RunSta(vfdo =>
    {
        const int stride = 64 * 4 + 16;
        var pixels = new byte[stride * 32];
        Array.Fill(pixels, (byte)0x80);

        Assert.IsTrue(vfdo.SetDragImage(pixels, 64, 32, stride, new Point(32, 32)));
    }));

    [TestMethod]
    public void RawPixelsShorterThanTheImageThrow() => RunSta(vfdo =>
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => vfdo.SetDragImage(new byte[100], 64, 32, 64 * 4, new Point())));

    // The shell takes over the bitmap, so the test doesn't free it
    [TestMethod]
    public void ShellHelperTakesAnHBitmap() => Assert.IsTrue(RunSta(vfdo =>
    {
        var bitmap = Vanara.PInvoke.Gdi32.CreateDIBSection(Vanara.PInvoke.HDC.NULL, new Vanara.PInvoke.Gdi32.BITMAPINFO(64, -32),
            Vanara.PInvoke.Gdi32.DIBColorMode.DIB_RGB_COLORS, out _);

        Assert.IsTrue(vfdo.SetDragImage(bitmap.DangerousGetHandle(), new Point(32, 32)));
        bitmap.SetHandleAsInvalid();
    }));

    // The helper is an STA object; returns whether the shell took a drag image
    private static bool RunSta(Action<VirtualFileDataObject> setImage)
    {
        var hasImage = false;
        Exception? error = null;

        Thread thread = new(() =>
        {
            try
            {
                VirtualFileDataObject vfdo = new();
                vfdo.SetFileDescriptors([new FileDescriptor { Name = "a.txt" }], includeContent: false);

                setImage(vfdo);
                hasImage = vfdo.HasShellDragImage;
            }
            catch (Exception e)
            {
                error = e;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.IsNull(error);

        return hasImage;
    }
}
