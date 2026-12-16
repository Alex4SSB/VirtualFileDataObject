# VirtualFileDataObject

[![NuGet](https://img.shields.io/nuget/v/VFDO)](https://www.nuget.org/packages/VFDO)
[![Downloads](https://img.shields.io/nuget/dt/VFDO)](https://www.nuget.org/packages/VFDO)

Drag files that don't exist on disk from a WPF app to File Explorer (or any shell drop target), or put them on the clipboard for Paste. Each file's content is produced only when the target reads it, so it can come from memory, a network or a device.

Based on David Anson's [VirtualFileDataObject sample](https://dlaa.me/blog/post/9913083) (MIT), extended in [ADB Explorer](https://github.com/Alex4SSB/ADB-Explorer).

## Install

Get it from [nuget.org](https://www.nuget.org/packages/VFDO), as the package **VFDO**:

```
dotnet add package VFDO
```

or in the project file:

```xml
<PackageReference Include="VFDO" Version="0.2.1" />
```

The package ID is VFDO; the assembly and namespace are `VirtualFileDataObject` and `VirtualFiles`.
The package's copy on GitHub Packages is only a mirror, which needs a GitHub sign-in to restore.

## Features

- `CFSTR_FILEDESCRIPTORW` / `CFSTR_FILECONTENTS`, with folders, sizes over 4 GiB and change times
- Drag and drop (left or right button) with the shell's drag image and drop descriptions, and the clipboard with copy and cut
- A drag image from a `BitmapSource`, raw premultiplied BGRA pixels or an HBITMAP (`SetDragImage`)
- Files announced before their descriptors are ready (`SetFileDescriptorsPending`)
- Asynchronous transfers (`IAsyncOperation`), so the target reads content off the UI thread
- `OperationCompleted`, raised when the target reports a finished paste or drop
- Reading descriptors and contents dropped by other apps (`FileDescriptor.FromDataObject`, `ShellContentStream`)

## Usage

```csharp
using VirtualFiles;

VirtualFileDataObject data = new(DragDropEffects.Copy);
data.SetFileDescriptors(
[
    new FileDescriptor { Name = "Folder", IsDirectory = true },
    new FileDescriptor
    {
        Name = @"Folder\Hello.txt",
        // A COM IStream pointer whose reference the target takes over
        Stream = () => CreateStreamFor("Hello.txt"),
    },
]);

var effect = data.DoDragDrop(DragDropEffects.Copy);   // blocks until the drop; or
data.SetClipboard(DragDropEffects.Copy);
```

`ExcludeFromClipboardHistory` keeps files that can't be read again out of clipboard history, and
`UseDefaultDragCursors = false` replaces OLE's effect cursors with a plain arrow, for a source that draws its own drag window.

Subclass `VirtualFileDataObject` to hook logging, drop descriptions and drag feedback (`Log`, `OnCurrentEffectChanged` and the other virtual members).

See `samples/VirtualFileDataObject.Sample` for a complete WPF app.

## Requirements

.NET 10 on Windows, WPF. Depends on [Vanara](https://github.com/dahall/Vanara) (`Vanara.PInvoke.Shell32`).

## License

MIT. See [LICENSE](LICENSE).
