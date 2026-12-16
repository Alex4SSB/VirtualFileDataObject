using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vanara.PInvoke;
using static Vanara.PInvoke.Gdi32;
using static Vanara.PInvoke.Shell32;

namespace VirtualFiles;

public partial class VirtualFileDataObject
{
    // Posted to the shell's drag window (its handle is in DragWindow) so it redraws, e.g. a new drop description
    private const uint WM_INVALIDATEDRAGIMAGE = (uint)User32.WindowMessage.WM_USER + 3;

    private static readonly short DragWindowId = FormatId("DragWindow");
    private static readonly short IsShowingLayeredId = FormatId("IsShowingLayered");

    /// <summary>True once the shell's drag-image manager draws this object's drag image.</summary>
    public bool HasShellDragImage { get; private set; }

    // The helper sets this when its image is a layered window that also shows the drop description
    private bool IsShowingLayered => ReadStoredInt32(IsShowingLayeredId) is { } value && value != 0;

    /// <summary>
    /// Has the shell draw <paramref name="image"/> under the cursor while dragging, with the drop description text
    /// targets set (e.g. "Copy to Desktop"). Call before <see cref="DoDragDrop"/>, on the UI thread.
    /// </summary>
    /// <param name="image">The image, in device pixels; it may be translucent.</param>
    /// <param name="cursorOffset">Where the cursor sits in the image, in its pixels.</param>
    /// <returns>True when the shell took the image.</returns>
    public bool SetDragImage(BitmapSource image, Point cursorOffset)
    {
        using var bitmap = CreateDibSection(image);

        return bitmap is not null && SetDragImage(bitmap, image.PixelWidth, image.PixelHeight, cursorOffset);
    }

    /// <summary>
    /// <see cref="SetDragImage(BitmapSource, Point)"/> from raw pixels: top-down rows of premultiplied
    /// 32 bpp BGRA, <paramref name="stride"/> bytes apart.
    /// </summary>
    /// <returns>True when the shell took the image.</returns>
    public bool SetDragImage(ReadOnlySpan<byte> pixels, int width, int height, int stride, Point cursorOffset)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfLessThan(stride, width * 4);
        ArgumentOutOfRangeException.ThrowIfLessThan(pixels.Length, stride * (height - 1) + width * 4, nameof(pixels));

        using var bitmap = CreateDibSection(width, height, out var bits);
        if (bitmap is null)
            return false;

        var rowLength = width * 4;
        unsafe
        {
            Span<byte> destination = new((void*)bits, rowLength * height);
            for (int y = 0; y < height; y++)
                pixels.Slice(y * stride, rowLength).CopyTo(destination.Slice(y * rowLength, rowLength));
        }

        return SetDragImage(bitmap, width, height, cursorOffset);
    }

    /// <summary>
    /// <see cref="SetDragImage(BitmapSource, Point)"/> from a 32 bpp premultiplied DIB section.
    /// On success the shell owns <paramref name="bitmap"/> and frees it; on failure the caller still does.
    /// </summary>
    /// <returns>True when the shell took the image.</returns>
    public bool SetDragImage(IntPtr bitmap, Point cursorOffset)
    {
        var info = GetObject<BITMAP>((HBITMAP)bitmap);

        return SetDragImage((HBITMAP)bitmap, info.bmWidth, Math.Abs(info.bmHeight), cursorOffset);
    }

    private bool SetDragImage(SafeHBITMAP bitmap, int width, int height, Point cursorOffset)
    {
        // The helper owns the bitmap once it took the image
        if (!SetDragImage((HBITMAP)bitmap, width, height, cursorOffset))
            return false;

        bitmap.SetHandleAsInvalid();

        return true;
    }

    private bool SetDragImage(HBITMAP bitmap, int width, int height, Point cursorOffset)
    {
        SHDRAGIMAGE dragImage = new()
        {
            sizeDragImage = new(width, height),
            ptOffset = new((int)cursorOffset.X, (int)cursorOffset.Y),
            hbmpDragImage = bitmap,
        };

        return InitializeShellDragImage(helper => helper.InitializeFromBitmap(dragImage, this));
    }

    private bool InitializeShellDragImage(Action<IDragSourceHelper2> initialize)
    {
        try
        {
            var helper = (IDragSourceHelper2)Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_DragDropHelper)!)!;

            // Must come before the image; without it, an image hides the description
            helper.SetFlags(DSH_FLAGS.DSH_ALLOWDROPDESCRIPTIONTEXT);
            initialize(helper);

            HasShellDragImage = true;
        }
        catch (Exception e)
        {
            Log($"Shell drag image failed: {e.Message}");
        }

        return HasShellDragImage;
    }

    private static readonly short DropDescriptionFormatId = FormatId(ShellClipboardFormat.CFSTR_DROPDESCRIPTION);

    // Empty DROPDESCRIPTIONs: INVALID shows no text, with the cursor's effect; NONE shows the no-drop sign
    private static readonly byte[] InvalidDropDescription = CreateEmptyDropDescription(DROPIMAGETYPE.DROPIMAGE_INVALID);
    private static readonly byte[] NoDropDescription = CreateEmptyDropDescription(DROPIMAGETYPE.DROPIMAGE_NONE);

    private volatile bool _dropDescriptionChanged;
    private DragDropEffects? _lastFeedbackEffect;

    // The target's last description, kept while hidden for a None effect
    private byte[]? _targetDescription;
    private bool _targetDescriptionValid;
    private bool _descriptionHidden;

    private bool IsDescriptionShown => _targetDescriptionValid && !_descriptionHidden;

    // The drag window draws the description or the no-drop sign, so the cursor is a plain arrow
    private bool IsDrawingDescription => IsDescriptionShown || _descriptionHidden;

    private static byte[] CreateEmptyDropDescription(DROPIMAGETYPE type)
    {
        var bytes = new byte[sizeof(int) + 2 * 2 * Kernel32.MAX_PATH];
        BitConverter.TryWriteBytes(bytes, (int)type);

        return bytes;
    }

    // A drag starts without a description; the shell shows text only from a source that holds one
    private void ResetDropDescription()
    {
        _targetDescription = null;
        _targetDescriptionValid = false;
        _descriptionHidden = false;
        _lastFeedbackEffect = null;
        _dropDescriptionChanged = true;
        StoreData(DropDescriptionFormatId, InvalidDropDescription);
    }

    // Runs in GiveFeedback, after the target's DragEnter/DragOver (and its drop description) for this move or key change
    private void UpdateShellDragImage(DragDropEffects effect)
    {
        // A target refusing the drop (or a modifier's forbidden Move/Link) may leave its last text: show the no-drop
        // sign instead, until a real effect
        if (effect is DragDropEffects.None && IsDescriptionShown)
        {
            _descriptionHidden = true;
            _dropDescriptionChanged = true;
            StoreData(DropDescriptionFormatId, NoDropDescription);
        }
        else if (effect is not DragDropEffects.None && _descriptionHidden && _targetDescription is { } description)
        {
            _descriptionHidden = false;
            _dropDescriptionChanged = true;
            StoreData(DropDescriptionFormatId, description);
        }

        // While the window draws a description, every feedback redraws (as File Explorer does as a source):
        // it ignores a single redraw, and drops the text on its own next repaint
        if (!_dropDescriptionChanged && effect == _lastFeedbackEffect && !IsDrawingDescription)
            return;

        if (ReadStoredInt32(DragWindowId) is not { } window)
        {
            Log($"Drag image: no DragWindow yet (effect={effect})");
            return;
        }

        if (_dropDescriptionChanged || effect != _lastFeedbackEffect)
            Log($"Drag image: redraw (effect={effect}, descriptionChanged={_dropDescriptionChanged}, shown={IsDescriptionShown}, layered={IsShowingLayered})");

        _dropDescriptionChanged = false;
        _lastFeedbackEffect = effect;
        User32.PostMessage((IntPtr)window, WM_INVALIDATEDRAGIMAGE);
    }

    // A top-down 32 bpp premultiplied DIB, the format the drag-image manager blends with its alpha
    private static SafeHBITMAP? CreateDibSection(BitmapSource image)
    {
        var source = image.Format == PixelFormats.Pbgra32 ? image : new FormatConvertedBitmap(image, PixelFormats.Pbgra32, null, 0);
        var width = source.PixelWidth;
        var height = source.PixelHeight;

        var bitmap = CreateDibSection(width, height, out var bits);
        if (bitmap is null)
            return null;

        var stride = width * 4;
        source.CopyPixels(Int32Rect.Empty, bits, stride * height, stride);

        return bitmap;
    }

    private static SafeHBITMAP? CreateDibSection(int width, int height, out IntPtr bits)
    {
        var bitmap = CreateDIBSection(HDC.NULL, new BITMAPINFO(width, -height), DIBColorMode.DIB_RGB_COLORS, out bits);
        if (!bitmap.IsInvalid && bits != IntPtr.Zero)
            return bitmap;

        bitmap.Dispose();

        return null;
    }
}
