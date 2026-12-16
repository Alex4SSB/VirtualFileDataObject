using static Vanara.PInvoke.Kernel32;
using DROPIMAGETYPE = Vanara.PInvoke.Shell32.DROPIMAGETYPE;

namespace VirtualFiles;

/// <summary>
/// CFSTR_DROPDESCRIPTION, which a shell drop target writes to the source's data object: the text it shows under
/// the drag image, e.g. "Copy to %1" with "Desktop" as <see cref="Insert"/>.
/// </summary>
/// <param name="Type">The drop image type (copy, move, link, no drop...).</param>
/// <param name="Message">The text, with %1 where <paramref name="Insert"/> goes.</param>
/// <param name="Insert">The text for %1, usually the target's name.</param>
public record DropDescription(DROPIMAGETYPE Type, string Message, string Insert)
{
    /// <summary>True when the target describes the drop, rather than clearing its description.</summary>
    public bool IsValid => Type is not DROPIMAGETYPE.DROPIMAGE_INVALID && !string.IsNullOrEmpty(Message);

    /// <summary>Reads the format's bytes (a DWORD type, then two WCHAR[MAX_PATH] strings), or null when they're too short.</summary>
    public static DropDescription? FromBytes(byte[] bytes)
    {
        if (bytes.Length < sizeof(int) + MAX_PATH * 2 * 2)
            return null;

        static string ReadString(byte[] bytes, int offset)
        {
            var text = Encoding.Unicode.GetString(bytes, offset, MAX_PATH * 2);
            var end = text.IndexOf('\0');
            return end < 0 ? text : text[..end];
        }

        return new((DROPIMAGETYPE)BitConverter.ToInt32(bytes, 0),
                   ReadString(bytes, sizeof(int)),
                   ReadString(bytes, sizeof(int) + MAX_PATH * 2));
    }
}
