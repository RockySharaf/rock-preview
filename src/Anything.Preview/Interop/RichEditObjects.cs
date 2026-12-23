using System;
using System.Runtime.InteropServices;

namespace Anything.Preview.Interop;

/// <summary>richole.h's IRichEditOleCallback: RichEdit asks its host about every object it is about to hold.</summary>
[ComImport, Guid("00020D03-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IRichEditOleCallback
{
    [PreserveSig] int GetNewStorage(out IntPtr storage);
    [PreserveSig] int GetInPlaceContext(out IntPtr frame, out IntPtr document, IntPtr frameInfo);
    [PreserveSig] int ShowContainerUI(int show);
    [PreserveSig] int QueryInsertObject(ref Guid clsid, IntPtr storage, int position);
    [PreserveSig] int DeleteObject(IntPtr obj);
    [PreserveSig] int QueryAcceptData(IntPtr data, IntPtr format, int operation, int really, IntPtr metafilePicture);
    [PreserveSig] int ContextSensitiveHelp(int enter);
    [PreserveSig] int GetClipboardData(IntPtr range, int operation, out IntPtr data);
    [PreserveSig] int GetDragDropEffect(int drag, int keys, IntPtr effect);
    [PreserveSig] int GetContextMenu(short selection, IntPtr obj, IntPtr range, out IntPtr menu);
}

/// <summary>
/// Lets RichEdit hold pictures and nothing else: every other object would run its program's component inside Rock Preview.
/// The preview's RTF comes without objects already (RtfObjects); this holds if one is ever read another way. What it
/// answers otherwise is what WinForms' own callback answers for a box that takes no drops.
/// </summary>
internal sealed class PicturesOnly : IRichEditOleCallback
{
    private const int S_OK = 0, S_FALSE = 1, E_NOTIMPL = unchecked((int)0x80004001), E_FAIL = unchecked((int)0x80004005);
    private const uint StorageMode = 0x1012; // STGM_CREATE | STGM_SHARE_EXCLUSIVE | STGM_READWRITE
    private const int RECO_DROP = 1;

    // Windows' own classes for a picture without a program (metafile, bitmap, enhanced metafile), and RichEdit's for a PNG or JPEG.
    private static readonly Guid[] Pictures =
    {
        new("00000315-0000-0000-C000-000000000046"), new("00000316-0000-0000-C000-000000000046"),
        new("00000319-0000-0000-C000-000000000046"), new("53FF24D9-6414-418F-8E8D-DDD1BA692DB5"),
    };

    [DllImport("ole32.dll")]
    private static extern int CreateILockBytesOnHGlobal(IntPtr memory, [MarshalAs(UnmanagedType.Bool)] bool deleteOnRelease, out IntPtr lockBytes);
    [DllImport("ole32.dll")]
    private static extern int StgCreateDocfileOnILockBytes(IntPtr lockBytes, uint mode, uint reserved, out IntPtr storage);

    public int QueryInsertObject(ref Guid clsid, IntPtr storage, int position) =>
        Array.IndexOf(Pictures, clsid) >= 0 ? S_OK : S_FALSE;

    /// <summary>Storage in memory: RichEdit keeps a picture's data in it.</summary>
    public int GetNewStorage(out IntPtr storage)
    {
        storage = IntPtr.Zero;
        int hr = CreateILockBytesOnHGlobal(IntPtr.Zero, true, out IntPtr memory);
        if (hr < 0) return hr;
        hr = StgCreateDocfileOnILockBytes(memory, StorageMode, 0, out storage);
        Marshal.Release(memory);
        return hr;
    }

    public int GetInPlaceContext(out IntPtr frame, out IntPtr document, IntPtr frameInfo)
    {
        frame = document = IntPtr.Zero;
        return E_NOTIMPL;
    }

    public int ShowContainerUI(int show) => S_OK;
    public int DeleteObject(IntPtr obj) => S_OK;
    public int QueryAcceptData(IntPtr data, IntPtr format, int operation, int really, IntPtr metafilePicture) =>
        operation == RECO_DROP ? E_FAIL : E_NOTIMPL;
    public int ContextSensitiveHelp(int enter) => E_NOTIMPL;

    public int GetClipboardData(IntPtr range, int operation, out IntPtr data)
    {
        data = IntPtr.Zero;
        return E_NOTIMPL;
    }

    public int GetDragDropEffect(int drag, int keys, IntPtr effect)
    {
        if (effect != IntPtr.Zero) Marshal.WriteInt32(effect, 0);
        return S_OK;
    }

    public int GetContextMenu(short selection, IntPtr obj, IntPtr range, out IntPtr menu)
    {
        menu = IntPtr.Zero;
        return S_OK;
    }
}
