using Vanara.Extensions;
using FD_FLAGS = Vanara.PInvoke.Shell32.FD_FLAGS;
using FILEDESCRIPTOR = Vanara.PInvoke.Shell32.FILEDESCRIPTOR;
using FileFlagsAndAttributes = Vanara.PInvoke.FileFlagsAndAttributes;

namespace VirtualFiles;

/// <summary>A set of files offered together: their descriptors, in order, and the CFSTR_FILEDESCRIPTORW they make.</summary>
public class FileGroup
{
    /// <summary>The files, in the order targets see them; a file's index is the index of its FileContents.</summary>
    public IReadOnlyList<FileDescriptor> FileDescriptors { get; }

    private readonly byte[] _groupDescriptorBytes;

    internal ReadOnlySpan<byte> GroupDescriptorBytes => _groupDescriptorBytes;

    /// <summary>Copies <paramref name="fileDescriptors"/>, so a lazy sequence is read once.</summary>
    public FileGroup(IEnumerable<FileDescriptor> fileDescriptors)
    {
        FileDescriptors = [.. fileDescriptors];

        _groupDescriptorBytes = FileGroupDescriptor.ToBytes([.. FileDescriptors.Select(FileGroupDescriptor.Create)]);
    }
}

/// <summary>
/// A virtual file (or folder) for drag/drop or the clipboard. A folder's files follow it, named with its path
/// (e.g. "Folder\File.txt").
/// </summary>
public class FileDescriptor
{
    /// <summary>The name, or a relative path for a file inside an offered folder.</summary>
    public string Name { get; set; } = "";

    /// <summary>The size in bytes, when known; targets show progress with it.</summary>
    public Int64? Length { get; set; }

    /// <summary>The last write time, when known.</summary>
    public DateTime? ChangeTimeUtc { get; set; }

    /// <summary>True for a folder, which has no content.</summary>
    public bool IsDirectory { get; set; }

    /// <summary>Where the file comes from, for the owner's use; not offered to targets.</summary>
    public string? SourcePath { get; set; }

    /// <summary>A COM IStream pointer whose reference the caller takes over, or 0 when there's no data to give.</summary>
    public delegate IntPtr StreamContents();

    /// <summary>Produces the file's content when a target reads it; unset for folders and for files read from a data object.</summary>
    public StreamContents? Stream { get; set; }

    /// <inheritdoc/>
    public override string ToString() => Name;

    /// <summary>The files a data object's CFSTR_FILEDESCRIPTORW describes, or null when it describes none yet.</summary>
    public static FileDescriptor[]? FromDataObject(IDataObject dataObject)
    {
        try
        {
            if (dataObject.GetData(ShellClipboardFormat.CFSTR_FILEDESCRIPTORW) is not MemoryStream fdStream)
                return null;

            var descriptors = FileGroupDescriptor.FromStream(fdStream);
            if (descriptors.Length == 0)
                return null;

            return [.. descriptors.Select(FileGroupDescriptor.GetFile)];
        }
        catch (COMException)
        {
            // Usually DV_E_FORMATETC, e.g. from a VirtualFileDataObject whose descriptors are pending
        }

        return null;
    }
}

/// <summary>
/// Reads and writes CFSTR_FILEDESCRIPTORW data: a count, then one <see cref="FILEDESCRIPTOR"/> per item.
/// </summary>
static class FileGroupDescriptor
{
    private static readonly int DescriptorSize = Marshal.SizeOf<FILEDESCRIPTOR>();

    public static unsafe byte[] ToBytes(IReadOnlyCollection<FILEDESCRIPTOR> descriptors)
    {
        var bytes = new byte[sizeof(uint) + descriptors.Count * DescriptorSize];
        fixed (byte* start = bytes)
        {
            *(uint*)start = (uint)descriptors.Count;

            var next = start + sizeof(uint);
            foreach (var item in descriptors)
            {
                Marshal.StructureToPtr(item, (IntPtr)next, false);
                next += DescriptorSize;
            }
        }

        return bytes;
    }

    /// <summary>Reads as many descriptors as the data holds, up to its count; a truncated tail is dropped.</summary>
    public static unsafe FILEDESCRIPTOR[] FromStream(MemoryStream stream)
    {
        using BinaryReader reader = new(stream);

        uint count;
        try
        {
            count = reader.ReadUInt32();
        }
        catch (EndOfStreamException)
        {
            return [];
        }

        // One read for all of them, capped by what the stream holds, as another app's count may be wrong
        var data = reader.ReadBytes((int)Math.Min(count * (long)DescriptorSize, stream.Length - stream.Position));
        var descriptors = new FILEDESCRIPTOR[data.Length / DescriptorSize];
        fixed (byte* start = data)
        {
            for (int i = 0; i < descriptors.Length; i++)
                descriptors[i] = Marshal.PtrToStructure<FILEDESCRIPTOR>((IntPtr)(start + i * DescriptorSize));
        }

        return descriptors;
    }

    public static FILEDESCRIPTOR Create(FileDescriptor file)
    {
        FILEDESCRIPTOR descriptor = new()
        {
            cFileName = file.Name,
            dwFlags = FD_FLAGS.FD_PROGRESSUI | FD_FLAGS.FD_ATTRIBUTES | FD_FLAGS.FD_UNICODE,
            dwFileAttributes = FileFlagsAndAttributes.FILE_ATTRIBUTE_VIRTUAL,
        };

        if (file.IsDirectory)
            descriptor.dwFileAttributes |= FileFlagsAndAttributes.FILE_ATTRIBUTE_DIRECTORY;

        if (file.ChangeTimeUtc is { } changeTime)
        {
            descriptor.dwFlags |= FD_FLAGS.FD_WRITESTIME;
            descriptor.ftLastWriteTime = changeTime.ToFileTimeStruct();
        }

        if (file.Length is { } length)
        {
            descriptor.dwFlags |= FD_FLAGS.FD_FILESIZE;
            descriptor.nFileSize = unchecked((ulong)length);
        }

        return descriptor;
    }

    private static readonly long MaxFileTime = DateTime.MaxValue.ToFileTimeUtc();

    // Another app's FILETIME may hold anything, which DateTime can't always represent
    private static DateTime? SafeUtc(System.Runtime.InteropServices.ComTypes.FILETIME time)
    {
        var value = ((long)time.dwHighDateTime << 32) | (uint)time.dwLowDateTime;

        return value >= 0 && value <= MaxFileTime ? DateTime.FromFileTimeUtc(value) : null;
    }

    public static FileDescriptor GetFile(FILEDESCRIPTOR descriptor)
    {
        DateTime? changeTime = null;
        if (descriptor.dwFlags.HasFlag(FD_FLAGS.FD_WRITESTIME))
            changeTime = SafeUtc(descriptor.ftLastWriteTime);

        long? length = null;
        if (descriptor.dwFlags.HasFlag(FD_FLAGS.FD_FILESIZE))
            length = unchecked((long)descriptor.nFileSize);

        return new()
        {
            Name = descriptor.cFileName,
            IsDirectory = descriptor.dwFlags.HasFlag(FD_FLAGS.FD_ATTRIBUTES) && descriptor.dwFileAttributes.HasFlag(FileFlagsAndAttributes.FILE_ATTRIBUTE_DIRECTORY),
            Length = length,
            ChangeTimeUtc = changeTime,
        };
    }
}
