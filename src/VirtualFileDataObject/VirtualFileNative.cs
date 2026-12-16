namespace VirtualFiles;

using System.Runtime.InteropServices.ComTypes;
using System.Runtime.InteropServices.Marshalling;
using static Vanara.PInvoke.Kernel32;
using static Vanara.PInvoke.Ole32;

#pragma warning disable SYSLIB1054 // Use 'LibraryImportAttribute' instead of 'DllImportAttribute' to generate P/Invoke marshalling code at compile time

/// <summary>The native interop <see cref="VirtualFileDataObject"/> and its streams use.</summary>
internal static partial class VirtualFileNative
{
    public const int VARIANT_FALSE = 0;
    public const int VARIANT_TRUE = -1;

    [GeneratedComInterface]
    [Guid("00000121-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public partial interface IDropSource
    {
        [PreserveSig]
        int QueryContinueDrag(int fEscapePressed, uint grfKeyState);
        [PreserveSig]
        int GiveFeedback(uint dwEffect);
    }

    // PreserveSig = false throws on failure; a return type would become an extra [out, retval] argument
    [DllImport("Ole32.dll", ExactSpelling = true, PreserveSig = false)]
    public static extern void DoDragDrop(IDataObject dataObject, IDropSource dropSource, DragDropEffects allowedEffects, out DragDropEffects finalEffect);

    /// <summary>
    /// A stream over a copy of <paramref name="medium"/>'s memory, which is then released.
    /// Copied, as the source may own that memory (pUnkForRelease).
    /// </summary>
    public static IStream TakeHGlobalAsStream(ref STGMEDIUM medium)
    {
        byte[] content;
        try
        {
            var size = (int)GlobalSize(medium.unionmember);
            var data = GlobalLock(medium.unionmember);
            content = new byte[size];

            if (data != 0)
            {
                Marshal.Copy(data, content, 0, size);
                GlobalUnlock(medium.unionmember);
            }
        }
        finally
        {
            ReleaseStgMedium(medium);
        }

        CreateStreamOnHGlobal(IntPtr.Zero, true, out var stream).ThrowIfFailed();
        stream.Write(content, content.Length, 0);
        stream.Seek(0, 0, 0);

        return stream;
    }
}
