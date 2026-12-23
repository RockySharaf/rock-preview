using System.Runtime.InteropServices;

namespace Anything.Core;

/// <summary>The header every window notice starts with (NMHDR): 24 bytes in a 64-bit process, padded after the code.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct NoticeHeader
{
    public nint HwndFrom;
    public nuint IdFrom;
    public int Code;
}

/// <summary>
/// A list saying a row changed (the start of NMLISTVIEW): the row (-1 for all of them), and what it was and is now
/// (LVIS_SELECTED, LVIS_FOCUSED).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RowChangeNotice
{
    public NoticeHeader Header;
    public int Item;
    public int SubItem;
    public uint NewState;
    public uint OldState;
}

/// <summary>
/// A list asking for a row's tooltip (NMLVGETINFOTIPW), kept apart from the windows so its layout can be tested. The
/// header stays a struct of its own: its fields written straight into this one lose the padding after the code, and
/// every field behind it is then read from the wrong place.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct InfoTipNotice
{
    public NoticeHeader Header;
    public uint Flags;
    /// <summary>Where the text goes (the list's own tip is already in it), and how many characters fit.</summary>
    public nint Text;
    public int TextMax;
    public int Item;
    public int SubItem;
    public nint LParam;
}
