using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using ComCtl32 = Vanara.PInvoke.ComCtl32;
using Shell32 = Vanara.PInvoke.Shell32;

namespace VirtualFiles.Sample;

public partial class MainWindow : Window
{
    private record SampleFile(string Name, bool IsDirectory = false);

    private static readonly SampleFile[] SampleFiles =
    [
        new("Hello.txt"),
        new("Notes", IsDirectory: true),
        new(@"Notes\Today.txt"),
        new("Generated.csv"),
    ];

    private Point? _dragStart;

    public MainWindow()
    {
        InitializeComponent();
        Files.ItemsSource = SampleFiles;
    }

    // Descriptors for the selection; a folder brings the files under it, as the shell expects their paths
    private FileDescriptor[] SelectedDescriptors()
    {
        var selected = Files.SelectedItems.Cast<SampleFile>().ToList();
        var folders = selected.Where(f => f.IsDirectory).Select(f => f.Name + @"\").ToList();
        var files = SampleFiles.Where(f => selected.Contains(f) || folders.Any(f.Name.StartsWith));

        return [.. files.Select(CreateDescriptor)];
    }

    private static FileDescriptor CreateDescriptor(SampleFile file)
    {
        if (file.IsDirectory)
            return new() { Name = file.Name, IsDirectory = true, ChangeTimeUtc = DateTime.UtcNow };

        return new()
        {
            Name = file.Name,
            ChangeTimeUtc = DateTime.UtcNow,
            // Called only when the target reads this file
            Stream = () => MemoryStreamPointer(Encoding.UTF8.GetBytes(ContentOf(file.Name))),
        };
    }

    private static string ContentOf(string name) => name.EndsWith(".csv")
        ? string.Join("\r\n", Enumerable.Range(1, 10).Select(i => $"{i},{i * i}"))
        : $"{name}, created by the VirtualFileDataObject sample at {DateTime.Now:T}";

    private VirtualFileDataObject? CreateDataObject(DragDropEffects effect, string operation)
    {
        var descriptors = SelectedDescriptors();
        if (descriptors.Length == 0)
            return null;

        VirtualFileDataObject dataObject = new(effect);
        dataObject.SetFileDescriptors(descriptors);

        // The target reports a finished paste or drop (S_OK) or a failed one
        dataObject.OperationCompleted += (_, result) =>
            Dispatcher.BeginInvoke(() => Status.Text = $"{operation} finished: {result}");

        return dataObject;
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => SendToClipboard(DragDropEffects.Copy);

    // A cut only marks the files as moved: the target tells when it's done, and a real source deletes them then
    private void Cut_Click(object sender, RoutedEventArgs e) => SendToClipboard(DragDropEffects.Move);

    private void SendToClipboard(DragDropEffects effect)
    {
        if (CreateDataObject(effect, "Paste") is not { } dataObject)
        {
            Status.Text = "Select files first";
            return;
        }

        try
        {
            dataObject.SetClipboard(effect);
            Status.Text = $"{effect} placed on the clipboard";
        }
        catch (COMException e)
        {
            // Another app holds the clipboard
            Status.Text = $"Clipboard unavailable: {e.Message}";
        }
    }

    private void Files_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => _dragStart = e.GetPosition(Files);

    private void Files_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragStart is not { } start)
            return;

        var delta = e.GetPosition(Files) - start;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _dragStart = null;

        // Copy and Move, so Shift changes the drop ("Move to Desktop"); a real source deletes moved files once the target is done
        var dataObject = CreateDataObject(DragDropEffects.Copy | DragDropEffects.Move, "Drop");
        if (dataObject is null)
            return;

        // The shell draws this under the cursor, with the target's drop description ("Copy to Desktop")
        var image = RenderDragImage(Files.SelectedItems.Cast<SampleFile>().ToList());
        dataObject.SetDragImage(image, new(image.PixelWidth / 2, image.PixelHeight * 3 / 4));

        // Blocks until the drop, like DragDrop.DoDragDrop
        var effect = dataObject.DoDragDrop(DragDropEffects.Copy | DragDropEffects.Move);
        if (effect is DragDropEffects.None)
            Status.Text = "Drag canceled";
    }

    // Like File Explorer's: the shell icons of up to three items, stacked, with a count badge for several.
    // Drawn at the screen's DPI, so the shell doesn't scale it.
    private BitmapSource RenderDragImage(IReadOnlyList<SampleFile> files)
    {
        const double iconSize = 96;
        const double step = 8;
        const int maxIcons = 3;

        var shown = files.Take(maxIcons).ToList();
        var size = iconSize + step * (maxIcons - 1);
        var dpi = VisualTreeHelper.GetDpi(this);

        DrawingVisual visual = new();
        using (var context = visual.RenderOpen())
        {
            // The last one drawn, the first selected, is on top
            for (int i = shown.Count - 1; i >= 0; i--)
            {
                if (ShellIcon(shown[i]) is { } icon)
                    context.DrawImage(icon, new(i * step, i * step, iconSize, iconSize));
            }

            if (files.Count > 1)
                DrawBadge(context, files.Count.ToString(CultureInfo.CurrentCulture), new(size - 12, 12), dpi);
        }

        RenderTargetBitmap bitmap = new((int)Math.Ceiling(size * dpi.DpiScaleX), (int)Math.Ceiling(size * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(visual);

        return bitmap;
    }

    private void DrawBadge(DrawingContext context, string count, Point center, DpiScale dpi)
    {
        FormattedText text = new(count, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(FontFamily, FontStyle, FontWeights.SemiBold, FontStretch), 13, Brushes.White, dpi.PixelsPerDip);

        var width = Math.Max(22, text.Width + 12);
        Rect badge = new(center.X - width / 2, center.Y - 11, width, 22);

        context.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0x00, 0x67, 0xC0)), new Pen(Brushes.White, 1.5), badge, 11, 11);
        context.DrawText(text, new(center.X - text.Width / 2, center.Y - text.Height / 2));
    }

    // The icon File Explorer shows for this kind of item, from the system image list (256 px, so it scales down cleanly).
    // USEFILEATTRIBUTES: by name and attributes only, as the file doesn't exist.
    private static BitmapSource? ShellIcon(SampleFile file)
    {
        var attributes = file.IsDirectory ? FileAttributes.Directory : FileAttributes.Normal;
        Shell32.SHFILEINFO info = new();

        if (Shell32.SHGetFileInfo(Path.GetFileName(file.Name), attributes, ref info, Marshal.SizeOf(info),
                Shell32.SHGFI.SHGFI_SYSICONINDEX | Shell32.SHGFI.SHGFI_USEFILEATTRIBUTES) == IntPtr.Zero)
            return null;

        Shell32.SHGetImageList(Shell32.SHIL.SHIL_JUMBO, typeof(ComCtl32.IImageList).GUID, out var list).ThrowIfFailed();
        using var icon = ((ComCtl32.IImageList)list!).GetIcon(info.iIcon, ComCtl32.IMAGELISTDRAWFLAGS.ILD_TRANSPARENT);

        var image = Imaging.CreateBitmapSourceFromHIcon(icon.DangerousGetHandle(), Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        image.Freeze();

        return image;
    }

    // A COM IStream over a copy of the bytes, with one reference that the target takes over
    private static IntPtr MemoryStreamPointer(byte[] data) => SHCreateMemStream(data, (uint)data.Length);

    [DllImport("shlwapi.dll")]
    private static extern IntPtr SHCreateMemStream(byte[] pInit, uint cbInit);
}
