// Virtual File Data Object library by David Anson
// https://dlaa.me/blog/post/9913083
// Copyright (c) 2009 David Anson, used and modified under the MIT license
// (see LICENSE)

using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices.ComTypes;
using static VirtualFiles.FileDescriptor;
using static Vanara.PInvoke.Kernel32;
using static Vanara.PInvoke.Shell32;

namespace VirtualFiles;

/// <summary>
/// A data object that offers virtual files to shell targets (File Explorer, the desktop, mail clients), by
/// drag &amp; drop or the clipboard. Each file's content is produced on demand, when the target reads it.
/// </summary>
/// <remarks>Create, fill and send it on an STA thread (the UI thread).</remarks>
public partial class VirtualFileDataObject : System.Runtime.InteropServices.ComTypes.IDataObject, IAsyncOperation
{
    // DATA_S_SAMEFORMATETC: the canonical format is the one asked for
    private const int DATA_S_SAMEFORMATETC = 0x00040130;

    /// <summary>The files last set by <see cref="SetFileDescriptors"/>, or an empty group while they're pending.</summary>
    public FileGroup? FileGroup { get; private set; }

    /// <summary>False when the descriptors were set without their content, so targets get the names only.</summary>
    public bool IsContentIncluded { get; private set; } = true;

    /// <summary>The data offered, one entry per format (and per index for file contents), in the order set.</summary>
    private readonly List<DataObject> _dataObjects = [];

    /// <summary>
    /// Guards <see cref="_dataObjects"/>: targets read it on COM threads while the owner may fill it in on the UI
    /// thread (e.g. descriptors prepared once the drag has begun).
    /// </summary>
    private readonly Lock _dataLock = new();

    /// <summary>True while a target extracts the data asynchronously, from StartOperation to EndOperation.</summary>
    private volatile bool _inOperation;

    /// <summary>
    /// How the object reaches targets, set by <see cref="DoDragDrop"/> and <see cref="SetClipboard"/>. A drag's file
    /// contents are refused until the drop; set Clipboard when handing the object to OLE some other way.
    /// </summary>
    public DataObjectMethod Method { get; set; } = DataObjectMethod.DragDrop;

    /// <summary>Creates an empty data object.</summary>
    /// <param name="preferredDropEffect">The effect a target should prefer when it can choose (CFSTR_PREFERREDDROPEFFECT).</param>
    public VirtualFileDataObject(DragDropEffects preferredDropEffect = DragDropEffects.Copy | DragDropEffects.Move)
    {
        PreferredDropEffect = preferredDropEffect;
    }

    #region IDataObject Members
    // Explicit interface implementation hides the technical details from users of VirtualFileDataObject.

    int System.Runtime.InteropServices.ComTypes.IDataObject.DAdvise(ref FORMATETC pFormatetc, ADVF advf, IAdviseSink adviseSink, out int connection)
    {
        connection = 0;

        return (int)HRESULT.OLE_E_ADVISENOTSUPPORTED;
    }

    void System.Runtime.InteropServices.ComTypes.IDataObject.DUnadvise(int connection)
        => throw new COMException(null, (int)HRESULT.OLE_E_ADVISENOTSUPPORTED);

    int System.Runtime.InteropServices.ComTypes.IDataObject.EnumDAdvise(out IEnumSTATDATA enumAdvise)
    {
        enumAdvise = null!;

        return (int)HRESULT.OLE_E_ADVISENOTSUPPORTED;
    }

    IEnumFORMATETC System.Runtime.InteropServices.ComTypes.IDataObject.EnumFormatEtc(DATADIR direction)
    {
        if (direction != DATADIR.DATADIR_GET)
            throw new NotImplementedException();

        FORMATETC[] formats;
        lock (_dataLock)
            formats = [.. _dataObjects.Select(d => d.FORMATETC)];

        // SHCreateStdEnumFmtEtc fails for a count of 0
        if (formats.Length == 0)
            throw new InvalidOperationException("VirtualFileDataObject requires at least one data object to enumerate.");

        var res = SHCreateStdEnumFmtEtc((uint)formats.Length, formats, out var enumerator);
        if (res == HRESULT.S_OK && enumerator is not null)
            return enumerator;

        // Returning null here can cause an AV in the caller; throw instead
        throw Marshal.GetExceptionForHR((int)res)!;
    }

    int System.Runtime.InteropServices.ComTypes.IDataObject.GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut)
    {
        formatOut = formatIn with { ptd = IntPtr.Zero };

        return DATA_S_SAMEFORMATETC;
    }

    void System.Runtime.InteropServices.ComTypes.IDataObject.GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        var formatCopy = format;
        medium = new();

        var hr = (HRESULT)((System.Runtime.InteropServices.ComTypes.IDataObject)this).QueryGetData(ref format);
        var formatName = FormatName(formatCopy.cfFormat);

        // Formats we don't hold are polled on every move (e.g. the shell's drag image helper's), so they're not logged
        if (hr != HRESULT.DV_E_FORMATETC)
            Log($"Query: {formatName}");

        if (hr == HRESULT.S_OK)
        {
            DataObject? dataObject;
            lock (_dataLock)
            {
                dataObject = _dataObjects.FirstOrDefault(d =>
                    d.FORMATETC.cfFormat == formatCopy.cfFormat
                    && 0 != (d.FORMATETC.dwAspect & formatCopy.dwAspect)
                    && 0 != (d.FORMATETC.tymed & formatCopy.tymed)
                    && d.FORMATETC.lindex == formatCopy.lindex);
            }

            if (dataObject is null)
                hr = HRESULT.DV_E_FORMATETC;
            else if (formatCopy.cfFormat == FileContentsId && !_inOperation && Method is DataObjectMethod.DragDrop)
            {
                // No file contents before the drop starts; other streams (the drag image helper's) are read during the drag
                hr = HRESULT.DV_E_FORMATETC;
            }
            else
            {
                var index = formatCopy.cfFormat == FileContentsId ? $"[{dataObject.FORMATETC.lindex}]" : "";
                Log($"Get data: {formatName}{index} ({ThreadInfo}, method={Method}, inOperation={_inOperation})");

                medium.tymed = dataObject.FORMATETC.tymed;
                var (data, result) = dataObject.GetData(); // Possible call to user code

                hr = result;
                if (hr == HRESULT.S_OK)
                    medium.unionmember = data;
            }
        }

        if (hr != HRESULT.S_OK)
            throw Marshal.GetExceptionForHR((int)hr)!;
    }

    void System.Runtime.InteropServices.ComTypes.IDataObject.GetDataHere(ref FORMATETC format, ref STGMEDIUM medium)
        => throw new NotImplementedException();

    int System.Runtime.InteropServices.ComTypes.IDataObject.QueryGetData(ref FORMATETC format)
    {
        var formatCopy = format;
        FORMATETC[] formatMatches;
        lock (_dataLock)
            formatMatches = [.. _dataObjects.Select(d => d.FORMATETC).Where(f => f.cfFormat == formatCopy.cfFormat)];

        if (formatMatches.Length == 0)
            return (int)HRESULT.DV_E_FORMATETC;

        var tymedMatches = formatMatches.Where(f => 0 != (f.tymed & formatCopy.tymed)).ToList();
        if (tymedMatches.Count == 0)
            return (int)HRESULT.DV_E_TYMED;

        // The shell's drop target may ask with more than one aspect (e.g. content | thumbnail)
        if (!tymedMatches.Any(f => 0 != (f.dwAspect & formatCopy.dwAspect)))
            return (int)HRESULT.DV_E_DVASPECT;

        return (int)HRESULT.S_OK;
    }

    void System.Runtime.InteropServices.ComTypes.IDataObject.SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release)
    {
        // A stream is kept as it is and handed back on GetData (e.g. the drag image helper's drag context)
        if (medium.tymed is TYMED.TYMED_ISTREAM && formatIn.dwAspect is DVASPECT.DVASPECT_CONTENT)
        {
            StoreStream(formatIn, medium, release);
            Log($"Set data: {FormatName(formatIn.cfFormat)} (stream, {ThreadInfo})");

            return;
        }

        if (medium.tymed != formatIn.tymed || formatIn is not { dwAspect: DVASPECT.DVASPECT_CONTENT, tymed: TYMED.TYMED_HGLOBAL })
            throw new NotImplementedException();

        byte[]? data = null;
        try
        {
            var ptr = GlobalLock(medium.unionmember);
            if (ptr != IntPtr.Zero)
            {
                try
                {
                    data = new byte[(int)GlobalSize(medium.unionmember)];
                    Marshal.Copy(ptr, data, 0, data.Length);
                }
                finally
                {
                    GlobalUnlock(medium.unionmember);
                }
            }
        }
        finally
        {
            // An owned medium is released the way its pUnkForRelease asks
            if (release)
                Vanara.PInvoke.Ole32.ReleaseStgMedium(medium);
        }

        if (data is null)
            throw new COMException(null, (int)HRESULT.E_INVALIDARG);

        // Replaces any earlier value, so GetData returns the latest
        StoreData(formatIn.cfFormat, data);

        var value = data.Length == sizeof(int) ? $", value={BitConverter.ToInt32(data)}" : "";
        Log($"Set data: {FormatName(formatIn.cfFormat)} ({data.Length} bytes{value}, {ThreadInfo})");

        OnTargetDataSet(formatIn.cfFormat, data);
    }

    /// <summary>
    /// Reacts to data a target wrote. It runs inside the target's COM call (e.g. its DragOver, while our UI thread
    /// waits on it), so it only hands work off and never waits.
    /// </summary>
    private void OnTargetDataSet(short format, byte[] data)
    {
        if (format == DropDescriptionId)
        {
            var description = DropDescription.FromBytes(data);
            Log($"  {description}");

            // Redrawn at the next GiveFeedback: the shell's drag window may not exist yet (DragEnter)
            _targetDescription = data;
            _targetDescriptionValid = description?.IsValid is true;
            _descriptionHidden = false;
            _dropDescriptionChanged = true;
            OnDropDescriptionSet(description);
        }
        else if (format == PasteSucceededId)
        {
            // Paste has no EndOperation (drag only). Explorer sets PerformedDropEffect with the applied effect,
            // then PasteSucceeded, whose own value is always None.
            HRESULT completionResult = PerformedDropEffect is DragDropEffects.None
                ? HRESULT.E_CANCELLED
                : HRESULT.S_OK;

            Log($"PasteSucceeded received. PerformedDropEffect={PerformedDropEffect}, completionResult={completionResult}");

            RaiseOperationCompleted(completionResult);
        }
    }

    #endregion

    /// <summary>A target set the drop description. Runs inside its COM call, so it must not wait.</summary>
    protected virtual void OnDropDescriptionSet(DropDescription? description) { }

    /// <summary>The effect the drag currently shows changed.</summary>
    protected virtual void OnCurrentEffectChanged(DragDropEffects effect) { }

    /// <summary>The drag source decided whether the drag goes on (S_OK), drops or is canceled.</summary>
    protected virtual void OnQueryContinueDrag(HRESULT result) { }

    /// <summary>Lets a subclass change the effect a target reported, before the cursor is set.</summary>
    protected virtual DragDropEffects AdjustFeedbackEffect(DragDropEffects effect) => effect;

    /// <summary>Receives the object's debug lines; logs nothing unless a subclass overrides it.</summary>
    protected virtual void Log(string message) { }

    private static string ThreadInfo
        => $"thread={Environment.CurrentManagedThreadId}, {Thread.CurrentThread.GetApartmentState()}";

    // Not in Vanara's ShellClipboardFormat; Windows documents them with clipboard history and cloud clipboard
    private const string CanIncludeInClipboardHistory = "CanIncludeInClipboardHistory";
    private const string CanUploadToCloudClipboard = "CanUploadToCloudClipboard";

    private static readonly short FileContentsId = FormatId(ShellClipboardFormat.CFSTR_FILECONTENTS);
    private static readonly short FileDescriptorId = FormatId(ShellClipboardFormat.CFSTR_FILEDESCRIPTORW);
    private static readonly short DropDescriptionId = FormatId(ShellClipboardFormat.CFSTR_DROPDESCRIPTION);
    private static readonly short PasteSucceededId = FormatId(ShellClipboardFormat.CFSTR_PASTESUCCEEDED);

    /// <summary>The id clipboard format <paramref name="name"/> is registered with, registering it if needed.</summary>
    internal static short FormatId(string name) => (short)DataFormats.GetDataFormat(name).Id;

    private static string FormatName(short id) => DataFormats.GetDataFormat(id).Name;

    // File contents are streams; everything else is memory
    private static FORMATETC CreateFormat(short format, int index = -1) => new()
    {
        cfFormat = format,
        ptd = IntPtr.Zero,
        dwAspect = DVASPECT.DVASPECT_CONTENT,
        lindex = index,
        tymed = format == FileContentsId ? TYMED.TYMED_ISTREAM : TYMED.TYMED_HGLOBAL,
    };

    /// <summary>Offers <paramref name="data"/> as clipboard format <paramref name="format"/>, replacing any earlier value. The data is copied.</summary>
    /// <exception cref="ArgumentException">The format is FileContents, which is a stream: use <see cref="SetData(string, int, StreamContents)"/>.</exception>
    public void SetData(string format, ReadOnlySpan<byte> data)
    {
        var id = FormatId(format);
        if (id == FileContentsId)
            throw new ArgumentException("FileContents is a stream; set it with SetData(format, index, stream).", nameof(format));

        StoreData(id, data.ToArray());
    }

    // Takes the array over; nothing else may change it
    private void StoreData(short format, byte[] data) => Store(CreateDataObject(format, data));

    // Replaces the entry with the same format and index, keeping its place, or adds it last
    private void Store(DataObject stored)
    {
        lock (_dataLock)
        {
            var index = _dataObjects.FindIndex(d => d.FORMATETC.cfFormat == stored.FORMATETC.cfFormat
                                                    && d.FORMATETC.lindex == stored.FORMATETC.lindex);
            if (index < 0)
                _dataObjects.Add(stored);
            else
                _dataObjects[index] = stored;
        }
    }

    // Holds one reference to the stream, replacing (and releasing) any earlier value of the format
    private void StoreStream(FORMATETC format, STGMEDIUM medium, bool release)
    {
        var stream = medium.unionmember;

        // Our own reference; an owned medium is then released the way its pUnkForRelease asks
        Marshal.AddRef(stream);
        if (release)
            Vanara.PInvoke.Ole32.ReleaseStgMedium(medium);

        DataObject stored = new()
        {
            FORMATETC = format with { tymed = TYMED.TYMED_ISTREAM, ptd = IntPtr.Zero },
            OwnedStream = stream,
            // The caller of GetData releases its own reference
            GetData = () =>
            {
                Marshal.AddRef(stream);
                return (stream, HRESULT.S_OK);
            },
        };

        List<DataObject> replaced;
        lock (_dataLock)
        {
            replaced = _dataObjects.FindAll(d => d.FORMATETC.cfFormat == format.cfFormat);
            _dataObjects.RemoveAll(d => d.FORMATETC.cfFormat == format.cfFormat);
            _dataObjects.Add(stored);
        }

        foreach (var old in replaced)
        {
            if (old.OwnedStream != IntPtr.Zero)
                Marshal.Release(old.OwnedStream);
        }
    }

    private static DataObject CreateDataObject(short format, byte[] data) => new()
    {
        FORMATETC = CreateFormat(format),
        Bytes = data,
        GetData = () =>
        {
            // The receiver owns and frees the HGLOBAL, so each call needs its own copy
            var ptr = Marshal.AllocHGlobal(data.Length);
            Marshal.Copy(data, 0, ptr, data.Length);
            return (ptr, HRESULT.S_OK);
        },
    };

    /// <summary>
    /// Offers the content of the <paramref name="index"/>th file as clipboard format <paramref name="format"/>
    /// (a stream, e.g. FileContents), replacing any earlier one at that index.
    /// </summary>
    /// <param name="format">Clipboard format name.</param>
    /// <param name="index">The file's index in the descriptors.</param>
    /// <param name="streamData">Called when a target reads the file.</param>
    public void SetData(string format, int index, StreamContents streamData)
        => Store(CreateDataObject(FormatId(format), index, streamData));

    private static DataObject CreateDataObject(short format, int index, StreamContents streamData) => new()
    {
        FORMATETC = CreateFormat(format, index),
        GetData = () =>
        {
            var ptr = streamData();
            if (ptr == 0)
                return (IntPtr.Zero, HRESULT.DV_E_FORMATETC);

            return (ptr, HRESULT.S_OK);
        },
    };

    // A format registered but not readable yet: targets see it's coming, and GetData refuses it until it's set
    private static DataObject CreatePendingDataObject(short format) => new()
    {
        FORMATETC = CreateFormat(format),
        GetData = () => (IntPtr.Zero, HRESULT.DV_E_FORMATETC),
    };

    /// <summary>
    /// Offers <paramref name="fileDescriptors"/> (CFSTR_FILEDESCRIPTORW) and, unless <paramref name="includeContent"/>
    /// is false, each file's content (CFSTR_FILECONTENTS at the file's index), replacing any earlier files.
    /// </summary>
    public void SetFileDescriptors(IEnumerable<FileDescriptor> fileDescriptors, bool includeContent = true)
    {
        FileGroup group = new(fileDescriptors);

        // Built first, so the swap below is atomic and a target never sees the contents missing
        List<DataObject> contents = [];
        if (includeContent)
        {
            for (int i = 0; i < group.FileDescriptors.Count; i++)
            {
                if (group.FileDescriptors[i].Stream is { } stream)
                    contents.Add(CreateDataObject(FileContentsId, i, stream));
            }
        }

        var descriptor = CreateDataObject(FileDescriptorId, group.GroupDescriptorBytes.ToArray());
        lock (_dataLock)
        {
            _dataObjects.RemoveAll(d => d.FORMATETC.cfFormat == FileContentsId);
            Store(descriptor);
            _dataObjects.AddRange(contents);

            FileGroup = group;
            IsContentIncluded = includeContent;
        }
    }

    /// <summary>
    /// Announces files whose descriptors aren't ready yet: targets see the formats but can't read them until
    /// <see cref="SetFileDescriptors"/>. File Explorer otherwise reads a clipboard's contents as soon as they appear.
    /// </summary>
    public void SetFileDescriptorsPending()
    {
        lock (_dataLock)
        {
            _dataObjects.RemoveAll(d => d.FORMATETC.cfFormat == FileContentsId);
            Store(CreatePendingDataObject(FileDescriptorId));
            _dataObjects.Add(CreatePendingDataObject(FileContentsId));

            FileGroup = new([]);
            IsContentIncluded = true;
        }
    }

    /// <summary>The mouse buttons and modifier keys at the drag source's last check.</summary>
    public DragDropKeyStates DragModifiers { get; private set; }

    /// <summary>
    /// The effect the drag currently shows, then (after EndOperation) the one the target performed. A source
    /// deletes moved files when <see cref="OperationCompleted"/> reports success with a Move here.
    /// </summary>
    public DragDropEffects CurrentEffect
    {
        get;
        set
        {
            if (field == value)
                return;

            field = value;
            OnCurrentEffectChanged(value & ~DragDropEffects.Scroll);
        }
    } = DragDropEffects.None;

    /// <summary>CFSTR_PASTESUCCEEDED: set by a target that finished a paste.</summary>
    public DragDropEffects? PasteSucceeded
    {
        get => GetDropEffect(PasteSucceededId);
        set => SetDropEffect(PasteSucceededId, value);
    }

    /// <summary>CFSTR_PERFORMEDDROPEFFECT: the effect a target performed.</summary>
    public DragDropEffects? PerformedDropEffect
    {
        get => GetDropEffect(FormatId(ShellClipboardFormat.CFSTR_PERFORMEDDROPEFFECT));
        set => SetDropEffect(FormatId(ShellClipboardFormat.CFSTR_PERFORMEDDROPEFFECT), value);
    }

    /// <summary>CFSTR_PREFERREDDROPEFFECT: the effect a target should prefer when it can choose (e.g. Move for a cut).</summary>
    public DragDropEffects? PreferredDropEffect
    {
        get => GetDropEffect(FormatId(ShellClipboardFormat.CFSTR_PREFERREDDROPEFFECT));
        set => SetDropEffect(FormatId(ShellClipboardFormat.CFSTR_PREFERREDDROPEFFECT), value);
    }

    /// <summary>
    /// Keeps the object out of clipboard history and off the cloud clipboard, e.g. for files read live from a
    /// device that a later paste couldn't read again. Applies at <see cref="SetClipboard"/>.
    /// </summary>
    public bool ExcludeFromClipboardHistory { get; set; }

    /// <summary>
    /// True (the default) to show OLE's drag cursors for the current effect; false to show a plain arrow (or the
    /// no-drop cursor), for a source that shows the effect in its own drag window.
    /// </summary>
    public bool UseDefaultDragCursors { get; set; } = true;

    /// <summary>The CFSTR_PREFERREDDROPEFFECT a data object holds, or None when it holds none.</summary>
    public static DragDropEffects GetPreferredDropEffect(System.Windows.IDataObject dataObject)
    {
        if (!dataObject.GetDataPresent(ShellClipboardFormat.CFSTR_PREFERREDDROPEFFECT)
            || dataObject.GetData(ShellClipboardFormat.CFSTR_PREFERREDDROPEFFECT) is not MemoryStream { Length: >= sizeof(int) } stream)
            return DragDropEffects.None;

        Span<byte> value = stackalloc byte[sizeof(int)];
        stream.Position = 0;
        stream.ReadExactly(value);

        return (DragDropEffects)BitConverter.ToInt32(value);
    }

    /// <summary>Sets CFSTR_PREFERREDDROPEFFECT on any data object.</summary>
    public static void SetPreferredDropEffect(System.Windows.IDataObject dataObject, DragDropEffects dropEffects)
        => dataObject.SetData(ShellClipboardFormat.CFSTR_PREFERREDDROPEFFECT, BitConverter.GetBytes((UInt32)dropEffects));

    private DragDropEffects? GetDropEffect(short format) => (DragDropEffects?)ReadStoredInt32(format);

    private void SetDropEffect(short format, DragDropEffects? value)
        => StoreData(format, BitConverter.GetBytes((UInt32)(value ?? DragDropEffects.None)));

    // A 4-byte value (a DWORD, BOOL or 32-bit HWND), the latest one stored
    private int? ReadStoredInt32(short format)
    {
        byte[]? bytes;
        lock (_dataLock)
            bytes = _dataObjects.LastOrDefault(d => d.FORMATETC.cfFormat == format)?.Bytes;

        return bytes?.Length == sizeof(int) ? BitConverter.ToInt32(bytes) : null;
    }

    #region IAsyncOperation Members
    // Explicit interface implementation hides the technical details from users of VirtualFileDataObject.

    void IAsyncOperation.SetAsyncMode(int fDoOpAsync)
    {
        // Always asynchronous
    }

    void IAsyncOperation.GetAsyncMode(out int pfIsOpAsync) => pfIsOpAsync = VirtualFileNative.VARIANT_TRUE;

    void IAsyncOperation.StartOperation(IBindCtx pbcReserved)
    {
        Log("IAsyncOperation.StartOperation called");

        _inOperation = true;
    }

    void IAsyncOperation.InOperation(out int pfInAsyncOp)
        => pfInAsyncOp = _inOperation ? VirtualFileNative.VARIANT_TRUE : VirtualFileNative.VARIANT_FALSE;

    void IAsyncOperation.EndOperation(int hResult, IBindCtx pbcReserved, uint dwEffects)
    {
        var hRes = (HRESULT)hResult;
        var dwEffect = (DragDropEffects)dwEffects;

        Log($"EndOperation called with hResult={hRes}, dwEffects={dwEffect}");

        _inOperation = false;

        // What the target actually did, which replaces the effect last seen in the drag
        if (hRes == HRESULT.S_OK)
            CurrentEffect = dwEffect & ~DragDropEffects.Scroll;

        RaiseOperationCompleted(hRes);
    }

    #endregion

    /// <summary>
    /// A target finished reading the files (S_OK) or failed. Raised on a pool thread, not inside the target's COM
    /// call, so subscribers may block (e.g. to delete moved files); raises run one after another.
    /// </summary>
    public event EventHandler<HRESULT>? OperationCompleted;

    private readonly Lock _completionLock = new();
    private Task _completions = Task.CompletedTask;

    private void RaiseOperationCompleted(HRESULT hResult)
    {
        lock (_completionLock)
            _completions = _completions.ContinueWith(_ => InvokeOperationCompleted(hResult), TaskScheduler.Default);
    }

    internal void InvokeOperationCompleted(HRESULT hResult)
    {
        // Read when it runs, so a subscriber that unsubscribed in an earlier raise isn't called again
        if (OperationCompleted is not { } handlers)
            return;

        // Each subscriber on its own, so one that throws doesn't skip the rest
        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<HRESULT>>())
        {
            try
            {
                handler(this, hResult);
            }
            catch (Exception e)
            {
                Log($"OperationCompleted handler failed: {e.Message}");
            }
        }
    }

    /// <summary>One offered format: its FORMATETC and how to produce its data.</summary>
    private record DataObject
    {
        public FORMATETC FORMATETC { get; init; }

        /// <summary>Returns the data as an HGLOBAL or a COM stream the caller owns, and an HRESULT.</summary>
        public required Func<(IntPtr, HRESULT)> GetData { get; init; }

        /// <summary>The stored bytes of an HGLOBAL format, read back without a copy.</summary>
        public byte[]? Bytes { get; init; }

        /// <summary>A stream a target stored, whose reference this object holds.</summary>
        public IntPtr OwnedStream { get; init; }
    }

    /// <summary>How the object reaches the target.</summary>
    public enum DataObjectMethod
    {
        /// <summary>By <see cref="DoDragDrop"/>.</summary>
        DragDrop,

        /// <summary>By <see cref="SetClipboard"/>.</summary>
        Clipboard,
    }

    /// <summary>Places the object on the clipboard, e.g. Copy (<paramref name="effect"/> = Copy) or Cut (Move).</summary>
    /// <exception cref="COMException">The clipboard couldn't be opened.</exception>
    public void SetClipboard(DragDropEffects effect)
    {
        Method = DataObjectMethod.Clipboard;
        CurrentEffect = effect;
        PerformedDropEffect = effect;

        if (ExcludeFromClipboardHistory)
        {
            SetData(CanIncludeInClipboardHistory, BitConverter.GetBytes(0));
            SetData(CanUploadToCloudClipboard, BitConverter.GetBytes(0));
        }

        Clipboard.SetDataObject(this);
    }

    // The mouse button the drag started with; releasing it drops, pressing another cancels
    private DragDropKeyStates _dragButton = DragDropKeyStates.LeftMouseButton;

    // An exception thrown in a drag callback (e.g. by a subclass's hook): it can't cross OLE's native frames,
    // so the drag is canceled and DoDragDrop rethrows it once OLE returns
    private ExceptionDispatchInfo? _dragError;

    private const DragDropKeyStates MouseButtons
        = DragDropKeyStates.LeftMouseButton | DragDropKeyStates.RightMouseButton | DragDropKeyStates.MiddleMouseButton;

    /// <summary>
    /// Starts a drag and blocks until it ends, like System.Windows.DragDrop.DoDragDrop, which doesn't pass this
    /// object to the shell as it is. Call it while the left or right mouse button is down.
    /// </summary>
    /// <returns>The effect the drop had, or None when canceled.</returns>
    /// <exception cref="COMException">OLE couldn't start the drag.</exception>
    /// <remarks>An exception thrown by a hook during the drag cancels it, and is rethrown here once the drag ends.</remarks>
    public DragDropEffects DoDragDrop(DragDropEffects allowedEffects)
    {
        Method = DataObjectMethod.DragDrop;

        if (Mouse.RightButton is MouseButtonState.Pressed && Mouse.LeftButton is not MouseButtonState.Pressed)
            _dragButton = DragDropKeyStates.RightMouseButton;
        else
            _dragButton = DragDropKeyStates.LeftMouseButton;

        // Tells targets the drag is still on, so they hold off on the file contents until the drop
        var contentIncluded = IsContentIncluded;
        if (contentIncluded)
            SetData(ShellClipboardFormat.CFSTR_INDRAGLOOP, BitConverter.GetBytes(1));

        if (HasShellDragImage)
            ResetDropDescription();

        _dragError = null;
        try
        {
            VirtualFileNative.DoDragDrop(this, new DropSource(this), allowedEffects, out var finalEffect);
            Log($"DoDragDrop result: {finalEffect}");

            RethrowDragError();

            return finalEffect;
        }
        finally
        {
            if (contentIncluded)
                SetData(ShellClipboardFormat.CFSTR_INDRAGLOOP, BitConverter.GetBytes(0));
        }
    }

    internal void RethrowDragError() => _dragError?.Throw();

    private void CaptureDragError(Exception e)
    {
        _dragError ??= ExceptionDispatchInfo.Capture(e);
        Log($"Drag callback failed, canceling the drag: {e.Message}");
    }

    /// <summary>The drag's source: whether it goes on, and the feedback (cursor and drag image) for each effect.</summary>
    internal class DropSource(VirtualFileDataObject vfdo) : VirtualFileNative.IDropSource
    {
        public int QueryContinueDrag(int fEscapePressed, uint grfKeyState)
        {
            if (vfdo._dragError is not null)
                return (int)HRESULT.DRAGDROP_S_CANCEL;

            try
            {
                return QueryContinueDragCore(fEscapePressed, grfKeyState);
            }
            catch (Exception e)
            {
                vfdo.CaptureDragError(e);
                return (int)HRESULT.DRAGDROP_S_CANCEL;
            }
        }

        public int GiveFeedback(uint dwEffect)
        {
            if (vfdo._dragError is not null)
                return (int)HRESULT.DRAGDROP_S_USEDEFAULTCURSORS;

            try
            {
                return GiveFeedbackCore(dwEffect);
            }
            catch (Exception e)
            {
                vfdo.CaptureDragError(e);
                return (int)HRESULT.DRAGDROP_S_USEDEFAULTCURSORS;
            }
        }

        private int QueryContinueDragCore(int fEscapePressed, uint grfKeyState)
        {
            vfdo.DragModifiers = (DragDropKeyStates)grfKeyState;

            HRESULT res = HRESULT.S_OK;
            var otherButtons = MouseButtons & ~vfdo._dragButton;

            if (fEscapePressed != 0 || (vfdo.DragModifiers & otherButtons) != 0)
                res = HRESULT.DRAGDROP_S_CANCEL;
            else if (!vfdo.DragModifiers.HasFlag(vfdo._dragButton))
            {
                res = vfdo.CurrentEffect is DragDropEffects.None
                    ? HRESULT.DRAGDROP_S_CANCEL
                    : HRESULT.DRAGDROP_S_DROP;
            }

            vfdo.OnQueryContinueDrag(res);
            vfdo.Log($"QueryContinueDrag result: {res}");

            return (int)res;
        }

        private int GiveFeedbackCore(uint dwEffect)
        {
            var dragDropEffects = vfdo.AdjustFeedbackEffect(SingleEffect((DragDropEffects)dwEffect & ~DragDropEffects.Scroll));
            vfdo.CurrentEffect = dragDropEffects;

            vfdo.Log($"GiveFeedback dwEffect: {dragDropEffects}");

            if (vfdo.HasShellDragImage)
            {
                vfdo.UpdateShellDragImage(dragDropEffects);

                // A layered shell image showing a description replaces the cursor's effect, under a plain arrow
                if (vfdo.IsShowingLayered && vfdo.IsDrawingDescription)
                {
                    Mouse.SetCursor(Cursors.Arrow);
                    return (int)HRESULT.S_OK;
                }
            }

            if (vfdo.UseDefaultDragCursors)
                return (int)HRESULT.DRAGDROP_S_USEDEFAULTCURSORS;

            Mouse.SetCursor(dragDropEffects is DragDropEffects.None ? Cursors.No : Cursors.Arrow);

            return (int)HRESULT.S_OK;
        }

        // A shell target's DragEnter may report every effect it allows: keep the first the source prefers
        private DragDropEffects SingleEffect(DragDropEffects effects)
        {
            var preferred = vfdo.PreferredDropEffect ?? DragDropEffects.None;
            DragDropEffects[] order = [DragDropEffects.Copy, DragDropEffects.Move, DragDropEffects.Link];

            foreach (var effect in order.Where(e => preferred.HasFlag(e)).Concat(order))
            {
                if (effects.HasFlag(effect))
                    return effect;
            }

            return effects;
        }
    }

    /// <summary>The <paramref name="index"/>th FileContents stream of a data object (e.g. one dropped on the app).</summary>
    public static IStream GetFileContents(System.Windows.IDataObject dataObject, int index)
        => GetFileContents((System.Runtime.InteropServices.ComTypes.IDataObject)dataObject, index);

    /// <inheritdoc cref="GetFileContents(System.Windows.IDataObject, int)"/>
    public static IStream GetFileContents(System.Runtime.InteropServices.ComTypes.IDataObject dataObject, int index)
        => (IStream)GetFileContentsObject(dataObject, index);

    /// <summary>The FileContents stream: a COM proxy, or the managed stream itself when served in this process.</summary>
    public static object GetFileContentsObject(System.Runtime.InteropServices.ComTypes.IDataObject dataObject, int index)
    {
        var fmtEtc = CreateFormat(FileContentsId, index);

        // A source that registers its contents as memory refuses a request for a stream alone (Firefox's link shortcuts)
        fmtEtc.tymed |= TYMED.TYMED_HGLOBAL;

        dataObject.GetData(ref fmtEtc, out STGMEDIUM medium);

        if (medium.tymed is TYMED.TYMED_HGLOBAL)
            return VirtualFileNative.TakeHGlobalAsStream(ref medium);

        // The wrapper holds its own reference, so the one the medium handed over is released
        var stream = Marshal.GetObjectForIUnknown(medium.unionmember);
        Marshal.Release(medium.unionmember);

        return stream;
    }
}
