using System.Runtime.InteropServices.ComTypes;

namespace VirtualFiles;

/// <summary>
/// IAsyncOperation (IDataObjectAsyncCapability): lets a drop target extract a data object's files on a thread of
/// its own, then report the result. <see cref="VirtualFileDataObject"/> implements it; a target casts a dropped
/// COM data object to it.
/// </summary>
[ComImport]
[Guid("3D8B0590-F691-11d2-8EA9-006097DF5BD4")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IAsyncOperation
{
    /// <summary>Sets whether the data object extracts asynchronously (VARIANT_TRUE).</summary>
    void SetAsyncMode([In] Int32 fDoOpAsync);

    /// <summary>Whether the data object supports asynchronous extraction (VARIANT_TRUE).</summary>
    void GetAsyncMode([Out] out Int32 pfIsOpAsync);

    /// <summary>The target starts extracting.</summary>
    void StartOperation([In] IBindCtx pbcReserved);

    /// <summary>Whether a target is extracting (VARIANT_TRUE).</summary>
    void InOperation([Out] out Int32 pfInAsyncOp);

    /// <summary>The target finished extracting with <paramref name="hResult"/>, performing <paramref name="dwEffects"/>.</summary>
    void EndOperation([In] Int32 hResult, [In] IBindCtx pbcReserved, [In] UInt32 dwEffects);
}

/// <summary>
/// IStream with its buffers as pointers. A stream served through <see cref="FileDescriptor.Stream"/> that
/// implements it is read without a managed array allocated and copied for every Read the target makes.
/// </summary>
[ComImport]
[Guid("0000000c-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IPointerStream
{
    /// <summary>Reads up to <paramref name="cb"/> bytes into <paramref name="pv"/>; S_FALSE at the end.</summary>
    [PreserveSig] HRESULT Read(IntPtr pv, int cb, IntPtr pcbRead);

    /// <summary>Writes <paramref name="cb"/> bytes from <paramref name="pv"/>.</summary>
    [PreserveSig] HRESULT Write(IntPtr pv, int cb, IntPtr pcbWritten);

    /// <summary>Moves the read position.</summary>
    [PreserveSig] HRESULT Seek(long dlibMove, SeekOrigin dwOrigin, IntPtr plibNewPosition);

    /// <summary>Changes the stream's size.</summary>
    [PreserveSig] HRESULT SetSize(long libNewSize);

    /// <summary>Copies <paramref name="cb"/> bytes to another stream.</summary>
    [PreserveSig] HRESULT CopyTo(IntPtr pstm, long cb, IntPtr pcbRead, IntPtr pcbWritten);

    /// <summary>Commits changes of a transacted stream.</summary>
    [PreserveSig] HRESULT Commit(int grfCommitFlags);

    /// <summary>Discards changes of a transacted stream.</summary>
    [PreserveSig] HRESULT Revert();

    /// <summary>Locks a byte range.</summary>
    [PreserveSig] HRESULT LockRegion(long libOffset, long cb, int dwLockType);

    /// <summary>Unlocks a byte range.</summary>
    [PreserveSig] HRESULT UnlockRegion(long libOffset, long cb, int dwLockType);

    /// <summary>The stream's statistics, such as its size.</summary>
    [PreserveSig] HRESULT Stat(out STATSTG pstatstg, int grfStatFlag);

    /// <summary>A new stream over the same data.</summary>
    [PreserveSig] HRESULT Clone(out IntPtr ppstm);
}
