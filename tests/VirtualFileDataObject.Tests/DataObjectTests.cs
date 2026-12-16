#nullable enable

using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows;
using static Vanara.PInvoke.Shell32;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace VirtualFiles.Tests;

[TestClass]
public class DataObjectTests
{
    private static short Id(string format) => (short)DataFormats.GetDataFormat(format).Id;

    private static FORMATETC Format(string format, TYMED tymed, int index = -1) => new()
    {
        cfFormat = Id(format),
        dwAspect = DVASPECT.DVASPECT_CONTENT,
        lindex = index,
        tymed = tymed,
    };

    private static byte[] ReadHGlobal(ComDataObject dataObject, string format)
    {
        var formatEtc = Format(format, TYMED.TYMED_HGLOBAL);
        dataObject.GetData(ref formatEtc, out var medium);

        var size = (int)Vanara.PInvoke.Kernel32.GlobalSize(medium.unionmember);
        var bytes = new byte[size];
        Marshal.Copy(medium.unionmember, bytes, 0, size);
        Marshal.FreeHGlobal(medium.unionmember);

        return bytes;
    }

    // Each file's content is at the file's own index, also after a folder, which has none
    [TestMethod]
    public void FileContentsKeepTheirFileIndex()
    {
        var requested = -1;
        VirtualFileDataObject vfdo = new(DragDropEffects.Copy);
        vfdo.SetFileDescriptors([
            new FileDescriptor { Name = "Folder", IsDirectory = true },
            new FileDescriptor { Name = @"Folder\b.txt", Stream = () => { requested = 1; return IntPtr.Zero; } },
            new FileDescriptor { Name = "c.txt", Stream = () => { requested = 2; return IntPtr.Zero; } },
        ]);
        // A drag's contents are read once the target starts extracting
        ((IAsyncOperation)vfdo).StartOperation(null!);

        var comObject = (ComDataObject)vfdo;
        var folder = Format(ShellClipboardFormat.CFSTR_FILECONTENTS, TYMED.TYMED_ISTREAM, 0);
        Assert.ThrowsExactly<COMException>(() => comObject.GetData(ref folder, out _));
        Assert.AreEqual(-1, requested);

        foreach (var index in new[] { 1, 2 })
        {
            var formatEtc = Format(ShellClipboardFormat.CFSTR_FILECONTENTS, TYMED.TYMED_ISTREAM, index);

            // The stream gives no data, so GetData fails, after asking the right file
            Assert.ThrowsExactly<COMException>(() => comObject.GetData(ref formatEtc, out _));
            Assert.AreEqual(index, requested);
        }
    }

    [TestMethod]
    public void SetDataReplacesTheEarlierValue()
    {
        VirtualFileDataObject vfdo = new();
        vfdo.SetData("Test format", [1, 2]);
        vfdo.SetData("Test format", [3]);

        CollectionAssert.AreEqual(new byte[] { 3 }, ReadHGlobal(vfdo, "Test format"));
    }

    [TestMethod]
    public void FileContentsCannotBeSetAsBytes()
        => Assert.ThrowsExactly<ArgumentException>(() => new VirtualFileDataObject().SetData(ShellClipboardFormat.CFSTR_FILECONTENTS, []));

    // Pending files are announced but refused, until the descriptors arrive
    [TestMethod]
    public void PendingDescriptorsAreRefusedUntilSet()
    {
        VirtualFileDataObject vfdo = new();
        vfdo.SetFileDescriptorsPending();

        var comObject = (ComDataObject)vfdo;
        var formatEtc = Format(ShellClipboardFormat.CFSTR_FILEDESCRIPTORW, TYMED.TYMED_HGLOBAL);
        Assert.AreEqual(0, comObject.QueryGetData(ref formatEtc));
        Assert.ThrowsExactly<COMException>(() => comObject.GetData(ref formatEtc, out _));
        Assert.IsNotNull(vfdo.FileGroup);
        Assert.AreEqual(0, vfdo.FileGroup.FileDescriptors.Count);

        vfdo.SetFileDescriptors([new FileDescriptor { Name = "a.txt" }], includeContent: false);

        Assert.AreEqual(4 + 592, ReadHGlobal(vfdo, ShellClipboardFormat.CFSTR_FILEDESCRIPTORW).Length);
    }

    // A target's HGLOBAL value is read back, and the medium it handed over is released
    [TestMethod]
    public void TargetValuesAreReadBack()
    {
        VirtualFileDataObject vfdo = new();
        var formatEtc = Format(ShellClipboardFormat.CFSTR_PERFORMEDDROPEFFECT, TYMED.TYMED_HGLOBAL);

        var memory = Marshal.AllocHGlobal(sizeof(int));
        Marshal.WriteInt32(memory, (int)DragDropEffects.Move);
        STGMEDIUM medium = new() { tymed = TYMED.TYMED_HGLOBAL, unionmember = memory };

        ((ComDataObject)vfdo).SetData(ref formatEtc, ref medium, true);

        Assert.AreEqual(DragDropEffects.Move, vfdo.PerformedDropEffect);
    }
}
